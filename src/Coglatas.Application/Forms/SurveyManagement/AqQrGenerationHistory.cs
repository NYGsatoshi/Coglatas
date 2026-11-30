using System.Text.Json;
using System.Text.Json.Serialization;
using Coglatas.Application.Common;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed record AqQrGenerationHistoryItem(DateTimeOffset GeneratedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Format, string Outcome);

public sealed partial class AqSurveyManagementService
{
    public async Task<Result<AqManagementPage<AqQrGenerationHistoryItem>>> ReadProgramQrHistoryAsync(
        Guid eventId, string? cursor, int pageSize, CancellationToken token)
    {
        var scope = await RequireEventAsync(eventId, Manage, token);
        return scope.IsSuccess
            ? await ReadQrHistoryAsync(scope.Value!, nameof(ActivityEvent), eventId, cursor, pageSize, token)
            : Failure<AqManagementPage<AqQrGenerationHistoryItem>>(scope.ErrorDetail!);
    }

    public async Task<Result<AqManagementPage<AqQrGenerationHistoryItem>>> ReadSurveyQrHistoryAsync(
        Guid campaignId, Guid? targetId, string? cursor, int pageSize, CancellationToken token)
    {
        var scoped = await RequireCampaignAsync(campaignId, Manage, token);
        if (!scoped.IsSuccess)
            return Failure<AqManagementPage<AqQrGenerationHistoryItem>>(scoped.ErrorDetail!);

        var (scope, campaign) = scoped.Value;
        if (targetId is { } target && !await store.AnyAsync<SurveyTarget>(
            row => row.Id == target && row.CampaignId == campaign.Id && row.EventId == scope.Event.Id, token))
            return NotFound<AqManagementPage<AqQrGenerationHistoryItem>>();

        var entityType = targetId.HasValue ? nameof(SurveyTarget) : nameof(SurveyCampaign);
        return await ReadQrHistoryAsync(scope, entityType, targetId ?? campaign.Id, cursor, pageSize, token);
    }

    private Task<Result<AqManagementPage<AqQrGenerationHistoryItem>>> ReadQrHistoryAsync(EventScope scope,
        string entityType, Guid entityId, string? cursor, int pageSize, CancellationToken token) =>
        PageAsync<AuditLog, AqQrGenerationHistoryItem>(
            row => row.TenantId == scope.Project.TenantId && row.WorkspaceId == scope.Project.WorkspaceId &&
                row.ProjectId == scope.Project.Id && row.GroupId == scope.Project.GroupId &&
                row.Action == QrGenerationAction && row.EntityType == entityType && row.EntityId == entityId,
            entityId, cursor, pageSize, row => new(row.CreatedAt, ReadArtifactFormat(row.MetadataJson), "generated"), token);

    private static string? ReadArtifactFormat(string? metadata)
    {
        if (metadata is null)
            return null;

        try
        {
            using var parsed = JsonDocument.Parse(metadata);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object && parsed.RootElement.TryGetProperty("format", out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() is "preview" or "png" or "svg" or "pdf")
                return value.GetString();
        }
        catch (JsonException)
        {
            // A malformed historical entry can still report its generation time.
        }
        return null;
    }
}
