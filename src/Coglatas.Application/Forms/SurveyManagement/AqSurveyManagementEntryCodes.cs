using System.Text.Json.Serialization;
using Coglatas.Application.Common;
using Coglatas.Application.Common.Interfaces;
using Coglatas.Application.Forms.PublicSurveys;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed record AqChangeCodeRequest(long ExpectedVersionNo, string? Reason);
public sealed record AqChangedCode(long VersionNo, string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EntryRef);
public sealed record AqProgramQrEntry(string EntryRef, string? Title, Guid CodeGenerationRef);

public sealed record AqPresentationQrEntry(string Title, string EntryRef, Guid CodeGenerationRef);
public enum AqQrArtifactFormat { Preview, Png, Svg, Pdf }
public sealed record AqQrArtifact<T>(T Value, AqQrArtifactFormat Format);

public sealed partial class AqSurveyManagementService
{
    private const string QrGenerationAction = "aq.distribution.qr.generate";
    private const string TargetLinkCopyAction = "aq.distribution.link.copy";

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

    public Task<Result<T>> GenerateProgramQrArtifactAsync<T>(Guid eventId,
        Func<AqProgramQrEntry, Result<AqQrArtifact<T>>> generate, CancellationToken cancellationToken) =>
        WriteEventAsync(eventId, Manage, async (scope, token) =>
        {
            var entry = await ReadProgramQrEntryAsync(eventId, token);
            if (!entry.IsSuccess)
                return Failure<T>(entry.ErrorDetail!);

            var program = entry.Value!;
            return await CompleteQrGenerationAsync(scope, nameof(ActivityEvent), eventId, [program.CodeGenerationRef],
                generate(program), token);
        }, cancellationToken);

    public Task<Result<T>> GenerateSurveyQrArtifactAsync<T>(Guid campaignId, Guid? targetId,
        Func<IReadOnlyList<AqPresentationQrEntry>, Result<AqQrArtifact<T>>> generate, CancellationToken cancellationToken) =>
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
            var items = entries.Value!;
            return await CompleteQrGenerationAsync(scope, entityType, targetId ?? campaign.Id,
                items.Select(entry => entry.CodeGenerationRef).ToArray(), generate(items), token);
        }, cancellationToken);

    public Task<Result<bool>> RecordTargetLinkCopyAsync(Guid campaignId, Guid targetId, Guid codeGenerationRef,
        CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var scoped = await RequireCampaignAsync(campaignId, Manage, token);
            if (!scoped.IsSuccess)
                return Failure<bool>(scoped.ErrorDetail!);

            var (scope, campaign) = scoped.Value;
            var entries = await ListQrEntriesAsync(campaign, targetId, token);
            if (!entries.IsSuccess || entries.Value!.Single().CodeGenerationRef != codeGenerationRef)
                return NotFound<bool>();

            await audit.LogAsync(new AuditLogEntry(scope.Actor, TargetLinkCopyAction, nameof(SurveyTarget), targetId,
                WorkspaceId: scope.Project.WorkspaceId, GroupId: scope.Project.GroupId, ProjectId: scope.Project.Id,
                Metadata: new Dictionary<string, object?>
                {
                    ["format"] = "url",
                    ["outcome"] = "browser-reported-copy",
                    ["codeGenerationRefs"] = new[] { codeGenerationRef }
                },
                TenantId: scope.Project.TenantId), token);
            return Success(true);
        }, cancellationToken);

    private async Task<Result<T>> CompleteQrGenerationAsync<T>(EventScope scope, string entityType, Guid entityId,
        IReadOnlyList<Guid> codeGenerationRefs, Result<AqQrArtifact<T>> result, CancellationToken token)
    {
        if (!result.IsSuccess)
            return Failure<T>(result.ErrorDetail!);

        var artifact = result.Value!;
        await audit.LogAsync(new AuditLogEntry(scope.Actor, QrGenerationAction, entityType, entityId,
            WorkspaceId: scope.Project.WorkspaceId, GroupId: scope.Project.GroupId, ProjectId: scope.Project.Id,
            Metadata: new Dictionary<string, object?>
            {
                ["format"] = artifact.Format.ToString().ToLowerInvariant(),
                ["outcome"] = "generated",
                ["codeGenerationRefs"] = codeGenerationRefs
            },
            TenantId: scope.Project.TenantId), token);
        return Success(artifact.Value);
    }

    private async Task<Result<AqProgramQrEntry>> ReadProgramQrEntryAsync(Guid eventId, CancellationToken cancellationToken)
    {
        var binding = await store.FindAsync<SurveyPublicCode>(
            row => row.EventId == eventId && row.RevokedAtUtc == null, cancellationToken);
        if (binding?.ProtectedReprintValue is not { } protectedCode ||
            codec.UnprotectEntry(protectedCode) is not { Length: 64 } code ||
            code.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            !string.Equals(AqPublicSurveyService.Hash(code), binding.CodeDigest, StringComparison.Ordinal))
        {
            return NotFound<AqProgramQrEntry>();
        }

        // Use the public program's current eligibility, including publication and revocation.
        var program = await publicSurveys.ReadProgramAsync(code, cursor: null, pageSize: 1, cancellationToken);
        return program is null
            ? NotFound<AqProgramQrEntry>()
            : Success(new AqProgramQrEntry(code, program.Title, binding.Id));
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
            var binding = codesByTarget.GetValueOrDefault(target.Id);
            if (binding?.ProtectedReprintValue is not { } protectedCode
                || presentationsById.GetValueOrDefault(target.PresentationId) is not { } presentation)
                continue;
            var code = codec.UnprotectEntry(protectedCode);
            if (code is not { Length: 64 } || code.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
                || !string.Equals(
                    AqPublicSurveyService.Hash(code), binding.CodeDigest, StringComparison.Ordinal))
                continue;
            entries.Add(new AqPresentationQrEntry(presentation.Title, code, binding.Id));
        }
        return entries.Count == 0
            ? NotFound<IReadOnlyList<AqPresentationQrEntry>>()
            : Success<IReadOnlyList<AqPresentationQrEntry>>(entries.OrderBy(x => x.Title, StringComparer.Ordinal).ToArray());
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
