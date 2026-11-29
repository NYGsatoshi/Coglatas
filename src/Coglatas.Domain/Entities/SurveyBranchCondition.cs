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

    public static SurveyBranchCondition All(params SurveyBranchCondition?[] conditions) => Group(conditions, matchAll: true);

    public static SurveyBranchCondition Any(params SurveyBranchCondition?[] conditions) => Group(conditions, matchAll: false);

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

    internal static bool AreProvablyDisjoint(SurveyBranchCondition left, SurveyBranchCondition right) =>
        (left, right) switch
        {
            (GroupCondition any, _) when !any.MatchAll =>
                any.Children.All(child => AreProvablyDisjoint(child, right)),
            (_, GroupCondition any) when !any.MatchAll =>
                any.Children.All(child => AreProvablyDisjoint(left, child)),
            (GroupCondition all, _) =>
                all.Children.Any(child => AreProvablyDisjoint(child, right)),
            (_, GroupCondition all) =>
                all.Children.Any(child => AreProvablyDisjoint(left, child)),
            (ComparisonCondition first, ComparisonCondition second) => first.IsDisjointFrom(second),
            _ => false,
        };

    private static SurveyBranchCondition Group(SurveyBranchCondition?[] conditions, bool matchAll)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        if (conditions.Length == 0)
        {
            throw new ArgumentException("A logical group requires one or more conditions.", nameof(conditions));
        }

        var copy = conditions.Select(condition => condition ??
            throw new ArgumentException("A logical group requires one or more conditions.", nameof(conditions))).ToArray();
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
        internal IReadOnlyList<SurveyBranchCondition> Children { get; } = conditions;
        internal bool MatchAll { get; } = matchAll;

        internal override bool UsesPublishedFields(IReadOnlyDictionary<string, SurveyField> fields) =>
            Children.All(condition => condition.UsesPublishedFields(fields));

        private protected override bool MatchReached(IReadOnlyDictionary<string, JsonElement> answers) =>
            MatchAll ? Children.All(condition => condition.MatchReached(answers))
                : Children.Any(condition => condition.MatchReached(answers));
    }

    private sealed class ComparisonCondition(SurveyField field, SurveyBranchComparison comparison, JsonElement? operand)
        : SurveyBranchCondition([field.FieldKey])
    {
        private SurveyField Field { get; } = field;
        private SurveyBranchComparison Comparison { get; } = comparison;
        private JsonElement? Operand { get; } = operand;

        internal override bool UsesPublishedFields(IReadOnlyDictionary<string, SurveyField> fields) =>
            fields.TryGetValue(Field.FieldKey, out var published) &&
            Field with { Options = published.Options } == published && Field.Options.SequenceEqual(published.Options);

        internal bool IsDisjointFrom(ComparisonCondition other)
        {
            if (Field.FieldKey != other.Field.FieldKey || Field.Type != other.Field.Type)
                return false;

            if (Comparison == SurveyBranchComparison.IsAbsent || other.Comparison == SurveyBranchComparison.IsAbsent)
                return Comparison != other.Comparison;

            if (Operand is not { } left || other.Operand is not { } right ||
                Field.Type == SurveyFieldType.MultipleChoice)
            {
                return false;
            }

            // A single-choice membership check is equivalent to equality for its option key.
            var first = Comparison == SurveyBranchComparison.ContainsOption ? SurveyBranchComparison.Equal : Comparison;
            var second = other.Comparison == SurveyBranchComparison.ContainsOption ? SurveyBranchComparison.Equal : other.Comparison;
            var order = CompareValues(left, right);
            if (first == SurveyBranchComparison.Equal && second == SurveyBranchComparison.Equal)
                return order != 0;
            if (first == SurveyBranchComparison.Equal && second == SurveyBranchComparison.NotEqual ||
                first == SurveyBranchComparison.NotEqual && second == SurveyBranchComparison.Equal)
            {
                return order == 0;
            }
            if (first == SurveyBranchComparison.NotEqual && second == SurveyBranchComparison.NotEqual)
                return Field.Type == SurveyFieldType.Boolean && order != 0;

            return Field.Type is SurveyFieldType.Number or SurveyFieldType.Scale &&
                (BoundsAreDisjoint(first, second, order) || BoundsAreDisjoint(second, first, -order));
        }

        private static bool BoundsAreDisjoint(SurveyBranchComparison lower, SurveyBranchComparison upper, int order) =>
            lower is SurveyBranchComparison.Equal or SurveyBranchComparison.AtLeast or SurveyBranchComparison.GreaterThan &&
            upper is SurveyBranchComparison.Equal or SurveyBranchComparison.AtMost or SurveyBranchComparison.LessThan &&
            (order > 0 || order == 0 &&
                (lower == SurveyBranchComparison.GreaterThan || upper == SurveyBranchComparison.LessThan));

        private protected override bool MatchReached(IReadOnlyDictionary<string, JsonElement> answers)
        {
            var present = answers.TryGetValue(Field.FieldKey, out var answer) && !IsBlank(answer);
            if (!present)
            {
                return Comparison == SurveyBranchComparison.IsAbsent;
            }

            if (!Field.Accepts(answer))
            {
                throw new ArgumentException("A branch answer does not match its question definition.", nameof(answers));
            }

            return Comparison switch
            {
                SurveyBranchComparison.IsAbsent => false,
                SurveyBranchComparison.IsPresent => true,
                _ => ComparePresent(answer, Operand!.Value)
            };
        }

        private bool IsBlank(JsonElement answer) =>
            answer.ValueKind == JsonValueKind.Null ||
            Field.Type == SurveyFieldType.Text && answer.ValueKind == JsonValueKind.String &&
                string.IsNullOrWhiteSpace(answer.GetString()) ||
            Field.Type == SurveyFieldType.MultipleChoice && answer.ValueKind == JsonValueKind.Array &&
                answer.GetArrayLength() == 0;

        private bool ComparePresent(JsonElement answer, JsonElement target)
        {
            if (Comparison == SurveyBranchComparison.ContainsOption)
            {
                return answer.ValueKind == JsonValueKind.Array
                    ? answer.EnumerateArray().Any(item => item.GetString() == target.GetString())
                    : answer.GetString() == target.GetString();
            }

            var order = CompareValues(answer, target);
            return Comparison switch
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

        private int CompareValues(JsonElement answer, JsonElement target) => Field.Type switch
        {
            SurveyFieldType.Number or SurveyFieldType.Scale => answer.GetDecimal().CompareTo(target.GetDecimal()),
            SurveyFieldType.Boolean => answer.GetBoolean().CompareTo(target.GetBoolean()),
            _ => string.CompareOrdinal(answer.GetString(), target.GetString())
        };
    }
}
