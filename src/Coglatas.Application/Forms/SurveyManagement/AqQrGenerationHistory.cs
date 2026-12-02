using System.Text.Json;
using System.Text.Json.Serialization;
using Coglatas.Application.Common;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed record AqQrGenerationHistoryItem(DateTimeOffset GeneratedAtUtc,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] string? Format, string Outcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] Guid? ActorRef,
    IReadOnlyList<Guid> CodeGenerationRefs);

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
                (row.Action == QrGenerationAction || row.Action == TargetLinkCopyAction) &&
                row.EntityType == entityType && row.EntityId == entityId,
            entityId, cursor, pageSize, ReadQrGeneration, token);

    private static AqQrGenerationHistoryItem ReadQrGeneration(AuditLog row)
    {
        var (format, references) = ReadQrGenerationMetadata(row.MetadataJson);
        return row.Action == TargetLinkCopyAction
            ? new(row.CreatedAt, "url", "browser-reported-copy", row.ActorUserId, references)
            : new(row.CreatedAt, format, "generated", row.ActorUserId, references);
    }

    private static (string? Format, IReadOnlyList<Guid> References) ReadQrGenerationMetadata(string? metadata)
    {
        if (metadata is null)
            return (null, []);

        try
        {
            using var parsed = JsonDocument.Parse(metadata);
            var root = parsed.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                var format = root.TryGetProperty("format", out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is "preview" or "png" or "svg" or "pdf" ? value.GetString() : null;
                var references = new List<Guid>();
                if (root.TryGetProperty("codeGenerationRefs", out var values) && values.ValueKind == JsonValueKind.Array
                    && values.GetArrayLength() <= AssignmentLimit)
                {
                    foreach (var reference in values.EnumerateArray())
                        if (reference.ValueKind == JsonValueKind.String && reference.TryGetGuid(out var id) && id != Guid.Empty)
                            references.Add(id);
                }
                return (format, references);
            }
        }
        catch (JsonException)
        {
            // A malformed historical entry can still report its generation time.
        }
        return (null, []);
    }
}
