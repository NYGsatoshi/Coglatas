using System.Net;
using System.Text.Json;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Coglatas.Tests.PostgreSql;
using Microsoft.EntityFrameworkCore;

namespace Coglatas.Tests.Aq;

public sealed partial class AqPublicSurveyHostedPostgreSqlTests
{
    [PostgreSqlFact]
    public Task ReportFollowUpIsExplicitRetrySafeAndIndependentOfReportResolution() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity, presenterFeedbackFixture: true);
            await AssignModerationAsync(database, host, project, survey);
            await host.LoginAsync();

            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            using (var submitted = await SubmitAsync(guest, survey.TargetCode, "report-task", Payload(survey)))
                await ReadMinimalReceiptAsync(submitted);

            using var feedback = await GetDataAsync(host.Client,
                $"/api/v1/core/presentations/{survey.PresentationId:D}/feedback");
            var row = Assert.Single(feedback.RootElement.GetProperty("data").GetProperty("items").EnumerateArray());
            var answerId = Assert.Single(row.GetProperty("answers").EnumerateArray())
                .GetProperty("id").GetGuid();
            const string reportReason = "Synthetic restricted report reason";
            using var reported = await host.PostAsync($"/api/v1/core/feedback/answers/{answerId:D}/reports",
                new { reason = reportReason });
            Assert.Equal(HttpStatusCode.Created, reported.StatusCode);
            using var reportBody = JsonDocument.Parse(await reported.Content.ReadAsStringAsync());
            var reportId = reportBody.RootElement.GetProperty("data").GetProperty("reportId").GetGuid();
            var reportRoute = $"/api/v1/core/feedback/reports/{reportId:D}";
            var command = new { expectedVersionNo = 1L };
            using (var denied = await host.PostAsync(reportRoute + "/follow-up-task", command))
                await AssertErrorAsync(denied, HttpStatusCode.Forbidden, "CapabilityDenied");

            await ConfigureFollowUpWorkflowAsync(database, project);
            using (var detail = await GetDataAsync(host.Client, reportRoute))
            {
                Assert.True(detail.RootElement.GetProperty("data").GetProperty("canCreateFollowUpTask").GetBoolean());
                Assert.False(detail.RootElement.GetProperty("data").TryGetProperty("followUpTask", out _));
            }
            await using (var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database))
                Assert.Empty(await db.TaskItems.Where(task => task.ProjectId == project.Id).ToListAsync());

            using (var stale = await host.PostAsync(reportRoute + "/follow-up-task", new { expectedVersionNo = 2L }))
                await AssertErrorAsync(stale, HttpStatusCode.Conflict, "RowVersionConflict");

            // Make the report update fail after the ordinary Task command has staged and saved its data.
            await PostgreSqlMigrationTestDatabase.ExecuteAsync(database, """
                ALTER TABLE feedback_report_cases ADD CONSTRAINT test_report_follow_up_failure
                CHECK ("FollowUpTaskId" IS NULL) NOT VALID
                """);
            try
            {
                using var rejected = await host.PostAsync(reportRoute + "/follow-up-task", command);
                Assert.Equal(HttpStatusCode.InternalServerError, rejected.StatusCode);
                await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
                Assert.Empty(await db.TaskItems.Where(task => task.ProjectId == project.Id).ToListAsync());
            }
            finally
            {
                await PostgreSqlMigrationTestDatabase.ExecuteAsync(database,
                    "ALTER TABLE feedback_report_cases DROP CONSTRAINT test_report_follow_up_failure");
            }

            var attempts = await Task.WhenAll(
                host.PostAsync(reportRoute + "/follow-up-task", command),
                host.PostAsync(reportRoute + "/follow-up-task", command));
            Guid taskId;
            using (attempts[0])
            using (attempts[1])
            {
                Assert.All(attempts, response => Assert.Contains(response.StatusCode,
                    new[] { HttpStatusCode.OK, HttpStatusCode.Conflict }));
                var success = attempts.Where(response => response.StatusCode == HttpStatusCode.OK).ToArray();
                Assert.NotEmpty(success);
                using var body = JsonDocument.Parse(await success.First().Content.ReadAsStringAsync());
                var data = body.RootElement.GetProperty("data");
                Assert.Equal("open", data.GetProperty("report").GetProperty("state").GetString());
                Assert.Equal(2, data.GetProperty("report").GetProperty("versionNo").GetInt64());
                Assert.Equal(project.Id, data.GetProperty("followUpTask").GetProperty("projectId").GetGuid());
                taskId = data.GetProperty("followUpTask").GetProperty("taskId").GetGuid();
            }

            using (var replay = await host.PostAsync(reportRoute + "/follow-up-task", command))
            {
                Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
                using var body = JsonDocument.Parse(await replay.Content.ReadAsStringAsync());
                Assert.Equal(taskId, body.RootElement.GetProperty("data").GetProperty("followUpTask")
                    .GetProperty("taskId").GetGuid());
            }

            using (var resolved = await host.PostAsync(reportRoute + "/resolve",
                       new { expectedVersionNo = 2L, resolution = "resolve", reason = "Synthetic disposition" }))
                Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);

            await using (var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database))
            {
                var task = Assert.Single(await db.TaskItems.Where(task => task.ProjectId == project.Id).ToListAsync());
                Assert.Equal(taskId, task.Id);
                Assert.NotNull(task.WorkflowStageId);
                Assert.DoesNotContain(reportReason, task.Title, StringComparison.Ordinal);
                Assert.Null(task.Description);
                var report = await db.Set<FeedbackReportCase>().SingleAsync(report => report.Id == reportId);
                Assert.Equal(FeedbackReportStatus.Resolved, report.Status);
                Assert.Equal(taskId, report.FollowUpTaskId);
                var grant = await db.Set<CapabilityGrant>().SingleAsync(candidate =>
                    candidate.SubjectUserId == host.Actor.Id && candidate.CapabilityKey == "feedback.moderate");
                grant.RevokedAt = DateTimeOffset.UtcNow;
                await db.SaveChangesAsync();
            }

            using (var revoked = await host.PostAsync(reportRoute + "/follow-up-task", command))
                await AssertErrorAsync(revoked, HttpStatusCode.NotFound, "NotFound");
        });

    private static async Task ConfigureFollowUpWorkflowAsync(string database, Project project)
    {
        await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
        var stored = await db.Projects.SingleAsync(candidate => candidate.Id == project.Id);
        stored.ActivationState = ProjectActivationState.Activated;
        stored.ActivationVersion = 1;
        stored.ActivatedAtUtc = DateTimeOffset.UtcNow;
        var workflow = new TaskWorkflowDefinition
        {
            TenantId = project.TenantId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = project.Id,
            Name = "Synthetic follow-up workflow"
        };
        db.Add(workflow);
        db.Add(new TaskWorkflowStage
        {
            TenantId = project.TenantId,
            WorkspaceId = project.WorkspaceId,
            ProjectId = project.Id,
            DefinitionId = workflow.Id,
            Name = "Todo",
            InternalCategory = TaskStageCategory.Todo,
            IsInitialStage = true,
            SortKey = 1024
        });
        await db.SaveChangesAsync();
    }
}
