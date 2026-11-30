using System.Net;
using System.Text.Json;
using Coglatas.Application.Forms.PublicSurveys;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Tests.PostgreSql;
using Coglatas.Web.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using AdmissionHost = Coglatas.Tests.PostgreSql.ConversationAdmissionHostedHttpTests.AdmissionHost;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
[Trait("Category", "PostgreSQLIntegration")]
public sealed class AqVersionCompatibilityHostedPostgreSqlTests
{
    private const string Core = "/api/v1/core";

    [PostgreSqlFact]
    public Task AuthoringACompatibleCorrectionKeepsHistoricalLabelsAndPoolsOnlyApprovedLineage() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity);
            var publicRoute = "/api/v1/public/surveys/" + survey.EntryCode;
            var commonRoute = $"{Core}/forms/{survey.Definition.Id:D}/versions";
            var targetRoute = $"{Core}/survey-targets/{survey.Target.Id:D}";
            var feedbackRoute = $"{Core}/presentations/{survey.Presentation.Id:D}/feedback";
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            await host.LoginAsync();

            var initialForm = await GetDataAsync(guest, publicRoute);
            Assert.Equal("Raiting", Field(initialForm, "rating").GetProperty("label").GetString());
            var first = await SubmitAsync(guest, publicRoute, initialForm, "correction-intent-one", 2, HttpStatusCode.Created);

            using (var denied = await SendAsync(host.Client, HttpMethod.Post, commonRoute, Correction(survey.Definition.VersionNo)))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            await GrantAuthoringAsync(database, host, project);
            using (var unreviewed = await SendAsync(host.Client, HttpMethod.Post, commonRoute, new
            {
                expectedVersionNo = survey.Definition.VersionNo,
                action = "publish",
                fields = new[] { new { fieldKey = "rating", label = "Rating", type = "number", required = true } }
            }))
                Assert.Equal(HttpStatusCode.Conflict, unreviewed.StatusCode);
            using (var incompatible = await SendAsync(host.Client, HttpMethod.Post, commonRoute,
                       Correction(survey.Definition.VersionNo, new { maximum = 10 })))
                Assert.Equal(HttpStatusCode.Conflict, incompatible.StatusCode);

            using var published = await SendAsync(host.Client, HttpMethod.Post, commonRoute, Correction(survey.Definition.VersionNo));
            var publication = (await ReadAsync(published, HttpStatusCode.Created)).GetProperty("data");
            var newCommonId = publication.GetProperty("id").GetGuid();
            var priorVersion = await GetDataAsync(host.Client, $"{commonRoute}/{survey.Common.Id:D}");
            Assert.Equal("Raiting", Field(priorVersion, "rating").GetProperty("label").GetString());
            var nextVersion = await GetDataAsync(host.Client, $"{commonRoute}/{newCommonId:D}");
            Assert.Equal("Correct a typo", nextVersion.GetProperty("changeReason").GetString());
            Assert.Equal(["rating", "color", "materials"], nextVersion.GetProperty("compatibility").EnumerateArray()
                .Select(field => field.GetProperty("previousFieldKey").GetString()));

            using var selected = await SendAsync(host.Client, HttpMethod.Patch, targetRoute,
                new { expectedVersionNo = survey.Target.VersionNo, commonVersionId = newCommonId });
            var selectedTarget = (await ReadAsync(selected, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal(newCommonId, selectedTarget.GetProperty("commonVersionId").GetGuid());
            Assert.Equal(survey.Target.VersionNo + 1, selectedTarget.GetProperty("versionNo").GetInt64());

            var currentForm = await GetDataAsync(guest, publicRoute);
            Assert.Equal("Rating", Field(currentForm, "rating").GetProperty("label").GetString());
            Assert.NotEqual(initialForm.GetProperty("schemaDigest").GetString(), currentForm.GetProperty("schemaDigest").GetString());
            Assert.Equal(initialForm.GetProperty("localMarkerKey").GetString(), currentForm.GetProperty("localMarkerKey").GetString());
            var replay = await SubmitAsync(guest, publicRoute, initialForm, "correction-intent-one", 2, HttpStatusCode.Created);
            Assert.Equal(first.GetProperty("requestId").GetString(), replay.GetProperty("requestId").GetString());
            await SubmitAsync(guest, publicRoute, initialForm, "correction-stale-key", 5, HttpStatusCode.Conflict);
            await SubmitAsync(guest, publicRoute, currentForm, "correction-intent-two", 4, HttpStatusCode.Created);

            var feedback = await GetDataAsync(host.Client, feedbackRoute);
            var answers = feedback.GetProperty("items").EnumerateArray()
                .Select(row => row.GetProperty("answers").EnumerateArray()
                    .ToDictionary(answer => answer.GetProperty("fieldKey").GetString()!))
                .ToDictionary(row => row["rating"].GetProperty("value").GetInt32());
            Assert.Equal("Raiting", answers[2]["rating"].GetProperty("label").GetString());
            Assert.Equal("Rating", answers[4]["rating"].GetProperty("label").GetString());
            Assert.Equal("Favourite color", answers[2]["color"].GetProperty("label").GetString());
            Assert.Equal("Favorite color", answers[4]["color"].GetProperty("label").GetString());
            Assert.Equal("blue-key", answers[2]["color"].GetProperty("value").GetString());
            Assert.Equal(["Dark blue"], Labels(answers[2]["color"], "choiceLabels"));
            Assert.Equal(["Navy"], Labels(answers[4]["color"], "choiceLabels"));
            Assert.False(answers[4]["rating"].TryGetProperty("choiceLabels", out _));
            Assert.Equal(["front", "rear"], Labels(answers[2]["materials"], "value"));
            Assert.Equal(["Front sheet", "Rear sheet"], Labels(answers[2]["materials"], "choiceLabels"));
            Assert.Equal(["Cover sheet", "Back sheet"], Labels(answers[4]["materials"], "choiceLabels"));
            var summary = await GetDataAsync(host.Client, feedbackRoute + "-summary");
            var questions = summary.GetProperty("questions").EnumerateArray()
                .ToDictionary(question => question.GetProperty("fieldKey").GetString()!);
            Assert.Equal(2, questions["rating"].GetProperty("denominator").GetInt64());
            Assert.Equal(3m, questions["rating"].GetProperty("mean").GetDecimal());
            Assert.Equal(["Raiting", "Rating"], Labels(questions["rating"], "labels"));
            Assert.Equal(["Favorite color", "Favourite color"], Labels(questions["color"], "labels"));
            var blue = Assert.Single(questions["color"].GetProperty("distribution").EnumerateArray());
            Assert.Equal("blue-key", blue.GetProperty("optionKey").GetString());
            Assert.Equal(2, blue.GetProperty("responses").GetInt64());
            Assert.Equal(["Dark blue", "Navy"], Labels(blue, "labels"));
            var materials = questions["materials"].GetProperty("distribution").EnumerateArray()
                .ToDictionary(option => option.GetProperty("optionKey").GetString()!);
            Assert.Equal(2, materials["front"].GetProperty("responses").GetInt64());
            Assert.Equal(2, materials["rear"].GetProperty("responses").GetInt64());
            Assert.Equal(["Cover sheet", "Front sheet"], Labels(materials["front"], "labels"));
            Assert.Equal(["Back sheet", "Rear sheet"], Labels(materials["rear"], "labels"));

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var priorField = await db.Set<FormFieldDefinition>().SingleAsync(x => x.FormVersionId == survey.Common.Id && x.FieldKey == "rating");
            var nextField = await db.Set<FormFieldDefinition>().SingleAsync(x => x.FormVersionId == newCommonId && x.FieldKey == "rating");
            Assert.Equal(priorField.Id, nextField.CompatiblePreviousFieldId);
            Assert.Equal(priorField.Id, nextField.CompatibilityRootFieldId);
            Assert.Equal(2, await db.Set<PublishedSurveySchema>().CountAsync(x => x.SurveyTargetId == survey.Target.Id));
            Assert.Equal(2, await db.Set<FormSubmission>().CountAsync(x => x.SurveyTargetId == survey.Target.Id));
        });

    [PostgreSqlFact]
    public Task ReviewedIncompatibleCommonPublicationRequiresExplicitTargetReplacement() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false);
            var formRoute = $"{Core}/forms/{survey.Definition.Id:D}";
            var versions = formRoute + "/versions";
            var targetRoute = $"{Core}/survey-targets/{survey.Target.Id:D}";
            var publicRoute = "/api/v1/public/surveys/" + survey.EntryCode;
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var original = await GetDataAsync(guest, publicRoute);
            var accepted = await SubmitAsync(guest, publicRoute, original, "old-schema-intent", 2, HttpStatusCode.Created, includeChoiceFixtures: false);

            await host.LoginAsync();
            await GrantAuthoringAsync(database, host, project, editOnly: true);
            var fields = new[]
            {
                new { fieldKey = "rating", label = "Updated meaning", type = "number", required = true, constraints = new { minimum = 4 } }
            };
            using var draft = await SendAsync(host.Client, HttpMethod.Put, formRoute + "/question-draft",
                new { expectedVersionNo = 0, fields });
            var revision = (await ReadAsync(draft, HttpStatusCode.OK)).GetProperty("data").GetProperty("revision").GetInt64();
            object PublishRequest(long expectedDraftRevision, string? reason) =>
                new { expectedVersionNo = survey.Definition.VersionNo, expectedDraftRevision, action = "publish", changeReason = reason };
            using (var denied = await SendAsync(host.Client, HttpMethod.Post, versions, PublishRequest(revision, "Change rating scale")))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            await GrantCapabilityAsync(database, host, project, "survey.manage");
            using (var missingReason = await SendAsync(host.Client, HttpMethod.Post, versions, PublishRequest(revision, null)))
                Assert.Equal(HttpStatusCode.Conflict, missingReason.StatusCode);
            using (var stale = await SendAsync(host.Client, HttpMethod.Post, versions, PublishRequest(revision + 1, "Change rating scale")))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            using var published = await SendAsync(host.Client, HttpMethod.Post, versions, PublishRequest(revision, "Change rating scale"));
            var newCommonId = (await ReadAsync(published, HttpStatusCode.Created)).GetProperty("data").GetProperty("id").GetGuid();
            var publishedVersion = await GetDataAsync(host.Client, $"{versions}/{newCommonId:D}");
            Assert.Equal("Change rating scale", publishedVersion.GetProperty("changeReason").GetString());
            Assert.Empty(publishedVersion.GetProperty("compatibility").EnumerateArray());
            var retainedDraft = await GetDataAsync(host.Client, formRoute + "/question-draft");
            Assert.Equal(revision + 1, retainedDraft.GetProperty("revision").GetInt64());
            var stillBound = await GetDataAsync(guest, publicRoute);
            Assert.Equal(original.GetProperty("versionRef").GetString(), stillBound.GetProperty("versionRef").GetString());
            Assert.Equal("Raiting", Field(stillBound, "rating").GetProperty("label").GetString());

            using (var unconfirmed = await SendAsync(host.Client, HttpMethod.Patch, targetRoute,
                       new { expectedVersionNo = survey.Target.VersionNo, commonVersionId = newCommonId }))
                Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
            using (var staleTarget = await SendAsync(host.Client, HttpMethod.Patch, targetRoute,
                       new { expectedVersionNo = survey.Target.VersionNo + 1, commonVersionId = newCommonId, acceptIncompatiblePublication = true }))
                Assert.Equal(HttpStatusCode.Conflict, staleTarget.StatusCode);
            using var replacement = await SendAsync(host.Client, HttpMethod.Patch, targetRoute,
                new { expectedVersionNo = survey.Target.VersionNo, commonVersionId = newCommonId, acceptIncompatiblePublication = true });
            var replaced = (await ReadAsync(replacement, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal(newCommonId, replaced.GetProperty("commonVersionId").GetGuid());

            var current = await GetDataAsync(guest, publicRoute);
            Assert.Equal("Updated meaning", Field(current, "rating").GetProperty("label").GetString());
            Assert.Equal(original.GetProperty("localMarkerKey").GetString(), current.GetProperty("localMarkerKey").GetString());
            var replay = await SubmitAsync(guest, publicRoute, original, "old-schema-intent", 2, HttpStatusCode.Created, includeChoiceFixtures: false);
            Assert.Equal(accepted.GetProperty("requestId").GetString(), replay.GetProperty("requestId").GetString());
            await SubmitAsync(guest, publicRoute, original, "uncommitted-old-schema", 5, HttpStatusCode.Conflict, includeChoiceFixtures: false);
            await SubmitAsync(guest, publicRoute, current, "new-schema-intent", 5, HttpStatusCode.Created, includeChoiceFixtures: false);

            var feedback = await GetDataAsync(host.Client, $"{Core}/presentations/{survey.Presentation.Id:D}/feedback");
            var labels = feedback.GetProperty("items").EnumerateArray().Select(row =>
                    Assert.Single(row.GetProperty("answers").EnumerateArray()))
                .ToDictionary(answer => answer.GetProperty("value").GetInt32(), answer => answer.GetProperty("label").GetString());
            Assert.Equal("Raiting", labels[2]);
            Assert.Equal("Updated meaning", labels[5]);
            var summary = await GetDataAsync(host.Client, $"{Core}/presentations/{survey.Presentation.Id:D}/feedback-summary");
            Assert.Equal(2, summary.GetProperty("responses").GetInt64());
            Assert.Empty(summary.GetProperty("questions").EnumerateArray());

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var unlinked = await db.Set<FormFieldDefinition>().SingleAsync(field => field.FormVersionId == newCommonId);
            Assert.Null(unlinked.CompatiblePreviousFieldId);
            Assert.Null(unlinked.CompatibilityRootFieldId);
            Assert.Equal(host.Actor.Id, (await db.AuditLogs.SingleAsync(row =>
                row.EntityId == newCommonId && row.Action == "aq.form.version.publish-unlinked")).ActorUserId);
            var replacementAudit = await db.AuditLogs.SingleAsync(row =>
                row.EntityId == survey.Target.Id && row.Action == "aq.target.common-version.publish-unlinked");
            using var recordedBinding = JsonDocument.Parse(Assert.IsType<string>(replacementAudit.MetadataJson));
            Assert.Equal(survey.Common.Id, recordedBinding.RootElement.GetProperty("previousCommonVersionId").GetGuid());
            Assert.Equal(newCommonId, recordedBinding.RootElement.GetProperty("commonVersionId").GetGuid());
            Assert.Equal(2, await db.Set<PublishedSurveySchema>().CountAsync(schema => schema.SurveyTargetId == survey.Target.Id));
            Assert.Equal(2, await db.Set<FormSubmission>().CountAsync(submission => submission.SurveyTargetId == survey.Target.Id));
        });

    [PostgreSqlFact]
    public Task ReviewedIncompatibleAdditionalQuestionsRequireExplicitTargetReplacement() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false);
            var targetRoute = $"{Core}/survey-targets/{survey.Target.Id:D}";
            var publicRoute = "/api/v1/public/surveys/" + survey.EntryCode;
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var original = await GetDataAsync(guest, publicRoute);
            await SubmitAsync(guest, publicRoute, original, "before-additional-replacement", 2, HttpStatusCode.Created, includeChoiceFixtures: false);

            await host.LoginAsync();
            await GrantAuthoringAsync(database, host, project);
            using var draft = await SendAsync(host.Client, HttpMethod.Put, targetRoute + "/question-draft", new
            {
                expectedVersionNo = 0,
                fields = new[] { new { fieldKey = "follow-up", label = "Follow-up", type = "text", required = false } }
            });
            var revision = (await ReadAsync(draft, HttpStatusCode.OK)).GetProperty("data").GetProperty("revision").GetInt64();
            var publicationRoute = targetRoute + "/question-set-versions";
            object PublishRequest(bool acceptIncompatiblePublication) => new
            {
                expectedVersionNo = survey.Target.VersionNo,
                expectedDraftRevision = revision,
                action = "publish",
                changeReason = "Add a follow-up",
                acceptIncompatiblePublication
            };
            using (var unconfirmed = await SendAsync(host.Client, HttpMethod.Post, publicationRoute, PublishRequest(false)))
                Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
            Assert.Equal(original.GetProperty("versionRef").GetString(),
                (await GetDataAsync(guest, publicRoute)).GetProperty("versionRef").GetString());

            using var published = await SendAsync(host.Client, HttpMethod.Post, publicationRoute, PublishRequest(true));
            var versionId = (await ReadAsync(published, HttpStatusCode.Created)).GetProperty("data").GetProperty("id").GetGuid();
            var detail = await GetDataAsync(host.Client, $"{publicationRoute}/{versionId:D}");
            Assert.Equal("Add a follow-up", detail.GetProperty("changeReason").GetString());
            Assert.Empty(detail.GetProperty("compatibility").EnumerateArray());
            var updated = await GetDataAsync(guest, publicRoute);
            Assert.Equal("Follow-up", Field(updated, "follow-up").GetProperty("label").GetString());
            Assert.NotEqual(original.GetProperty("versionRef").GetString(), updated.GetProperty("versionRef").GetString());
            Assert.Equal(original.GetProperty("localMarkerKey").GetString(), updated.GetProperty("localMarkerKey").GetString());
            Assert.Equal(revision + 1, (await GetDataAsync(host.Client, targetRoute + "/question-draft")).GetProperty("revision").GetInt64());

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var oldBinding = await db.Set<PublishedSurveySchema>().SingleAsync(row => row.SurveyTargetId == survey.Target.Id &&
                row.VersionRef == original.GetProperty("versionRef").GetString());
            Assert.Equal(1, await db.Set<FormSubmission>().CountAsync(row => row.PublishedSurveySchemaId == oldBinding.Id));
            Assert.Equal(host.Actor.Id, (await db.AuditLogs.SingleAsync(row =>
                row.EntityId == versionId && row.Action == "aq.target.questions.publish-unlinked")).ActorUserId);
        });

    [PostgreSqlFact]
    public Task UnansweredFormCanPublishNewQuestionIdentitiesWithoutCompatibility() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false);
            await host.LoginAsync();
            await GrantAuthoringAsync(database, host, project);
            var versions = $"{Core}/forms/{survey.Definition.Id:D}/versions";
            using var published = await SendAsync(host.Client, HttpMethod.Post, versions, new
            {
                expectedVersionNo = survey.Definition.VersionNo,
                action = "publish",
                changeReason = "Add a question",
                fields = new object[]
                {
                    new { fieldKey = "rating", label = "Raiting", type = "number", required = true },
                    new
                    {
                        fieldKey = "rating-copy", label = "Rating follow-up", type = "singleChoice", required = false,
                        options = new[] { new { optionKey = "choice-copy", label = "Follow-up" } }
                    }
                }
            });
            var publication = (await ReadAsync(published, HttpStatusCode.Created)).GetProperty("data");
            var nextId = publication.GetProperty("id").GetGuid();
            var prior = await GetDataAsync(host.Client, $"{versions}/{survey.Common.Id:D}");
            Assert.Equal("rating", Assert.Single(prior.GetProperty("fields").EnumerateArray()).GetProperty("fieldKey").GetString());

            var current = await GetDataAsync(host.Client, $"{versions}/{nextId:D}");
            var fields = current.GetProperty("fields").EnumerateArray().ToArray();
            Assert.Collection(fields,
                field => Assert.Equal("rating", field.GetProperty("fieldKey").GetString()),
                field => Assert.Equal("rating-copy", field.GetProperty("fieldKey").GetString()));
            Assert.Equal("choice-copy", Assert.Single(fields[1].GetProperty("options").EnumerateArray()).GetProperty("optionKey").GetString());
            Assert.True(!current.TryGetProperty("compatibility", out var compatibility) || compatibility.ValueKind == JsonValueKind.Null);
        });

    [PostgreSqlFact]
    public Task SavedDraftsRetainIndependentEditsAndLeavePublishedSchemaUnchanged() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false);
            var commonDraftRoute = $"{Core}/forms/{survey.Definition.Id:D}/question-draft";
            var targetDraftRoute = $"{Core}/survey-targets/{survey.Target.Id:D}/question-draft";
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var publicRoute = "/api/v1/public/surveys/" + survey.EntryCode;
            var original = await GetDataAsync(guest, publicRoute);
            await host.LoginAsync();
            using (var denied = await host.Client.GetAsync(commonDraftRoute))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            await GrantAuthoringAsync(database, host, project, editOnly: true);

            Assert.Equal(0, (await GetDataAsync(host.Client, commonDraftRoute)).GetProperty("revision").GetInt64());
            var questions = new[]
            {
                new { fieldKey = "rating", label = "Unpublished label", type = "number", required = true },
                new { fieldKey = "follow-up", label = "Reason", type = "text", required = false }
            };
            using var initial = await SendAsync(host.Client, HttpMethod.Put, commonDraftRoute,
                new { expectedVersionNo = 0, fields = questions });
            var saved = (await ReadAsync(initial, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal(1, saved.GetProperty("revision").GetInt64());

            var firstEdit = SendAsync(host.Client, HttpMethod.Patch, commonDraftRoute + "/questions",
                new
                {
                    expectedVersionNo = 1,
                    field = new { fieldKey = "rating", label = "First change", type = "number", required = true }
                });
            var secondEdit = SendAsync(host.Client, HttpMethod.Patch, commonDraftRoute + "/questions",
                new
                {
                    expectedVersionNo = 1,
                    field = new { fieldKey = "follow-up", label = "Second change", type = "text", required = false }
                });
            await Task.WhenAll(firstEdit, secondEdit);
            using var first = await firstEdit;
            using var second = await secondEdit;
            await ReadAsync(first, HttpStatusCode.OK);
            await ReadAsync(second, HttpStatusCode.OK);
            using var stale = await SendAsync(host.Client, HttpMethod.Put, commonDraftRoute,
                new { expectedVersionNo = 1, fields = questions });
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            using var targetDraft = await SendAsync(host.Client, HttpMethod.Put, targetDraftRoute,
                new { expectedVersionNo = 0, fields = Array.Empty<object>() });
            await ReadAsync(targetDraft, HttpStatusCode.OK);
            var reopened = await GetDataAsync(host.Client, commonDraftRoute);
            Assert.Equal(3, reopened.GetProperty("revision").GetInt64());
            Assert.Equal(["First change", "Second change"], reopened.GetProperty("questions").EnumerateArray()
                .Select(question => question.GetProperty("field").GetProperty("label").GetString()));
            Assert.Empty((await GetDataAsync(host.Client, targetDraftRoute)).GetProperty("questions").EnumerateArray());

            var published = await GetDataAsync(guest, publicRoute);
            Assert.Equal(original.GetProperty("schemaDigest").GetString(), published.GetProperty("schemaDigest").GetString());
            Assert.Equal("Raiting", Assert.Single(published.GetProperty("fields").EnumerateArray()).GetProperty("label").GetString());
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            Assert.Equal(2, await db.Set<SurveyQuestionDraft>().CountAsync());

            var versions = $"{Core}/forms/{survey.Definition.Id:D}/versions";
            using var editorPublish = await SendAsync(host.Client, HttpMethod.Post, versions,
                new { expectedVersionNo = survey.Definition.VersionNo, expectedDraftRevision = 3, action = "publish" });
            Assert.Equal(HttpStatusCode.NotFound, editorPublish.StatusCode);
            await GrantCapabilityAsync(database, host, project, "survey.manage");

            using var unreviewedPublish = await SendAsync(host.Client, HttpMethod.Post, versions,
                new { expectedVersionNo = survey.Definition.VersionNo, fields = questions, action = "publish" });
            Assert.Equal(HttpStatusCode.Conflict, unreviewedPublish.StatusCode);
            using var staleReview = await SendAsync(host.Client, HttpMethod.Post, versions,
                new { expectedVersionNo = survey.Definition.VersionNo, expectedDraftRevision = 2, action = "publish" });
            Assert.Equal(HttpStatusCode.Conflict, staleReview.StatusCode);
            using var publication = await SendAsync(host.Client, HttpMethod.Post, versions,
                new { expectedVersionNo = survey.Definition.VersionNo, expectedDraftRevision = 3, action = "publish" });
            var id = (await ReadAsync(publication, HttpStatusCode.Created)).GetProperty("data").GetProperty("id").GetGuid();
            var reviewed = await GetDataAsync(host.Client, $"{versions}/{id:D}");
            Assert.Equal(["First change", "Second change"], reviewed.GetProperty("fields").EnumerateArray()
                .Select(field => field.GetProperty("label").GetString()));
            Assert.Equal(4, (await GetDataAsync(host.Client, commonDraftRoute)).GetProperty("revision").GetInt64());
        });

    [PostgreSqlFact]
    public Task AuthorizedChoiceOrderPublicationProjectsMetadataAndAcceptsStableKeys() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false, includeChoice: true);
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var publicRoute = "/api/v1/public/surveys/" + survey.EntryCode;
            var versions = $"{Core}/forms/{survey.Definition.Id:D}/versions";
            var targetRoute = $"{Core}/survey-targets/{survey.Target.Id:D}";
            var original = await GetDataAsync(guest, publicRoute);
            Assert.All(original.GetProperty("fields").EnumerateArray(),
                field => Assert.False(field.TryGetProperty("constraints", out _)));
            await host.LoginAsync();

            object Publication(int algorithmVersion, string fieldType = "singleChoice") => new
            {
                expectedVersionNo = survey.Definition.VersionNo,
                action = "publish",
                changeReason = "Vary the presentation order",
                compatibility = new[]
                {
                    new { previousFieldKey = "rating", fieldKey = "rating" },
                    new { previousFieldKey = "rating-choice", fieldKey = "rating-choice" },
                },
                fields = new object[]
                {
                    new { fieldKey = "rating", label = "Rating", type = "number", required = true },
                    new
                    {
                        fieldKey = "rating-choice", label = "Choose a view", type = fieldType, required = true,
                        options = new[] { new { optionKey = "river", label = "River" }, new { optionKey = "sky", label = "Sky" } },
                        constraints = new { choiceOrderVersion = algorithmVersion },
                    }
                },
            };

            using (var denied = await SendAsync(host.Client, HttpMethod.Post, versions, Publication(1)))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            await GrantAuthoringAsync(database, host, project);
            using (var unsupported = await SendAsync(host.Client, HttpMethod.Post, versions, Publication(2)))
                Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
            using (var wrongType = await SendAsync(host.Client, HttpMethod.Post, versions, Publication(1, "number")))
                Assert.Equal(HttpStatusCode.BadRequest, wrongType.StatusCode);

            using var accepted = await SendAsync(host.Client, HttpMethod.Post, versions, Publication(1));
            var version = (await ReadAsync(accepted, HttpStatusCode.Created)).GetProperty("data").GetProperty("id").GetGuid();
            using var selected = await SendAsync(host.Client, HttpMethod.Patch, targetRoute, new
            {
                expectedVersionNo = survey.Target.VersionNo, commonVersionId = version,
            });
            await ReadAsync(selected, HttpStatusCode.OK);
            var updated = await GetDataAsync(guest, publicRoute);
            Assert.NotEqual(original.GetProperty("schemaDigest").GetString(), updated.GetProperty("schemaDigest").GetString());
            var question = Assert.Single(updated.GetProperty("fields").EnumerateArray(),
                field => field.GetProperty("fieldKey").GetString() == "rating-choice");
            Assert.Equal(1, question.GetProperty("constraints").GetProperty("choiceOrderVersion").GetInt32());
            Assert.Equal(["river", "sky"], question.GetProperty("options").EnumerateArray()
                .Select(option => option.GetProperty("optionKey").GetString()));
            using var response = await SendAsync(guest, HttpMethod.Post, publicRoute + "/submissions", new
            {
                versionRef = updated.GetProperty("versionRef").GetString(),
                schemaDigest = updated.GetProperty("schemaDigest").GetString(),
                answers = new object[]
                {
                    new { fieldKey = "rating", value = 3 },
                    new { fieldKey = "rating-choice", value = "sky" }
                },
            }, "choice-order-intent");
            await ReadAsync(response, HttpStatusCode.Created);

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var persistedField = await db.Set<FormFieldDefinition>().SingleAsync(field =>
                field.FormVersionId == version && field.FieldKey == "rating-choice");
            var selectedValue = await db.Set<FormSubmissionValue>().SingleAsync(value =>
                value.FormFieldDefinitionId == persistedField.Id);
            Assert.Equal("\"sky\"", selectedValue.ValueJson);
            Assert.Equal(1, persistedField.ToSurveyField().Constraints!.ChoiceOrderVersion);
        });

    [PostgreSqlFact]
    public Task PublishedLabelTranslationsRemainBoundToTheirVersion()
        => AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false, includeChoice: true);
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var publicRoute = "/api/v1/public/surveys/" + survey.EntryCode;
            var versions = $"{Core}/forms/{survey.Definition.Id:D}/versions";
            var original = await GetDataAsync(guest, publicRoute);
            await host.LoginAsync();
            await GrantAuthoringAsync(database, host, project);
            using var published = await SendAsync(host.Client, HttpMethod.Post, versions, new
            {
                expectedVersionNo = survey.Definition.VersionNo,
                action = "publish",
                changeReason = "Translate published labels",
                compatibility = new[]
                {
                    new { previousFieldKey = "rating", fieldKey = "rating" },
                    new { previousFieldKey = "rating-choice", fieldKey = "rating-choice" },
                },
                fields = new object[]
                {
                    new { fieldKey = "rating", label = "Rating", type = "number", required = true },
                    new
                    {
                        fieldKey = "rating-choice", label = "景色", type = "singleChoice", required = true,
                        constraints = new { labelTranslations = new { en = "Choose a view" } },
                        options = new object[]
                        {
                            new { optionKey = "river", label = "川", labelTranslations = new { en = "River" } },
                            new { optionKey = "sky", label = "空" },
                        },
                    },
                },
            });
            var next = (await ReadAsync(published, HttpStatusCode.Created)).GetProperty("data").GetProperty("id").GetGuid();
            using var selected = await SendAsync(host.Client, HttpMethod.Patch, $"{Core}/survey-targets/{survey.Target.Id:D}",
                new { expectedVersionNo = survey.Target.VersionNo, commonVersionId = next });
            await ReadAsync(selected, HttpStatusCode.OK);

            var current = await GetDataAsync(guest, publicRoute);
            Assert.NotEqual(original.GetProperty("schemaDigest").GetString(), current.GetProperty("schemaDigest").GetString());
            var choice = Choice(current);
            Assert.Equal("景色", choice.GetProperty("label").GetString());
            Assert.Equal("Choose a view", choice.GetProperty("constraints").GetProperty("labelTranslations").GetProperty("en").GetString());
            Assert.Collection(choice.GetProperty("options").EnumerateArray(), river =>
            {
                Assert.Equal("river", river.GetProperty("optionKey").GetString());
                Assert.Equal("River", river.GetProperty("labelTranslations").GetProperty("en").GetString());
            }, sky =>
            {
                Assert.Equal("sky", sky.GetProperty("optionKey").GetString());
                Assert.False(sky.TryGetProperty("labelTranslations", out _));
            });

            var previous = Choice(await GetDataAsync(host.Client, $"{versions}/{survey.Common.Id:D}"));
            Assert.Equal("Choose a view", previous.GetProperty("label").GetString());
            Assert.All(previous.GetProperty("options").EnumerateArray(), option =>
                Assert.False(option.TryGetProperty("labelTranslations", out _)));

            static JsonElement Choice(JsonElement data) => Assert.Single(data.GetProperty("fields").EnumerateArray(),
                field => field.GetProperty("fieldKey").GetString() == "rating-choice");
        });

    [PostgreSqlFact]
    public Task ReviewedTargetDraftRequiresPublicationAuthority() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false);
            var targetRoute = $"{Core}/survey-targets/{survey.Target.Id:D}";
            var draftRoute = targetRoute + "/question-draft";
            var versionsRoute = targetRoute + "/question-set-versions";
            var publicRoute = "/api/v1/public/surveys/" + survey.EntryCode;
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var original = await GetDataAsync(guest, publicRoute);
            var originalDigest = original.GetProperty("schemaDigest").GetString();
            await host.LoginAsync();
            await GrantAuthoringAsync(database, host, project, editOnly: true);

            var fields = new[]
            {
                new { fieldKey = "target-comment", label = "Presentation comment", type = "text", required = false }
            };
            using var save = await SendAsync(host.Client, HttpMethod.Put, draftRoute, new { expectedVersionNo = 0, fields });
            var draft = (await ReadAsync(save, HttpStatusCode.OK)).GetProperty("data");
            var reviewedRevision = draft.GetProperty("revision").GetInt64();
            using var unchangedSave = await SendAsync(host.Client, HttpMethod.Put, draftRoute,
                new { expectedVersionNo = reviewedRevision, fields });
            var unchanged = (await ReadAsync(unchangedSave, HttpStatusCode.OK)).GetProperty("data");
            Assert.Equal(reviewedRevision, unchanged.GetProperty("revision").GetInt64());
            var publish = new { expectedVersionNo = survey.Target.VersionNo, expectedDraftRevision = reviewedRevision, action = "publish" };
            using var denied = await SendAsync(host.Client, HttpMethod.Post, versionsRoute, publish);
            Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            var afterDenied = await GetDataAsync(guest, publicRoute);
            Assert.Equal(originalDigest, afterDenied.GetProperty("schemaDigest").GetString());
            Assert.Equal(reviewedRevision, (await GetDataAsync(host.Client, draftRoute)).GetProperty("revision").GetInt64());

            await GrantCapabilityAsync(database, host, project, "survey.manage");
            using var accepted = await SendAsync(host.Client, HttpMethod.Post, versionsRoute, publish);
            var newVersion = (await ReadAsync(accepted, HttpStatusCode.Created)).GetProperty("data").GetProperty("id").GetGuid();
            var detail = await GetDataAsync(host.Client, $"{versionsRoute}/{newVersion:D}");
            Assert.Equal("Presentation comment", Assert.Single(detail.GetProperty("fields").EnumerateArray()).GetProperty("label").GetString());
            Assert.Equal(reviewedRevision + 1, (await GetDataAsync(host.Client, draftRoute)).GetProperty("revision").GetInt64());
            var current = await GetDataAsync(guest, publicRoute);
            Assert.NotEqual(originalDigest, current.GetProperty("schemaDigest").GetString());
            Assert.Equal(["Raiting", "Presentation comment"], current.GetProperty("fields").EnumerateArray()
                .Select(field => field.GetProperty("label").GetString()));

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var savedAudit = await db.Set<AuditLog>().SingleAsync(x =>
                x.Action == "aq.target.draft.save" && x.EntityId == survey.Target.Id);
            Assert.Equal(host.Actor.Id, savedAudit.ActorUserId);
            Assert.NotEqual(default, savedAudit.CreatedAt);
            using var savedMetadata = JsonDocument.Parse(Assert.IsType<string>(savedAudit.MetadataJson));
            Assert.Equal(reviewedRevision, savedMetadata.RootElement.GetProperty("draftRevision").GetInt64());
            Assert.Single(savedMetadata.RootElement.EnumerateObject());

            var publishedAudit = await db.Set<AuditLog>().SingleAsync(x => x.Action == "aq.target.questions.publish");
            Assert.Equal(newVersion, publishedAudit.EntityId);
            Assert.Equal(host.Actor.Id, publishedAudit.ActorUserId);
            using var publishedMetadata = JsonDocument.Parse(Assert.IsType<string>(publishedAudit.MetadataJson));
            Assert.Equal(survey.Target.Id, publishedMetadata.RootElement.GetProperty("ownerId").GetGuid());
            Assert.Equal(survey.Target.VersionNo, publishedMetadata.RootElement.GetProperty("publishedVersion").GetInt64());
            Assert.Equal(reviewedRevision, publishedMetadata.RootElement.GetProperty("reviewedDraftRevision").GetInt64());
            Assert.Equal(3, publishedMetadata.RootElement.EnumerateObject().Count());
        });

    [PostgreSqlFact]
    public Task DormantBranchKeepsQuestionHistoryPrivateAndDoesNotBlockReviewedPublication() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false);
            var target = survey.Target;
            var targetRoute = $"{Core}/survey-targets/{target.Id:D}";
            var versionsRoute = targetRoute + "/question-set-versions";
            var draftRoute = targetRoute + "/question-draft";
            var occupiedNumber = checked((int)target.VersionNo);
            Guid priorVersionId;
            Guid dormantVersionId;
            await using (var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database))
            {
                var active = await db.Set<PublishedSurveySchema>().SingleAsync(schema => schema.Id == target.PublishedSchemaId);
                var common = await db.Set<FormVersion>().Include(version => version.Fields)
                    .SingleAsync(version => version.Id == active.FormVersionId);
                var prior = await db.Set<TargetQuestionSetVersion>().SingleAsync(version => version.Id == active.TargetQuestionSetVersionId);
                priorVersionId = prior.Id;
                const string rules = """{"version":1,"questions":[{"fieldKey":"rating","transitions":[]}]}""";
                var prepared = SurveyBranchPublication.Prepare(target, active, common, prior, occupiedNumber,
                    "synthetic-dormant-for-history", rules, DateTimeOffset.UtcNow);
                var dormant = PublishedSurveySchema.AssembleInactiveBranch(target, common, prepared);
                dormantVersionId = prepared.AdditionalVersion.Id;
                db.AddRange(prepared.AdditionalVersion, dormant);
                await db.SaveChangesAsync();
            }

            await host.LoginAsync();
            await GrantAuthoringAsync(database, host, project);
            var initialPage = await GetDataAsync(host.Client, versionsRoute + "?pageSize=1");
            Assert.Equal(priorVersionId, Assert.Single(initialPage.GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
            Assert.False(initialPage.TryGetProperty("nextCursor", out var initialCursor) && initialCursor.ValueKind != JsonValueKind.Null);
            using var dormantDetail = await host.Client.GetAsync($"{versionsRoute}/{dormantVersionId:D}");
            Assert.Equal(HttpStatusCode.NotFound, dormantDetail.StatusCode);

            using var saved = await SendAsync(host.Client, HttpMethod.Put, draftRoute, new
            {
                expectedVersionNo = 0,
                fields = new[] { new { fieldKey = "new-question", label = "New question", type = "text", required = false } }
            });
            var revision = (await ReadAsync(saved, HttpStatusCode.OK)).GetProperty("data").GetProperty("revision").GetInt64();
            var request = new { expectedVersionNo = target.VersionNo, expectedDraftRevision = revision, action = "publish" };
            using var published = await SendAsync(host.Client, HttpMethod.Post, versionsRoute, request);
            var current = (await ReadAsync(published, HttpStatusCode.Created)).GetProperty("data");
            var currentVersionId = current.GetProperty("id").GetGuid();
            Assert.Equal(occupiedNumber + 1, current.GetProperty("versionNo").GetInt32());
            using var stale = await SendAsync(host.Client, HttpMethod.Post, versionsRoute, request);
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
            Assert.Equal(revision + 1, (await GetDataAsync(host.Client, draftRoute)).GetProperty("revision").GetInt64());

            var firstPage = await GetDataAsync(host.Client, versionsRoute + "?pageSize=1");
            var cursor = Uri.EscapeDataString(Assert.IsType<string>(firstPage.GetProperty("nextCursor").GetString()));
            var secondPage = await GetDataAsync(host.Client, $"{versionsRoute}?pageSize=1&cursor={cursor}");
            var visibleVersionIds = firstPage.GetProperty("items").EnumerateArray().Concat(secondPage.GetProperty("items").EnumerateArray())
                .Select(item => item.GetProperty("id").GetGuid());
            Assert.Equal(new[] { priorVersionId, currentVersionId }.Order(), visibleVersionIds.Order());
            Assert.False(secondPage.TryGetProperty("nextCursor", out var lastCursor) && lastCursor.ValueKind != JsonValueKind.Null);
            Assert.Empty((await GetDataAsync(host.Client, $"{versionsRoute}/{priorVersionId:D}")).GetProperty("fields").EnumerateArray());
            var currentDetail = await GetDataAsync(host.Client, $"{versionsRoute}/{currentVersionId:D}");
            Assert.Equal("new-question", Assert.Single(currentDetail.GetProperty("fields").EnumerateArray()).GetProperty("fieldKey").GetString());

            await using var final = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var storedTarget = await final.Set<SurveyTarget>().SingleAsync(item => item.Id == target.Id);
            var schema = await final.Set<PublishedSurveySchema>().SingleAsync(item => item.Id == storedTarget.PublishedSchemaId);
            Assert.Equal(target.VersionNo + 1, storedTarget.VersionNo);
            Assert.Equal(currentVersionId, schema.TargetQuestionSetVersionId);
            Assert.Null(schema.BranchSnapshotJson);
            Assert.Equal(3, await final.Set<TargetQuestionSetVersion>().CountAsync(item => item.SurveyTargetId == target.Id));
        });

    [PostgreSqlFact]
    public Task ReviewedPublicationRaceCommitsOneVersionAndPreservesNewDraftEdits() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, includeChoiceFixtures: false);
            var formRoute = $"{Core}/forms/{survey.Definition.Id:D}";
            var drafts = formRoute + "/question-draft";
            var versions = formRoute + "/versions";
            var publicationVersion = survey.Definition.VersionNo;
            await host.LoginAsync();
            await GrantAuthoringAsync(database, host, project);

            async Task<long> SaveDraft(long expectedRevision, string label)
            {
                using var save = await SendAsync(host.Client, HttpMethod.Put, drafts, new
                {
                    expectedVersionNo = expectedRevision,
                    fields = new[] { new { fieldKey = "rating", label, type = "number", required = true } }
                });
                return (await ReadAsync(save, HttpStatusCode.OK)).GetProperty("data").GetProperty("revision").GetInt64();
            }

            object PublishRequest(long revision) => new
            {
                expectedVersionNo = publicationVersion, expectedDraftRevision = revision, action = "publish"
            };

            var firstRevision = await SaveDraft(0, "Original draft edit");
            var reviewedRevision = await SaveDraft(firstRevision, "Reviewed change");
            using var stale = await SendAsync(host.Client, HttpMethod.Post, versions, PublishRequest(firstRevision));
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            var first = SendAsync(host.Client, HttpMethod.Post, versions, PublishRequest(reviewedRevision));
            var second = SendAsync(host.Client, HttpMethod.Post, versions, PublishRequest(reviewedRevision));
            await Task.WhenAll(first, second);
            using var firstResponse = await first;
            using var secondResponse = await second;
            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict],
                new[] { firstResponse.StatusCode, secondResponse.StatusCode }.Order());
            var successful = firstResponse.StatusCode == HttpStatusCode.Created ? firstResponse : secondResponse;
            var version = (await ReadAsync(successful, HttpStatusCode.Created)).GetProperty("data").GetProperty("id").GetGuid();

            Assert.Equal(reviewedRevision + 2, await SaveDraft(reviewedRevision + 1, "Next unpublished edit"));
            var published = await GetDataAsync(host.Client, $"{versions}/{version:D}");
            Assert.Equal("Reviewed change", Assert.Single(published.GetProperty("fields").EnumerateArray()).GetProperty("label").GetString());
            var prior = await GetDataAsync(host.Client, $"{versions}/{survey.Common.Id:D}");
            Assert.Equal("Raiting", Assert.Single(prior.GetProperty("fields").EnumerateArray()).GetProperty("label").GetString());

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            Assert.Equal(2, await db.Set<FormVersion>().CountAsync(x => x.FormDefinitionId == survey.Definition.Id));
            var audit = await db.Set<AuditLog>().SingleAsync(x => x.Action == "aq.form.version.publish");
            Assert.Equal(version, audit.EntityId);
            Assert.Equal(host.Actor.Id, audit.ActorUserId);
            using var metadata = JsonDocument.Parse(Assert.IsType<string>(audit.MetadataJson));
            Assert.Equal(reviewedRevision, metadata.RootElement.GetProperty("reviewedDraftRevision").GetInt64());
        });

    private static object Correction(long expectedVersionNo, object? constraints = null) => new
    {
        expectedVersionNo,
        action = "publish",
        fields = new object[]
        {
            new { fieldKey = "rating", label = "Rating", type = "number", required = true, constraints },
            new
            {
                fieldKey = "color", label = "Favorite color", type = "singleChoice", required = true,
                options = new[] { new { optionKey = "blue-key", label = "Navy" } }
            },
            new
            {
                fieldKey = "materials", label = "Materials", type = "multipleChoice", required = true,
                options = new[]
                {
                    new { optionKey = "front", label = "Cover sheet" },
                    new { optionKey = "rear", label = "Back sheet" }
                }
            }
        },
        changeReason = "Correct a typo",
        compatibility = new[]
        {
            new { previousFieldKey = "rating", fieldKey = "rating" },
            new { previousFieldKey = "color", fieldKey = "color" },
            new { previousFieldKey = "materials", fieldKey = "materials" }
        }
    };

    private static async Task SeedAssignmentsAsync(AdmissionHost host, Project project, Presentation presentation,
        Coglatas.Infrastructure.Persistence.AppDbContext db)
    {
        var member = await db.WorkspaceMembers.SingleAsync(x => x.TenantId == project.TenantId &&
            x.WorkspaceId == project.WorkspaceId && x.UserId == host.Actor.Id);
        db.Add(PresentationParticipant.Assign(presentation, project, member, PresentationParticipantRole.Presenter));
    }

    private static async Task<(FormDefinition Definition, FormVersion Common, Presentation Presentation, SurveyTarget Target, string EntryCode)>
        SeedAsync(string database, AdmissionHost host, Project project, ActivityEvent activity, bool includeChoiceFixtures = true, bool includeChoice = false)
    {
        var settings = EventFeedbackSettings.Create(activity, activity.StartsAt, activity.EndsAt, "UTC");
        var definition = FormDefinition.Create(project.TenantId, host.Actor.Id, null, null, project.Id,
            FormPurpose.Survey, "Synthetic versioned survey");
        var now = DateTimeOffset.UtcNow.AddMinutes(-5);
        var rating = new SurveyField("rating", "Raiting", SurveyFieldType.Number, true, []);
        var common = FormVersion.Publish(definition, 1, includeChoiceFixtures
            ? [
                rating,
                new SurveyField("color", "Favourite color", SurveyFieldType.SingleChoice, true,
                    [new SurveyOption("blue-key", "Dark blue")]),
                new SurveyField("materials", "Materials", SurveyFieldType.MultipleChoice, true,
                    [new SurveyOption("front", "Front sheet"), new SurveyOption("rear", "Rear sheet")])
            ] : includeChoice
            ? [rating, new SurveyField("rating-choice", "Choose a view", SurveyFieldType.SingleChoice, true,
                [new("river", "River"), new("sky", "Sky")])]
            : [rating], now);
        definition.AdvancePublicationVersion(definition.VersionNo);
        var presentation = Presentation.Create(activity, "Synthetic presentation", null, activity.StartsAt, activity.EndsAt);
        var campaign = SurveyCampaign.Create(activity, project, definition);
        campaign.SetPublication(campaign.VersionNo, enabled: true, published: true);
        var target = SurveyTarget.Create(campaign, presentation, Guid.NewGuid().ToString("N"));
        target.Configure(target.VersionNo, settings, null, null, enabled: true, resultsStopped: false);
        var extra = TargetQuestionSetVersion.Publish(target, 1, [], now);
        var original = PublishedSurveySchema.Compose(target, common, extra, "synthetic-correction-version", now);
        var code = Guid.NewGuid().ToString("N");
        var codec = host.Services.GetRequiredService<IAqPublicProjectionCodec>();
        var entry = SurveyPublicCode.ForTarget(target, AqPublicSurveyService.Hash(code), codec.ProtectEntry(code));

        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        db.AddRange(settings, definition, common, presentation, campaign, target, extra);
        await SeedAssignmentsAsync(host, project, presentation, db);
        await db.SaveChangesAsync();
        db.Add(original);
        await db.SaveChangesAsync();
        target.Publish(target.VersionNo, original);
        db.Add(entry);
        await db.SaveChangesAsync();
        return (definition, common, presentation, target, code);
    }

    private static async Task GrantAuthoringAsync(string database, AdmissionHost host, Project project, bool editOnly = false)
    {
        await GrantCapabilityAsync(database, host, project, "survey.questions.edit");
        if (!editOnly)
            await GrantCapabilityAsync(database, host, project, "survey.manage");
    }

    private static async Task GrantCapabilityAsync(string database, AdmissionHost host, Project project, string capability)
    {
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        db.Add(new CapabilityGrant
        {
            TenantId = project.TenantId,
            SubjectUserId = host.Actor.Id,
            GrantedByUserId = host.Actor.Id,
            CapabilityKey = capability,
            ScopeType = CapabilityScopeType.Workspace,
            ScopeId = project.WorkspaceId,
            GrantedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        await db.SaveChangesAsync();
    }

    private static async Task<JsonElement> SubmitAsync(HttpClient client, string route, JsonElement form,
        string key, int answer, HttpStatusCode expected, bool includeChoiceFixtures = true)
    {
        var answers = new List<object> { new { fieldKey = "rating", value = answer } };
        if (includeChoiceFixtures)
        {
            answers.Add(new { fieldKey = "color", value = "blue-key" });
            answers.Add(new { fieldKey = "materials", value = new[] { "rear", "front" } });
        }
        using var response = await SendAsync(client, HttpMethod.Post, route + "/submissions", new
        {
            versionRef = form.GetProperty("versionRef").GetString(),
            schemaDigest = form.GetProperty("schemaDigest").GetString(),
            answers
        }, key);
        return await ReadAsync(response, expected);
    }

    private static JsonElement Field(JsonElement form, string fieldKey) =>
        Assert.Single(form.GetProperty("fields").EnumerateArray(),
            field => field.GetProperty("fieldKey").GetString() == fieldKey);

    private static IEnumerable<string?> Labels(JsonElement item, string property) =>
        item.GetProperty(property).EnumerateArray().Select(label => label.GetString());

    private static async Task<JsonElement> GetDataAsync(HttpClient client, string route)
    {
        using var response = await client.GetAsync(route);
        return (await ReadAsync(response, HttpStatusCode.OK)).GetProperty("data");
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string route,
        object body, string? idempotencyKey = null)
    {
        using var csrf = await client.GetAsync("/api/security/csrf-token");
        var csrfPayload = await ReadAsync(csrf, HttpStatusCode.OK);
        using var request = new HttpRequestMessage(method, route);
        request.Content = JsonContent.Create(body);
        request.Headers.Add(SecurityOptions.CsrfHeaderName, csrfPayload.GetProperty("token").GetString());
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected}. Observed {(int)response.StatusCode}: {content}");
        using var json = JsonDocument.Parse(content);
        return json.RootElement.Clone();
    }
}
