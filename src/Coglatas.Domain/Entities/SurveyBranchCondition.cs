using System.Text.Json;
using Coglatas.Domain.Enums;

namespace Coglatas.Domain.Entities;

public enum SurveyBranchComparison
{
    IsAbsent,
    IsPresent,
    Equal,
    NotEqual,
    LessThan,
    AtMost,
    GreaterThan,
    AtLeast,
    ContainsOption
}

/// <summary>
/// An immutable typed branch condition compiled against the published question definitions.
/// The path evaluator supplies which questions were reached before evaluating it.
/// </summary>
public abstract class SurveyBranchCondition
{
    private SurveyBranchCondition(IEnumerable<string> dependencies) =>
        Dependencies = Array.AsReadOnly(dependencies.Distinct(StringComparer.Ordinal).ToArray());

    public IReadOnlyList<string> Dependencies { get; }

    public static SurveyBranchCondition Compare(SurveyField field, SurveyBranchComparison comparison,
        JsonElement? operand = null)
    {
        ArgumentNullException.ThrowIfNull(field);
        field.ValidateDefinition();
        if (!Enum.IsDefined(comparison))
        {
            throw new ArgumentOutOfRangeException(nameof(comparison));
        }

        var presence = comparison is SurveyBranchComparison.IsAbsent or SurveyBranchComparison.IsPresent;
        if (presence ? operand.HasValue : operand is not { } value || !AcceptsOperand(field, comparison, value))
        {
            throw new ArgumentException("The branch operand does not match the question and comparison.", nameof(operand));
        }

        var definition = field with { Options = Array.AsReadOnly(field.Options.ToArray()) };
        return new ComparisonCondition(definition, comparison, operand?.Clone());
    }

    public static SurveyBranchCondition All(params SurveyBranchCondition[] conditions) => Group(conditions, matchAll: true);

    public static SurveyBranchCondition Any(params SurveyBranchCondition[] conditions) => Group(conditions, matchAll: false);

    public bool Matches(IReadOnlySet<string> reachedFields, IReadOnlyDictionary<string, JsonElement> answers)
    {
        ArgumentNullException.ThrowIfNull(reachedFields);
        ArgumentNullException.ThrowIfNull(answers);
        if (Dependencies.Any(key => !reachedFields.Contains(key)))
        {
            throw new InvalidOperationException("A branch condition references a question outside the reached path.");
        }

        return MatchReached(answers);
    }

    private protected abstract bool MatchReached(IReadOnlyDictionary<string, JsonElement> answers);

    internal abstract bool UsesPublishedFields(IReadOnlyDictionary<string, SurveyField> fields);

    private static SurveyBranchCondition Group(SurveyBranchCondition[] conditions, bool matchAll)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        var copy = conditions.ToArray();
        if (copy.Length == 0 || copy.Any(condition => condition is null))
        {
            throw new ArgumentException("A logical group requires one or more conditions.", nameof(conditions));
        }

        return new GroupCondition(copy, matchAll);
    }

    private static bool AcceptsOperand(SurveyField field, SurveyBranchComparison comparison, JsonElement operand)
    {
        if (comparison == SurveyBranchComparison.ContainsOption)
        {
            return field.Type is SurveyFieldType.SingleChoice or SurveyFieldType.MultipleChoice &&
                operand.ValueKind == JsonValueKind.String &&
                field.Options.Any(option => string.Equals(option.OptionKey, operand.GetString(), StringComparison.Ordinal));
        }

        if (field.Type is SurveyFieldType.Number or SurveyFieldType.Scale)
        {
            return operand.ValueKind == JsonValueKind.Number && operand.TryGetDecimal(out _);
        }

        if (comparison is not (SurveyBranchComparison.Equal or SurveyBranchComparison.NotEqual))
        {
            return false;
        }

        return field.Type switch
        {
            SurveyFieldType.Text => operand.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(operand.GetString()),
            SurveyFieldType.Boolean => operand.ValueKind is JsonValueKind.True or JsonValueKind.False,
            SurveyFieldType.Date or SurveyFieldType.SingleChoice => field.Accepts(operand),
            _ => false
        };
    }

    private sealed class GroupCondition(SurveyBranchCondition[] conditions, bool matchAll)
        : SurveyBranchCondition(conditions.SelectMany(condition => condition.Dependencies))
    {
        internal override bool UsesPublishedFields(IReadOnlyDictionary<string, SurveyField> fields) =>
            conditions.All(condition => condition.UsesPublishedFields(fields));

        private protected override bool MatchReached(IReadOnlyDictionary<string, JsonElement> answers) =>
            matchAll ? conditions.All(condition => condition.MatchReached(answers))
                : conditions.Any(condition => condition.MatchReached(answers));
    }

    private sealed class ComparisonCondition(SurveyField field, SurveyBranchComparison comparison, JsonElement? operand)
        : SurveyBranchCondition([field.FieldKey])
    {
        internal override bool UsesPublishedFields(IReadOnlyDictionary<string, SurveyField> fields) =>
            fields.TryGetValue(field.FieldKey, out var published) &&
            field with { Options = published.Options } == published && field.Options.SequenceEqual(published.Options);

        private protected override bool MatchReached(IReadOnlyDictionary<string, JsonElement> answers)
        {
            var present = answers.TryGetValue(field.FieldKey, out var answer) && !IsBlank(answer);
            if (!present)
            {
                return comparison == SurveyBranchComparison.IsAbsent;
            }

            if (!field.Accepts(answer))
            {
                throw new ArgumentException("A branch answer does not match its question definition.", nameof(answers));
            }

            return comparison switch
            {
                SurveyBranchComparison.IsAbsent => false,
                SurveyBranchComparison.IsPresent => true,
                _ => ComparePresent(answer, operand!.Value)
            };
        }

        private bool IsBlank(JsonElement answer) =>
            answer.ValueKind == JsonValueKind.Null ||
            field.Type == SurveyFieldType.Text && answer.ValueKind == JsonValueKind.String &&
                string.IsNullOrWhiteSpace(answer.GetString()) ||
            field.Type == SurveyFieldType.MultipleChoice && answer.ValueKind == JsonValueKind.Array &&
                answer.GetArrayLength() == 0;

        private bool ComparePresent(JsonElement answer, JsonElement target)
        {
            if (comparison == SurveyBranchComparison.ContainsOption)
            {
                return answer.ValueKind == JsonValueKind.Array
                    ? answer.EnumerateArray().Any(item => item.GetString() == target.GetString())
                    : answer.GetString() == target.GetString();
            }

            var order = field.Type switch
            {
                SurveyFieldType.Number or SurveyFieldType.Scale => answer.GetDecimal().CompareTo(target.GetDecimal()),
                SurveyFieldType.Boolean => answer.GetBoolean().CompareTo(target.GetBoolean()),
                _ => string.CompareOrdinal(answer.GetString(), target.GetString())
            };

            return comparison switch
            {
                SurveyBranchComparison.Equal => order == 0,
                SurveyBranchComparison.NotEqual => order != 0,
                SurveyBranchComparison.LessThan => order < 0,
                SurveyBranchComparison.AtMost => order <= 0,
                SurveyBranchComparison.GreaterThan => order > 0,
                SurveyBranchComparison.AtLeast => order >= 0,
                _ => throw new InvalidOperationException("The branch comparison is unsupported.")
            };
        }
    }
}
