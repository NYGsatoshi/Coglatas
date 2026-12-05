using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Coglatas.Application.Forms.SurveyManagement;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Tests.PostgreSql;
using Coglatas.Web.Configuration;
using Coglatas.Web.Models;
using Microsoft.EntityFrameworkCore;
using AdmissionHost = Coglatas.Tests.PostgreSql.ConversationAdmissionHostedHttpTests.AdmissionHost;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
[Trait("Category", "PostgreSQLIntegration")]
public sealed class AqOperatorHostedPostgreSqlTests
{
    [PostgreSqlFact]
    public Task WorkspaceAuthoringEditsRevisionCheckedSurveyDraftsWithoutAnEvent() =>
        PostgreSqlMigrationTestDatabase.WithMigratedTemporaryDatabaseAsync(
            PostgreSqlTestEnvironment.RequireConnectionString(), async database =>
            {
                await using var host = await AdmissionHost.CreateAsync(database, configurationOverrides:
                    new Dictionary<string, string?> { ["AQ:EnableQuestionDraftArchival"] = "true" });
                await host.LoginAsync();
                var workspaceRoute = $"/api/v1/core/workspaces/{host.Workspace.Id:D}/survey-forms";
                using (var denied = await host.Client.GetAsync(workspaceRoute))
                    Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

                await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
                var membership = await db.WorkspaceMembers.SingleAsync(row =>
                    row.WorkspaceId == host.Workspace.Id && row.UserId == host.Actor.Id);
                membership.Role = WorkspaceRole.Admin;
                void Grant(string capability) => db.Set<CapabilityGrant>().Add(new CapabilityGrant
                {
                    TenantId = host.Tenant.Id,
                    SubjectUserId = host.Actor.Id,
                    GrantedByUserId = host.Actor.Id,
                    CapabilityKey = capability,
                    ScopeType = CapabilityScopeType.Workspace,
                    ScopeId = host.Workspace.Id,
                    GrantedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
                });
                Grant("survey.questions.edit");
                await db.SaveChangesAsync();

                var draft = await WriteAsync(host.Client, HttpMethod.Post, "/api/v1/core/forms",
                    new AqCreateFormRequest(new("workspace", host.Workspace.Id), "survey", "Workspace draft", null),
                    HttpStatusCode.Created);
                var reopened = await GetAsync(host.Client, workspaceRoute);
                var listed = Assert.Single(reopened.GetProperty("items").EnumerateArray());
                Assert.Equal(draft.GetProperty("id").GetGuid(), listed.GetProperty("id").GetGuid());
                Assert.Equal("Workspace draft", listed.GetProperty("title").GetString());
                Assert.False(listed.GetProperty("canPublishFirstVersion").GetBoolean());

                var formRoute = $"/api/v1/core/forms/{draft.GetProperty("id").GetGuid():D}";
                var questionsRoute = formRoute + "/question-draft";
                var versionsRoute = formRoute + "/versions";
                var original = await WriteAsync(host.Client, HttpMethod.Put, questionsRoute,
                    new AqReplaceQuestionDraftRequest(0, [new("question", "Original question", "text", false, null, null)]));
                var publish = new AqPublishQuestionVersionRequest(draft.GetProperty("versionNo").GetInt64(),
                    "publish", null, null, null, ExpectedDraftRevision: original.GetProperty("revision").GetInt64());
                using (var denied = await SendAsync(host.Client, HttpMethod.Post, versionsRoute, publish))
                    Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

                Grant("survey.manage");
                await db.SaveChangesAsync();
                var available = await GetAsync(host.Client, workspaceRoute);
                Assert.True(Assert.Single(available.GetProperty("items").EnumerateArray())
                    .GetProperty("canPublishFirstVersion").GetBoolean());
                using (var stalePublish = await SendAsync(host.Client, HttpMethod.Post, versionsRoute,
                    publish with { ExpectedDraftRevision = publish.ExpectedDraftRevision + 1 }))
                    Assert.Equal(HttpStatusCode.Conflict, stalePublish.StatusCode);

                var publication = await WriteAsync(host.Client, HttpMethod.Post, versionsRoute, publish, HttpStatusCode.Created);
                var versionId = publication.GetProperty("id").GetGuid();
                var publishedCatalogue = await GetAsync(host.Client, workspaceRoute);
                Assert.False(Assert.Single(publishedCatalogue.GetProperty("items").EnumerateArray())
                    .GetProperty("canPublishFirstVersion").GetBoolean());
                var active = await GetAsync(host.Client, questionsRoute);
                await WriteAsync(host.Client, HttpMethod.Put, questionsRoute,
                    new AqReplaceQuestionDraftRequest(active.GetProperty("revision").GetInt64(), null, Archive: true));
                var restored = await WriteAsync(host.Client, HttpMethod.Put, questionsRoute,
                    new AqReplaceQuestionDraftRequest(0, null, RestoreFromVersionId: versionId));
                var revision = restored.GetProperty("revision").GetInt64();
                var editedQuestion = new AqFormField("question", "Edited question", "text", true, null,
                    new SurveyFieldConstraints(MinLength: 5));
                var edited = await WriteAsync(host.Client, HttpMethod.Put, questionsRoute,
                    new AqReplaceQuestionDraftRequest(revision, [editedQuestion]));
                Assert.True(edited.GetProperty("revision").GetInt64() > revision);
                using (var stale = await SendAsync(host.Client, HttpMethod.Put, questionsRoute,
                    new AqReplaceQuestionDraftRequest(revision, [editedQuestion])))
                    Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

                var saved = await GetAsync(host.Client, questionsRoute);
                var savedField = Assert.Single(saved.GetProperty("questions").EnumerateArray()).GetProperty("field");
                Assert.Equal("Edited question", savedField.GetProperty("label").GetString());
                Assert.Equal(5, savedField.GetProperty("constraints").GetProperty("minLength").GetInt32());
                var preserved = await GetAsync(host.Client, formRoute + $"/versions/{versionId:D}");
                var preservedField = Assert.Single(preserved.GetProperty("fields").EnumerateArray());
                Assert.Equal("Original question", preservedField.GetProperty("label").GetString());
                Assert.False(preservedField.GetProperty("required").GetBoolean());

                Assert.False(await db.ActivityEvents.AnyAsync());
                using var outside = await host.Client.GetAsync($"/api/v1/core/workspaces/{Guid.NewGuid():D}/survey-forms");
                Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
            });

    [PostgreSqlFact]
    public Task StandardTemplateCreatesIndependentProjectDraftsUnderExistingCreationAuthority() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, _) =>
        {
            const string forms = "/api/v1/core/forms";
            await host.LoginAsync();
            var request = new AqCreateFormRequest(new("project", project.Id), "survey", "Template draft", null,
                StandardTemplateVersion: "presentation-feedback-v1");
            using (var denied = await SendAsync(host.Client, HttpMethod.Post, forms, request))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

            await GrantOperatorAsync(database, host, project);
            using (var unknown = await SendAsync(host.Client, HttpMethod.Post, forms,
                       request with { StandardTemplateVersion = "presentation-feedback-v2" }))
                Assert.Equal(HttpStatusCode.BadRequest, unknown.StatusCode);
            using (var ambiguous = await SendAsync(host.Client, HttpMethod.Post, forms,
                       request with { CopyFrom = new(Guid.NewGuid(), Guid.NewGuid()) }))
                Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);

            var first = await WriteAsync(host.Client, HttpMethod.Post, forms, request, HttpStatusCode.Created);
            var second = await WriteAsync(host.Client, HttpMethod.Post, forms, request with { Title = "Second draft" }, HttpStatusCode.Created);
            var firstId = first.GetProperty("id").GetGuid();
            var secondId = second.GetProperty("id").GetGuid();
            Assert.NotEqual(firstId, secondId);
            Assert.Equal("draft", first.GetProperty("state").GetString());
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var drafts = await db.Set<SurveyQuestionDraft>().AsNoTracking().Where(draft =>
                draft.FormDefinitionId == firstId || draft.FormDefinitionId == secondId).ToArrayAsync();
            Assert.Equal(2, drafts.Length);
            var firstFields = drafts.Single(draft => draft.FormDefinitionId == firstId).ReadQuestions();
            var secondFields = drafts.Single(draft => draft.FormDefinitionId == secondId).ReadQuestions();
            Assert.Equal(2, firstFields.Count);
            Assert.Equal("What stood out from the presentation?", firstFields[0].Field.Constraints?.LabelTranslations?.En);
            Assert.Empty(firstFields.Select(question => question.Field.FieldKey)
                .Intersect(secondFields.Select(question => question.Field.FieldKey), StringComparer.Ordinal));
            Assert.False(await db.Set<FormVersion>().AnyAsync(row => row.FormDefinitionId == firstId || row.FormDefinitionId == secondId));
        });

    [PostgreSqlFact]
    public Task CopiesAnAuthorizedCommonVersionIntoAnIndependentDraft() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, _) =>
        {
            const string forms = "/api/v1/core/forms";
            await host.LoginAsync();
            await GrantOperatorAsync(database, host, project);
            var owner = new AqFormOwnerRequest("project", project.Id);
            var source = await WriteAsync(host.Client, HttpMethod.Post, forms,
                new AqCreateFormRequest(owner, "survey", "Source survey", "Synthetic description"), HttpStatusCode.Created);
            var sourceId = source.GetProperty("id").GetGuid();
            var sourcePath = $"{forms}/{sourceId:D}";
            var published = await WriteAsync(host.Client, HttpMethod.Post, sourcePath + "/versions", new
            {
                expectedVersionNo = 1,
                action = "publish",
                fields = new[] { new
                {
                    fieldKey = "source-question", label = "Synthetic choice", type = "singleChoice", required = true,
                    options = new[] { new { optionKey = "source-option", label = "Synthetic option" } },
                    constraints = new { labelTranslations = new { en = "Translated synthetic choice" } }
                } }
            }, HttpStatusCode.Created);
            var versionId = published.GetProperty("id").GetGuid();
            var request = new AqCreateFormRequest(owner, "survey", "Copied survey", null, new(sourceId, versionId));
            using (var unknownDestination = await SendAsync(host.Client, HttpMethod.Post, forms,
                request with { Owner = new AqFormOwnerRequest("project", Guid.NewGuid()) }))
                Assert.Equal(HttpStatusCode.NotFound, unknownDestination.StatusCode);
            using (var unknownVersion = await SendAsync(host.Client, HttpMethod.Post, forms,
                request with { CopyFrom = new(sourceId, Guid.NewGuid()) }))
                Assert.Equal(HttpStatusCode.NotFound, unknownVersion.StatusCode);

            var copied = await WriteAsync(host.Client, HttpMethod.Post, forms, request, HttpStatusCode.Created);
            var copyId = copied.GetProperty("id").GetGuid();
            Assert.NotEqual(sourceId, copyId);
            Assert.Equal("draft", copied.GetProperty("state").GetString());
            Assert.Equal(1, copied.GetProperty("versionNo").GetInt64());
            var copyPath = $"{forms}/{copyId:D}";
            var draft = await GetAsync(host.Client, copyPath + "/question-draft");
            Assert.Equal(1, draft.GetProperty("revision").GetInt64());
            var field = Assert.Single(draft.GetProperty("questions").EnumerateArray()).GetProperty("field");
            Assert.NotEqual("source-question", field.GetProperty("fieldKey").GetString());
            Assert.Equal("Synthetic choice", field.GetProperty("label").GetString());
            Assert.True(field.GetProperty("required").GetBoolean());
            Assert.Equal("Translated synthetic choice", field.GetProperty("constraints").GetProperty("labelTranslations").GetProperty("en").GetString());
            var option = Assert.Single(field.GetProperty("options").EnumerateArray());
            Assert.NotEqual("source-option", option.GetProperty("optionKey").GetString());
            Assert.Equal("Synthetic option", option.GetProperty("label").GetString());
            Assert.Empty((await GetAsync(host.Client, copyPath + "/versions")).GetProperty("items").EnumerateArray());
            var original = await GetAsync(host.Client, $"{sourcePath}/versions/{versionId:D}");
            Assert.Equal("source-question", Assert.Single(original.GetProperty("fields").EnumerateArray()).GetProperty("fieldKey").GetString());

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var duplicate = await db.Set<FormDefinition>().SingleAsync(row => row.Id == copyId);
            Assert.Equal(project.Id, duplicate.ProjectId);
            Assert.Equal("Copied survey", duplicate.Title);
            Assert.Equal("Synthetic description", duplicate.Description);
            Assert.False(await db.Set<SurveyCampaign>().AnyAsync(row => row.FormDefinitionId == copyId));
            Assert.False(await db.Set<FormSubmission>().AnyAsync(row => row.FormDefinitionId == copyId));
        });

    [PostgreSqlFact]
    public Task OperatorBuildsSurveyAndRotatesTheSameTargetThroughHostedRoutes() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            const string core = "/api/v1/core";
            var eventRoute = $"{core}/events/{activity.Id:D}";
            await host.LoginAsync();
            using (var denied = await host.Client.GetAsync(eventRoute + "/presentations"))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
            using (var denied = await host.Client.GetAsync(eventRoute + "/program-readiness"))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

            await GrantOperatorAsync(database, host, project);
            var missingSettings = await GetAsync(host.Client, eventRoute + "/program-readiness");
            Assert.False(missingSettings.GetProperty("ready").GetBoolean());
            Assert.Contains(missingSettings.GetProperty("issues").EnumerateArray(), issue =>
                issue.GetProperty("code").GetString() == "ReceptionConfigurationMissing" && issue.GetProperty("blocking").GetBoolean());

            var settings = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = 1L,
                startAt = activity.StartsAt,
                endAt = activity.EndsAt,
                timeZone = "UTC",
                nameMode = "anonymous"
            });
            Assert.Equal(2, settings.GetProperty("versionNo").GetInt64());
            using (var denied = await SendAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = settings.GetProperty("versionNo").GetInt64(), programPublished = true,
            }))
                Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);

            var primary = await CreatePresentationAsync(host.Client, eventRoute, activity, "合成発表");
            var alternate = await CreatePresentationAsync(host.Client, eventRoute, activity, "Synthetic alternate");
            var presentationId = primary.GetProperty("presentation").GetProperty("id").GetGuid();
            var alternateId = alternate.GetProperty("presentation").GetProperty("id").GetGuid();
            var firstPage = await GetAsync(host.Client, eventRoute + "/presentations?pageSize=1");
            var cursor = firstPage.GetProperty("nextCursor").GetString();
            Assert.False(string.IsNullOrWhiteSpace(cursor));
            var secondPage = await GetAsync(host.Client, eventRoute + "/presentations?pageSize=1&cursor=" + Uri.EscapeDataString(cursor));
            var ids = new[] { firstPage, secondPage }.Select(page =>
                Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("presentation").GetProperty("id").GetGuid()).ToArray();
            Assert.Equal(new[] { presentationId, alternateId }.Order(), ids.Order());

            var assignmentsRoute = $"{core}/presentations/{presentationId:D}/participants";
            var assignmentRequest = new
            {
                expectedVersionNo = primary.GetProperty("versionNo").GetInt64(),
                assignments = new[] { new { role = "presenter", personRef = host.Actor.Id } },
                pendingPresenters = new[] { new { pendingRosterRef = "synthetic-pending" } }
            };
            var assignment = await WriteAsync(host.Client, HttpMethod.Put, assignmentsRoute, assignmentRequest);
            Assert.Equal(host.Actor.Id, Assert.Single(assignment.GetProperty("assignments").EnumerateArray()).GetProperty("personRef").GetGuid());
            Assert.Equal("synthetic-pending", Assert.Single(assignment.GetProperty("pendingPresenters").EnumerateArray())
                .GetProperty("pendingRosterRef").GetString());
            var assignmentRead = await GetAsync(host.Client, assignmentsRoute);
            Assert.Equal(assignment.GetProperty("versionNo").GetInt64(), assignmentRead.GetProperty("versionNo").GetInt64());
            using (var stale = await SendAsync(host.Client, HttpMethod.Put, assignmentsRoute, assignmentRequest))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            var form = await WriteAsync(host.Client, HttpMethod.Post, core + "/forms", new
            {
                owner = new AqFormOwnerRequest("project", project.Id),
                purpose = "survey",
                title = "Synthetic AQ form",
                description = "Protected form catalogue detail"
            }, HttpStatusCode.Created);
            var formId = form.GetProperty("id").GetGuid();
            var common = await WriteAsync(host.Client, HttpMethod.Post, $"{core}/forms/{formId:D}/versions", new
            {
                expectedVersionNo = form.GetProperty("versionNo").GetInt64(),
                action = "publish",
                fields = new[] { new { fieldKey = "rating", label = "Rating", type = "number", required = true } }
            }, HttpStatusCode.Created);

            var campaign = await WriteAsync(host.Client, HttpMethod.Post, eventRoute + "/survey-campaigns", new
            {
                formDefinitionId = formId,
                policyRef = activity.Id
            }, HttpStatusCode.Created);
            var campaignId = campaign.GetProperty("id").GetGuid();
            var campaignRoute = $"{core}/survey-campaigns/{campaignId:D}";
            using (var deniedRetention = await SendAsync(host.Client, HttpMethod.Patch, campaignRoute,
                new AqUpdateCampaignRequest(campaign.GetProperty("versionNo").GetInt64(), Enabled: null,
                    Published: null, Retention: new AqRetentionPolicyRequest(Guid.NewGuid(), "Synthetic unapproved policy"))))
            {
                Assert.Equal(HttpStatusCode.Conflict, deniedRetention.StatusCode);
            }
            const string publishedDescription = "**公開のお知らせ**\n- [Details](https://example.test)";
            using (var oversized = await SendAsync(host.Client, HttpMethod.Post, campaignRoute + "/targets", new
            {
                presentationId,
                commonVersionId = common.GetProperty("id").GetGuid(),
                settings = new { enabled = true, resultsStopped = false },
                publicDescriptionMarkdown = new string('表', 4_000)
            }))
                Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);

            using (var invalidTheme = await SendAsync(host.Client, HttpMethod.Post, campaignRoute + "/targets", new
            {
                presentationId,
                commonVersionId = common.GetProperty("id").GetGuid(),
                settings = new { enabled = true, resultsStopped = false },
                publicThemePreset = "custom"
            }))
                Assert.Equal(HttpStatusCode.BadRequest, invalidTheme.StatusCode);

            var target = await WriteAsync(host.Client, HttpMethod.Post, campaignRoute + "/targets", new
            {
                presentationId,
                commonVersionId = common.GetProperty("id").GetGuid(),
                settings = new { enabled = true, resultsStopped = false },
                publicThemePreset = "school",
                publicDescriptionMarkdown = publishedDescription.Replace("\n", "\r\n", StringComparison.Ordinal)
            }, HttpStatusCode.Created);
            var targetId = target.GetProperty("id").GetGuid();
            var code = target.GetProperty("surveyEntryRef").GetString();

            // A presentation can have one target in each of several campaigns.
            var otherCampaign = await WriteAsync(host.Client, HttpMethod.Post, eventRoute + "/survey-campaigns", new
            {
                formDefinitionId = formId,
                policyRef = activity.Id
            }, HttpStatusCode.Created);
            var otherCampaignRoute = $"{core}/survey-campaigns/{otherCampaign.GetProperty("id").GetGuid():D}";
            await WriteAsync(host.Client, HttpMethod.Patch, otherCampaignRoute, new
            {
                expectedVersionNo = otherCampaign.GetProperty("versionNo").GetInt64(),
                enabled = true,
                published = true
            });
            var otherTarget = await WriteAsync(host.Client, HttpMethod.Post, otherCampaignRoute + "/targets", new
            {
                presentationId,
                commonVersionId = common.GetProperty("id").GetGuid(),
                settings = new { enabled = true, resultsStopped = false }
            }, HttpStatusCode.Created);
            var otherTargetId = otherTarget.GetProperty("id").GetGuid();
            var otherCode = otherTarget.GetProperty("surveyEntryRef").GetString();
            Assert.NotEqual(targetId, otherTargetId);
            Assert.NotEqual(code, otherCode);

            var draft = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = settings.GetProperty("versionNo").GetInt64(),
                startAt = activity.StartsAt.ToOffset(TimeSpan.FromHours(9)),
                endAt = activity.EndsAt.ToOffset(TimeSpan.FromHours(9)),
                timeZone = "Asia/Tokyo",
                publicFields = new[] { "presenterNames" },
                programTargets = new[] { new { presentationId, targetId } }
            });
            Assert.Equal(activity.StartsAt.ToUniversalTime(), draft.GetProperty("settings").GetProperty("startAt").GetDateTimeOffset());
            var blocked = await GetAsync(host.Client, eventRoute + "/program-readiness");
            Assert.False(blocked.GetProperty("ready").GetBoolean());
            var blockingIssues = blocked.GetProperty("issues").EnumerateArray().Where(issue => issue.GetProperty("blocking").GetBoolean())
                .Select(issue => issue.GetProperty("code").GetString()).ToArray();
            Assert.Contains("PresenterNamesApprovalRequired", blockingIssues);
            Assert.Contains("ProgramCampaignUnpublished", blockingIssues);
            Assert.NotNull(code);
            Assert.DoesNotContain(code, blocked.GetRawText(), StringComparison.Ordinal);

            using (var denied = await SendAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = draft.GetProperty("versionNo").GetInt64(), programPublished = true, publicFields = new[] { "title" }
            }))
                Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
            var scoped = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = draft.GetProperty("versionNo").GetInt64(), publicFields = new[] { "title" }
            });
            var publishedCampaign = await WriteAsync(host.Client, HttpMethod.Patch, campaignRoute, new
            {
                expectedVersionNo = campaign.GetProperty("versionNo").GetInt64(),
                enabled = true,
                published = true,
                responseCapacity = new { limit = 2L }
            });
            Assert.Equal(2L, publishedCampaign.GetProperty("responseCapacity").GetProperty("limit").GetInt64());
            using (var ambiguous = await SendAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = scoped.GetProperty("versionNo").GetInt64(),
                programPublished = true,
                publicFields = new[] { "title" },
                programTargets = new[] { new { presentationId, targetId }, new { presentationId, targetId = otherTargetId } }
            }))
            {
                Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
            }

            var ready = await GetAsync(host.Client, eventRoute + "/program-readiness");
            Assert.True(ready.GetProperty("ready").GetBoolean());
            Assert.Equal(scoped.GetProperty("versionNo").GetInt64(), ready.GetProperty("expectedVersionNo").GetInt64());
            Assert.Contains(ready.GetProperty("issues").EnumerateArray(), issue =>
                issue.GetProperty("code").GetString() == "ProgramReviewerAssignmentMissing" && !issue.GetProperty("blocking").GetBoolean());
            using (var denied = await SendAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = ready.GetProperty("expectedVersionNo").GetInt64(), programPublished = true,
                startAt = activity.EndsAt, endAt = activity.StartsAt,
            }))
                Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
            var configuredProgram = await WriteAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = ready.GetProperty("expectedVersionNo").GetInt64(), programPublished = true
            });
            using (var invalidOffset = await SendAsync(host.Client, HttpMethod.Patch, eventRoute + "/feedback-settings", new
            {
                expectedVersionNo = configuredProgram.GetProperty("versionNo").GetInt64(),
                startAt = activity.StartsAt.ToOffset(TimeSpan.FromHours(8))
            }))
                Assert.Equal(HttpStatusCode.BadRequest, invalidOffset.StatusCode);
            var programSharePath = eventRoute + "/program-code/qr-share";
            using (var unissuedShare = await host.Client.GetAsync(programSharePath))
                Assert.Equal(HttpStatusCode.NotFound, unissuedShare.StatusCode);
            var programQrPath = eventRoute + "/program-code/qr-export";
            var programPdfPath = programQrPath + "?format=pdf";
            using (var unissuedQr = await host.Client.GetAsync(programQrPath))
                Assert.Equal(HttpStatusCode.NotFound, unissuedQr.StatusCode);
            using (var unissuedPdf = await host.Client.GetAsync(programPdfPath))
                Assert.Equal(HttpStatusCode.NotFound, unissuedPdf.StatusCode);
            var program = await WriteAsync(host.Client, HttpMethod.Post, eventRoute + "/program-code/rotate", new
            {
                expectedVersionNo = configuredProgram.GetProperty("versionNo").GetInt64()
            });
            var publicProgramPath = "/api/v1/public/events/" + program.GetProperty("entryRef").GetString() + "/presentations";
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            using (var guestProgramShare = await guest.GetAsync(programSharePath))
                Assert.Equal(HttpStatusCode.Unauthorized, guestProgramShare.StatusCode);
            using (var programShare = await host.Client.GetAsync(programSharePath))
            {
                Assert.Equal(HttpStatusCode.OK, programShare.StatusCode);
                Assert.True(programShare.Headers.CacheControl?.NoStore is true);
                using var document = JsonDocument.Parse(await programShare.Content.ReadAsStringAsync());
                var data = document.RootElement.GetProperty("data");
                var expectedUrl = new Uri(host.Client.BaseAddress!,
                    "/app/aq/events/" + program.GetProperty("entryRef").GetString()).AbsoluteUri;
                Assert.Equal(expectedUrl, data.GetProperty("programUrl").GetString());
                Assert.Equal(AqQrDocuments.Png(expectedUrl), Convert.FromBase64String(data.GetProperty("pngBase64").GetString()!));
            }
            using (var guestQr = await guest.GetAsync(programQrPath))
                Assert.Equal(HttpStatusCode.Unauthorized, guestQr.StatusCode);
            using (var programQr = await host.Client.GetAsync(programQrPath))
            {
                Assert.Equal(HttpStatusCode.OK, programQr.StatusCode);
                Assert.Equal("image/png", programQr.Content.Headers.ContentType?.MediaType);
                Assert.True(programQr.Headers.CacheControl?.NoStore is true);
                var programUrl = new Uri(host.Client.BaseAddress!, "/app/aq/events/" + program.GetProperty("entryRef").GetString());
                Assert.Equal(AqQrDocuments.Png(programUrl.AbsoluteUri), await programQr.Content.ReadAsByteArrayAsync());
                using var svgQr = await host.Client.GetAsync(programQrPath + "?format=svg");
                Assert.Equal(HttpStatusCode.OK, svgQr.StatusCode);
                Assert.Equal("image/svg+xml", svgQr.Content.Headers.ContentType?.MediaType);
                Assert.True(svgQr.Headers.CacheControl?.NoStore is true);
                Assert.Equal("event-program-qr.svg", svgQr.Content.Headers.ContentDisposition?.FileNameStar);
                Assert.Equal(AqQrDocuments.Svg(programUrl.AbsoluteUri), await svgQr.Content.ReadAsByteArrayAsync());
            }
            using (var guestPdf = await guest.GetAsync(programPdfPath))
                Assert.Equal(HttpStatusCode.Unauthorized, guestPdf.StatusCode);
            foreach (var invalidQuery in new[] { "?format=pdf&layout=unknown", "?format=svg&layout=poster", "?format=jpg" })
            {
                using var invalidQr = await host.Client.GetAsync(programQrPath + invalidQuery);
                Assert.Equal(HttpStatusCode.BadRequest, invalidQr.StatusCode);
            }
            var otherPublicPath = "/api/v1/public/surveys/" + otherCode;
            var otherForm = await GetAsync(guest, otherPublicPath);
            var listing = await GetAsync(guest, publicProgramPath);
            var programTitle = listing.TryGetProperty("title", out var title) ? title.GetString() : null;
            var pdfTitle = string.IsNullOrWhiteSpace(programTitle) ? "Event program" : $"Event program: {programTitle}";
            var pdfUrl = new Uri(host.Client.BaseAddress!, "/app/aq/events/" + program.GetProperty("entryRef").GetString()).AbsoluteUri;
            foreach (var layout in new[] { AqQrPrintLayout.Compact, AqQrPrintLayout.Poster })
            {
                var route = layout == AqQrPrintLayout.Poster ? programPdfPath + "&layout=poster" : programPdfPath;
                using var pdf = await host.Client.GetAsync(route);
                Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
                Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
                Assert.True(pdf.Headers.CacheControl?.NoStore is true);
                Assert.Equal("event-program-qr.pdf", pdf.Content.Headers.ContentDisposition?.FileNameStar);
                Assert.Equal(AqQrDocuments.Pdf([(pdfTitle, pdfUrl)], layout), await pdf.Content.ReadAsByteArrayAsync());
            }
            var publicPresentation = Assert.Single(listing.GetProperty("presentations").EnumerateArray());
            Assert.Equal(code, publicPresentation.GetProperty("surveyEntryRef").GetString());
            Assert.Equal("合成発表", publicPresentation.GetProperty("title").GetString());
            Assert.False(publicPresentation.TryGetProperty("presenterDisplayNames", out _));
            Assert.False(publicPresentation.TryGetProperty("startAt", out _));

            var shareRoute = campaignRoute + $"/qr-share?targetId={targetId:D}";
            var pngRoute = campaignRoute + $"/qr-export?format=png&targetId={targetId:D}";
            var svgRoute = campaignRoute + $"/qr-export?format=svg&targetId={targetId:D}";
            var share = await GetAsync(host.Client, shareRoute);
            using (var cache = await host.Client.GetAsync(shareRoute))
            {
                Assert.Equal(HttpStatusCode.OK, cache.StatusCode);
                Assert.True(cache.Headers.CacheControl?.NoStore is true);
            }
            using (var invalidTarget = await host.Client.GetAsync(campaignRoute + $"/qr-share?targetId={Guid.Empty:D}"))
                Assert.Equal(HttpStatusCode.BadRequest, invalidTarget.StatusCode);
            using (var unknownCampaign = await host.Client.GetAsync(core + $"/survey-campaigns/{Guid.NewGuid():D}/qr-share?targetId={targetId:D}"))
                Assert.Equal(HttpStatusCode.NotFound, unknownCampaign.StatusCode);
            Assert.Equal("合成発表", share.GetProperty("title").GetString());
            var surveyUrl = new Uri(host.Client.BaseAddress!, "/app/aq/surveys/" + code).AbsoluteUri;
            Assert.Equal(surveyUrl, share.GetProperty("surveyUrl").GetString());
            var originalGeneration = share.GetProperty("codeGenerationRef").GetGuid();
            var copyRoute = campaignRoute + $"/targets/{targetId:D}/link-copy";
            using (var rejected = await SendAsync(guest, HttpMethod.Post, copyRoute, new { codeGenerationRef = originalGeneration }))
                Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            using (var missingGeneration = await SendAsync(host.Client, HttpMethod.Post, copyRoute, new { }))
                Assert.Equal(HttpStatusCode.BadRequest, missingGeneration.StatusCode);
            using (var emptyGeneration = await SendAsync(host.Client, HttpMethod.Post, copyRoute, new { codeGenerationRef = Guid.Empty }))
                Assert.Equal(HttpStatusCode.BadRequest, emptyGeneration.StatusCode);
            using (var wrongGeneration = await SendAsync(host.Client, HttpMethod.Post, copyRoute, new { codeGenerationRef = Guid.NewGuid() }))
                Assert.Equal(HttpStatusCode.NotFound, wrongGeneration.StatusCode);
            using (var mismatchedTarget = await SendAsync(host.Client, HttpMethod.Post,
                otherCampaignRoute + $"/targets/{targetId:D}/link-copy", new { codeGenerationRef = originalGeneration }))
                Assert.Equal(HttpStatusCode.NotFound, mismatchedTarget.StatusCode);
            using (var unexpectedUrl = await SendAsync(host.Client, HttpMethod.Post, copyRoute,
                new { codeGenerationRef = originalGeneration, url = surveyUrl }))
                Assert.Equal(HttpStatusCode.BadRequest, unexpectedUrl.StatusCode);
            var copied = await WriteAsync(host.Client, HttpMethod.Post, copyRoute, new { codeGenerationRef = originalGeneration });
            Assert.True(copied.GetBoolean());
            using (var deniedShare = await guest.GetAsync(shareRoute))
                Assert.Equal(HttpStatusCode.Unauthorized, deniedShare.StatusCode);
            using (var missingShare = await host.Client.GetAsync(campaignRoute + $"/qr-share?targetId={Guid.NewGuid():D}"))
                Assert.Equal(HttpStatusCode.NotFound, missingShare.StatusCode);
            var pngBytes = await AssertTargetQrAsync(host.Client, pngRoute, "image/png", "survey-qr.png");
            Assert.Equal(AqQrDocuments.Png(surveyUrl), pngBytes);
            Assert.Equal(pngBytes, Convert.FromBase64String(share.GetProperty("pngBase64").GetString()!));
            Assert.Equal(AqQrDocuments.Svg(surveyUrl),
                await AssertTargetQrAsync(host.Client, svgRoute, "image/svg+xml", "survey-qr.svg"));
            foreach (var path in new[] { pngRoute, svgRoute })
            {
                using var deniedDownload = await guest.GetAsync(path);
                Assert.Equal(HttpStatusCode.Unauthorized, deniedDownload.StatusCode);
            }
            foreach (var format in new[] { "png", "svg" })
            {
                using var otherCampaignDownload = await host.Client.GetAsync(
                    campaignRoute + $"/qr-export?format={format}&targetId={otherTargetId:D}");
                Assert.Equal(HttpStatusCode.NotFound, otherCampaignDownload.StatusCode);
            }
            using (var pdf = await host.Client.GetAsync(campaignRoute + "/qr-export?format=pdf"))
            {
                Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
                Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
                Assert.StartsWith("%PDF-1.4", Encoding.ASCII.GetString(await pdf.Content.ReadAsByteArrayAsync()), StringComparison.Ordinal);
            }

            var posterRoute = campaignRoute + "/qr-export?format=pdf&layout=poster";
            using (var poster = await host.Client.GetAsync(posterRoute + $"&targetId={targetId:D}"))
            {
                Assert.Equal(HttpStatusCode.OK, poster.StatusCode);
                Assert.True(poster.Headers.CacheControl?.NoStore is true);
                var document = await poster.Content.ReadAsStringAsync();
                Assert.Contains("/MediaBox [0 0 595 842]", document, StringComparison.Ordinal);
                Assert.Contains("BT /F1 12 Tf", document, StringComparison.Ordinal);
            }
            using (var anonymousPoster = await guest.GetAsync(posterRoute))
                Assert.Equal(HttpStatusCode.Unauthorized, anonymousPoster.StatusCode);
            using (var invalidLayout = await host.Client.GetAsync(campaignRoute + "/qr-export?format=pdf&layout=unknown"))
                Assert.Equal(HttpStatusCode.BadRequest, invalidLayout.StatusCode);

            var activeCampaign = await GetAsync(host.Client, campaignRoute);
            var unpublishedCampaign = await WriteAsync(host.Client, HttpMethod.Patch, campaignRoute, new
            {
                expectedVersionNo = activeCampaign.GetProperty("versionNo").GetInt64(),
                published = false
            });
            foreach (var path in new[] { shareRoute, pngRoute, svgRoute, campaignRoute + "/qr-export?format=pdf", posterRoute })
            {
                using var unavailableQr = await host.Client.GetAsync(path);
                Assert.Equal(HttpStatusCode.NotFound, unavailableQr.StatusCode);
            }
            using (var unavailableForm = await guest.GetAsync("/api/v1/public/surveys/" + code))
                Assert.Equal(HttpStatusCode.NotFound, unavailableForm.StatusCode);

            await WriteAsync(host.Client, HttpMethod.Patch, campaignRoute, new
            {
                expectedVersionNo = unpublishedCampaign.GetProperty("versionNo").GetInt64(),
                published = true
            });
            var restoredShare = await GetAsync(host.Client, shareRoute);
            Assert.Equal(share.GetProperty("surveyUrl").GetString(), restoredShare.GetProperty("surveyUrl").GetString());

            var previousForm = await GetAsync(guest, "/api/v1/public/surveys/" + code);
            Assert.Equal(publishedDescription, previousForm.GetProperty("descriptionMarkdown").GetString());
            var pinnedTheme = previousForm.GetProperty("theme");
            Assert.Equal("#087B65", pinnedTheme.GetProperty("actionBackground").GetString());
            Assert.Equal("spacious", pinnedTheme.GetProperty("spacing").GetString());
            Assert.False(otherForm.TryGetProperty("theme", out _));
            Assert.DoesNotContain("Protected form catalogue detail", previousForm.GetRawText());
            Assert.False(otherForm.TryGetProperty("descriptionMarkdown", out _));
            var targetRoute = $"{core}/survey-targets/{targetId:D}";
            var limited = await WriteAsync(host.Client, HttpMethod.Patch, targetRoute, new
            {
                expectedVersionNo = target.GetProperty("versionNo").GetInt64(),
                responseCapacity = new { limit = 0L }
            });
            Assert.Equal(0L, limited.GetProperty("responseCapacity").GetProperty("limit").GetInt64());
            var fullForm = await GetAsync(guest, "/api/v1/public/surveys/" + code);
            Assert.Equal("closed", fullForm.GetProperty("receptionState").GetString());
            Assert.Equal("responseCapacityExhausted", fullForm.GetProperty("receptionReason").GetString());
            var unlimited = await WriteAsync(host.Client, HttpMethod.Patch, targetRoute, new
            {
                expectedVersionNo = limited.GetProperty("versionNo").GetInt64(),
                responseCapacity = new { limit = (long?)null }
            });
            Assert.Equal(JsonValueKind.Null, unlimited.GetProperty("responseCapacity").GetProperty("limit").ValueKind);
            var stopped = await WriteAsync(host.Client, HttpMethod.Patch, targetRoute, new
            {
                expectedVersionNo = unlimited.GetProperty("versionNo").GetInt64(),
                receptionStopped = true,
                requiresConfirmation = true
            });
            Assert.False(stopped.GetProperty("settings").GetProperty("resultsStopped").GetBoolean());
            var pausedForm = await GetAsync(guest, "/api/v1/public/surveys/" + code);
            Assert.Equal("manualStop", pausedForm.GetProperty("receptionReason").GetString());
            Assert.True(pausedForm.GetProperty("requiresConfirmation").GetBoolean());
            var pausedReadiness = await GetAsync(host.Client, eventRoute + "/program-readiness");
            Assert.True(pausedReadiness.GetProperty("ready").GetBoolean());
            var stoppedIssue = Assert.Single(pausedReadiness.GetProperty("issues").EnumerateArray(), issue =>
                issue.GetProperty("code").GetString() == "ProgramTargetReceptionDisabled");
            Assert.False(stoppedIssue.GetProperty("blocking").GetBoolean());
            Assert.Equal(presentationId, stoppedIssue.GetProperty("presentationId").GetGuid());
            var resumed = await WriteAsync(host.Client, HttpMethod.Patch, targetRoute, new
            {
                expectedVersionNo = stopped.GetProperty("versionNo").GetInt64(),
                receptionStopped = false
            });
            Assert.True(resumed.GetProperty("settings").GetProperty("requiresConfirmation").GetBoolean());
            var resumedForm = await GetAsync(guest, "/api/v1/public/surveys/" + code);
            Assert.Equal("open", resumedForm.GetProperty("receptionState").GetString());
            var resumedReadiness = await GetAsync(host.Client, eventRoute + "/program-readiness");
            Assert.True(resumedReadiness.GetProperty("ready").GetBoolean());
            Assert.DoesNotContain(resumedReadiness.GetProperty("issues").EnumerateArray(), issue =>
                issue.GetProperty("code").GetString() == "ProgramTargetReceptionDisabled");
            var rotation = await WriteAsync(host.Client, HttpMethod.Post, targetRoute + "/public-code/rotate", new
            {
                expectedVersionNo = resumed.GetProperty("versionNo").GetInt64()
            });
            var newCode = rotation.GetProperty("entryRef").GetString();
            Assert.NotEqual(code, newCode);
            var rotatedShare = await GetAsync(host.Client, shareRoute);
            var rotatedUrl = new Uri(host.Client.BaseAddress!, "/app/aq/surveys/" + newCode).AbsoluteUri;
            Assert.Equal(rotatedUrl, rotatedShare.GetProperty("surveyUrl").GetString());
            Assert.NotEqual(originalGeneration, rotatedShare.GetProperty("codeGenerationRef").GetGuid());
            using (var staleCopy = await SendAsync(host.Client, HttpMethod.Post, copyRoute,
                new { codeGenerationRef = originalGeneration }))
                Assert.Equal(HttpStatusCode.NotFound, staleCopy.StatusCode);
            Assert.Equal(AqQrDocuments.Png(rotatedUrl),
                await AssertTargetQrAsync(host.Client, pngRoute, "image/png", "survey-qr.png"));
            Assert.Equal(AqQrDocuments.Svg(rotatedUrl),
                await AssertTargetQrAsync(host.Client, svgRoute, "image/svg+xml", "survey-qr.svg"));
            Assert.NotEqual(share.GetProperty("pngBase64").GetString(), rotatedShare.GetProperty("pngBase64").GetString());
            using (var revoked = await guest.GetAsync("/api/v1/public/surveys/" + code))
                Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            var currentForm = await GetAsync(guest, "/api/v1/public/surveys/" + newCode);
            Assert.Equal(publishedDescription, currentForm.GetProperty("descriptionMarkdown").GetString());
            Assert.Equal(previousForm.GetProperty("versionRef").GetString(), currentForm.GetProperty("versionRef").GetString());
            Assert.Equal(previousForm.GetProperty("schemaDigest").GetString(), currentForm.GetProperty("schemaDigest").GetString());
            Assert.Equal(previousForm.GetProperty("localMarkerKey").GetString(), currentForm.GetProperty("localMarkerKey").GetString());
            Assert.NotEqual(otherForm.GetProperty("localMarkerKey").GetString(), currentForm.GetProperty("localMarkerKey").GetString());
            var rotatedProgram = await GetAsync(guest, publicProgramPath);
            Assert.Equal(newCode, Assert.Single(rotatedProgram.GetProperty("presentations").EnumerateArray())
                .GetProperty("surveyEntryRef").GetString());
            await WriteAsync(host.Client, HttpMethod.Post, targetRoute + "/question-set-versions", new
            {
                expectedVersionNo = rotation.GetProperty("versionNo").GetInt64(),
                action = "publish",
                fields = new[] { new { fieldKey = "note", label = "Synthetic note", type = "text", required = false } }
            }, HttpStatusCode.Created);
            var republished = await GetAsync(guest, "/api/v1/public/surveys/" + newCode);
            Assert.NotEqual(currentForm.GetProperty("versionRef").GetString(), republished.GetProperty("versionRef").GetString());
            Assert.Equal(publishedDescription, republished.GetProperty("descriptionMarkdown").GetString());
            Assert.Equal(pinnedTheme.GetRawText(), republished.GetProperty("theme").GetRawText());
            var republishedTarget = await GetAsync(host.Client, targetRoute);
            await WriteAsync(host.Client, HttpMethod.Post, targetRoute + "/public-code/revoke", new
            {
                expectedVersionNo = republishedTarget.GetProperty("versionNo").GetInt64()
            });
            using (var revoked = await guest.GetAsync("/api/v1/public/surveys/" + newCode))
                Assert.Equal(HttpStatusCode.NotFound, revoked.StatusCode);
            var revokedReadiness = await GetAsync(host.Client, eventRoute + "/program-readiness");
            Assert.False(revokedReadiness.GetProperty("ready").GetBoolean());
            Assert.Contains(revokedReadiness.GetProperty("issues").EnumerateArray(), issue =>
                issue.GetProperty("code").GetString() == "ProgramTargetLinkMissing" && issue.GetProperty("blocking").GetBoolean());

            foreach (var path in new[] { shareRoute, pngRoute, svgRoute })
            {
                using var revokedQr = await host.Client.GetAsync(path);
                Assert.Equal(HttpStatusCode.NotFound, revokedQr.StatusCode);
            }

            var revokedProgram = await GetAsync(guest, publicProgramPath);
            Assert.Empty(revokedProgram.GetProperty("presentations").EnumerateArray());
            var remainingForm = await GetAsync(guest, otherPublicPath);
            Assert.Equal(otherForm.GetProperty("localMarkerKey").GetString(), remainingForm.GetProperty("localMarkerKey").GetString());
            var currentProgramSettings = await GetAsync(host.Client, eventRoute + "/feedback-settings");
            await WriteAsync(host.Client, HttpMethod.Post, eventRoute + "/program-code/revoke", new
            {
                expectedVersionNo = currentProgramSettings.GetProperty("versionNo").GetInt64()
            });
            using (var revokedProgramShare = await host.Client.GetAsync(programSharePath))
                Assert.Equal(HttpStatusCode.NotFound, revokedProgramShare.StatusCode);
            using (var revokedQr = await host.Client.GetAsync(programQrPath))
                Assert.Equal(HttpStatusCode.NotFound, revokedQr.StatusCode);
            using (var revokedSvgQr = await host.Client.GetAsync(programQrPath + "?format=svg"))
                Assert.Equal(HttpStatusCode.NotFound, revokedSvgQr.StatusCode);
            using (var revokedPdf = await host.Client.GetAsync(programPdfPath + "&layout=poster"))
                Assert.Equal(HttpStatusCode.NotFound, revokedPdf.StatusCode);
            using (var revokedLink = await guest.GetAsync(publicProgramPath))
                Assert.Equal(HttpStatusCode.NotFound, revokedLink.StatusCode);

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var storedSelection = await db.Set<SurveyProgramEntry>().SingleAsync(x => x.PresentationId == presentationId);
            Assert.Equal(targetId, storedSelection.SurveyTargetId);
            Assert.Equal(2, await db.Set<SurveyPublicCode>().CountAsync(x => x.SurveyTargetId == targetId && x.RevokedAtUtc.HasValue));
            Assert.Equal(2, await db.Set<PresentationParticipant>().CountAsync(x => x.PresentationId == presentationId));

            var generated = await db.AuditLogs.AsNoTracking()
                .Where(row => row.Action == "aq.distribution.qr.generate").ToArrayAsync();
            foreach (var row in generated)
            {
                Assert.Equal(host.Actor.Id, row.ActorUserId);
                Assert.Equal(project.TenantId, row.TenantId);
                Assert.Equal(project.WorkspaceId, row.WorkspaceId);
                Assert.Equal(project.GroupId, row.GroupId);
                Assert.Equal(project.Id, row.ProjectId);
            }
            var history = generated.Select(row =>
            {
                using var metadata = JsonDocument.Parse(row.MetadataJson!);
                var payload = metadata.RootElement;
                Assert.Equal(["codeGenerationRefs", "format", "outcome"],
                    payload.EnumerateObject().Select(property => property.Name).Order());
                Assert.Equal("generated", payload.GetProperty("outcome").GetString());
                var references = payload.GetProperty("codeGenerationRefs").EnumerateArray().Select(value => value.GetGuid()).ToArray();
                return (row.EntityType, row.EntityId, Format: payload.GetProperty("format").GetString(), References: references);
            }).ToArray();
            Assert.Equal(["pdf", "pdf", "png", "preview", "svg"], history
                .Where(row => row.EntityType == nameof(ActivityEvent) && row.EntityId == activity.Id)
                .Select(row => row.Format).Order());
            Assert.Equal(["pdf", "png", "png", "preview", "preview", "preview", "preview", "svg", "svg"], history
                .Where(row => row.EntityType == nameof(SurveyTarget) && row.EntityId == targetId)
                .Select(row => row.Format).Order());
            var batchGeneration = Assert.Single(history, row => row.EntityType == nameof(SurveyCampaign));
            Assert.Equal((campaignId, "pdf"), (batchGeneration.EntityId!.Value, batchGeneration.Format));
            var recordedTargetCodes = history.Where(row => row.EntityType == nameof(SurveyTarget) && row.EntityId == targetId)
                .Select(row => Assert.Single(row.References)).Distinct().Order();
            var expectedTargetCodes = await db.Set<SurveyPublicCode>().Where(row => row.SurveyTargetId == targetId)
                .Select(row => row.Id).ToArrayAsync();
            Assert.Equal(expectedTargetCodes.Order(), recordedTargetCodes);
            Assert.Contains(Assert.Single(batchGeneration.References), expectedTargetCodes);
            Assert.Equal(15, history.Length);

            var historyRoute = campaignRoute + "/qr-history";
            var completeHistory = await GetAsync(host.Client, historyRoute + $"?targetId={targetId:D}");
            var copy = Assert.Single(completeHistory.GetProperty("items").EnumerateArray(),
                row => row.GetProperty("outcome").GetString() == "browser-reported-copy");
            Assert.Equal("url", copy.GetProperty("format").GetString());
            Assert.Equal(host.Actor.Id, copy.GetProperty("actorRef").GetGuid());
            Assert.Equal(originalGeneration, Assert.Single(copy.GetProperty("codeGenerationRefs").EnumerateArray()).GetGuid());
            Assert.DoesNotContain(surveyUrl, copy.GetRawText(), StringComparison.Ordinal);
            var targetHistory = await GetAsync(host.Client, historyRoute + $"?targetId={targetId:D}&pageSize=2");
            Assert.Equal(2, targetHistory.GetProperty("items").GetArrayLength());
            Assert.DoesNotContain(code, targetHistory.GetRawText(), StringComparison.Ordinal);
            Assert.DoesNotContain(newCode!, targetHistory.GetRawText(), StringComparison.Ordinal);
            Assert.All(targetHistory.GetProperty("items").EnumerateArray(), item =>
            {
                Assert.Equal(host.Actor.Id, item.GetProperty("actorRef").GetGuid());
                Assert.Contains(Assert.Single(item.GetProperty("codeGenerationRefs").EnumerateArray()).GetGuid(), expectedTargetCodes);
            });
            var historyCursor = Uri.EscapeDataString(targetHistory.GetProperty("nextCursor").GetString()!);
            using (var wrongCursor = await host.Client.GetAsync(historyRoute + "?cursor=" + historyCursor))
                Assert.Equal(HttpStatusCode.BadRequest, wrongCursor.StatusCode);
            using (var unknownTarget = await host.Client.GetAsync(historyRoute + $"?targetId={Guid.NewGuid():D}"))
                Assert.Equal(HttpStatusCode.NotFound, unknownTarget.StatusCode);
            var batch = await GetAsync(host.Client, historyRoute);
            var batchItem = Assert.Single(batch.GetProperty("items").EnumerateArray());
            Assert.Equal("pdf", batchItem.GetProperty("format").GetString());
            Assert.Equal(host.Actor.Id, batchItem.GetProperty("actorRef").GetGuid());
            Assert.Equal(Assert.Single(batchGeneration.References),
                Assert.Single(batchItem.GetProperty("codeGenerationRefs").EnumerateArray()).GetGuid());
            await AssertProgramHistoryIsolationAsync(database, host, guest, project, activity.Id, eventRoute + "/program-code/qr-history");
        });

    [PostgreSqlFact]
    public Task RosterPreviewDoesNotWriteAndCommitUsesConfirmedSourceVersionAndIdempotency() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            const string core = "/api/v1/core";
            var eventRoute = $"{core}/events/{activity.Id:D}";
            await GrantOperatorAsync(database, host, project);
            await host.LoginAsync();
            var created = await CreatePresentationAsync(host.Client, eventRoute, activity, "Synthetic CSV roster target");
            var presentationId = created.GetProperty("presentation").GetProperty("id").GetGuid();
            var participants = $"{core}/presentations/{presentationId:D}/participants";
            var before = await GetAsync(host.Client, participants);
            var originalVersion = before.GetProperty("versionNo").GetInt64();
            Assert.Empty(before.GetProperty("assignments").EnumerateArray());

            var header = "presentationId,role,personRef,pendingRosterRef\n";
            var row = $"{presentationId:D},reviewer,{host.Actor.Id:D},\n";
            var duplicates = await PreviewAsync(host.Client, eventRoute, header + row + row);
            Assert.Equal(JsonValueKind.Null, duplicates.GetProperty("previewRef").ValueKind);
            Assert.Equal("DuplicateAssignment", Assert.Single(duplicates.GetProperty("diagnostics").EnumerateArray())
                .GetProperty("code").GetString());
            var invalid = await PreviewAsync(host.Client, eventRoute, header + $"{presentationId:D},unrecognized,{host.Actor.Id:D},\n");
            Assert.Equal(JsonValueKind.Null, invalid.GetProperty("previewRef").ValueKind);
            Assert.Equal("InvalidRosterRow", Assert.Single(invalid.GetProperty("diagnostics").EnumerateArray())
                .GetProperty("code").GetString());

            var preview = await PreviewAsync(host.Client, eventRoute, header + row);
            Assert.Empty(preview.GetProperty("diagnostics").EnumerateArray());
            var proposed = Assert.Single(preview.GetProperty("proposedAssignments").EnumerateArray());
            Assert.Equal(2, proposed.GetProperty("row").GetInt32());
            Assert.Equal(presentationId, proposed.GetProperty("presentationId").GetGuid());
            Assert.Equal("reviewer", proposed.GetProperty("role").GetString());
            Assert.Equal(host.Actor.Id, proposed.GetProperty("personRef").GetGuid());
            var version = Assert.Single(preview.GetProperty("expectedSourceVersions").EnumerateArray());
            Assert.Equal(originalVersion, version.GetProperty("versionNo").GetInt64());
            var untouched = await GetAsync(host.Client, participants);
            Assert.Empty(untouched.GetProperty("assignments").EnumerateArray());
            Assert.Equal(originalVersion, untouched.GetProperty("versionNo").GetInt64());

            var accepted = new
            {
                previewRef = preview.GetProperty("previewRef").GetString(),
                confirmedAssignments = new[]
                {
                    new AqRosterConfirmation(2, new AqParticipantAssignment("reviewer", host.Actor.Id), PendingPresenter: null)
                },
                expectedSourceVersions = preview.GetProperty("expectedSourceVersions")
            };
            var commitRoute = eventRoute + "/presentations/import-commit";
            const string key = "synthetic-roster-intent";
            var committed = await WriteAsync(host.Client, HttpMethod.Post, commitRoute, accepted, idempotencyKey: key);
            Assert.Equal(1, committed.GetProperty("presentationsUpdated").GetInt32());
            Assert.Equal(1, committed.GetProperty("assignmentsApplied").GetInt32());
            var replay = await WriteAsync(host.Client, HttpMethod.Post, commitRoute, accepted, idempotencyKey: key);
            Assert.Equal(committed.GetRawText(), replay.GetRawText());
            using (var stale = await SendAsync(host.Client, HttpMethod.Post, commitRoute, accepted, "synthetic-roster-other"))
                Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

            var final = await GetAsync(host.Client, participants);
            var reviewer = Assert.Single(final.GetProperty("assignments").EnumerateArray());
            Assert.Equal("reviewer", reviewer.GetProperty("role").GetString());
            Assert.Equal(host.Actor.Id, reviewer.GetProperty("personRef").GetGuid());
            Assert.Equal(originalVersion + 1, final.GetProperty("versionNo").GetInt64());
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            Assert.Equal(1, await db.Set<PresentationParticipant>().CountAsync(x => x.PresentationId == presentationId));
        });

    [PostgreSqlFact]
    public Task PresentationSearchUsesAnAuthorizedEventAndKeepsTheQueryAcrossPages() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var eventRoute = $"/api/v1/core/events/{activity.Id:D}";
            var presentations = eventRoute + "/presentations";
            await host.LoginAsync();
            using (var denied = await host.Client.GetAsync(presentations + "?search=poster"))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

            await GrantOperatorAsync(database, host, project);
            var first = await CreatePresentationAsync(host.Client, eventRoute, activity, "Poster session");
            var second = await WriteAsync(host.Client, HttpMethod.Post, presentations, new
            {
                schedule = new AqPresentationSchedule("Room introduction", activity.StartsAt, activity.EndsAt, "POSTER hall"),
            }, HttpStatusCode.Created);
            await CreatePresentationAsync(host.Client, eventRoute, activity, "Other session");

            var firstPage = await GetAsync(host.Client, presentations + "?search=%20POSTER%20&pageSize=1");
            var cursor = Uri.EscapeDataString(firstPage.GetProperty("nextCursor").GetString()!);
            var nextPage = await GetAsync(host.Client, presentations + "?search=poster&pageSize=1&cursor=" + cursor);
            var actual = new[] { firstPage, nextPage }.Select(page =>
                Assert.Single(page.GetProperty("items").EnumerateArray()).GetProperty("presentation").GetProperty("id").GetGuid());
            var expected = new[] { first, second }.Select(row => row.GetProperty("presentation").GetProperty("id").GetGuid());
            Assert.Equal(expected.Order(), actual.Order());
            Assert.False(nextPage.TryGetProperty("nextCursor", out var next) && next.ValueKind != JsonValueKind.Null);

            using (var different = await host.Client.GetAsync(presentations + "?search=other&cursor=" + cursor))
                Assert.Equal(HttpStatusCode.BadRequest, different.StatusCode);
            using (var unfiltered = await host.Client.GetAsync(presentations + "?cursor=" + cursor))
                Assert.Equal(HttpStatusCode.BadRequest, unfiltered.StatusCode);
            using (var tooLong = await host.Client.GetAsync(presentations + "?search=" + new string('a', 101)))
                Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        });

    private static async Task<JsonElement> PreviewAsync(HttpClient client, string eventRoute, string csv)
    {
        using var multipart = new MultipartFormDataContent();
        multipart.Add(new StringContent(csv, Encoding.UTF8, "text/csv"), "file", "synthetic-roster.csv");
        using var request = new HttpRequestMessage(HttpMethod.Post, eventRoute + "/presentations/import-preview");
        request.Content = multipart;
        request.Headers.Add(SecurityOptions.CsrfHeaderName, await ReadCsrfAsync(client));
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Roster preview: {(int)response.StatusCode} {body}");
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty("data").Clone();
    }

    [PostgreSqlFact]
    public Task WorkbookRosterPreviewAndCommitUseSharedAndInlineText() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            const string core = "/api/v1/core";
            var eventRoute = $"{core}/events/{activity.Id:D}";
            await host.LoginAsync();
            using (var denied = await PreviewWorkbookAsync(host.Client, eventRoute, Guid.NewGuid(), host.Actor.Id))
                Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);

            await GrantOperatorAsync(database, host, project);
            var presentation = await CreatePresentationAsync(host.Client, eventRoute, activity, "Synthetic workbook roster target");
            var presentationId = presentation.GetProperty("presentation").GetProperty("id").GetGuid();
            var participants = $"{core}/presentations/{presentationId:D}/participants";
            using (var unsupported = await PreviewWorkbookAsync(host.Client, eventRoute, presentationId, host.Actor.Id, useNumericCell: true))
            {
                Assert.Equal(HttpStatusCode.BadRequest, unsupported.StatusCode);
                using var error = JsonDocument.Parse(await unsupported.Content.ReadAsStringAsync());
                Assert.Equal("ValidationFailed", error.RootElement.GetProperty("error").GetProperty("code").GetString());
            }

            using var response = await PreviewWorkbookAsync(host.Client, eventRoute, presentationId, host.Actor.Id);
            var body = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"Workbook preview: {(int)response.StatusCode} {body}");
            using var document = JsonDocument.Parse(body);
            var preview = document.RootElement.GetProperty("data");
            Assert.Empty(preview.GetProperty("diagnostics").EnumerateArray());
            var proposed = Assert.Single(preview.GetProperty("proposedAssignments").EnumerateArray());
            Assert.Equal(4, proposed.GetProperty("row").GetInt32());
            Assert.Equal(presentationId, proposed.GetProperty("presentationId").GetGuid());
            Assert.Equal("reviewer", proposed.GetProperty("role").GetString());
            Assert.Equal(host.Actor.Id, proposed.GetProperty("personRef").GetGuid());
            Assert.Empty((await GetAsync(host.Client, participants)).GetProperty("assignments").EnumerateArray());

            var receipt = await WriteAsync(host.Client, HttpMethod.Post, eventRoute + "/presentations/import-commit", new
            {
                previewRef = preview.GetProperty("previewRef").GetString(),
                confirmedAssignments = new[]
                {
                    new AqRosterConfirmation(4, new AqParticipantAssignment("reviewer", host.Actor.Id), PendingPresenter: null)
                },
                expectedSourceVersions = preview.GetProperty("expectedSourceVersions")
            }, idempotencyKey: "synthetic-workbook-roster");
            Assert.Equal(1, receipt.GetProperty("assignmentsApplied").GetInt32());
            var saved = Assert.Single((await GetAsync(host.Client, participants)).GetProperty("assignments").EnumerateArray());
            Assert.Equal(host.Actor.Id, saved.GetProperty("personRef").GetGuid());
        });

    private static async Task<HttpResponseMessage> PreviewWorkbookAsync(
        HttpClient client, string eventRoute, Guid presentationId, Guid personRef, bool useNumericCell = false)
    {
        using var multipart = new MultipartFormDataContent();
        var file = new ByteArrayContent(CreateRosterWorkbook(presentationId, personRef, useNumericCell));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
        multipart.Add(file, "file", "synthetic-roster.xlsx");
        using var request = new HttpRequestMessage(HttpMethod.Post, eventRoute + "/presentations/import-preview");
        request.Content = multipart;
        request.Headers.Add(SecurityOptions.CsrfHeaderName, await ReadCsrfAsync(client));
        return await client.SendAsync(request);
    }

    private static byte[] CreateRosterWorkbook(Guid presentationId, Guid personRef, bool useNumericCell)
    {
        const string spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        const string officeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
        const string packageRelationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        using var output = new MemoryStream();
        using (var workbook = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Part("[Content_Types].xml", """
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                  <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                  <Default Extension="xml" ContentType="application/xml"/>
                  <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                  <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                  <Override PartName="/xl/sharedStrings.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sharedStrings+xml"/>
                </Types>
                """);
            Part("_rels/.rels", $"""
                <Relationships xmlns="{packageRelationships}"><Relationship Id="rId1" Type="{officeRelationships}/officeDocument" Target="xl/workbook.xml"/></Relationships>
                """);
            Part("xl/workbook.xml", $"""
                <workbook xmlns="{spreadsheet}" xmlns:r="{officeRelationships}"><sheets><sheet name="Roster" sheetId="1" r:id="rId1"/></sheets></workbook>
                """);
            Part("xl/_rels/workbook.xml.rels", $"""
                <Relationships xmlns="{packageRelationships}">
                  <Relationship Id="rId1" Type="{officeRelationships}/worksheet" Target="/xl/worksheets/sheet1.xml"/>
                  <Relationship Id="rId2" Type="{officeRelationships}/sharedStrings" Target="sharedStrings.xml"/>
                </Relationships>
                """);
            Part("xl/sharedStrings.xml", $"""
                <sst xmlns="{spreadsheet}"><si><t>reviewer</t></si><si><t>{personRef:D}</t></si></sst>
                """);
            var presentation = useNumericCell ? "<c r=\"A4\"><v>42</v></c>"
                : $"<c r=\"A4\" t=\"inlineStr\"><is><t>{presentationId:D}</t></is></c>";
            Part("xl/worksheets/sheet1.xml", $"""
                <worksheet xmlns="{spreadsheet}"><sheetData>
                  <row r="1">
                    <c r="A1" t="inlineStr"><is><t>presentationId</t></is></c><c r="B1" t="inlineStr"><is><t>role</t></is></c>
                    <c r="C1" t="inlineStr"><is><t>personRef</t></is></c><c r="D1" t="inlineStr"><is><t>pendingRosterRef</t></is></c>
                  </row>
                  <row r="4">{presentation}<c r="B4" t="s"><v>0</v></c><c r="C4" t="s"><v>1</v></c></row>
                </sheetData></worksheet>
                """);

            void Part(string name, string value)
            {
                using var writer = new StreamWriter(workbook.CreateEntry(name).Open());
                writer.Write(value);
            }
        }
        return output.ToArray();
    }

    private static async Task AssertProgramHistoryIsolationAsync(string database, AdmissionHost host,
        HttpClient guest, Project project, Guid eventId, string historyRoute)
    {
        const string generation = "aq.distribution.qr.generate";
        const string syntheticPrivateValue = "synthetic private audit metadata";
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        var otherTenant = new Tenant { Name = "Other synthetic tenant", Slug = "other-aq-history", DisplayName = "Other synthetic tenant" };
        db.Tenants.Add(otherTenant);
        await db.SaveChangesAsync();
        AuditLog HistoryRow(Guid tenantId, Guid? workspaceId, Guid? projectId, string action, string type, Guid id) => new()
        {
            TenantId = tenantId, WorkspaceId = workspaceId, ProjectId = projectId, GroupId = project.GroupId,
            Action = action, EntityType = type, EntityId = id, CreatedAt = DateTimeOffset.UtcNow,
            Summary = syntheticPrivateValue,
            MetadataJson = JsonSerializer.Serialize(new { format = syntheticPrivateValue, destination = syntheticPrivateValue })
        };
        const string eventType = nameof(ActivityEvent);
        db.AuditLogs.AddRange(
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, generation, eventType, eventId),
            HistoryRow(otherTenant.Id, project.WorkspaceId, project.Id, generation, eventType, eventId),
            HistoryRow(project.TenantId, null, project.Id, generation, eventType, eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, null, generation, eventType, eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, "unrelated.audit.action", eventType, eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, generation, nameof(SurveyTarget), eventId),
            HistoryRow(project.TenantId, project.WorkspaceId, project.Id, generation, eventType, Guid.NewGuid()));
        await db.SaveChangesAsync();

        using (var unauthorized = await guest.GetAsync(historyRoute))
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        string? cursor = null;
        var formats = new List<string?>();
        for (var pageNo = 0; pageNo < 3; pageNo++)
        {
            var page = await GetAsync(host.Client, historyRoute + "?pageSize=2" +
                (cursor is null ? string.Empty : "&cursor=" + Uri.EscapeDataString(cursor)));
            Assert.DoesNotContain(syntheticPrivateValue, page.GetRawText(), StringComparison.Ordinal);
            foreach (var row in page.GetProperty("items").EnumerateArray())
            {
                Assert.Equal(["actorRef", "codeGenerationRefs", "format", "generatedAtUtc", "outcome"],
                    row.EnumerateObject().Select(field => field.Name).Order());
                Assert.Equal("generated", row.GetProperty("outcome").GetString());
                formats.Add(row.GetProperty("format").GetString());
                if (row.GetProperty("format").ValueKind == JsonValueKind.Null)
                {
                    Assert.Equal(JsonValueKind.Null, row.GetProperty("actorRef").ValueKind);
                    Assert.Empty(row.GetProperty("codeGenerationRefs").EnumerateArray());
                }
            }
            cursor = page.TryGetProperty("nextCursor", out var next) ? next.GetString() : null;
        }
        Assert.Equal([null, "pdf", "pdf", "png", "preview", "svg"], formats.Order());
        Assert.Null(cursor);

        var grant = await db.Set<CapabilityGrant>().SingleAsync(row => row.SubjectUserId == host.Actor.Id &&
            row.ScopeId == project.WorkspaceId && row.CapabilityKey == "survey.manage");
        grant.RevokedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        using var denied = await host.Client.GetAsync(historyRoute);
        Assert.Equal(HttpStatusCode.NotFound, denied.StatusCode);
    }

    internal static async Task GrantOperatorAsync(string database, AdmissionHost host, Project project)
    {
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        foreach (var capability in new[] { "survey.manage", "survey.questions.edit", "presentation.assign", "survey.retention.manage" })
        {
            db.Set<CapabilityGrant>().Add(new CapabilityGrant
            {
                TenantId = project.TenantId,
                SubjectUserId = host.Actor.Id,
                GrantedByUserId = host.Actor.Id,
                CapabilityKey = capability,
                ScopeType = CapabilityScopeType.Workspace,
                ScopeId = project.WorkspaceId,
                GrantedAt = DateTimeOffset.UtcNow.AddMinutes(-1)
            });
        }

        await db.SaveChangesAsync();
    }

    private static Task<JsonElement> CreatePresentationAsync(HttpClient client, string eventRoute, ActivityEvent activity, string title) =>
        WriteAsync(client, HttpMethod.Post, eventRoute + "/presentations", new
        {
            schedule = new AqPresentationSchedule(title, activity.StartsAt, activity.EndsAt, Venue: null)
        }, HttpStatusCode.Created);

    private static async Task<byte[]> AssertTargetQrAsync(HttpClient client, string path, string mediaType, string fileName)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore is true);
        Assert.Equal(mediaType, response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(fileName, response.Content.Headers.ContentDisposition?.FileNameStar);
        return await response.Content.ReadAsByteArrayAsync();
    }

    private static async Task<JsonElement> GetAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"{path}: {(int)response.StatusCode} {body}");
        using var result = JsonDocument.Parse(body);
        return result.RootElement.GetProperty("data").Clone();
    }

    private static async Task<JsonElement> WriteAsync<T>(
        HttpClient client, HttpMethod method, string path, T payload, HttpStatusCode expected = HttpStatusCode.OK,
        string? idempotencyKey = null)
    {
        using var response = await SendAsync(client, method, path, payload, idempotencyKey);
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"{path}: {(int)response.StatusCode} {body}");
        using var result = JsonDocument.Parse(body);
        return result.RootElement.GetProperty("data").Clone();
    }

    private static async Task<HttpResponseMessage> SendAsync<T>(
        HttpClient client, HttpMethod method, string path, T payload, string? idempotencyKey = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Content = JsonContent.Create(payload);
        request.Headers.Add(SecurityOptions.CsrfHeaderName, await ReadCsrfAsync(client));
        if (idempotencyKey is not null)
            request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static async Task<string> ReadCsrfAsync(HttpClient client)
    {
        using var csrf = await client.GetAsync("/api/security/csrf-token");
        csrf.EnsureSuccessStatusCode();
        using var csrfJson = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync());
        return csrfJson.RootElement.GetProperty("token").GetString()!;
    }
}
