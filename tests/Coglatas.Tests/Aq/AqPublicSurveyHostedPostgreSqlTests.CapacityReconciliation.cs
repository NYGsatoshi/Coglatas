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
    public Task HostedCapacityFencesOldWritersAndReconcilesExactRetainedAndErasedHistory() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity);
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            var retainedId = await AcceptAndReadSubmissionIdAsync(database, guest, survey, "synthetic-retained", "Retained");
            var erasedId = await AcceptAndReadSubmissionIdAsync(database, guest, survey, "synthetic-erased", "Erased");

            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var retained = await db.Set<FormSubmission>().SingleAsync(row => row.Id == retainedId);
            retained.Void(retained.VersionNo);
            await db.SaveChangesAsync();
            var erasedAuditId = await db.AuditLogs.Where(row => row.EntityId == erasedId && row.Action == "AqPublicSurveySubmitted")
                .Select(row => row.Id).SingleAsync();
            await EraseSyntheticCapacitySubmissionAsync(database, erasedId);

            // Preserve canonical records through the previous Main schema and
            // reproduce the old accepted audit shape on this disposable fixture.
            await db.GetService<IMigrator>().MigrateAsync("20261124091631_TrackCompatiblePublishedSurveyFields");
            await PostgreSqlMigrationTestDatabase.ExecuteAsync(database, """
                UPDATE audit_logs SET "MetadataJson" = NULL WHERE "Action" = 'AqPublicSurveySubmitted';
                """);
            await db.GetService<IMigrator>().MigrateAsync(null);
            db.ChangeTracker.Clear();
            var target = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == survey.TargetId);
            var campaign = await db.Set<SurveyCampaign>().SingleAsync(row => row.Id == target.CampaignId);
            Assert.False(target.ResponseCapacityHistoryReconciled);
            Assert.False(campaign.ResponseCapacityHistoryReconciled);
            Assert.False((await db.Set<FormSubmission>().SingleAsync(row => row.Id == retainedId)).ResponseCapacityAccounted);

            var rejectedOldWriter = await Assert.ThrowsAsync<PostgresException>(() => PostgreSqlMigrationTestDatabase.ExecuteAsync(database, """
                INSERT INTO form_submissions ("Id", "TenantId", "FormDefinitionId", "FormVersionId", "SurveyTargetId",
                    "PublishedSurveySchemaId", "SubmittedAtUtc", "Status", "VersionNo", "FieldLockSnapshotJson", "CreatedAt")
                SELECT @id, "TenantId", "FormDefinitionId", "FormVersionId", "SurveyTargetId", "PublishedSurveySchemaId",
                    now(), 'Submitted', 1, "FieldLockSnapshotJson", now() FROM form_submissions WHERE "Id" = @retained;
                """, ("id", Guid.NewGuid()), ("retained", retainedId)));
            Assert.Equal(PostgresErrorCodes.CheckViolation, rejectedOldWriter.SqlState);
            Assert.Contains("capacity-aware application writer", rejectedOldWriter.MessageText, StringComparison.Ordinal);

            var historyReference = Guid.NewGuid();
            Assert.Equal("unresolved", await ReconcileCapacityAsync(database, target.TenantId, historyReference, "{}"));
            var invalidMap = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [erasedAuditId] = Guid.NewGuid() });
            Assert.Equal("unresolved", await ReconcileCapacityAsync(database, target.TenantId, historyReference, invalidMap));
            Assert.False(await db.AuditLogs.AnyAsync(row => row.Action == "AqResponseCapacityHistoryReconciled"));

            var afterCutover = await AcceptAndReadSubmissionIdAsync(database, guest, survey, "synthetic-post-cutover", "Post-cutover");
            Assert.True((await db.Set<FormSubmission>().SingleAsync(row => row.Id == afterCutover)).ResponseCapacityAccounted);
            await EraseSyntheticCapacitySubmissionAsync(database, afterCutover);
            db.ChangeTracker.Clear();
            await db.Entry(campaign).ReloadAsync();
            await db.Entry(target).ReloadAsync();
            Assert.Equal(1, campaign.AcceptedResponseCount);
            Assert.Equal(1, target.AcceptedResponseCount);

            var mapped = JsonSerializer.Serialize(new Dictionary<Guid, Guid> { [erasedAuditId] = target.Id });
            await PostgreSqlMigrationTestDatabase.ExecuteAsync(database, """
                ALTER TABLE audit_logs ADD CONSTRAINT test_aq_reconciliation_audit_failure
                CHECK ("Action" <> 'AqResponseCapacityHistoryReconciled') NOT VALID;
                """);
            try
            {
                var deniedAudit = await Assert.ThrowsAsync<PostgresException>(() => ReconcileCapacityAsync(database,
                    target.TenantId, historyReference, mapped));
                Assert.Equal(PostgresErrorCodes.CheckViolation, deniedAudit.SqlState);
                await db.Entry(campaign).ReloadAsync();
                await db.Entry(target).ReloadAsync();
                Assert.False(campaign.ResponseCapacityHistoryReconciled);
                Assert.False(target.ResponseCapacityHistoryReconciled);
                Assert.Equal(1, campaign.AcceptedResponseCount);
                Assert.Equal(1, target.AcceptedResponseCount);
            }
            finally
            {
                await PostgreSqlMigrationTestDatabase.ExecuteAsync(database,
                    "ALTER TABLE audit_logs DROP CONSTRAINT test_aq_reconciliation_audit_failure;");
            }

            Assert.True(await PostgreSqlMigrationTestDatabase.ScalarAsync<bool>(database, """
                SELECT NOT EXISTS (
                    SELECT 1 FROM pg_proc AS fn
                    CROSS JOIN LATERAL aclexplode(coalesce(fn.proacl, acldefault('f', fn.proowner))) AS acl
                    WHERE fn.oid = 'public.aq_reconcile_response_capacity(uuid,uuid,jsonb)'::regprocedure
                        AND acl.grantee = 0 AND acl.privilege_type = 'EXECUTE');
                """));
            await AssertReconciliationDeniedToNonOwnerAsync(database, target.TenantId, historyReference);
            Assert.Equal("reconciled", await ReconcileCapacityAsync(database, target.TenantId, historyReference, mapped));
            Assert.Equal("alreadyReconciled", await ReconcileCapacityAsync(database, target.TenantId, historyReference, mapped));
            await db.Entry(campaign).ReloadAsync();
            await db.Entry(target).ReloadAsync();
            Assert.True(campaign.ResponseCapacityHistoryReconciled);
            Assert.True(target.ResponseCapacityHistoryReconciled);
            Assert.Equal(3, campaign.AcceptedResponseCount);
            Assert.Equal(3, target.AcceptedResponseCount);

            var audit = await db.AuditLogs.SingleAsync(row => row.Action == "AqResponseCapacityHistoryReconciled");
            using var evidence = JsonDocument.Parse(audit.MetadataJson!);
            Assert.Equal(historyReference, evidence.RootElement.GetProperty("historyReference").GetGuid());
            Assert.Equal(2, evidence.RootElement.GetProperty("historicalAccepted").GetInt64());
            Assert.Equal(64, evidence.RootElement.GetProperty("historyDigest").GetString()!.Length);
            Assert.DoesNotContain(erasedId.ToString(), audit.MetadataJson!, StringComparison.Ordinal);
            Assert.DoesNotContain(erasedAuditId.ToString(), audit.MetadataJson!, StringComparison.Ordinal);

            campaign.SetPublication(campaign.VersionNo, true, true, new(3));
            await db.SaveChangesAsync();
            using var full = await SubmitAsync(guest, survey.TargetCode, "synthetic-full-after-backfill", Payload(survey));
            await AssertCapacityExhaustedAsync(full);
        });

    [PostgreSqlFact]
    public Task HostedCapacityReconciliationAndLiveAcceptanceCountAcrossCutoverExactlyOnce() =>
        AqPostgreSqlScenario.WithHostedEventAsync(async (database, host, project, activity) =>
        {
            var survey = await SeedAsync(database, host, project, activity);
            using var guest = AqPostgreSqlScenario.CreateGuestClient(host);
            _ = await AcceptAndReadSubmissionIdAsync(database, guest, survey, "synthetic-pre-cutover", "Legacy");
            await using var db = PostgreSqlMigrationTestDatabase.CreatePlatformContext(database);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261124091631_TrackCompatiblePublishedSurveyFields");
            await PostgreSqlMigrationTestDatabase.ExecuteAsync(database, """
                UPDATE audit_logs SET "MetadataJson" = NULL WHERE "Action" = 'AqPublicSurveySubmitted';
                """);
            await migrator.MigrateAsync(null);
            var target = await db.Set<SurveyTarget>().SingleAsync(row => row.Id == survey.TargetId);
            var campaign = await db.Set<SurveyCampaign>().SingleAsync(row => row.Id == target.CampaignId);

            await using var blocker = new NpgsqlConnection(database);
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using var block = new NpgsqlCommand("""
                SELECT "Id" FROM survey_campaigns WHERE "Id" = @campaign FOR UPDATE
                """, blocker, transaction);
            block.Parameters.AddWithValue("campaign", campaign.Id);
            Assert.Equal(campaign.Id, Assert.IsType<Guid>(await block.ExecuteScalarAsync()));
            var reconcile = ReconcileCapacityAsync(database, target.TenantId, Guid.NewGuid(), "{}");
            Assert.True(await ObservePostgreSqlWaitersAsync(database, blocker.ProcessID, reconcile, minimumWaiters: 1));
            var submission = SubmitAsync(guest, survey.TargetCode, "synthetic-cutover-race", Payload(survey));
            var both = Task.WhenAll(reconcile, submission);
            Assert.True(await ObservePostgreSqlWaitersAsync(database, blocker.ProcessID, both));
            await transaction.CommitAsync();
            await both;

            Assert.Equal("reconciled", await reconcile);
            using var accepted = await submission;
            await ReadMinimalReceiptAsync(accepted);
            await db.Entry(campaign).ReloadAsync();
            await db.Entry(target).ReloadAsync();
            Assert.Equal(2, campaign.AcceptedResponseCount);
            Assert.Equal(2, target.AcceptedResponseCount);
            Assert.Equal(2, await db.Set<FormSubmission>().CountAsync(row => row.SurveyTargetId == target.Id));
        });

    private static Task<string> ReconcileCapacityAsync(string database, Guid tenantId, Guid historyReference, string erasedMap) =>
        PostgreSqlMigrationTestDatabase.ScalarAsync<string>(database,
            "SELECT aq_reconcile_response_capacity(@tenant, @reference, CAST(@map AS jsonb));",
            ("tenant", tenantId), ("reference", historyReference), ("map", erasedMap));

    private static async Task AssertReconciliationDeniedToNonOwnerAsync(string database, Guid tenantId, Guid historyReference)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var grant = new NpgsqlCommand("""
            GRANT EXECUTE ON FUNCTION aq_reconcile_response_capacity(uuid, uuid, jsonb) TO pg_monitor;
            SET LOCAL ROLE pg_monitor;
            """, connection, transaction);
        await grant.ExecuteNonQueryAsync();
        await using var call = new NpgsqlCommand("SELECT aq_reconcile_response_capacity(@tenant, @reference);", connection, transaction);
        call.Parameters.AddWithValue("tenant", tenantId);
        call.Parameters.AddWithValue("reference", historyReference);
        var denied = await Assert.ThrowsAsync<PostgresException>(() => call.ExecuteScalarAsync());
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
        Assert.Contains("database owner role", denied.MessageText, StringComparison.Ordinal);
        await transaction.RollbackAsync();
    }

    private static async Task<Guid> AcceptAndReadSubmissionIdAsync(
        string database, HttpClient guest, SeededSurvey survey, string key, string answer)
    {
        using var accepted = await SubmitAsync(guest, survey.TargetCode, key, Payload(survey, answer));
        await ReadMinimalReceiptAsync(accepted);
        return await PostgreSqlMigrationTestDatabase.ScalarAsync<Guid>(database, """
            SELECT "FormSubmissionId" FROM submission_idempotency WHERE "SurveyTargetId" = @target AND "KeyDigest" = @key;
            """, ("target", survey.TargetId), ("key", AqPublicSurveyService.Hash(key)));
    }

    private static Task EraseSyntheticCapacitySubmissionAsync(string database, Guid submissionId) =>
        PostgreSqlMigrationTestDatabase.ExecuteAsync(database, """
            DELETE FROM submission_idempotency WHERE "FormSubmissionId" = @submission;
            DELETE FROM form_submission_values WHERE "FormSubmissionId" = @submission;
            DELETE FROM form_submissions WHERE "Id" = @submission;
            """, ("submission", submissionId));
}
