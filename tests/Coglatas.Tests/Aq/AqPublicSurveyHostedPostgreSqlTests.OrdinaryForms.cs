using System.Net;
using System.Text.Json;
using Coglatas.Application.Forms;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Tests.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Coglatas.Tests.Aq;

public sealed partial class AqPublicSurveyHostedPostgreSqlTests
{
    [PostgreSqlFact]
    public Task OrdinaryFormEditArchiveAndResponseReadsDoNotActOnAnAcceptedSurvey() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity);
            await host.LoginAsync();
            using (var accepted = await SubmitAsync(host.Client, survey.TargetCode,
                "ordinary-form-isolation", Payload(survey)))
            {
                await ReadMinimalReceiptAsync(accepted);
            }

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var before = await db.Set<FormSubmission>().Include(row => row.Values).AsNoTracking()
                .SingleAsync(row => row.SurveyTargetId == survey.TargetId);
            var beforeValue = Assert.Single(before.Values);
            Assert.Equal(FormSubmissionStatus.Submitted, before.Status);

            var ordinary = new InternalForm
            {
                TenantId = host.Tenant.Id,
                WorkspaceId = host.Workspace.Id,
                CreatedByUserId = host.Actor.Id,
                Title = "Ordinary synthetic control",
                Status = FormStatus.Draft
            };
            db.InternalForms.Add(ordinary);
            await db.SaveChangesAsync();
            var ordinaryPath = $"/api/forms/{ordinary.Id:D}";
            using (var edited = await PatchAsync(host.Client, ordinaryPath, new UpdateFormRequest(Title: "Updated ordinary control")))
                Assert.Equal(HttpStatusCode.OK, edited.StatusCode);
            using (var review = await host.Client.GetAsync(ordinaryPath + "/responses"))
                Assert.Equal(HttpStatusCode.OK, review.StatusCode);
            using (var archive = new HttpRequestMessage(HttpMethod.Delete, ordinaryPath))
            using (var archived = await SendAsync(host.Client, archive, includeCsrf: true))
                Assert.Equal(HttpStatusCode.OK, archived.StatusCode);

            var surveyPath = $"/api/forms/{before.FormDefinitionId:D}";
            using (var edit = await PatchAsync(host.Client, surveyPath, new UpdateFormRequest(Title: "Ordinary edit must not change Survey")))
                Assert.Equal(HttpStatusCode.BadRequest, edit.StatusCode);
            using (var archive = new HttpRequestMessage(HttpMethod.Delete, surveyPath))
            using (var rejected = await SendAsync(host.Client, archive, includeCsrf: true))
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            foreach (var suffix in new[] { "/responses", "/responses/me", "/summary" })
            {
                using var review = await host.Client.GetAsync(surveyPath + suffix);
                Assert.Equal(HttpStatusCode.BadRequest, review.StatusCode);
                Assert.DoesNotContain(AnswerText, await review.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            }

            var definition = await db.Set<FormDefinition>().AsNoTracking().SingleAsync(row => row.Id == before.FormDefinitionId);
            Assert.Equal(FormPurpose.Survey, definition.Purpose);
            Assert.Equal("Synthetic audience feedback", definition.Title);
            Assert.False(definition.IsDeleted);
            var after = await db.Set<FormSubmission>().Include(row => row.Values).AsNoTracking()
                .SingleAsync(row => row.SurveyTargetId == survey.TargetId);
            Assert.Equal(before.Id, after.Id);
            Assert.Equal(before.Status, after.Status);
            Assert.Equal(before.VersionNo, after.VersionNo);
            Assert.Equal(before.PublishedSurveySchemaId, after.PublishedSurveySchemaId);
            var afterValue = Assert.Single(after.Values);
            Assert.Equal(beforeValue.Id, afterValue.Id);
            Assert.Equal(beforeValue.ValueJson, afterValue.ValueJson);
            Assert.Equal(AnswerText, JsonSerializer.Deserialize<string>(afterValue.ValueJson));
        });
}
