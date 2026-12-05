using System.Globalization;
using System.Text.Json;
using Coglatas.Application.Common;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Application.Forms.SurveyManagement;

public sealed partial class AqSurveyManagementService
{
    public async Task<Result<AqManagementPage<AqFormSummary>>> ListWorkspaceFormsAsync(
        Guid workspaceId, string? cursor, int pageSize, CancellationToken token)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is not { } actor)
            return Failure<AqManagementPage<AqFormSummary>>(new("AuthenticationRequired", "Sign in to continue."));
        if (workspaceId == Guid.Empty || currentTenant is not { IsAvailable: true, IsPlatformScope: false }
            || !await forms.CanCreateForm(actor, workspaceId, null, null, token)
            || !await HasAsync(actor, workspaceId, EditQuestions, token))
            return NotFound<AqManagementPage<AqFormSummary>>();

        var canPublish = await HasAsync(actor, workspaceId, Manage, token);
        return await PageAsync<FormDefinition, AqFormSummary>(
            form => form.Purpose == FormPurpose.Survey && form.WorkspaceId == workspaceId && form.DeletedAt == null,
            workspaceId, cursor, pageSize,
            form => ToFormSummary(form) with { CanPublishFirstVersion = canPublish && form.VersionNo == 1 },
            token, "workspace-surveys");
    }

    public async Task<Result<AqManagementPage<AqFormSummary>>> ListFormsAsync(
        Guid eventId, string? cursor, int pageSize, CancellationToken cancellationToken)
    {
        var result = await RequireEventAsync(eventId, Manage, cancellationToken);
        if (!result.IsSuccess)
            return Failure<AqManagementPage<AqFormSummary>>(result.ErrorDetail!);
        var project = result.Value!.Project;
        return await PageAsync<FormDefinition, AqFormSummary>(
            form => form.Purpose == FormPurpose.Survey && form.DeletedAt == null &&
                (form.ProjectId == project.Id || form.WorkspaceId == project.WorkspaceId ||
                    project.GroupId != null && form.GroupId == project.GroupId),
            eventId, cursor, pageSize, ToFormSummary, cancellationToken);
    }

    public Task<Result<AqFormCreated>> CreateFormAsync(AqCreateFormRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            if (!currentUser.IsAuthenticated || currentUser.UserId is not { } actor)
                return Failure<AqFormCreated>(new("AuthenticationRequired", "Sign in to continue."));
            if (currentTenant is not { IsAvailable: true, IsPlatformScope: false })
                return NotFound<AqFormCreated>();
            if (request.Owner is not { } owner || owner.ScopeId == Guid.Empty ||
                request.Purpose != "survey" || string.IsNullOrWhiteSpace(request.Title) || request.Title.Length > 200)
                return Invalid<AqFormCreated>("Supply a Survey purpose, title, and valid owning scope.");
            var workspaceId = owner.ScopeType == "workspace" ? (Guid?)owner.ScopeId : null;
            var groupId = owner.ScopeType == "group" ? (Guid?)owner.ScopeId : null;
            var projectId = owner.ScopeType == "project" ? (Guid?)owner.ScopeId : null;
            var parent = await ResolveFormWorkspaceAsync(workspaceId, groupId, projectId, token);
            if (parent is null || !await forms.CanCreateForm(actor, workspaceId, groupId, projectId, token)
                || !await HasAsync(actor, parent.Value, EditQuestions, token))
                return NotFound<AqFormCreated>();
            var description = request.Description;
            IReadOnlyList<SurveyField>? draftFields = null;
            var createdAction = "aq.form.create";
            if (request.StandardTemplateVersion is { } template)
            {
                if (request.CopyFrom is not null || template != "presentation-feedback-v1")
                    return Invalid<AqFormCreated>("Select one supported standard template version or one source form.");

                draftFields =
                [
                    new("takeaway", "発表で印象に残ったことは何ですか？", SurveyFieldType.Text, true, [],
                        new SurveyFieldConstraints(LabelTranslations: new SurveyLabelTranslations(
                            "発表で印象に残ったことは何ですか？", "What stood out from the presentation?"))),
                    new("suggestion", "発表への提案があればお書きください。", SurveyFieldType.Text, false, [],
                        new SurveyFieldConstraints(LabelTranslations: new SurveyLabelTranslations(
                            "発表への提案があればお書きください。", "What would you suggest for the presentation?"))),
                ];
                createdAction = "aq.form.template.instantiate";
            }
            if (request.CopyFrom is { } source)
            {
                if (source.FormId == Guid.Empty || source.VersionId == Guid.Empty)
                    return Invalid<AqFormCreated>("Supply an existing source form and version.");
                var sourceForm = await RequireFormAsync(source.FormId, token);
                if (!sourceForm.IsSuccess)
                    return Failure<AqFormCreated>(sourceForm.ErrorDetail!);
                var sourceVersion = await store.FindCommonVersionAsync(source.FormId, source.VersionId, token);
                if (sourceVersion is null)
                    return NotFound<AqFormCreated>();
                description ??= sourceForm.Value!.Description;
                draftFields = sourceVersion.Fields.OrderBy(field => field.SortOrder).Select(field => field.ToSurveyField()).ToArray();
                createdAction = "aq.form.duplicate";
            }

            var form = FormDefinition.Create(currentTenant.TenantId, actor, workspaceId, groupId, projectId,
                FormPurpose.Survey, request.Title, description);
            store.Add(form);
            if (draftFields is not null)
            {
                var draft = SurveyQuestionDraft.Create(form);
                draft.ReplaceQuestions(draftFields.Select(field => field with
                    {
                        FieldKey = Guid.NewGuid().ToString("N"),
                        Options = field.Options.Select(option => option with { OptionKey = Guid.NewGuid().ToString("N") }).ToArray()
                    }).ToArray());
                store.Add(draft);
            }
            await AuditAsync(actor, createdAction, form.Id, token);
            return Success(new AqFormCreated(form.Id, "draft", form.VersionNo));
        }, cancellationToken);

    public async Task<Result<AqManagementPage<AqVersionSummary>>> ListCommonVersionsAsync(
        Guid formId, string? cursor, int pageSize, CancellationToken cancellationToken)
    {
        var form = await RequireFormAsync(formId, cancellationToken);
        return form.IsSuccess
            ? await PageAsync<FormVersion, AqVersionSummary>(x => x.FormDefinitionId == formId, formId, cursor, pageSize,
                item => new(item.Id, "published", item.Number), cancellationToken)
            : Failure<AqManagementPage<AqVersionSummary>>(form.ErrorDetail!);
    }

    public async Task<Result<AqVersionDetail>> GetCommonVersionAsync(Guid formId, Guid versionId, CancellationToken cancellationToken)
    {
        var form = await RequireFormAsync(formId, cancellationToken);
        if (!form.IsSuccess)
            return Failure<AqVersionDetail>(form.ErrorDetail!);
        var item = await store.FindCommonVersionAsync(formId, versionId, cancellationToken);
        return item is null ? NotFound<AqVersionDetail>() : Success(ToVersionDetail(item.Id, item.Number, item.Fields, item.CompatibilityChangeReason));
    }

    public Task<Result<AqVersionSummary>> PublishCommonVersionAsync(
        Guid formId, AqPublishQuestionVersionRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var result = await RequireFormAsync(formId, token);
            if (!result.IsSuccess)
                return Failure<AqVersionSummary>(result.ErrorDetail!);
            var form = result.Value!;
            var workspaceId = await ResolveFormWorkspaceAsync(form.WorkspaceId, form.GroupId, form.ProjectId, token);
            if (workspaceId is null || !await HasAsync(currentUser.UserId!.Value, workspaceId.Value, Manage, token))
                return NotFound<AqVersionSummary>();

            var versionError = CheckVersion<AqVersionSummary>(form.VersionNo, request.ExpectedVersionNo);
            if (versionError is not null)
                return versionError;
            var reviewed = await ResolvePublicationFieldsAsync(formId, false, request, token);
            if (!reviewed.IsSuccess)
                return Failure<AqVersionSummary>(reviewed.ErrorDetail!);
            var (fields, draft) = reviewed.Value;
            if (request.AcceptIncompatiblePublication)
                return Invalid<AqVersionSummary>("Confirm the replacement separately on each affected target.");
            if (fields.Count == 0)
                return Invalid<AqVersionSummary>("Supply at least one common field and a publish action.");

            // Publishing a new common version leaves existing target bindings unchanged.
            // A deliberate change without lineage requires a saved, reviewed draft.
            var changeReason = draft is not null && !string.IsNullOrWhiteSpace(request.ChangeReason)
                ? request.ChangeReason.Trim()
                : null;
            FormVersion? previous = null;
            if (request.Compatibility is not null)
            {
                var previousId = await store.FindAsync<FormVersion>(
                    x => x.FormDefinitionId == formId && x.Number == form.VersionNo - 1, token);
                previous = previousId is null ? null : await store.FindCommonVersionAsync(formId, previousId.Id, token);
                if (!CompatibleChange(previous?.Fields, fields, request))
                    return Conflict<AqVersionSummary>("An explicit correction must preserve the preceding field set and answer contracts.");
            }
            else if (changeReason is null && await store.AnyAsync<FormSubmission>(
                         x => x.FormDefinitionId == formId && x.SurveyTargetId != null, token))
            {
                return Conflict<AqVersionSummary>("Review the saved draft and supply a reason to publish without analytical compatibility.");
            }

            var nextNumber = checked((int)form.VersionNo);
            var now = clock.UtcNow;
            var version = previous is null
                ? FormVersion.Publish(form, nextNumber, fields, now, changeReason)
                : FormVersion.PublishCorrection(form, previous, nextNumber, fields, now, request.ChangeReason!);
            form.AdvancePublicationVersion(request.ExpectedVersionNo);
            draft?.AdvancePublicationRevision();
            store.Add(version);
            var action = previous is null && changeReason is not null
                ? "aq.form.version.publish-unlinked"
                : "aq.form.version.publish";
            await AuditQuestionVersionAsync(currentUser.UserId!.Value, action, version.Id, formId,
                nextNumber, request.ExpectedDraftRevision, token);
            return Success(new AqVersionSummary(version.Id, "published", version.Number));
        }, cancellationToken);

    public async Task<Result<AqManagementPage<AqCampaignSummary>>> ListCampaignsAsync(
        Guid eventId, string? cursor, int pageSize, CancellationToken cancellationToken)
    {
        var scope = await RequireEventAsync(eventId, Manage, cancellationToken);
        return scope.IsSuccess
            ? await PageAsync<SurveyCampaign, AqCampaignSummary>(x => x.EventId == eventId,
                eventId, cursor, pageSize, ToCampaign, cancellationToken)
            : Failure<AqManagementPage<AqCampaignSummary>>(scope.ErrorDetail!);
    }

    public async Task<Result<AqCampaignSummary>> GetCampaignAsync(Guid campaignId, CancellationToken cancellationToken)
    {
        var scoped = await RequireCampaignAsync(campaignId, Manage, cancellationToken);
        return scoped.IsSuccess
            ? Success(ToCampaign(scoped.Value.Campaign))
            : Failure<AqCampaignSummary>(scoped.ErrorDetail!);
    }

    public Task<Result<AqCampaignSummary>> CreateCampaignAsync(
        Guid eventId, AqCreateCampaignRequest request, CancellationToken cancellationToken) =>
        WriteEventAsync(eventId, Manage, async (scope, token) =>
        {
            var settings = await store.FindAsync<EventFeedbackSettings>(x => x.EventId == eventId, token);
            if (settings is null || request.PolicyRef is { } policyRef && policyRef != eventId)
                return Invalid<AqCampaignSummary>("Configure the selected Event survey policy first.");
            var definition = await store.FindAsync<FormDefinition>(x => x.Id == request.FormDefinitionId
                && x.Purpose == FormPurpose.Survey && x.DeletedAt == null &&
                (x.ProjectId == scope.Project.Id || x.WorkspaceId == scope.Project.WorkspaceId ||
                    scope.Project.GroupId != null && x.GroupId == scope.Project.GroupId), token);
            if (definition is null)
                return NotFound<AqCampaignSummary>();
            var item = SurveyCampaign.Create(scope.Event, scope.Project, definition);
            store.Add(item);
            await AuditAsync(scope.Actor, "aq.campaign.create", item.Id, token);
            return Success(ToCampaign(item));
        }, cancellationToken);

    public Task<Result<AqCampaignSummary>> UpdateCampaignAsync(
        Guid campaignId, AqUpdateCampaignRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var scoped = await RequireCampaignAsync(campaignId, Manage, token);
            if (!scoped.IsSuccess)
                return Failure<AqCampaignSummary>(scoped.ErrorDetail!);
            var (scope, item) = scoped.Value;
            var versionError = CheckVersion<AqCampaignSummary>(item.VersionNo, request.ExpectedVersionNo);
            if (versionError is not null)
                return versionError;
            if (request.Retention is not null)
            {
                if (!await HasAsync(scope.Actor, scope.Project.WorkspaceId, ManageRetention, token))
                    return Failure<AqCampaignSummary>(new("CapabilityDenied", "Retention policy management is separately authorized."));
                return Conflict<AqCampaignSummary>("No approved retention policy is available in this scope.");
            }
            if (request.Enabled is null && request.Published is null && request.ResponseCapacity is null)
                return Invalid<AqCampaignSummary>("Provide a campaign setting to update.");
            var capacityError = ValidateResponseCapacity<AqCampaignSummary>(request.ResponseCapacity, item.ResponseCapacityHistoryReconciled);
            if (capacityError is not null)
                return capacityError;
            item.SetPublication(request.ExpectedVersionNo, request.Enabled ?? item.IsEnabled, request.Published ?? item.IsPublished,
                request.ResponseCapacity is { } capacity ? new SurveyResponseLimitChange(capacity.Limit) : null);
            await AuditAsync(scope.Actor, "aq.campaign.settings.update", item.Id, token);
            return Success(ToCampaign(item));
        }, cancellationToken);

    public async Task<Result<AqManagementPage<AqTargetSummary>>> ListTargetsAsync(
        Guid campaignId, string? cursor, int pageSize, CancellationToken cancellationToken)
    {
        var scoped = await RequireCampaignAsync(campaignId, Manage, cancellationToken);
        if (!scoped.IsSuccess)
            return Failure<AqManagementPage<AqTargetSummary>>(scoped.ErrorDetail!);
        if (pageSize is < 1 or > 100 || !TryReadCursor<SurveyTarget>(cursor, campaignId, out var after))
            return Invalid<AqManagementPage<AqTargetSummary>>("The cursor or page size is invalid.");

        var settings = await store.FindAsync<EventFeedbackSettings>(x => x.EventId == scoped.Value.Campaign.EventId, cancellationToken);
        var rows = await store.PageAsync<SurveyTarget>(x => x.CampaignId == campaignId, after, pageSize + 1, cancellationToken);
        var publishedIds = rows.Take(pageSize).Select(x => x.PublishedSchemaId).OfType<Guid>().ToArray();
        var schemas = await store.PageAsync<PublishedSurveySchema>(x => publishedIds.Contains(x.Id), null, pageSize, cancellationToken);
        var bySchemaId = schemas.ToDictionary(x => x.Id);
        var items = rows.Take(pageSize).Select(item => ToTarget(item,
            item.PublishedSchemaId is { } id ? bySchemaId.GetValueOrDefault(id) : null, settings)).ToArray();
        return Success(new AqManagementPage<AqTargetSummary>(items,
            rows.Count > pageSize ? MakeCursor<SurveyTarget>(rows[pageSize - 1].Id, campaignId) : null));
    }

    public async Task<Result<AqTargetSummary>> GetTargetAsync(Guid targetId, CancellationToken cancellationToken)
    {
        var scoped = await RequireTargetAsync(targetId, Manage, cancellationToken);
        if (!scoped.IsSuccess)
            return Failure<AqTargetSummary>(scoped.ErrorDetail!);
        var item = scoped.Value.Target;
        var settings = await store.FindAsync<EventFeedbackSettings>(x => x.EventId == item.EventId, cancellationToken);
        var publication = await CurrentPublicationAsync(item, cancellationToken);
        return Success(ToTarget(item, publication, settings));
    }

    public Task<Result<AqTargetSummary>> CreateTargetAsync(
        Guid campaignId, AqCreateTargetRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var scoped = await RequireCampaignAsync(campaignId, Manage, token);
            if (!scoped.IsSuccess)
                return Failure<AqTargetSummary>(scoped.ErrorDetail!);
            var (scope, campaign) = scoped.Value;
            var presentation = await store.FindAsync<Presentation>(
                x => x.Id == request.PresentationId && x.EventId == campaign.EventId, token);
            var settings = await store.FindAsync<EventFeedbackSettings>(x => x.EventId == campaign.EventId, token);
            var common = await store.FindCommonVersionAsync(campaign.FormDefinitionId, request.CommonVersionId, token);
            if (presentation is null || common is null)
                return NotFound<AqTargetSummary>();
            if (settings is null || request.Settings is not { } boundaries)
                return Invalid<AqTargetSummary>("Configure the Event reception and supply target settings.");
            var duplicate = await store.FindAsync<SurveyTarget>(
                x => x.CampaignId == campaignId && x.PresentationId == presentation.Id, token);
            if (duplicate is not null)
                return Conflict<AqTargetSummary>("The campaign already has a target for this presentation.");

            var selectedPreset = request.PublicThemePreset switch
            {
                "standard" => FormDesignPreset.Standard,
                "school" => FormDesignPreset.School,
                "event" => FormDesignPreset.Event,
                "business" => FormDesignPreset.Business,
                _ => (FormDesignPreset?)null
            };
            if (request.PublicThemePreset is not null && selectedPreset is null)
                return Failure<AqTargetSummary>(new("ValidationFailed",
                    "Select a supported survey theme.", Target: "publicThemePreset"));
            var design = selectedPreset is { } preset ? FormDesignSnapshot.Preset(preset) : null;
            var description = request.PublicDescriptionMarkdown;

            var target = SurveyTarget.Create(campaign, presentation, NewOpaqueToken());
            target.Configure(target.VersionNo, settings, boundaries.StartAt, boundaries.EndAt, boundaries.Enabled, boundaries.ResultsStopped,
                receptionStopped: boundaries.ReceptionStopped, requiresConfirmation: boundaries.RequiresConfirmation);
            var now = clock.UtcNow;
            var emptyVersion = TargetQuestionSetVersion.Publish(target, 1, [], now);
            PublishedSurveySchema composition;
            var versionRef = NewOpaqueToken();
            try
            {
                composition = design is not null || description is { Length: > 0 }
                    ? PublishedSurveyAppearance.Compose(target, common, emptyVersion, versionRef, now,
                        null, null, null, design, description, renderTheme: design is not null).Schema
                    : PublishedSurveySchema.Compose(target, common, emptyVersion, versionRef, now);
            }
            catch (ArgumentException) when (request.PublicDescriptionMarkdown is { Length: > 0 })
            {
                return Failure<AqTargetSummary>(new("ValidationFailed",
                    "Shorten the public survey description or remove invalid characters.", Target: "publicDescriptionMarkdown"));
            }

            store.Add(target);
            await store.FlushAsync(token);
            store.Add(emptyVersion);
            store.Add(composition);
            await store.FlushAsync(token);
            target.Publish(target.VersionNo, composition);
            var entryRef = IssueTargetCode(target);
            await AuditAsync(scope.Actor, "aq.target.create", target.Id, token);
            return Success(ToTarget(target, composition, settings) with { SurveyEntryRef = entryRef });
        }, cancellationToken);

    public Task<Result<AqTargetSummary>> UpdateTargetAsync(Guid targetId, AqUpdateTargetRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var scoped = await RequireTargetAsync(targetId, Manage, token);
            if (!scoped.IsSuccess)
                return Failure<AqTargetSummary>(scoped.ErrorDetail!);
            var (scope, target) = scoped.Value;
            var versionError = CheckVersion<AqTargetSummary>(target.VersionNo, request.ExpectedVersionNo);
            if (versionError is not null)
                return versionError;
            var settings = await store.FindAsync<EventFeedbackSettings>(x => x.EventId == target.EventId, token);
            if (settings is null)
                return Conflict<AqTargetSummary>("Configure the Event reception first.");
            if (request.CommonVersionId is { } versionId)
            {
                return await RepinCommonVersionAsync(scope, target, settings, versionId, request, token);
            }
            if (request.AcceptIncompatiblePublication)
                return Invalid<AqTargetSummary>("Select the replacement common publication to confirm the change.");
            if (!TryDateBoundary(request.StartAt, target.StartsAtUtc, out var start)
                || !TryDateBoundary(request.EndAt, target.EndsAtUtc, out var end))
                return Invalid<AqTargetSummary>("Target reception boundaries must be valid timestamps or null.");
            var capacityError = ValidateResponseCapacity<AqTargetSummary>(request.ResponseCapacity, target.ResponseCapacityHistoryReconciled);
            if (capacityError is not null)
                return capacityError;

            var publication = await CurrentPublicationAsync(target, token);
            var desiredResultsStop = request.ResultsStopped ?? target.ResultsStopped;
            var affected = desiredResultsStop != target.ResultsStopped ? new[] { target.PresentationId } : [];
            var readers = await CaptureFeedbackAccessAsync(affected, token);
            target.Configure(request.ExpectedVersionNo, settings, start, end,
                request.Enabled ?? target.IsEnabled, desiredResultsStop,
                request.ResponseCapacity is { } capacity ? new SurveyResponseLimitChange(capacity.Limit) : null,
                request.ReceptionStopped, request.RequiresConfirmation);
            await AuditAsync(scope.Actor, "aq.target.settings.update", target.Id, token);
            await PublishFeedbackAccessChangesAsync(affected, readers, token);
            return Success(ToTarget(target, publication, settings));
        }, cancellationToken);

    public async Task<Result<AqManagementPage<AqVersionSummary>>> ListTargetVersionsAsync(
        Guid targetId, string? cursor, int pageSize, CancellationToken cancellationToken)
    {
        var scoped = await RequireTargetAsync(targetId, EditQuestions, cancellationToken);
        return scoped.IsSuccess
            ? await PageAsync<TargetQuestionSetVersion, AqVersionSummary>(
                (after, take, token) => store.PagePublishedAdditionalVersionsAsync(targetId, after, take, token),
                targetId, cursor, pageSize,
                item => new(item.Id, "published", item.Number), cancellationToken)
            : Failure<AqManagementPage<AqVersionSummary>>(scoped.ErrorDetail!);
    }

    public async Task<Result<AqVersionDetail>> GetTargetVersionAsync(Guid targetId, Guid versionId, CancellationToken cancellationToken)
    {
        var scoped = await RequireTargetAsync(targetId, EditQuestions, cancellationToken);
        if (!scoped.IsSuccess)
            return Failure<AqVersionDetail>(scoped.ErrorDetail!);

        var item = await store.FindPublishedAdditionalVersionAsync(targetId, versionId, cancellationToken);
        return item is null ? NotFound<AqVersionDetail>() : Success(ToVersionDetail(item.Id, item.Number, item.Fields, item.CompatibilityChangeReason));
    }

    public Task<Result<AqVersionSummary>> PublishTargetVersionAsync(
        Guid targetId, AqPublishQuestionVersionRequest request, CancellationToken cancellationToken) =>
        store.WriteAsync(async token =>
        {
            var scoped = await RequireTargetAsync(targetId, EditQuestions, token);
            if (!scoped.IsSuccess)
                return Failure<AqVersionSummary>(scoped.ErrorDetail!);
            var (scope, target) = scoped.Value;
            if (!await HasAsync(scope.Actor, scope.Project.WorkspaceId, Manage, token))
                return NotFound<AqVersionSummary>();
            var versionError = CheckVersion<AqVersionSummary>(target.VersionNo, request.ExpectedVersionNo);
            if (versionError is not null)
                return versionError;
            var reviewed = await ResolvePublicationFieldsAsync(targetId, true, request, token);
            if (!reviewed.IsSuccess)
                return Failure<AqVersionSummary>(reviewed.ErrorDetail!);
            var (fields, draft) = reviewed.Value;

            var publication = await CurrentPublicationAsync(target, token);
            var common = publication is null ? null :
                await store.FindCommonVersionAsync(target.FormDefinitionId, publication.FormVersionId, token);
            if (common is null || publication is null)
                return Conflict<AqVersionSummary>("The target has no current published common version.");
            string? changeReason = null;
            if (request.AcceptIncompatiblePublication)
            {
                if (draft is null || request.Compatibility is not null || string.IsNullOrWhiteSpace(request.ChangeReason))
                    return Invalid<AqVersionSummary>("Review the saved draft and supply a reason to confirm a replacement without analytical compatibility.");
                changeReason = request.ChangeReason.Trim();
            }

            TargetQuestionSetVersion? previous = null;
            if (request.Compatibility is not null || changeReason is null &&
                await store.AnyAsync<FormSubmission>(x => x.SurveyTargetId == targetId, token))
            {
                previous = await store.FindPublishedAdditionalVersionAsync(targetId, publication.TargetQuestionSetVersionId, token);
                if (!CompatibleChange(previous?.Fields, fields, request))
                    return Conflict<AqVersionSummary>("An explicit correction must preserve the preceding field set and answer contracts.");
            }

            var now = clock.UtcNow;
            // Dormant branch compositions share the immutable component numbers without advancing the target.
            var latest = await store.ReadLatestAdditionalVersionNumberAsync(targetId, token);
            var next = Math.Max(target.VersionNo, (long)(latest ?? 0) + 1);
            if (next > int.MaxValue)
                return Conflict<AqVersionSummary>("The target question-set version limit is exhausted.");
            var nextNumber = (int)next;
            var addition = previous is null
                ? TargetQuestionSetVersion.Publish(target, nextNumber, fields, now, changeReason)
                : TargetQuestionSetVersion.PublishCorrection(target, previous, nextNumber, fields, now, request.ChangeReason!);
            var composition = PublishedSurveySchema.Compose(target, common, addition, NewOpaqueToken(), now);
            if (!TryCarryPublishedDesign(target, publication, composition))
                return Conflict<AqVersionSummary>("The current published design could not be preserved.");
            store.Add(addition);
            store.Add(composition);
            await store.FlushAsync(token);
            target.Publish(request.ExpectedVersionNo, composition);
            draft?.AdvancePublicationRevision();
            var action = changeReason is not null ? "aq.target.questions.publish-unlinked" : "aq.target.questions.publish";
            await AuditQuestionVersionAsync(scope.Actor, action, addition.Id, targetId,
                nextNumber, request.ExpectedDraftRevision, token);
            return Success(new AqVersionSummary(addition.Id, "published", addition.Number));
        }, cancellationToken);

    private async Task<Result<FormDefinition>> RequireFormAsync(Guid formId, CancellationToken token)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is not { } actor)
            return Failure<FormDefinition>(new("AuthenticationRequired", "Sign in to continue."));
        var form = await store.FindAsync<FormDefinition>(
            x => x.Id == formId && x.Purpose == FormPurpose.Survey && x.DeletedAt == null, token);
        if (form is null || form.TenantId != currentTenant.TenantId)
            return NotFound<FormDefinition>();
        var parent = await ResolveFormWorkspaceAsync(form.WorkspaceId, form.GroupId, form.ProjectId, token);
        return parent is not null && await forms.CanCreateForm(actor, form.WorkspaceId, form.GroupId, form.ProjectId, token)
            && await HasAsync(actor, parent.Value, EditQuestions, token)
            ? Success(form) : NotFound<FormDefinition>();
    }

    private async Task<Guid?> ResolveFormWorkspaceAsync(Guid? workspaceId, Guid? groupId, Guid? projectId, CancellationToken token)
    {
        if (groupId is { } group)
            return (await store.FindAsync<Group>(x => x.Id == group && x.DeletedAt == null, token))?.WorkspaceId;
        if (projectId is { } project)
            return (await store.FindAsync<Project>(x => x.Id == project && x.DeletedAt == null, token))?.WorkspaceId;
        return workspaceId;
    }

    private async Task<Result<(EventScope Event, SurveyCampaign Campaign)>> RequireCampaignAsync(
        Guid campaignId, string capability, CancellationToken token)
    {
        if (!currentUser.IsAuthenticated)
            return Failure<(EventScope, SurveyCampaign)>(new("AuthenticationRequired", "Sign in to continue."));
        var item = await store.FindAsync<SurveyCampaign>(x => x.Id == campaignId, token);
        if (item is null)
            return NotFound<(EventScope, SurveyCampaign)>();
        var scope = await RequireEventAsync(item.EventId, capability, token);
        return scope.IsSuccess ? Success((scope.Value!, item)) : Failure<(EventScope, SurveyCampaign)>(scope.ErrorDetail!);
    }

    private async Task<Result<(EventScope Event, SurveyTarget Target)>> RequireTargetAsync(Guid id, string capability, CancellationToken token)
    {
        if (!currentUser.IsAuthenticated)
            return Failure<(EventScope, SurveyTarget)>(new("AuthenticationRequired", "Sign in to continue."));
        var item = await store.FindAsync<SurveyTarget>(x => x.Id == id, token);
        if (item is null)
            return NotFound<(EventScope, SurveyTarget)>();
        var scope = await RequireEventAsync(item.EventId, capability, token);
        return scope.IsSuccess ? Success((scope.Value!, item)) : Failure<(EventScope, SurveyTarget)>(scope.ErrorDetail!);
    }

    private Task<PublishedSurveySchema?> CurrentPublicationAsync(SurveyTarget item, CancellationToken token) =>
        item.PublishedSchemaId is { } id
            ? store.FindAsync<PublishedSurveySchema>(x => x.Id == id && x.SurveyTargetId == item.Id, token)
            : Task.FromResult<PublishedSurveySchema?>(null);

    private static bool TryFields(AqPublishQuestionVersionRequest request, out IReadOnlyList<SurveyField> fields)
    {
        var result = new List<SurveyField>();
        fields = result;
        if (request.Action != "publish" || request.Fields is not { } inputs)
            return false;
        foreach (var item in inputs)
        {
            if (!TryWireEnum(item.Type, out SurveyFieldType type) || item.Constraints?.SupportsChoiceOrder(type) == false)
                return false;
            var field = new SurveyField(item.FieldKey, item.Label, type, item.Required, item.Options ?? [], item.Constraints);
            if (!field.HasValidLabelTranslations())
                return false;
            result.Add(field);
        }
        return true;
    }

    private static bool CompatibleChange(
        IReadOnlyList<FormFieldDefinition>? previous, IReadOnlyList<SurveyField> next, AqPublishQuestionVersionRequest request)
    {
        if (previous is null || previous.Count != next.Count || request.Compatibility is not { } mapping
            || mapping.Count != next.Count || string.IsNullOrWhiteSpace(request.ChangeReason))
            return false;
        var oldOrdered = previous.OrderBy(x => x.SortOrder).ToArray();
        var expectedKeys = oldOrdered.Select(item => item.FieldKey).ToHashSet(StringComparer.Ordinal);
        foreach (var pair in mapping)
        {
            if (pair.PreviousFieldKey != pair.FieldKey || !expectedKeys.Remove(pair.FieldKey))
                return false;
        }
        for (var index = 0; index < next.Count; index++)
        {
            if (!oldOrdered[index].IsCompatibleCorrectionOf(next[index]))
                return false;
        }
        return true;
    }

    private static bool TryDateBoundary(JsonElement input, DateTimeOffset? previous, out DateTimeOffset? result)
    {
        result = previous;
        if (input.ValueKind == JsonValueKind.Undefined)
            return true;
        if (input.ValueKind == JsonValueKind.Null)
        {
            result = null;
            return true;
        }
        if (input.ValueKind != JsonValueKind.String || !input.TryGetDateTimeOffset(out var parsed))
            return false;
        result = parsed;
        return true;
    }

    private static AqFormSummary ToFormSummary(FormDefinition item) =>
        new(item.Id, item.Title, "survey", item.VersionNo > 1 ? "published" : "draft", item.VersionNo);

    private static AqVersionDetail ToVersionDetail(
        Guid id, long versionNo, IReadOnlyList<FormFieldDefinition> fields, string? changeReason)
    {
        var ordered = fields.OrderBy(x => x.SortOrder).ToArray();
        var projection = ordered.Select(x => x.ToSurveyField()).Select(x => new AqFormField(
            x.FieldKey, x.Label, Wire(x.Type), x.Required, x.Options.Count == 0 ? null : x.Options, x.Constraints)).ToArray();
        return new AqVersionDetail(id, "published", versionNo, projection, changeReason, changeReason is null ? null :
            ordered.Where(x => x.CompatiblePreviousFieldId is not null)
                .Select(x => new AqFieldCompatibility(x.FieldKey, x.FieldKey)).ToArray());
    }

    private static Result<T>? ValidateResponseCapacity<T>(AqResponseCapacityChange? change, bool historyReconciled)
    {
        if (change?.Limit is not { } limit)
            return null;
        if (limit is < 0 or > SurveyResponseLimitChange.MaximumLimit)
            return Invalid<T>("The response limit must be a nonnegative integer supported by the client.");
        return historyReconciled ? null : Conflict<T>("The acceptance history must be reconciled before setting a response limit.");
    }

    private static AqCampaignSummary ToCampaign(SurveyCampaign item) =>
        new(item.Id, item.EventId, item.FormDefinitionId, item.VersionNo, item.IsEnabled, item.IsPublished, item.RetentionPolicyId,
            ToResponseCapacity(item.ResponseLimit, item.ResponseCapacityHistoryReconciled, item.AcceptedResponseCount));

    private static AqTargetSummary ToTarget(SurveyTarget item, PublishedSurveySchema? schema, EventFeedbackSettings? settings)
    {
        SurveyReceptionWindow? window = null;
        if (settings is not null)
        {
            var start = item.StartsAtUtc is { } targetStart && targetStart > settings.StartsAtUtc ? targetStart : settings.StartsAtUtc;
            var end = item.EndsAtUtc is { } targetEnd && targetEnd < settings.EndsAtUtc ? targetEnd : settings.EndsAtUtc;
            if (start < end)
                window = SurveyReceptionWindow.Intersect(settings, item);
        }
        return new(item.Id, item.CampaignId, item.PresentationId, schema?.FormVersionId ?? Guid.Empty, item.VersionNo,
            new(item.IsEnabled, item.ResultsStopped, item.StartsAtUtc, item.EndsAtUtc,
                item.ReceptionStopped, item.RequiresConfirmation), window?.StartsAtUtc, window?.EndsAtUtc,
            ResponseCapacity: ToResponseCapacity(item.ResponseLimit, item.ResponseCapacityHistoryReconciled,
                item.AcceptedResponseCount));
    }

    // The decimal string preserves the full bigint value through JavaScript clients.
    private static AqResponseCapacitySettings ToResponseCapacity(long? limit, bool reconciled, long acceptedCount) =>
        new(limit, reconciled, reconciled ? acceptedCount.ToString(CultureInfo.InvariantCulture) : null);

    private static string NewOpaqueToken() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
}
