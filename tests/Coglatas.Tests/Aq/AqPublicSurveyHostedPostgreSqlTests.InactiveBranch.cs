using System.Net;
using System.Text.Json;
using Coglatas.Application.Forms.PublicSurveys;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Tests.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Coglatas.Tests.Aq;

public sealed partial class AqPublicSurveyHostedPostgreSqlTests
{
    [PostgreSqlFact]
    public Task StoredBranchValidatesPinnedAnswersAndRemainsUnavailableToGuests() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            const string followUp = "follow-up";
            var fixture = await SeedAsync(database, host, project, activity, additionalQuestion:
                new SurveyField(followUp, "Synthetic follow-up", SurveyFieldType.Boolean, true, []));
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var target = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == fixture.TargetId);
            var active = await db.Set<PublishedSurveySchema>().SingleAsync(row => row.Id == fixture.SchemaId);
            var common = await db.Set<FormVersion>().Include(row => row.Fields)
                .SingleAsync(row => row.Id == active.FormVersionId);
            var additional = await db.Set<TargetQuestionSetVersion>().Include(row => row.Fields)
                .SingleAsync(row => row.Id == active.TargetQuestionSetVersionId);
            const string layout = """
                {"version":1,"questions":[
                  {"fieldKey":"comment","transitions":[
                    {"condition":{"kind":"comparison","fieldKey":"comment","comparison":"equal",
                                   "operand":"Synthetic audience answer"},
                     "destination":{"kind":"complete"}}
                  ]},
                  {"fieldKey":"follow-up","transitions":[]}
                ]}
                """;
            var revision = SurveyBranchPublication.Prepare(target, active, common, additional, additional.Number + 1,
                "synthetic-inactive-admission", layout, DateTimeOffset.UtcNow);
            var inactive = PublishedSurveySchema.AssembleInactiveBranch(target, common, revision);
            db.AddRange(revision.AdditionalVersion, inactive);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();

            var stored = await db.Set<PublishedSurveySchema>().AsNoTracking().Include(row => row.Fields)
                .ThenInclude(row => row.FormFieldDefinition).SingleAsync(row => row.Id == inactive.Id);
            var additionalVersions = db.Set<TargetQuestionSetVersion>().AsNoTracking();
            var components = await (from storedCommon in db.Set<FormVersion>().AsNoTracking()
                                    from storedAdditional in additionalVersions
                                    where storedCommon.Id == stored.FormVersionId &&
                                        storedCommon.TenantId == stored.TenantId &&
                                        storedCommon.FormDefinitionId == stored.FormDefinitionId &&
                                        storedAdditional.Id == stored.TargetQuestionSetVersionId &&
                                        storedAdditional.TenantId == stored.TenantId &&
                                        storedAdditional.SurveyTargetId == stored.SurveyTargetId
                                    select new PublishedSurveyComponentSnapshots(storedCommon.SnapshotJson,
                                        storedAdditional.SnapshotJson)).SingleAsync();

            var submitted = Payload(fixture);
            var answers = submitted.Answers.ToDictionary(answer => answer.FieldKey, answer => answer.Value,
                StringComparer.Ordinal);
            var early = stored.ValidateSubmissionAnswers(answers, components);
            Assert.Null(early.Error);
            Assert.Equal([FieldKey], early.ReachedFields);
            Assert.Throws<InvalidOperationException>(() => stored.ValidateSubmissionAnswers(answers));
            Assert.Throws<InvalidOperationException>(() => stored.ValidateSubmissionAnswers(answers,
                components with { Additional = " " + components.Additional }));

            answers[followUp] = JsonSerializer.SerializeToElement(true);
            Assert.Equal(SurveyBranchAnswerError.OutsidePath, stored.ValidateSubmissionAnswers(answers, components).Error);
            answers.Remove(followUp);
            answers[FieldKey] = JsonSerializer.SerializeToElement("Synthetic answer requiring follow-up");
            var missing = stored.ValidateSubmissionAnswers(answers, components);
            Assert.Equal(SurveyBranchAnswerError.Required, missing.Error);
            Assert.Equal(followUp, missing.FieldKey);
            answers[followUp] = JsonSerializer.SerializeToElement(true);
            var continued = stored.ValidateSubmissionAnswers(answers, components);
            Assert.Null(continued.Error);
            Assert.Equal([FieldKey, followUp], continued.ReachedFields);

            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            using (var form = await GetDataAsync(guest, SurveyRoute + fixture.TargetCode))
            {
                var data = form.RootElement.GetProperty("data");
                Assert.Equal(fixture.Digest, data.GetProperty("schemaDigest").GetString());
                Assert.Equal(fixture.VersionRef, data.GetProperty("versionRef").GetString());
                Assert.Equal([FieldKey, followUp], data.GetProperty("fields").EnumerateArray()
                    .Select(field => field.GetProperty("fieldKey").GetString()));
            }

            const string key = "synthetic-inactive-branch";
            var before = await CaptureReplayStateAsync(database, 0, fixture.TargetId);
            using (var inactiveResult = await SubmitAsync(guest, fixture.TargetCode, key,
                       submitted with { VersionRef = stored.VersionRef, SchemaDigest = stored.SchemaDigest }))
                await AssertErrorAsync(inactiveResult, HttpStatusCode.Conflict, "InvalidStateTransition");
            using (var missingLinearAnswer = await SubmitAsync(guest, fixture.TargetCode, key, submitted))
                await AssertErrorAsync(missingLinearAnswer, HttpStatusCode.BadRequest, "ValidationFailed");
            Assert.Equal(before, await CaptureReplayStateAsync(database, 0, fixture.TargetId));

            using var accepted = await SubmitAsync(guest, fixture.TargetCode, key,
                submitted with { Answers = [.. submitted.Answers, new AqPublicAnswerInput(followUp, answers[followUp])] });
            await ReadMinimalReceiptAsync(accepted);
            var saved = await db.Set<FormSubmission>().AsNoTracking().SingleAsync(row => row.SurveyTargetId == fixture.TargetId);
            Assert.Equal(fixture.SchemaId, saved.PublishedSurveySchemaId);
            Assert.Equal(2, await db.Set<FormSubmissionValue>().CountAsync(row => row.FormSubmissionId == saved.Id));
            Assert.Equal(1, await db.Set<SubmissionIdempotency>().CountAsync(row => row.FormSubmissionId == saved.Id));
        });
}
