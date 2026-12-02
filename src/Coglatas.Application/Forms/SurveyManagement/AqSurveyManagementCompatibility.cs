using System.Text.Json;
using Coglatas.Application.Common;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed partial class AqSurveyManagementService
{
    private async Task<Result<AqTargetSummary>> RepinCommonVersionAsync(
        EventScope scope, SurveyTarget target, EventFeedbackSettings settings, Guid versionId,
        AqUpdateTargetRequest request, CancellationToken token)
    {
        if (versionId == Guid.Empty || request.Enabled is not null || request.ResultsStopped is not null || request.ResponseCapacity is not null ||
            request.ReceptionStopped is not null || request.RequiresConfirmation is not null ||
            request.StartAt.ValueKind != JsonValueKind.Undefined || request.EndAt.ValueKind != JsonValueKind.Undefined)
        {
            return Invalid<AqTargetSummary>("Select the common version separately from target reception and result settings.");
        }

        var current = await CurrentPublicationAsync(target, token);
        if (current is null)
            return Conflict<AqTargetSummary>("The target has no current published common version.");
        if (current.FormVersionId == versionId)
            return Success(ToTarget(target, current, settings));

        var next = await store.FindCommonVersionAsync(target.FormDefinitionId, versionId, token);
        if (next is null)
            return NotFound<AqTargetSummary>();
        var previous = await store.FindCommonVersionAsync(target.FormDefinitionId, current.FormVersionId, token);
        var additional = await store.FindPublishedAdditionalVersionAsync(target.Id, current.TargetQuestionSetVersionId, token);
        if (previous is null || additional is null || next.Number <= previous.Number)
            return Conflict<AqTargetSummary>("The replacement must be a later publication of the same common form.");

        var compatible = IsForwardCompatible(previous, next);
        if (!compatible)
        {
            if (!request.AcceptIncompatiblePublication || next.CompatibilityChangeReason is null ||
                next.Fields.Any(field => field.CompatiblePreviousFieldId is not null || field.CompatibilityRootFieldId is not null))
            {
                return Conflict<AqTargetSummary>("Confirm the reviewed replacement publication without analytical compatibility.");
            }
        }

        var composition = PublishedSurveySchema.Compose(target, next, additional, NewOpaqueToken(), clock.UtcNow);
        if (!TryCarryPublishedDesign(target, current, composition))
            return Conflict<AqTargetSummary>("The current published design could not be preserved.");
        store.Add(composition);
        await store.FlushAsync(token);
        target.Publish(request.ExpectedVersionNo, composition);
        var action = compatible ? "aq.target.common-version.publish" : "aq.target.common-version.publish-unlinked";
        await AuditAsync(scope.Actor, action, target.Id, token, compatible ? null :
            new Dictionary<string, object?> { ["previousCommonVersionId"] = previous.Id, ["commonVersionId"] = next.Id });
        return Success(ToTarget(target, composition, settings));
    }

    private static bool TryCarryPublishedDesign(SurveyTarget target, PublishedSurveySchema previous, PublishedSurveySchema next)
    {
        if (previous.BranchSnapshotJson is not null)
            return false;

        try
        {
            PublishedSurveyAppearance.CarryForward(target, previous, next);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool IsForwardCompatible(FormVersion prior, FormVersion next)
    {
        if (next.Number <= prior.Number || next.Fields.Count != prior.Fields.Count)
            return false;

        var previous = prior.Fields.ToDictionary(field => field.FieldKey, StringComparer.Ordinal);
        return next.Fields.All(field => previous.TryGetValue(field.FieldKey, out var preceding) &&
            field.CompatiblePreviousFieldId is not null &&
            field.CompatibilityRootFieldId == (preceding.CompatibilityRootFieldId ?? preceding.Id) &&
            preceding.IsCompatibleCorrectionOf(field.ToSurveyField()));
    }
}
