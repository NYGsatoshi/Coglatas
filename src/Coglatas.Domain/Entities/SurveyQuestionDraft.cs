using System.Text.Json;
using Coglatas.Domain.Common;
using Coglatas.Domain.Enums;

namespace Coglatas.Domain.Entities;

public sealed record SurveyDraftQuestion(SurveyField Field, long VersionNo);

public sealed class SurveyQuestionDraft : Entity, ITenantEntity
{
    private const int MaximumQuestions = 200;
    private const int MaximumOptions = 100;

    private SurveyQuestionDraft() { }

    public Guid TenantId { get; private init; }
    Guid ITenantEntity.TenantId
    {
        get => TenantId;
        set
        {
            if (value != TenantId)
                throw new InvalidOperationException("Tenant identity is immutable.");
        }
    }
    public Guid? FormDefinitionId { get; private set; }
    public Guid? SurveyTargetId { get; private set; }
    public long Revision { get; private set; }
    public DateTimeOffset? ArchivedAtUtc { get; private set; }
    public string QuestionsJson { get; private set; } = "[]";

    public static SurveyQuestionDraft Create(FormDefinition form) =>
        new() { TenantId = form.TenantId, FormDefinitionId = form.Id };

    public static SurveyQuestionDraft Create(SurveyTarget target) =>
        new() { TenantId = target.TenantId, SurveyTargetId = target.Id };

    public static SurveyQuestionDraft CreateFromPublication(FormDefinition form, FormVersion publication)
    {
        if (form.Purpose != FormPurpose.Survey || publication.TenantId != form.TenantId ||
            publication.FormDefinitionId != form.Id)
        {
            throw new ArgumentException("The publication must belong to the Survey form.", nameof(publication));
        }

        var draft = Create(form);
        draft.ReplaceQuestions(SurveySchemaSnapshot.ReadPart<SurveyField[]>(publication.SnapshotJson));
        return draft;
    }

    public static SurveyQuestionDraft CreateFromPublication(SurveyTarget target, TargetQuestionSetVersion publication)
    {
        if (publication.TenantId != target.TenantId || publication.SurveyTargetId != target.Id)
            throw new ArgumentException("The publication must belong to the Survey target.", nameof(publication));

        var draft = Create(target);
        draft.ReplaceQuestions(SurveySchemaSnapshot.ReadPart<SurveyField[]>(publication.SnapshotJson));
        return draft;
    }

    public IReadOnlyList<SurveyDraftQuestion> ReadQuestions() =>
        JsonSerializer.Deserialize<SurveyDraftQuestion[]>(QuestionsJson)
        ?? throw new InvalidOperationException("The saved survey draft has no question payload.");

    public void ReplaceQuestions(IReadOnlyList<SurveyField?> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count > MaximumQuestions)
            throw new ArgumentException("The draft exceeds the supported question count.");

        var keys = new HashSet<string>(StringComparer.Ordinal);
        var previous = ReadQuestions();
        var byKey = previous.Select((question, index) => (question, index))
            .ToDictionary(entry => entry.question.Field.FieldKey, StringComparer.Ordinal);
        var nextRevision = checked(Revision + 1);
        var updated = fields.Select((field, index) =>
        {
            ArgumentNullException.ThrowIfNull(field);
            Validate(field);
            if (!keys.Add(field.FieldKey))
                throw new ArgumentException("The draft requires distinct question keys.");
            if (!byKey.TryGetValue(field.FieldKey, out var existing))
                return new SurveyDraftQuestion(field, nextRevision);
            return existing.index == index && Equivalent(existing.question.Field, field)
                ? existing.question
                : new SurveyDraftQuestion(field, nextRevision);
        }).ToArray();
        if (Revision > 0 && updated.SequenceEqual(previous))
            return;

        Store(updated);
    }

    public bool TryUpdateQuestion(SurveyField field, long expectedVersionNo)
    {
        Validate(field);
        var previous = ReadQuestions().ToArray();
        var index = Array.FindIndex(previous, question => question.Field.FieldKey == field.FieldKey);
        if (index < 0 || previous[index].VersionNo != expectedVersionNo)
            return false;
        if (Equivalent(previous[index].Field, field))
            return true;

        previous[index] = new SurveyDraftQuestion(field, checked(Revision + 1));
        Store(previous);
        return true;
    }

    public void AdvancePublicationRevision() => Revision = checked(Revision + 1);

    public void Archive(DateTimeOffset archivedAt)
    {
        if (ArchivedAtUtc is not null)
            throw new InvalidOperationException("The question draft is already archived.");

        ArchivedAtUtc = archivedAt.ToUniversalTime();
    }

    public void AdvanceInitialRevisionPast(long previousRevision)
    {
        if (Revision != 1 || ArchivedAtUtc is not null || previousRevision < 0)
            throw new InvalidOperationException("Only a new question draft can start after an archived revision.");
        if (previousRevision == 0)
            return;

        var revision = checked(previousRevision + 1);
        QuestionsJson = JsonSerializer.Serialize(ReadQuestions().Select(question => question with { VersionNo = revision }));
        Revision = revision;
    }

    private void Store(SurveyDraftQuestion[] questions)
    {
        QuestionsJson = JsonSerializer.Serialize(questions);
        Revision = checked(Revision + 1);
    }

    private static bool Equivalent(SurveyField previous, SurveyField field) =>
        previous.Label == field.Label && previous.Type == field.Type && previous.Required == field.Required
        && previous.Constraints == field.Constraints && previous.Options.SequenceEqual(field.Options);

    private static void Validate(SurveyField field)
    {
        // Drafts may contain incomplete labels and constraints while an editor is typing.
        ArgumentNullException.ThrowIfNull(field.Options);
        if (!ValidKey(field.FieldKey) || !ValidLabel(field.Label) || !Enum.IsDefined(field.Type) ||
            field.Options.Count > MaximumOptions || field.Options.Any(option => !ValidOption(option)) ||
            field.Options.Select(option => option.OptionKey).Distinct(StringComparer.Ordinal).Count() != field.Options.Count)
        {
            throw new ArgumentException("The draft question exceeds the supported shape or has an invalid key.");
        }
    }

    private static bool ValidOption(SurveyOption? option) =>
        option is not null && ValidKey(option.OptionKey) && ValidLabel(option.Label);

    private static bool ValidKey(string? key) =>
        !string.IsNullOrWhiteSpace(key) && key.Length <= 128 && !key.Contains('\0');

    private static bool ValidLabel(string? label) =>
        label is { Length: <= 1000 } && !label.Contains('\0');
}
