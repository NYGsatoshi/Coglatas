using System.Net;
using System.Text.Json;
using Coglatas.Application.Forms.PublicSurveys;
using Coglatas.Domain.Entities;
using Coglatas.Tests.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;

namespace Coglatas.Tests.Aq;

public sealed partial class AqPublicSurveyHostedPostgreSqlTests
{
    [PostgreSqlFact]
    public Task HostedCapacitySerializesLastSlotsAndPreservesReceiptsAndVoidConsumption() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var first = await SeedAsync(database, host, project, activity);
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var firstTarget = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == first.TargetId);
            var campaign = await db.Set<SurveyCampaign>().SingleAsync(row => row.Id == firstTarget.CampaignId);
            var settings = await db.Set<EventFeedbackSettings>().SingleAsync(row => row.Id == first.SettingsId);
            var second = await SeedAsync(database, host, project, activity,
                existingSettingsId: first.SettingsId, existingCampaignId: campaign.Id);
            var secondTarget = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == second.TargetId);
            campaign.SetPublication(campaign.VersionNo, true, true, new(2));
            firstTarget.Configure(firstTarget.VersionNo, settings, null, null, true, false, new(1));
            secondTarget.Configure(secondTarget.VersionNo, settings, null, null, true, false, new(2));
            await db.SaveChangesAsync();
            using var guestA = AqPostgreSqlScenario.CreateGuestClient(host);
            using var guestB = AqPostgreSqlScenario.CreateGuestClient(host);

            var firstKey = await AssertOneCapacityWinnerAsync(database, campaign.Id, guestA, guestB, first, first, "target");
            await db.Entry(firstTarget).ReloadAsync();
            Assert.Equal(1, firstTarget.AcceptedResponseCount);

            firstTarget.Configure(firstTarget.VersionNo, settings, null, null, true, false, new(2));
            await db.SaveChangesAsync();
            _ = await AssertOneCapacityWinnerAsync(database, campaign.Id, guestA, guestB, first, second, "campaign");

            var beforeReplay = await CaptureReplayStateAsync(database, 2, first.TargetId, second.TargetId);
            using var replay = await SubmitAsync(guestA, first.TargetCode, firstKey.Key, Payload(first));
            Assert.Equal(firstKey.Receipt, await ReadMinimalReceiptAsync(replay));
            Assert.Equal(beforeReplay, await CaptureReplayStateAsync(database, 2, first.TargetId, second.TargetId));
            using var changed = await SubmitAsync(guestA, first.TargetCode, firstKey.Key, Payload(first, "Different synthetic text"));
            await AssertErrorAsync(changed, HttpStatusCode.Conflict, "IdempotencyConflict");

            var firstSubmission = await db.Set<FormSubmission>()
                .Where(row => row.SurveyTargetId == first.TargetId).OrderBy(row => row.SubmittedAtUtc).FirstAsync();
            firstSubmission.Void(firstSubmission.VersionNo);
            await db.SaveChangesAsync();
            using var afterVoid = await SubmitAsync(guestA, second.TargetCode, "synthetic-after-void", Payload(second));
            await AssertCapacityExhaustedAsync(afterVoid);
            using var closedForm = await GetDataAsync(guestA, SurveyRoute + second.TargetCode);
            var data = closedForm.RootElement.GetProperty("data");
            Assert.Equal("closed", data.GetProperty("receptionState").GetString());
            Assert.Equal(AqPublicSurveyService.ResponseCapacityExhausted, data.GetProperty("receptionReason").GetString());
            Assert.False(data.TryGetProperty("responseCapacity", out _));

            await db.Entry(campaign).ReloadAsync();
            await db.Entry(firstTarget).ReloadAsync();
            await db.Entry(secondTarget).ReloadAsync();
            Assert.Equal(2, campaign.AcceptedResponseCount);
            Assert.Equal(2, firstTarget.AcceptedResponseCount + secondTarget.AcceptedResponseCount);
            Assert.Equal(2, await db.Set<FormSubmission>().CountAsync(row => row.SurveyTargetId == first.TargetId || row.SurveyTargetId == second.TargetId));
            Assert.Equal(2, await db.Set<SubmissionIdempotency>().CountAsync(row => row.SurveyTargetId == first.TargetId || row.SurveyTargetId == second.TargetId));
            await host.LoginAsync();
            var campaignPath = $"/api/v1/core/survey-campaigns/{campaign.Id:D}";
            var targetPath = $"/api/v1/core/survey-targets/{first.TargetId:D}";
            using (var unscoped = await host.Client.GetAsync(targetPath))
                Assert.Equal(HttpStatusCode.NotFound, unscoped.StatusCode);
            await AqOperatorHostedPostgreSqlTests.GrantOperatorAsync(database, host, project);
            using var managedCampaign = await GetDataAsync(host.Client, campaignPath);
            using var managedTarget = await GetDataAsync(host.Client, targetPath);
            Assert.Equal("2", managedCampaign.RootElement.GetProperty("data").GetProperty("responseCapacity")
                .GetProperty("cumulativeAcceptedCount").GetString());
            Assert.Equal(firstTarget.AcceptedResponseCount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                managedTarget.RootElement.GetProperty("data").GetProperty("responseCapacity")
                    .GetProperty("cumulativeAcceptedCount").GetString());
            using var denied = await guestA.GetAsync(campaignPath);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

            campaign.SetPublication(campaign.VersionNo, true, true, new(3));
            await db.SaveChangesAsync();
            using var reopened = await GetDataAsync(guestA, SurveyRoute + second.TargetCode);
            Assert.Equal("open", reopened.RootElement.GetProperty("data").GetProperty("receptionState").GetString());
            campaign.SetPublication(campaign.VersionNo, true, true, new(1));
            await db.SaveChangesAsync();
            using var lowered = await SubmitAsync(guestA, second.TargetCode, "synthetic-after-lower", Payload(second));
            await AssertCapacityExhaustedAsync(lowered);
            Assert.Equal(2, campaign.AcceptedResponseCount);

            var replacement = await StopAndRotateAsync(database, host, first);
            using var revoked = await SubmitAsync(guestA, first.TargetCode, firstKey.Key, Payload(first));
            await AssertErrorAsync(revoked, HttpStatusCode.NotFound, "NotFound");
            using var replayAfterRotation = await SubmitAsync(guestA, replacement, firstKey.Key, Payload(first));
            Assert.Equal(firstKey.Receipt, await ReadMinimalReceiptAsync(replayAfterRotation));
        });

    [PostgreSqlFact]
    public Task HostedCapacityAppliesEachOptionalLimitAndPreservesHistoryWhenLowered() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var first = await SeedAsync(database, host, project, activity);
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var firstTarget = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == first.TargetId);
            var campaign = await db.Set<SurveyCampaign>().SingleAsync(row => row.Id == firstTarget.CampaignId);
            var settings = await db.Set<EventFeedbackSettings>().SingleAsync(row => row.Id == first.SettingsId);
            var second = await SeedAsync(database, host, project, activity,
                existingSettingsId: first.SettingsId, existingCampaignId: campaign.Id);
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);

            static async Task Accept(HttpClient client, SeededSurvey survey, string key)
            {
                using var response = await SubmitAsync(client, survey.TargetCode, key, Payload(survey));
                await ReadMinimalReceiptAsync(response);
            }

            static async Task Reject(HttpClient client, SeededSurvey survey, string key)
            {
                using var response = await SubmitAsync(client, survey.TargetCode, key, Payload(survey));
                await AssertCapacityExhaustedAsync(response);
            }

            await Accept(guest, first, "without-limits-one");
            await Accept(guest, first, "without-limits-two");

            await db.Entry(firstTarget).ReloadAsync();
            firstTarget.Configure(firstTarget.VersionNo, settings, null, null, true, false, new(2));
            await db.SaveChangesAsync();
            await Reject(guest, first, "target-limit-reached");
            await Accept(guest, second, "other-target-remains-open");

            await db.Entry(campaign).ReloadAsync();
            firstTarget.Configure(firstTarget.VersionNo, settings, null, null, true, false, new(null));
            campaign.SetPublication(campaign.VersionNo, true, true, new(3));
            await db.SaveChangesAsync();
            await Reject(guest, first, "only-campaign-limit-first-target");
            await Reject(guest, second, "only-campaign-limit-second-target");

            campaign.SetPublication(campaign.VersionNo, true, true, new(5));
            firstTarget.Configure(firstTarget.VersionNo, settings, null, null, true, false, new(3));
            await db.SaveChangesAsync();
            await Accept(guest, first, "both-limits-target-final");
            await Reject(guest, first, "both-limits-target-full");
            await Accept(guest, second, "both-limits-campaign-final");
            await Reject(guest, second, "both-limits-campaign-full");

            var beforeLowering = await CaptureReplayStateAsync(database, 5, first.TargetId, second.TargetId);
            await db.Entry(campaign).ReloadAsync();
            campaign.SetPublication(campaign.VersionNo, true, true, new(2));
            await db.SaveChangesAsync();
            await Reject(guest, second, "lowered-campaign-limit");
            Assert.Equal(beforeLowering, await CaptureReplayStateAsync(database, 5, first.TargetId, second.TargetId));
        });

    [PostgreSqlFact]
    public Task HostedCapacityRollsBackOnRequiredAuditFailure() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity);
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var target = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == survey.TargetId);
            var campaign = await db.Set<SurveyCampaign>().SingleAsync(row => row.Id == target.CampaignId);
            campaign.SetPublication(campaign.VersionNo, true, true, new(1));
            await db.SaveChangesAsync();
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            using (var invalid = await SubmitAsync(guest, survey.TargetCode, "synthetic-invalid-answer",
                       Payload(survey) with { Answers = [] }))
                await AssertErrorAsync(invalid, HttpStatusCode.BadRequest, "ValidationFailed");

            await PostgreSqlMigrationTestDatabase.ExecuteAsync(database, """
                CREATE FUNCTION test_aq_capacity_audit_failure() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION 'Synthetic required audit failure' USING ERRCODE = '23514';
                END;
                $$;
                CREATE CONSTRAINT TRIGGER test_aq_capacity_audit_failure
                AFTER INSERT ON audit_logs DEFERRABLE INITIALLY DEFERRED FOR EACH ROW
                WHEN (NEW."Action" = 'AqPublicSurveySubmitted')
                EXECUTE FUNCTION test_aq_capacity_audit_failure();
                """);
            const string key = "synthetic-retry-after-audit-rollback";
            try
            {
                using var failed = await SubmitAsync(guest, survey.TargetCode, key, Payload(survey));
                Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
                await db.Entry(campaign).ReloadAsync();
                await db.Entry(target).ReloadAsync();
                Assert.Equal(0, campaign.AcceptedResponseCount);
                Assert.Equal(0, target.AcceptedResponseCount);
                Assert.False(await db.Set<FormSubmission>().AnyAsync(row => row.SurveyTargetId == survey.TargetId));
                Assert.False(await db.Set<SubmissionIdempotency>().AnyAsync(row => row.SurveyTargetId == survey.TargetId));
            }
            finally
            {
                await PostgreSqlMigrationTestDatabase.ExecuteAsync(database,
                    """
                    DROP TRIGGER test_aq_capacity_audit_failure ON audit_logs;
                    DROP FUNCTION test_aq_capacity_audit_failure();
                    """);
            }

            using var retried = await SubmitAsync(guest, survey.TargetCode, key, Payload(survey));
            await ReadMinimalReceiptAsync(retried);
            await db.Entry(campaign).ReloadAsync();
            await db.Entry(target).ReloadAsync();
            Assert.Equal(1, campaign.AcceptedResponseCount);
            Assert.Equal(1, target.AcceptedResponseCount);
            Assert.Equal(1, await db.Set<SubmissionIdempotency>().CountAsync(row => row.SurveyTargetId == survey.TargetId));
        });

    [PostgreSqlFact]
    public Task CapacityMigrationKeepsExistingHistoryUnresolvedAndReceptionCompatible() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity);
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            using (var legacy = await SubmitAsync(guest, survey.TargetCode, "synthetic-before-capacity-migration", Payload(survey)))
                await ReadMinimalReceiptAsync(legacy);

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261124091631_TrackCompatiblePublishedSurveyFields");
            await migrator.MigrateAsync();
            await migrator.MigrateAsync();

            var target = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == survey.TargetId);
            var campaign = await db.Set<SurveyCampaign>().SingleAsync(row => row.Id == target.CampaignId);
            Assert.False(target.ResponseCapacityHistoryReconciled);
            Assert.False(campaign.ResponseCapacityHistoryReconciled);
            Assert.Null(target.ResponseLimit);
            Assert.Null(campaign.ResponseLimit);
            Assert.Throws<ArgumentException>(() => campaign.SetPublication(campaign.VersionNo, true, true, new(1)));
            var settings = await db.Set<EventFeedbackSettings>().SingleAsync(row => row.EventId == target.EventId);
            Assert.Throws<ArgumentException>(() => target.Configure(
                target.VersionNo, settings, target.StartsAtUtc, target.EndsAtUtc, target.IsEnabled,
                target.ResultsStopped, new(1)));
            Assert.Equal(1, await db.Set<FormSubmission>().CountAsync(row => row.SurveyTargetId == survey.TargetId));
            Assert.Equal(0, campaign.AcceptedResponseCount);
            Assert.Equal(0, target.AcceptedResponseCount);

            using var after = await SubmitAsync(guest, survey.TargetCode, "synthetic-after-capacity-migration", Payload(survey));
            await ReadMinimalReceiptAsync(after);
            await db.Entry(campaign).ReloadAsync();
            await db.Entry(target).ReloadAsync();
            Assert.False(campaign.ResponseCapacityHistoryReconciled);
            Assert.False(target.ResponseCapacityHistoryReconciled);
            Assert.Equal(1, campaign.AcceptedResponseCount);
            Assert.Equal(1, target.AcceptedResponseCount);
            Assert.Equal(2, await db.Set<FormSubmission>().CountAsync(row => row.SurveyTargetId == survey.TargetId));
            await AqOperatorHostedPostgreSqlTests.GrantOperatorAsync(database, host, project);
            await host.LoginAsync();
            foreach (var path in new[] { $"/api/v1/core/survey-campaigns/{campaign.Id:D}", $"/api/v1/core/survey-targets/{target.Id:D}" })
            {
                using var managed = await GetDataAsync(host.Client, path);
                var capacity = managed.RootElement.GetProperty("data").GetProperty("responseCapacity");
                Assert.False(capacity.GetProperty("historyReconciled").GetBoolean());
                Assert.False(capacity.TryGetProperty("cumulativeAcceptedCount", out _));
            }
        });

    [PostgreSqlFact]
    public Task HostedCapacityAndRotationAcquireCodeBeforeTargetAndCommitOneAcceptance() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity);
            await AqOperatorHostedPostgreSqlTests.GrantOperatorAsync(database, host, project);
            await host.LoginAsync();
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var target = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == survey.TargetId);
            var campaign = await db.Set<SurveyCampaign>().SingleAsync(row => row.Id == target.CampaignId);
            campaign.SetPublication(campaign.VersionNo, true, true, new(1));
            await db.SaveChangesAsync();

            await using var blocker = new NpgsqlConnection(database);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using var codeLock = new NpgsqlCommand("""
                SELECT "Id" FROM survey_public_codes WHERE "SurveyTargetId" = @target AND "RevokedAtUtc" IS NULL FOR UPDATE
                """, blocker, transaction);
            codeLock.Parameters.AddWithValue("target", target.Id);
            Assert.IsType<Guid>(await codeLock.ExecuteScalarAsync());

            var rotateTask = host.PostAsync($"/api/v1/core/survey-targets/{survey.TargetId:D}/public-code/rotate",
                new { expectedVersionNo = target.VersionNo });
            Assert.True(await ObservePostgreSqlWaitersAsync(database, blocker.ProcessID, rotateTask, minimumWaiters: 1));
            const string key = "synthetic-submit-while-rotating";
            var submitTask = SubmitAsync(guest, survey.TargetCode, key, Payload(survey));
            var requests = Task.WhenAll(rotateTask, submitTask);
            Assert.True(await ObservePostgreSqlWaitersAsync(database, blocker.ProcessID, requests));

            // A submission waiting on the code must not hold the target lock needed by rotation.
            await using var targetProbe = new NpgsqlCommand("""
                SELECT "Id" FROM survey_targets WHERE "Id" = @target FOR NO KEY UPDATE NOWAIT
                """, blocker, transaction);
            targetProbe.Parameters.AddWithValue("target", target.Id);
            Assert.Equal(target.Id, Assert.IsType<Guid>(await targetProbe.ExecuteScalarAsync()));
            await transaction.CommitAsync();

            var outcomes = await requests;
            using var rotated = outcomes[0];
            using var original = outcomes[1];
            Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
            await AssertErrorAsync(original, HttpStatusCode.NotFound, "NotFound");
            using var rotation = JsonDocument.Parse(await rotated.Content.ReadAsStringAsync());
            var replacement = rotation.RootElement.GetProperty("data").GetProperty("entryRef").GetString()!;
            using var accepted = await SubmitAsync(guest, replacement, key, Payload(survey));
            var receipt = await ReadMinimalReceiptAsync(accepted);
            using var replay = await SubmitAsync(guest, replacement, key, Payload(survey));
            Assert.Equal(receipt, await ReadMinimalReceiptAsync(replay));
            await db.Entry(campaign).ReloadAsync();
            await db.Entry(target).ReloadAsync();
            Assert.Equal(1, campaign.AcceptedResponseCount);
            Assert.Equal(1, target.AcceptedResponseCount);
            Assert.Equal(1, await db.Set<SurveyPublicCode>().CountAsync(row => row.SurveyTargetId == target.Id && row.RevokedAtUtc == null));
            Assert.Equal(1, await db.Set<SubmissionIdempotency>().CountAsync(row => row.SurveyTargetId == target.Id));
        });

    private static async Task<(string Key, string Receipt)> AssertOneCapacityWinnerAsync(
        string database, Guid campaignId, HttpClient firstClient, HttpClient secondClient,
        SeededSurvey first, SeededSurvey second, string race)
    {
        await using var blocker = new NpgsqlConnection(database);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using var hold = new NpgsqlCommand(
            """SELECT "Id" FROM survey_campaigns WHERE "Id" = @id FOR UPDATE""", blocker, transaction);
        hold.Parameters.AddWithValue("id", campaignId);
        Assert.Equal(campaignId, Assert.IsType<Guid>(await hold.ExecuteScalarAsync()));

        var keys = new[] { $"synthetic-{race}-race-A", $"synthetic-{race}-race-B" };
        var requests = Task.WhenAll(
            SubmitAsync(firstClient, first.TargetCode, keys[0], Payload(first)),
            SubmitAsync(secondClient, second.TargetCode, keys[1], Payload(second)));
        var observed = await ObservePostgreSqlWaitersAsync(database, blocker.ProcessID, requests);
        await transaction.CommitAsync();
        var outcomes = await requests;
        try
        {
            Assert.True(observed, "PostgreSQL did not observe both requests at the held campaign row.");
            var winningIndex = Array.FindIndex(outcomes, outcome => outcome.StatusCode == HttpStatusCode.Created);
            Assert.InRange(winningIndex, 0, 1);
            await AssertCapacityExhaustedAsync(outcomes[1 - winningIndex]);
            return (keys[winningIndex], await ReadMinimalReceiptAsync(outcomes[winningIndex]));
        }
        finally
        {
            foreach (var outcome in outcomes) outcome.Dispose();
        }
    }

    private static async Task AssertCapacityExhaustedAsync(HttpResponseMessage outcome)
    {
        await AssertErrorAsync(outcome, HttpStatusCode.Conflict, "InvalidStateTransition");
        using var body = JsonDocument.Parse(await outcome.Content.ReadAsStringAsync());
        Assert.Equal(AqPublicSurveyService.ResponseCapacityExhausted,
            body.RootElement.GetProperty("error").GetProperty("target").GetString());
    }
}
