using System.Net;
using System.Text.Json;
using Coglatas.Application.Forms.PublicSurveys;
using Coglatas.Domain.Entities;
using Coglatas.Tests.PostgreSql;
using Microsoft.EntityFrameworkCore;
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

            using var replay = await SubmitAsync(guestA, first.TargetCode, firstKey.Key, Payload(first));
            Assert.Equal(firstKey.Receipt, await ReadMinimalReceiptAsync(replay));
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

            await db.Entry(campaign).ReloadAsync();
            await db.Entry(firstTarget).ReloadAsync();
            await db.Entry(secondTarget).ReloadAsync();
            Assert.Equal(2, campaign.AcceptedResponseCount);
            Assert.Equal(2, firstTarget.AcceptedResponseCount + secondTarget.AcceptedResponseCount);
            Assert.Equal(2, await db.Set<FormSubmission>().CountAsync(row => row.SurveyTargetId == first.TargetId || row.SurveyTargetId == second.TargetId));
            Assert.Equal(2, await db.Set<SubmissionIdempotency>().CountAsync(row => row.SurveyTargetId == first.TargetId || row.SurveyTargetId == second.TargetId));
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
