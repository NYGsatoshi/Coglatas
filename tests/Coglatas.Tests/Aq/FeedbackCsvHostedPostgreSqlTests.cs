using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Coglatas.Application.SurveyFeedback.Csv;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Tests.PostgreSql;
using Coglatas.Web.Configuration;
using Coglatas.Web.Controllers;
using Microsoft.EntityFrameworkCore;
using AdmissionHost = Coglatas.Tests.PostgreSql.ConversationAdmissionHostedHttpTests.AdmissionHost;

namespace Coglatas.Tests.Aq;

[Trait("Feature", "AQ")]
[Trait("Category", "PostgreSQLIntegration")]
public sealed class FeedbackCsvHostedPostgreSqlTests
{
    [PostgreSqlFact]
    public Task CsvRequestReplayAndScopedGrantDeliverOnlyCurrentVisibleFeedback() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var (presentationId, answerId) = await SeedAsync(database, host, project, activity);
            var requestRoute = $"/api/v1/core/presentations/{presentationId:D}/feedback-export";
            await host.LoginAsync();

            var requestedFields = new FeedbackCsvRequest("detail", ["questionLabel", "answerValue"]);
            using var first = await PostAsync(host.Client, requestRoute, "native-csv-request", requestedFields);
            using var replay = await PostAsync(host.Client, requestRoute, "native-csv-request", requestedFields);
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
            Assert.Equal(HttpStatusCode.Accepted, replay.StatusCode);
            Assert.Equal(await first.Content.ReadAsStringAsync(), await replay.Content.ReadAsStringAsync());
            using var request = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
            var queued = request.RootElement.GetProperty("data");
            Assert.Equal("queued", queued.GetProperty("state").GetString());
            var requestId = queued.GetProperty("exportRequestId").GetGuid();
            var statusRoute = $"/api/v1/core/presentation-feedback-exports/{requestId:D}";

            using var ready = await host.Client.GetAsync(statusRoute);
            Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
            using var status = JsonDocument.Parse(await ready.Content.ReadAsStringAsync());
            Assert.Equal("ready", status.RootElement.GetProperty("data").GetProperty("state").GetString());
            Assert.True(ready.Headers.CacheControl!.NoStore);

            using var grantResponse = await PostAsync(host.Client, statusRoute + "/download-grants", "native-csv-grant");
            Assert.Equal(HttpStatusCode.Created, grantResponse.StatusCode);
            using var grant = JsonDocument.Parse(await grantResponse.Content.ReadAsStringAsync());
            var grantId = grant.RootElement.GetProperty("data").GetProperty("grantId").GetGuid();
            var delivery = statusRoute + $"/download-grants/{grantId:D}/content";

            using var csv = await host.Client.GetAsync(delivery);
            Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
            Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
            Assert.True(csv.Headers.CacheControl!.NoStore);
            Assert.Contains("\"Synthetic question\",\"'=fictional input\"", await csv.Content.ReadAsStringAsync());

            using var json = await host.Client.GetAsync(delivery + "?format=json");
            Assert.Equal(HttpStatusCode.OK, json.StatusCode);
            Assert.Equal("application/json", json.Content.Headers.ContentType!.MediaType);
            Assert.Equal("presentation-feedback.json", json.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
            Assert.True(json.Headers.CacheControl!.NoStore);
            using var package = JsonDocument.Parse(await json.Content.ReadAsStringAsync());
            var exportRow = Assert.Single(package.RootElement.GetProperty("rows").EnumerateArray());
            Assert.Equal("Synthetic question", exportRow.GetProperty("questionLabel").GetString());
            Assert.Equal("=fictional input", exportRow.GetProperty("answerValue").GetString());

            using var spreadsheet = await host.Client.GetAsync(delivery + "?format=xlsx");
            Assert.Equal(HttpStatusCode.OK, spreadsheet.StatusCode);
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                spreadsheet.Content.Headers.ContentType!.MediaType);
            Assert.Equal("presentation-feedback.xlsx", spreadsheet.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
            using var spreadsheetBytes = new MemoryStream(await spreadsheet.Content.ReadAsByteArrayAsync());
            using var workbook = new ZipArchive(spreadsheetBytes);
            using var sheet = workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open();
            var document = XDocument.Load(sheet);
            XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            Assert.Empty(document.Descendants(x + "f"));
            Assert.Contains(document.Descendants(x + "t"), value => value.Value == "=fictional input");

            using var pdf = await host.Client.GetAsync(delivery + "?format=pdf");
            Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
            Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
            Assert.Equal("presentation-feedback.pdf", pdf.Content.Headers.ContentDisposition!.FileName!.Trim('"'));
            Assert.True(pdf.Headers.CacheControl!.NoStore);
            var pdfText = Encoding.ASCII.GetString(await pdf.Content.ReadAsByteArrayAsync());
            Assert.StartsWith("%PDF-1.4", pdfText);
            Assert.Contains(Convert.ToHexString(Encoding.BigEndianUnicode.GetBytes("=fictional input")), pdfText);

            using var unsupportedFormat = await host.Client.GetAsync(delivery + "?format=xml");
            Assert.Equal(HttpStatusCode.BadRequest, unsupportedFormat.StatusCode);

            await using (var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database))
            {
                var export = await db.Set<SurveyFeedbackExportRequest>().SingleAsync();
                Assert.Equal(requestId, export.Id);
                Assert.Equal(host.Actor.Id, export.RequesterId);
                var issued = await db.Set<SurveyFeedbackExportGrant>().SingleAsync();
                Assert.Equal(grantId, issued.Id);
                Assert.Equal(host.Actor.Id, issued.RecipientUserId);

                var hidden = new AnswerVisibilityDecision { TenantId = host.Tenant.Id, FormSubmissionValueId = answerId };
                hidden.Decide(true, host.Actor.Id, "Synthetic hide after package grant", hidden.VersionNo);
                db.Add(hidden);
                await db.SaveChangesAsync();
            }

            using var stale = await host.Client.GetAsync(delivery);
            Assert.Equal(HttpStatusCode.Gone, stale.StatusCode);
            var error = await stale.Content.ReadAsStringAsync();
            Assert.Contains("ExportExpired", error);
            Assert.DoesNotContain("fictional input", error);

            using var staleJson = await host.Client.GetAsync(delivery + "?format=json");
            Assert.Equal(HttpStatusCode.Gone, staleJson.StatusCode);
            Assert.DoesNotContain("fictional input", await staleJson.Content.ReadAsStringAsync());
            using var staleWorkbook = await host.Client.GetAsync(delivery + "?format=xlsx");
            Assert.Equal(HttpStatusCode.Gone, staleWorkbook.StatusCode);
            using var stalePdf = await host.Client.GetAsync(delivery + "?format=pdf");
            Assert.Equal(HttpStatusCode.Gone, stalePdf.StatusCode);
            Assert.NotEqual("application/pdf", stalePdf.Content.Headers.ContentType?.MediaType);
        });

    [PostgreSqlFact]
    public Task PresenterDownloadsOnlyAggregateAndAResultStopDeniesTheIssuedGrant() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var (presentationId, _) = await SeedAsync(database, host, project, activity, PresentationParticipantRole.Presenter,
                numeric: true);
            var requestRoute = $"/api/v1/core/presentations/{presentationId:D}/feedback-export";
            await host.LoginAsync();

            using (var denied = await PostAsync(host.Client, requestRoute, "presenter-detail-denied",
                       new FeedbackCsvRequest("detail", ["answerValue"])))
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

            using var queued = await PostAsync(host.Client, requestRoute, "presenter-aggregate",
                new FeedbackCsvRequest("aggregate", ["questionKey", "questionLabel", "responseCount", "eligibleDenominator",
                    "choiceKey", "choiceLabel", "choiceCount", "numericMean", "numericMedian", "numericModes",
                    "numericLowerQuartile", "numericUpperQuartile", "populationStdDev", "numericFrequencies"]));
            Assert.Equal(HttpStatusCode.Accepted, queued.StatusCode);
            using var queue = JsonDocument.Parse(await queued.Content.ReadAsStringAsync());
            var requestId = queue.RootElement.GetProperty("data").GetProperty("exportRequestId").GetGuid();
            var statusRoute = $"/api/v1/core/presentation-feedback-exports/{requestId:D}";

            using var issued = await PostAsync(host.Client, statusRoute + "/download-grants", "presenter-aggregate-grant");
            Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
            using var grant = JsonDocument.Parse(await issued.Content.ReadAsStringAsync());
            var grantId = grant.RootElement.GetProperty("data").GetProperty("grantId").GetGuid();
            var delivery = statusRoute + $"/download-grants/{grantId:D}/content";
            using (var downloaded = await host.Client.GetAsync(delivery))
            {
                Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);
                Assert.Equal("text/csv", downloaded.Content.Headers.ContentType!.MediaType);
                Assert.Contains("\"rating\",\"Synthetic question\",\"1\",\"1\"", await downloaded.Content.ReadAsStringAsync());
            }
            using (var downloaded = await host.Client.GetAsync(delivery + "?format=json"))
            {
                Assert.Equal(HttpStatusCode.OK, downloaded.StatusCode);
                using var json = JsonDocument.Parse(await downloaded.Content.ReadAsStringAsync());
                var row = json.RootElement.GetProperty("rows")[0];
                Assert.Equal(17, row.GetProperty("numericMedian").GetDecimal());
                Assert.Equal(0, row.GetProperty("populationStdDev").GetDouble());
                Assert.Equal(17, row.GetProperty("numericModes")[0].GetDecimal());
                Assert.Equal(17, row.GetProperty("numericFrequencies")[0].GetProperty("value").GetDecimal());
                Assert.Equal(1, row.GetProperty("numericFrequencies")[0].GetProperty("responses").GetInt32());
            }

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var settings = await db.Set<EventFeedbackSettings>().SingleAsync(row => row.EventId == activity.Id);
            settings.SetResultsStop(settings.VersionNo, true);
            await db.SaveChangesAsync();
            using var stopped = await host.Client.GetAsync(delivery);
            Assert.Equal(HttpStatusCode.NotFound, stopped.StatusCode);
            Assert.NotEqual("text/csv", stopped.Content.Headers.ContentType?.MediaType);
            using var stoppedJson = await host.Client.GetAsync(delivery + "?format=json");
            Assert.Equal(HttpStatusCode.NotFound, stoppedJson.StatusCode);
        });

    private static async Task<(Guid PresentationId, Guid AnswerId)> SeedAsync(
        string database, AdmissionHost host, Project project, ActivityEvent activity,
        PresentationParticipantRole role = PresentationParticipantRole.Reviewer, bool numeric = false)
    {
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        var settings = EventFeedbackSettings.Create(activity, activity.StartsAt, activity.EndsAt, "UTC");
        var definition = FormDefinition.Create(host.Tenant.Id, host.Actor.Id, null, null, project.Id, FormPurpose.Survey,
            "Synthetic CSV feedback");
        var presentation = Presentation.Create(activity, "Synthetic export", null, activity.StartsAt, activity.EndsAt);
        var campaign = SurveyCampaign.Create(activity, project, definition);
        campaign.SetPublication(campaign.VersionNo, true, true);
        var target = SurveyTarget.Create(campaign, presentation, Guid.NewGuid().ToString("N"));
        target.Configure(target.VersionNo, settings, null, null, true, false);
        var publishedAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var field = numeric
            ? new SurveyField("rating", "Synthetic question", SurveyFieldType.Number, true, [])
            : new SurveyField("comment", "Synthetic question", SurveyFieldType.Text, true, []);
        var common = FormVersion.Publish(definition, 1, [field], publishedAt);
        var extra = TargetQuestionSetVersion.Publish(target, 1, [], publishedAt);
        var schema = PublishedSurveySchema.Compose(target, common, extra, "synthetic-export-version", publishedAt);
        var member = await db.WorkspaceMembers.SingleAsync(row =>
            row.TenantId == host.Tenant.Id && row.WorkspaceId == project.WorkspaceId && row.UserId == host.Actor.Id);
        var participant = PresentationParticipant.Assign(presentation, project, member, role);
        db.AddRange(settings, definition, presentation, campaign, target, common, extra, participant,
            new CapabilityGrant
            {
                TenantId = host.Tenant.Id,
                SubjectUserId = host.Actor.Id,
                GrantedByUserId = host.Actor.Id,
                ScopeType = CapabilityScopeType.Workspace,
                ScopeId = project.WorkspaceId,
                CapabilityKey = role == PresentationParticipantRole.Presenter ? "feedback.export.aggregate" : "feedback.export.detail",
                GrantedAt = publishedAt,
                ExpiresAt = publishedAt.AddHours(1)
            });
        await db.SaveChangesAsync();

        db.Add(schema);
        await db.SaveChangesAsync();
        target.Publish(target.VersionNo, schema);
        var answers = new Dictionary<string, JsonElement>
        {
            [field.FieldKey] = numeric ? JsonSerializer.SerializeToElement(17) : JsonSerializer.SerializeToElement("=fictional input")
        };
        var submission = FormSubmission.SubmitSurvey(definition, target, schema, answers, DateTimeOffset.UtcNow);
        db.Add(submission);
        await db.SaveChangesAsync();
        return (presentation.Id, Assert.Single(submission.Values).Id);
    }

    private static async Task<HttpResponseMessage> PostAsync(
        HttpClient client, string route, string key, FeedbackCsvRequest? body = null)
    {
        using var bootstrap = await client.GetAsync("/api/security/csrf-token");
        bootstrap.EnsureSuccessStatusCode();
        var token = await bootstrap.Content.ReadFromJsonAsync<CsrfTokenResponse>();
        Assert.NotNull(token);

        using var request = new HttpRequestMessage(HttpMethod.Post, route);
        request.Headers.Add(SecurityOptions.CsrfHeaderName, token.Token);
        request.Headers.Add("Idempotency-Key", key);
        if (body is not null)
            request.Content = JsonContent.Create(body);

        return await client.SendAsync(request);
    }
}
