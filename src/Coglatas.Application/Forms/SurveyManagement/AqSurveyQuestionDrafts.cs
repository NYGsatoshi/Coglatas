using Coglatas.Application.Common;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed record AqDraftQuestion(AqFormField Field, long VersionNo);
public sealed record AqQuestionDraft(long Revision, IReadOnlyList<AqDraftQuestion> Questions, bool ArchiveEnabled);
public sealed record AqDraftArchivalPolicy(bool Enabled);
public sealed record AqReplaceQuestionDraftRequest(
    long? ExpectedVersionNo, IReadOnlyList<AqFormField>? Fields, Guid? RestoreFromVersionId = null, bool Archive = false);
public sealed record AqUpdateDraftQuestionRequest(long? ExpectedVersionNo, AqFormField? Field);

public sealed partial class AqSurveyManagementService
{
    public async Task<Result<AqQuestionDraft>> GetQuestionDraftAsync(
        Guid ownerId, bool forTarget, CancellationToken cancellationToken)
    {
        var owner = await RequireDraftOwnerAsync(ownerId, forTarget, cancellationToken);
        if (!owner.IsSuccess)
            return Failure<AqQuestionDraft>(owner.ErrorDetail!);
        return Success(ToDraft(await FindDraftAsync(ownerId, forTarget, cancellationToken)));
    }

    public Task<Result<AqQuestionDraft>> ReplaceQuestionDraftAsync(
        Guid ownerId, bool forTarget, AqReplaceQuestionDraftRequest request, CancellationToken cancellationToken)
    {
        if (request.Archive)
            return ArchiveQuestionDraftAsync(ownerId, forTarget, request, cancellationToken);
        if (request.RestoreFromVersionId is { } versionId)
            return RestoreQuestionDraftAsync(ownerId, forTarget, versionId, request, cancellationToken);

        return SaveQuestionDraftAsync(ownerId, forTarget, request, cancellationToken);
    }

    private Task<Result<AqQuestionDraft>> SaveQuestionDraftAsync(
        Guid ownerId, bool forTarget, AqReplaceQuestionDraftRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var owner = await RequireDraftOwnerAsync(ownerId, forTarget, token);
            if (!owner.IsSuccess)
                return Failure<AqQuestionDraft>(owner.ErrorDetail!);
            if (request.ExpectedVersionNo is not >= 0 || request.Fields is not { } inputs)
                return Invalid<AqQuestionDraft>("Supply the expected draft revision and the ordered questions.");

            var fields = new List<SurveyField>(inputs.Count);
            foreach (var input in inputs)
            {
                if (!TryDraftField(input, out var field))
                    return Invalid<AqQuestionDraft>("Each draft question needs a supported type.");
                fields.Add(field);
            }

            var existing = await FindDraftAsync(ownerId, forTarget, token);
            if ((existing?.Revision ?? 0) != request.ExpectedVersionNo)
                return DraftConflict();

            var draft = existing ?? owner.Value!;
            var previousRevision = draft.Revision;
            draft.ReplaceQuestions(fields);
            if (existing is null)
                await AddNewQuestionDraftAsync(ownerId, forTarget, draft, token);
            if (draft.Revision != previousRevision)
                await AuditDraftRevisionAsync(ownerId, forTarget, draft.Revision, token);

            return Success(ToDraft(draft));
        }, cancellationToken);

    private Task<Result<AqQuestionDraft>> RestoreQuestionDraftAsync(
        Guid ownerId, bool forTarget, Guid versionId, AqReplaceQuestionDraftRequest request,
        CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            if (request.ExpectedVersionNo is not >= 0 || request.Fields is not null || versionId == Guid.Empty)
                return Invalid<AqQuestionDraft>("Supply a publication and the expected draft revision without editable fields.");

            SurveyQuestionDraft draft;
            if (forTarget)
            {
                var owner = await RequireTargetAsync(ownerId, EditQuestions, token);
                if (!owner.IsSuccess)
                    return Failure<AqQuestionDraft>(owner.ErrorDetail!);
                var publication = await store.FindPublishedAdditionalVersionAsync(ownerId, versionId, token);
                if (publication is null)
                    return NotFound<AqQuestionDraft>();
                if (request.ExpectedVersionNo != 0 || await FindDraftAsync(ownerId, true, token) is not null)
                    return DraftConflict();

                draft = SurveyQuestionDraft.CreateFromPublication(owner.Value.Target, publication);
            }
            else
            {
                var owner = await RequireFormAsync(ownerId, token);
                if (!owner.IsSuccess)
                    return Failure<AqQuestionDraft>(owner.ErrorDetail!);
                var publication = await store.FindCommonVersionAsync(ownerId, versionId, token);
                if (publication is null)
                    return NotFound<AqQuestionDraft>();
                if (request.ExpectedVersionNo != 0 || await FindDraftAsync(ownerId, false, token) is not null)
                    return DraftConflict();

                draft = SurveyQuestionDraft.CreateFromPublication(owner.Value!, publication);
            }

            await AddNewQuestionDraftAsync(ownerId, forTarget, draft, token);
            await AuditAsync(currentUser.UserId!.Value, forTarget ? "aq.target.draft.restore" : "aq.form.draft.restore",
                ownerId, token, new Dictionary<string, object?>
                {
                    ["sourceVersionId"] = versionId,
                    ["draftId"] = draft.Id,
                    ["draftRevision"] = draft.Revision
                });
            return Success(ToDraft(draft));
        }, cancellationToken);

    private Task<Result<AqQuestionDraft>> ArchiveQuestionDraftAsync(
        Guid ownerId, bool forTarget, AqReplaceQuestionDraftRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var owner = await RequireDraftOwnerAsync(ownerId, forTarget, token);
            if (!owner.IsSuccess)
                return Failure<AqQuestionDraft>(owner.ErrorDetail!);
            if (!archivalPolicy.Enabled)
                return Conflict<AqQuestionDraft>("Draft archival is disabled.");
            if (request.ExpectedVersionNo is not > 0 || request.Fields is not null || request.RestoreFromVersionId is not null)
                return Invalid<AqQuestionDraft>("Supply the expected revision of the draft to archive.");

            var draft = await FindDraftAsync(ownerId, forTarget, token);
            if (draft is null || draft.Revision != request.ExpectedVersionNo)
                return DraftConflict();

            draft.Archive(clock.UtcNow);
            await AuditAsync(currentUser.UserId!.Value, forTarget ? "aq.target.draft.archive" : "aq.form.draft.archive",
                ownerId, token, new Dictionary<string, object?>
                {
                    ["draftId"] = draft.Id,
                    ["draftRevision"] = draft.Revision
                });
            return Success(ToDraft(null));
        }, cancellationToken);

    private async Task AddNewQuestionDraftAsync(Guid ownerId, bool forTarget, SurveyQuestionDraft draft, CancellationToken token)
    {
        // A new draft gets fresh draft and question revisions so an old editor
        // cannot accidentally update it using a revision from an archived draft.
        draft.AdvanceInitialRevisionPast(await store.LatestArchivedDraftRevisionAsync(ownerId, forTarget, token));
        store.Add(draft);
    }

    public async Task<Result<AqQuestionDraft>> UpdateDraftQuestionAsync(
        Guid ownerId, bool forTarget, AqUpdateDraftQuestionRequest request, CancellationToken cancellationToken)
    {
        // PostgreSQL can reject concurrent writes to the same draft row. A fresh
        // transaction still compares the question's expected version after retry.
        const int maxAttempts = 3;
        for (var attempt = 1; ; attempt++)
        {
            var result = await store.WriteAsync(async token =>
            {
                var owner = await RequireDraftOwnerAsync(ownerId, forTarget, token);
                if (!owner.IsSuccess)
                    return Failure<AqQuestionDraft>(owner.ErrorDetail!);
                if (request.ExpectedVersionNo is not > 0 || !TryDraftField(request.Field, out var field))
                {
                    return Invalid<AqQuestionDraft>("Supply the question key and its positive expected version.");
                }

                var draft = await FindDraftAsync(ownerId, forTarget, token);
                if (draft is null)
                    return DraftConflict();

                var previousRevision = draft.Revision;
                if (!draft.TryUpdateQuestion(field, request.ExpectedVersionNo.Value))
                    return DraftConflict();
                if (draft.Revision != previousRevision)
                    await AuditDraftRevisionAsync(ownerId, forTarget, draft.Revision, token);

                return Success(ToDraft(draft));
            }, cancellationToken);

            if (result.ErrorDetail?.Code != "ConcurrentModification" || attempt == maxAttempts)
                return result;
        }
    }

    private async Task<Result<SurveyQuestionDraft>> RequireDraftOwnerAsync(
        Guid ownerId, bool forTarget, CancellationToken cancellationToken)
    {
        if (forTarget)
        {
            var target = await RequireTargetAsync(ownerId, EditQuestions, cancellationToken);
            return target.IsSuccess
                ? Success(SurveyQuestionDraft.Create(target.Value.Target))
                : Failure<SurveyQuestionDraft>(target.ErrorDetail!);
        }

        var form = await RequireFormAsync(ownerId, cancellationToken);
        return form.IsSuccess
            ? Success(SurveyQuestionDraft.Create(form.Value!))
            : Failure<SurveyQuestionDraft>(form.ErrorDetail!);
    }

    private Task<SurveyQuestionDraft?> FindDraftAsync(Guid ownerId, bool forTarget, CancellationToken cancellationToken) =>
        store.FindAsync<SurveyQuestionDraft>(
            draft => draft.ArchivedAtUtc == null &&
                (forTarget ? draft.SurveyTargetId == ownerId : draft.FormDefinitionId == ownerId), cancellationToken);

    private static bool TryDraftField(
        AqFormField? input, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out SurveyField? field)
    {
        field = null;
        if (input is null || !TryWireEnum(input.Type, out SurveyFieldType type) ||
            input.Constraints?.SupportsChoiceOrder(type) == false)
            return false;

        var proposed = new SurveyField(input.FieldKey, input.Label, type, input.Required, input.Options ?? [], input.Constraints);
        if (!proposed.HasValidLabelTranslations())
            return false;
        field = proposed;
        return true;
    }

    private AqQuestionDraft ToDraft(SurveyQuestionDraft? draft) =>
        draft is null
            ? new AqQuestionDraft(0, [], archivalPolicy.Enabled)
            : new AqQuestionDraft(draft.Revision, draft.ReadQuestions().Select(question =>
            {
                var field = question.Field;
                return new AqDraftQuestion(
                    new AqFormField(field.FieldKey, field.Label, Wire(field.Type), field.Required, field.Options, field.Constraints),
                    question.VersionNo);
            }).ToArray(), archivalPolicy.Enabled);

    private async Task<Result<(IReadOnlyList<SurveyField> Fields, SurveyQuestionDraft? Draft)>> ResolvePublicationFieldsAsync(
        Guid ownerId, bool forTarget, AqPublishQuestionVersionRequest request, CancellationToken cancellationToken)
    {
        var draft = await FindDraftAsync(ownerId, forTarget, cancellationToken);
        if (request.ExpectedDraftRevision is null && draft is null)
        {
            return TryFields(request, out var fields)
                ? Success((fields, (SurveyQuestionDraft?)null))
                : Invalid<(IReadOnlyList<SurveyField>, SurveyQuestionDraft?)>("Supply fields and a publish action.");
        }

        if (request.Action != "publish" || request.ExpectedDraftRevision is <= 0)
            return Invalid<(IReadOnlyList<SurveyField>, SurveyQuestionDraft?)>("Supply a positive draft revision and a publish action.");

        if (draft is null || draft.Revision != request.ExpectedDraftRevision)
        {
            return Failure<(IReadOnlyList<SurveyField>, SurveyQuestionDraft?)>(
                new("RowVersionConflict", "Reload and review the current draft before publication."));
        }

        IReadOnlyList<SurveyField> reviewed = draft.ReadQuestions().Select(question => question.Field).ToArray();
        return Success((reviewed, (SurveyQuestionDraft?)draft));
    }

    private static Result<AqQuestionDraft> DraftConflict() =>
        Failure<AqQuestionDraft>(new("RowVersionConflict", "Reload the current draft before updating it."));

    private Task AuditDraftRevisionAsync(Guid ownerId, bool forTarget, long revision, CancellationToken token) =>
        AuditAsync(currentUser.UserId!.Value, forTarget ? "aq.target.draft.save" : "aq.form.draft.save", ownerId, token,
            new Dictionary<string, object?> { ["draftRevision"] = revision });

    private Task AuditQuestionVersionAsync(Guid actor, string action, Guid versionId, Guid ownerId, int versionNumber,
        long? reviewedDraftRevision, CancellationToken token) =>
        AuditAsync(actor, action, versionId, token, reviewedDraftRevision is { } revision
            ? new Dictionary<string, object?>
            {
                ["ownerId"] = ownerId,
                ["publishedVersion"] = versionNumber,
                ["reviewedDraftRevision"] = revision
            }
            : null);
}
