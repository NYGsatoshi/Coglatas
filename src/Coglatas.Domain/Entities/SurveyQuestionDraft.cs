using System.Text.Json;
using Coglatas.Domain.Common;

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
    public string QuestionsJson { get; private set; } = "[]";

    public static SurveyQuestionDraft Create(FormDefinition form) =>
        new() { TenantId = form.TenantId, FormDefinitionId = form.Id };

    public static SurveyQuestionDraft Create(SurveyTarget target) =>
        new() { TenantId = target.TenantId, SurveyTargetId = target.Id };

    public IReadOnlyList<SurveyDraftQuestion> ReadQuestions() =>
        JsonSerializer.Deserialize<SurveyDraftQuestion[]>(QuestionsJson)
        ?? throw new InvalidOperationException("The saved survey draft has no question payload.");

    public void ReplaceQuestions(IReadOnlyList<SurveyField> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        if (fields.Count > MaximumQuestions ||
            fields.Any(field => field is null) ||
            fields.Select(field => field.FieldKey).Distinct(StringComparer.Ordinal).Count() != fields.Count)
        {
            throw new ArgumentException("The draft requires distinct question keys within the supported question count.");
        }

        var previous = ReadQuestions();
        var byKey = previous.Select((question, index) => (question, index))
            .ToDictionary(entry => entry.question.Field.FieldKey, StringComparer.Ordinal);
        var nextRevision = checked(Revision + 1);
        var updated = fields.Select((field, index) =>
        {
            Validate(field);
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
        if (string.IsNullOrWhiteSpace(field.FieldKey) || field.FieldKey.Length > 128 || field.FieldKey.Contains('\0') ||
            field.Label is null || field.Label.Length > 1000 || field.Label.Contains('\0') || !Enum.IsDefined(field.Type) ||
            field.Options is null || field.Options.Count > MaximumOptions ||
            field.Options.Any(option => option is null || string.IsNullOrWhiteSpace(option.OptionKey)
                || option.OptionKey.Length > 128 || option.OptionKey.Contains('\0') || option.Label is null
                || option.Label.Length > 1000 || option.Label.Contains('\0')) ||
            field.Options.Select(option => option.OptionKey).Distinct(StringComparer.Ordinal).Count() != field.Options.Count)
        {
            throw new ArgumentException("The draft question exceeds the supported shape or has an invalid key.");
        }
    }
}
