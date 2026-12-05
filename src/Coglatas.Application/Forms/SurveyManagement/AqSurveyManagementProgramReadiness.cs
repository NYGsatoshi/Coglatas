using Coglatas.Application.Common;
using Coglatas.Application.Forms.PublicSurveys;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed partial class AqSurveyManagementService
{
    public async Task<Result<AqProgramReadiness>> GetProgramReadinessAsync(Guid eventId, CancellationToken cancellationToken)
    {
        var scope = await RequireEventAsync(eventId, Manage, cancellationToken);
        if (!scope.IsSuccess)
            return Failure<AqProgramReadiness>(scope.ErrorDetail!);

        var settings = await store.FindAsync<EventFeedbackSettings>(x => x.EventId == eventId, cancellationToken);
        var entries = await ReadProgramEntriesAsync(eventId, cancellationToken);
        return Success(await InspectProgramReadinessAsync(scope.Value!, settings?.VersionNo ?? 1,
            settings?.StartsAtUtc, settings?.EndsAtUtc, settings?.TimeZoneId, settings?.ReceptionStopped ?? false,
            settings?.ProgramFields ?? SurveyProgramFields.None, entries, cancellationToken));
    }

    private async Task<AqProgramReadiness> InspectProgramReadinessAsync(EventScope scope, long version,
        DateTimeOffset? start, DateTimeOffset? end, string? zone, bool receptionStopped, SurveyProgramFields fields,
        IReadOnlyList<SurveyProgramEntry>? entries, CancellationToken token)
    {
        var issues = new List<AqProgramReadinessIssue>();
        if (start is null || end is null || string.IsNullOrWhiteSpace(zone))
            issues.Add(new("ReceptionConfigurationMissing", true));
        else if (start >= end || !TimeZoneInfo.TryFindSystemTimeZoneById(zone, out _))
            issues.Add(new("ReceptionConfigurationInvalid", true));
        else if (receptionStopped || end <= clock.UtcNow)
            issues.Add(new("ReceptionUnavailable", false));
        if (fields.HasFlag(SurveyProgramFields.PresenterNames))
            issues.Add(new("PresenterNamesApprovalRequired", true));
        if (entries is null)
            issues.Add(new("ProgramLimitExceeded", true));
        else if (entries.Count == 0)
            issues.Add(new("ProgramTargetSelectionMissing", true));
        else
            await InspectProgramEntriesAsync(scope, start, end, entries, issues, token);

        return new AqProgramReadiness(version, issues.All(issue => !issue.Blocking), issues);
    }

    private async Task InspectProgramEntriesAsync(EventScope scope, DateTimeOffset? start, DateTimeOffset? end,
        IReadOnlyList<SurveyProgramEntry> entries, List<AqProgramReadinessIssue> issues, CancellationToken token)
    {
        var eventId = scope.Event.Id;
        var presentationIds = entries.Select(entry => entry.PresentationId).Distinct().ToArray();
        var targetIds = entries.Select(entry => entry.SurveyTargetId).Distinct().ToArray();
        var presentations = await store.PageAsync<Presentation>(row => presentationIds.Contains(row.Id)
            && row.EventId == eventId && row.ProjectId == scope.Project.Id, null, presentationIds.Length, token);
        var targets = await store.PageAsync<SurveyTarget>(row => targetIds.Contains(row.Id) && row.EventId == eventId,
            null, targetIds.Length, token);
        var campaignIds = targets.Select(target => target.CampaignId).Distinct().ToArray();
        var campaigns = await store.PageAsync<SurveyCampaign>(row => campaignIds.Contains(row.Id) && row.EventId == eventId,
            null, campaignIds.Length, token);
        var definitionIds = targets.Select(target => target.FormDefinitionId).Distinct().ToArray();
        var definitions = await store.PageAsync<FormDefinition>(row => definitionIds.Contains(row.Id)
            && row.DeletedAt == null && row.Purpose == FormPurpose.Survey, null, definitionIds.Length, token);
        var schemaIds = targets.Select(target => target.PublishedSchemaId).OfType<Guid>().Distinct().ToArray();
        var schemas = await store.PageAsync<PublishedSurveySchema>(row => schemaIds.Contains(row.Id), null, schemaIds.Length, token);
        var withQuestions = await store.ReadSchemasWithQuestionsAsync(schemaIds, token);
        var publicCodes = await store.PageAsync<SurveyPublicCode>(row => row.SurveyTargetId.HasValue
            && targetIds.Contains(row.SurveyTargetId.Value) && row.EventId == null && row.RevokedAtUtc == null,
            null, targetIds.Length, token);
        var assignments = await store.PageAsync<PresentationParticipant>(row => presentationIds.Contains(row.PresentationId),
            null, presentationIds.Length * AssignmentLimit, token);

        var presentationsById = presentations.ToDictionary(row => row.Id);
        var targetsById = targets.ToDictionary(row => row.Id);
        var campaignsById = campaigns.ToDictionary(row => row.Id);
        var schemaByTarget = schemas.ToLookup(row => row.SurveyTargetId);
        var publicCodesByTarget = publicCodes.ToLookup(row => row.SurveyTargetId);
        var validDefinitions = definitions.Select(row => row.Id).ToHashSet();
        var assignmentsByPresentation = assignments.ToLookup(row => row.PresentationId);

        foreach (var entry in entries)
        {
            var id = entry.PresentationId;
            var presentation = presentationsById.GetValueOrDefault(id);
            if (presentation is null || !targetsById.TryGetValue(entry.SurveyTargetId, out var target) || target.PresentationId != id)
            {
                issues.Add(new("ProgramTargetUnavailable", true, presentation?.Id, presentation?.Title));
                continue;
            }

            var title = presentation.Title;
            var campaign = campaignsById.GetValueOrDefault(target.CampaignId);
            if (campaign is not { IsPublished: true }
                || campaign.FormDefinitionId != target.FormDefinitionId || !validDefinitions.Contains(target.FormDefinitionId))
                issues.Add(new("ProgramCampaignUnpublished", true, id, title));
            var schema = schemaByTarget[target.Id].SingleOrDefault(row => row.Id == target.PublishedSchemaId
                && row.FormDefinitionId == target.FormDefinitionId);
            if (schema is null || !withQuestions.Contains(schema.Id))
                issues.Add(new("ProgramQuestionsUnpublished", true, id, title));
            if (!publicCodesByTarget[target.Id].Any(IsReadableProgramTargetCode))
                issues.Add(new("ProgramTargetLinkMissing", true, id, title));
            if (start is { } eventStart && end is { } eventEnd &&
                !HasProgramReceptionWindow(target, eventStart, eventEnd))
                issues.Add(new("ProgramTargetWindowInvalid", true, id, title));
            AddProgramTargetAdvisories(presentation, target, campaign, assignmentsByPresentation[id], issues);
        }
    }

    private static void AddProgramTargetAdvisories(Presentation presentation, SurveyTarget target, SurveyCampaign? campaign,
        IEnumerable<PresentationParticipant> participants, List<AqProgramReadinessIssue> issues)
    {
        if (campaign is { IsEnabled: false } || !target.IsEnabled || target.ReceptionStopped)
            issues.Add(new("ProgramTargetReceptionDisabled", false, presentation.Id, presentation.Title));
        var hasPresenter = false;
        var hasReviewer = false;
        foreach (var participant in participants)
        {
            if (!participant.UserId.HasValue)
                continue;

            hasPresenter |= participant.Role == PresentationParticipantRole.Presenter;
            hasReviewer |= participant.Role == PresentationParticipantRole.Reviewer;
            if (hasPresenter && hasReviewer)
                break;
        }

        if (!hasPresenter)
            issues.Add(new("ProgramPresenterAssignmentMissing", false, presentation.Id, presentation.Title));
        if (!hasReviewer)
            issues.Add(new("ProgramReviewerAssignmentMissing", false, presentation.Id, presentation.Title));
    }

    private bool IsReadableProgramTargetCode(SurveyPublicCode code) =>
        code.ProtectedReprintValue is { } protectedValue && codec.UnprotectEntry(protectedValue) is { } value
        && string.Equals(AqPublicSurveyService.Hash(value), code.CodeDigest, StringComparison.Ordinal);

    private static bool HasProgramReceptionWindow(SurveyTarget target, DateTimeOffset start, DateTimeOffset end)
    {
        try
        {
            _ = SurveyReceptionWindow.Intersect(start, end, target.StartsAtUtc, target.EndsAtUtc);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
