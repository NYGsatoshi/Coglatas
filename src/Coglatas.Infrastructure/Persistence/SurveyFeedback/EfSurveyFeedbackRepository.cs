using System.Data;
using Coglatas.Application.SurveyFeedback;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Coglatas.Infrastructure.Persistence.SurveyFeedback;

public sealed class EfSurveyFeedbackRepository(AppDbContext dbContext) : ISurveyFeedbackRepository
{
    public Task<PresentationFeedbackScope?> GetScopeAsync(Guid tenantId, Guid presentationId,
        CancellationToken cancellationToken) =>
        Scopes(tenantId, presentationId).SingleOrDefaultAsync(cancellationToken);

    public Task<bool> IsInvitationEnabledAsync(Guid tenantId, Guid eventId, CancellationToken cancellationToken) =>
        dbContext.Set<FeedbackInvitationPolicy>().AsNoTracking().AnyAsync(policy => policy.TenantId == tenantId &&
            policy.EventId == eventId && policy.Enabled, cancellationToken);

    public Task<FeedbackEventScope?> GetEventScopeAsync(Guid tenantId, Guid eventId,
        CancellationToken cancellationToken) =>
        (from activityEvent in dbContext.Set<ActivityEvent>().AsNoTracking()
         join project in dbContext.Set<Project>().AsNoTracking() on activityEvent.ProjectId equals project.Id
         where activityEvent.Id == eventId && activityEvent.TenantId == tenantId && project.TenantId == tenantId &&
             !activityEvent.DeletedAt.HasValue && !project.DeletedAt.HasValue
         select new FeedbackEventScope(activityEvent.Id, project.Id, project.WorkspaceId))
        .SingleOrDefaultAsync(cancellationToken);

    public async Task<IReadOnlyList<PresentationFeedbackScope>> GetCandidateScopesAsync(Guid tenantId,
        CancellationToken cancellationToken) =>
        await Scopes(tenantId).ToListAsync(cancellationToken);

    public async Task<(bool Presenter, bool Reviewer)> GetAssignmentsAsync(Guid tenantId, Guid presentationId,
        Guid userId, CancellationToken cancellationToken)
    {
        var roles = await dbContext.Set<PresentationParticipant>().AsNoTracking()
            .Where(participant => participant.TenantId == tenantId && participant.PresentationId == presentationId &&
                participant.UserId == userId)
            .Select(participant => participant.Role)
            .ToListAsync(cancellationToken);
        return (roles.Contains(PresentationParticipantRole.Presenter), roles.Contains(PresentationParticipantRole.Reviewer));
    }

    public async Task<IReadOnlyList<Guid>> GetActiveGrantIssuersAsync(Guid tenantId, Guid presentationId,
        Guid userId, DateTimeOffset now, CancellationToken cancellationToken) =>
        await (from grant in dbContext.Set<FeedbackViewerGrant>().AsNoTracking()
               join policy in dbContext.Set<FeedbackInvitationPolicy>().AsNoTracking()
                   on grant.InvitationPolicyId equals policy.Id
               where grant.TenantId == tenantId && grant.PresentationId == presentationId &&
                   grant.RecipientUserId == userId && grant.Status == FeedbackViewerGrantStatus.Active &&
                   grant.ExpiresAtUtc > now && policy.TenantId == tenantId && policy.Enabled &&
                   policy.VersionNo == grant.InvitationPolicyVersion
               select grant.InviterUserId).ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SurveyFeedbackSnapshot>> ReadAsync(Guid tenantId, Guid presentationId,
        string? fieldKey, string visibility, FeedbackPagePosition? after, int take, CancellationToken cancellationToken)
    {
        var questions = Values(tenantId, presentationId, fieldKey);
        var submissions = Submissions(tenantId, presentationId);
        if (visibility != "all")
        {
            questions = questions.Where(answer => answer.IsHidden == (visibility == "hidden"));
        }

        if (fieldKey is not null || visibility == "hidden")
        {
            submissions = submissions.Where(submission =>
                questions.Any(answer => answer.SubmissionId == submission.Id));
        }
        if (after is not null)
        {
            submissions = submissions.Where(submission => submission.SubmittedAtUtc < after.SubmittedAt ||
                submission.SubmittedAtUtc == after.SubmittedAt && submission.Id.CompareTo(after.Id) < 0);
        }

        var rows = await submissions
            .OrderByDescending(submission => submission.SubmittedAtUtc)
            .ThenByDescending(submission => submission.Id)
            .Take(take)
            .Select(submission => new { submission.Id, submission.SubmittedAtUtc })
            .ToArrayAsync(cancellationToken);
        var submissionIds = rows.Select(row => row.Id).ToArray();
        var values = await questions.Where(answer => submissionIds.Contains(answer.SubmissionId))
            .OrderBy(answer => answer.SortOrder)
            .ThenBy(answer => answer.FieldKey)
            .ToListAsync(cancellationToken);

        var bySubmission = values.ToLookup(answer => answer.SubmissionId);
        return rows.Select(row => new SurveyFeedbackSnapshot(row.Id, presentationId, row.SubmittedAtUtc,
            bySubmission[row.Id].Select(ToValue).ToArray())).ToArray();
    }

    public async Task<FeedbackSummaryInput> ReadSummaryAsync(Guid tenantId, Guid presentationId, string? fieldKey,
        CancellationToken cancellationToken)
    {
        // The count and question cells must describe the same admitted responses
        // even if a guest submit, void or visibility decision commits mid-read.
        await using var snapshot = dbContext.Database.IsNpgsql()
            ? await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken)
            : null;
        var total = await Submissions(tenantId, presentationId).LongCountAsync(cancellationToken);
        var query = Values(tenantId, presentationId, fieldKey);
        var values = snapshot is null
            ? (await query.ToListAsync(cancellationToken)).Select(ToValue).ToArray()
            : await ReadSummaryValuesAsync(query, cancellationToken);
        if (snapshot is not null)
            await snapshot.CommitAsync(cancellationToken);

        return new FeedbackSummaryInput(total, values);
    }

    private static async Task<FeedbackValueSnapshot[]> ReadSummaryValuesAsync(
        IQueryable<AnswerProjection> query, CancellationToken cancellationToken)
    {
        // The summary only needs presence for text, date and Boolean answers.
        var cells = await (from answer in query
            let presenceOnly = answer.FieldType == SurveyFieldType.Text || answer.FieldType == SurveyFieldType.Date
                || answer.FieldType == SurveyFieldType.Boolean
            select new
            {
                answer.Id, answer.FieldKey, answer.FieldType, answer.CompatibilityRootFieldId,
                answer.IsHidden, answer.VisibilityVersionNo, answer.Label, answer.OptionsJson,
                ValueJson = presenceOnly ? null : answer.ValueJson,
                Present = presenceOnly && (answer.IsHidden || EF.Functions.JsonTypeof(answer.ValueJson) != "null"),
            }).ToArrayAsync(cancellationToken);

        return cells.Select(answer => new FeedbackValueSnapshot(answer.Id, answer.FieldKey, answer.FieldType.ToString(),
            answer.CompatibilityRootFieldId.ToString("D"), answer.ValueJson ?? (answer.Present ? "true" : "null"),
            answer.IsHidden, answer.VisibilityVersionNo, answer.Label, answer.OptionsJson)).ToArray();
    }

    private IQueryable<PresentationFeedbackScope> Scopes(Guid tenantId, Guid? presentationId = null) =>
        from presentation in dbContext.Set<Presentation>().AsNoTracking()
        join activityEvent in dbContext.Set<ActivityEvent>().AsNoTracking() on presentation.EventId equals activityEvent.Id
        join project in dbContext.Set<Project>().AsNoTracking() on presentation.ProjectId equals project.Id
        where presentation.TenantId == tenantId && activityEvent.TenantId == tenantId && project.TenantId == tenantId &&
            (!presentationId.HasValue || presentation.Id == presentationId) && !activityEvent.DeletedAt.HasValue && !project.DeletedAt.HasValue && activityEvent.ProjectId == project.Id
        select new PresentationFeedbackScope(tenantId, presentation.Id, presentation.EventId, presentation.ProjectId,
            project.WorkspaceId, presentation.Title, presentation.StartsAtUtc, presentation.EndsAtUtc, presentation.Venue,
            dbContext.Set<EventFeedbackSettings>().Any(settings => settings.TenantId == tenantId &&
                settings.EventId == presentation.EventId && settings.ResultsStopped) ||
            dbContext.Set<PresentationFeedbackSettings>().Any(settings => settings.TenantId == tenantId &&
                settings.PresentationId == presentation.Id && settings.ResultsStopped));

    private IQueryable<FormSubmission> Submissions(Guid tenantId, Guid presentationId) =>
        from submission in dbContext.Set<FormSubmission>().AsNoTracking()
        join target in dbContext.Set<SurveyTarget>().AsNoTracking() on submission.SurveyTargetId equals target.Id
        where submission.TenantId == tenantId && target.TenantId == tenantId &&
            target.PresentationId == presentationId && !target.ResultsStopped &&
            !dbContext.Set<EventFeedbackSettings>().Any(settings => settings.TenantId == tenantId &&
                settings.EventId == target.EventId && settings.ResultsStopped) &&
            !dbContext.Set<PresentationFeedbackSettings>().Any(settings => settings.TenantId == tenantId &&
                settings.PresentationId == target.PresentationId && settings.ResultsStopped) &&
            submission.Status == FormSubmissionStatus.Submitted
        select submission;

    private IQueryable<AnswerProjection> Values(Guid tenantId, Guid presentationId, string? fieldKey) =>
        from submission in Submissions(tenantId, presentationId)
        join answer in dbContext.Set<FormSubmissionValue>().AsNoTracking()
            on submission.Id equals answer.FormSubmissionId
        join field in dbContext.Set<FormFieldDefinition>().AsNoTracking() on answer.FormFieldDefinitionId equals field.Id
        join visibility in dbContext.Set<AnswerVisibilityDecision>().AsNoTracking().Where(item => item.TenantId == tenantId)
            on answer.Id equals visibility.FormSubmissionValueId into decisions
        from decision in decisions.DefaultIfEmpty()
        where answer.TenantId == tenantId && field.TenantId == tenantId &&
            (fieldKey == null || field.FieldKey == fieldKey)
        let hidden = decision != null && decision.IsHidden
        select new AnswerProjection
        {
            Id = answer.Id,
            SubmissionId = submission.Id,
            CompatibilityRootFieldId = field.CompatibilityRootFieldId ?? field.Id,
            FieldKey = field.FieldKey,
            Label = field.Label,
            OptionsJson = field.OptionsJson,
            FieldType = field.FieldType,
            ValueJson = hidden ? "true" : answer.ValueJson,
            SortOrder = field.SortOrder,
            IsHidden = hidden,
            VisibilityVersionNo = decision == null ? 1 : decision.VersionNo
        };

    private static FeedbackValueSnapshot ToValue(AnswerProjection answer) =>
        new(answer.Id, answer.FieldKey, answer.FieldType.ToString(), answer.CompatibilityRootFieldId.ToString("D"), answer.ValueJson, answer.IsHidden, answer.VisibilityVersionNo, Label: answer.Label, OptionsJson: answer.OptionsJson);

    private sealed class AnswerProjection
    {
        public Guid Id { get; init; }
        public Guid SubmissionId { get; init; }
        public Guid CompatibilityRootFieldId { get; init; }
        public required string FieldKey { get; init; }
        public required string Label { get; init; }
        public required string OptionsJson { get; init; }
        public SurveyFieldType FieldType { get; init; }
        public required string ValueJson { get; init; }
        public int SortOrder { get; init; }
        public bool IsHidden { get; init; }
        public long VisibilityVersionNo { get; init; }
    }
}
