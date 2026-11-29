using System.Text.Json.Serialization;
using Coglatas.Application.Common;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Forms.PublicSurveys;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed record AqChangeCodeRequest(long ExpectedVersionNo, string? Reason);
public sealed record AqChangedCode(long VersionNo, string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntryRef);
public sealed record AqPresentationQrEntry(string Title, string EntryRef);
public sealed record AqProgramQrEntry(string Title, string EntryRef);
public enum AqQrArtifactFormat { Preview, Png, Svg, Pdf }

public sealed partial class AqSurveyManagementService
{
    private const string QrGenerationAction = "aq.distribution.qr.generate";

    public Task<Result<AqChangedCode>> ChangeProgramCodeAsync(
        Guid eventId, AqChangeCodeRequest request, bool rotate, CancellationToken cancellationToken) =>
        WriteEventAsync(eventId, Manage, async (scope, token) =>
        {
            var settings = await store.FindAsync<EventFeedbackSettings>(x => x.EventId == eventId, token);
            if (settings is null)
                return NotFound<AqChangedCode>();
            var versionError = CheckVersion<AqChangedCode>(settings.VersionNo, request.ExpectedVersionNo);
            if (versionError is not null)
                return versionError;

            var current = await store.FindAsync<SurveyPublicCode>(x => x.EventId == eventId && x.RevokedAtUtc == null, token);
            if (current is null && !rotate)
                return Conflict<AqChangedCode>("There is no active program entry code.");
            settings.AdvancePublicEntryVersion(request.ExpectedVersionNo);
            await RevokeBeforeReplacementAsync(current, token);
            var replacement = rotate ? NewOpaqueToken() : null;
            if (replacement is not null)
                store.Add(SurveyPublicCode.ForProgram(settings, AqPublicSurveyService.Hash(replacement), codec.ProtectEntry(replacement)));

            await AuditAsync(scope.Actor, rotate ? "aq.program.code.rotate" : "aq.program.code.revoke", eventId, token);
            return Success(new AqChangedCode(settings.VersionNo, rotate ? "active" : "revoked", replacement));
        }, cancellationToken);

    public Task<Result<AqChangedCode>> ChangeTargetCodeAsync(
        Guid targetId, AqChangeCodeRequest request, bool rotate, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var scoped = await RequireTargetAsync(targetId, Manage, token);
            if (!scoped.IsSuccess)
                return Failure<AqChangedCode>(scoped.ErrorDetail!);
            var (scope, target) = scoped.Value;
            var versionError = CheckVersion<AqChangedCode>(target.VersionNo, request.ExpectedVersionNo);
            if (versionError is not null)
                return versionError;
            if (target.PublishedSchemaId is null)
                return Conflict<AqChangedCode>("Publish the survey target before issuing a code.");

            var current = await store.FindAsync<SurveyPublicCode>(x => x.SurveyTargetId == targetId && x.RevokedAtUtc == null, token);
            if (current is null && !rotate)
                return Conflict<AqChangedCode>("There is no active target entry code.");
            target.AdvancePublicEntryVersion(request.ExpectedVersionNo);
            await RevokeBeforeReplacementAsync(current, token);
            var replacement = rotate ? IssueTargetCode(target) : null;
            await AuditAsync(scope.Actor, rotate ? "aq.target.code.rotate" : "aq.target.code.revoke", targetId, token);
            return Success(new AqChangedCode(target.VersionNo, rotate ? "active" : "revoked", replacement));
        }, cancellationToken);

    public Task<Result<T>> GenerateProgramQrArtifactAsync<T>(Guid eventId, AqQrArtifactFormat format,
        Func<AqProgramQrEntry, Result<T>> generate, CancellationToken cancellationToken) =>
        WriteEventAsync(eventId, Manage, async (scope, token) =>
        {
            var entry = await ReadProgramQrEntryAsync(eventId, token);
            if (!entry.IsSuccess)
                return Failure<T>(entry.ErrorDetail!);

            return await ObserveQrGenerationAsync(scope, nameof(ActivityEvent), eventId, format, generate(entry.Value!), token);
        }, cancellationToken);

    public Task<Result<T>> GenerateSurveyQrArtifactAsync<T>(Guid campaignId, Guid? targetId, AqQrArtifactFormat format,
        Func<IReadOnlyList<AqPresentationQrEntry>, Result<T>> generate, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var scoped = await RequireCampaignAsync(campaignId, Manage, token);
            if (!scoped.IsSuccess)
                return Failure<T>(scoped.ErrorDetail!);

            var (scope, campaign) = scoped.Value;
            var entries = await ListQrEntriesAsync(campaign, targetId, token);
            if (!entries.IsSuccess)
                return Failure<T>(entries.ErrorDetail!);

            var entityType = targetId.HasValue ? nameof(SurveyTarget) : nameof(SurveyCampaign);
            return await ObserveQrGenerationAsync(scope, entityType, targetId ?? campaign.Id, format, generate(entries.Value!), token);
        }, cancellationToken);

    private async Task<Result<T>> ObserveQrGenerationAsync<T>(EventScope scope, string entityType, Guid entityId,
        AqQrArtifactFormat format, Result<T> artifact, CancellationToken token)
    {
        if (artifact.IsSuccess)
        {
            await audit.LogAsync(new AuditLogEntry(scope.Actor, QrGenerationAction, entityType, entityId,
                WorkspaceId: scope.Project.WorkspaceId, GroupId: scope.Project.GroupId, ProjectId: scope.Project.Id,
                Metadata: new Dictionary<string, object?>
                {
                    ["format"] = format.ToString().ToLowerInvariant(),
                    ["outcome"] = "generated"
                }), token);
        }
        return artifact;
    }

    private async Task<Result<AqProgramQrEntry>> ReadProgramQrEntryAsync(Guid eventId, CancellationToken token)
    {
        var binding = await store.FindAsync<SurveyPublicCode>(
            code => code.EventId == eventId && code.RevokedAtUtc == null, token);
        var entryRef = ReadQrCode(binding);
        if (entryRef is null)
            return NotFound<AqProgramQrEntry>();

        var program = await publicSurveys.ReadProgramAsync(entryRef, cursor: null, pageSize: 1, token);
        return program is null
            ? NotFound<AqProgramQrEntry>()
            : Success(new AqProgramQrEntry(program.Title ?? string.Empty, entryRef));
    }

    private async Task<Result<IReadOnlyList<AqPresentationQrEntry>>> ListQrEntriesAsync(
        SurveyCampaign campaign, Guid? targetId, CancellationToken cancellationToken)
    {
        if (!campaign.IsPublished)
            return NotFound<IReadOnlyList<AqPresentationQrEntry>>();

        var items = await store.PageAsync<SurveyTarget>(x => x.CampaignId == campaign.Id && x.PublishedSchemaId != null
            && (!targetId.HasValue || x.Id == targetId), null, AssignmentLimit + 1, cancellationToken);
        if (items.Count > AssignmentLimit)
            return Failure<IReadOnlyList<AqPresentationQrEntry>>(new("ExportTooLarge", "The selected QR batch exceeds the supported size."));

        var targetIds = items.Select(x => x.Id).ToArray();
        var presentationIds = items.Select(x => x.PresentationId).ToArray();
        var codes = await store.PageAsync<SurveyPublicCode>(
            x => x.SurveyTargetId.HasValue && targetIds.Contains(x.SurveyTargetId.Value) && x.RevokedAtUtc == null,
            null, AssignmentLimit, cancellationToken);
        var presentations = await store.PageAsync<Presentation>(x => presentationIds.Contains(x.Id), null, AssignmentLimit, cancellationToken);
        var codesByTarget = codes.ToDictionary(x => x.SurveyTargetId!.Value);
        var presentationsById = presentations.ToDictionary(x => x.Id);
        var entries = new List<AqPresentationQrEntry>();
        foreach (var target in items)
        {
            var code = ReadQrCode(codesByTarget.GetValueOrDefault(target.Id));
            if (code is not null && presentationsById.GetValueOrDefault(target.PresentationId) is { } presentation)
                entries.Add(new AqPresentationQrEntry(presentation.Title, code));
        }
        return entries.Count == 0
            ? NotFound<IReadOnlyList<AqPresentationQrEntry>>()
            : Success<IReadOnlyList<AqPresentationQrEntry>>(entries.OrderBy(x => x.Title, StringComparer.Ordinal).ToArray());
    }

    private string? ReadQrCode(SurveyPublicCode? binding)
    {
        if (binding?.ProtectedReprintValue is not { } protectedCode)
            return null;

        var code = codec.UnprotectEntry(protectedCode);
        return code is { Length: 64 } && code.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f') &&
            string.Equals(AqPublicSurveyService.Hash(code), binding.CodeDigest, StringComparison.Ordinal) ? code : null;
    }

    private string IssueTargetCode(SurveyTarget target)
    {
        var code = NewOpaqueToken();
        store.Add(SurveyPublicCode.ForTarget(target, AqPublicSurveyService.Hash(code), codec.ProtectEntry(code)));
        return code;
    }

    private async Task RevokeBeforeReplacementAsync(SurveyPublicCode? current, CancellationToken token)
    {
        if (current is null)
            return;
        current.Revoke(clock.UtcNow);
        // Persist revocation first under the active-code unique index, inside the
        // same transaction as the replacement. Neither state leaks mid-rotation.
        await store.FlushAsync(token);
    }
}
