using System.Text.Json;

namespace Coglatas.Domain.Entities;

public enum SurveyBranchAnswerError { Required, Invalid, OutsidePath, Empty }

public sealed record SurveyBranchPathResult(
    IReadOnlyList<string> ReachedFields, SurveyBranchAnswerError? Error = null, string? FieldKey = null);

/// <summary>Validates an answer set against a trusted, version-pinned question layout.</summary>
public static class SurveyBranchPath
{
    public static SurveyBranchPathResult ValidateAnswers(
        IReadOnlyList<SurveyField> fields, IReadOnlyList<SurveyBranchLayoutQuestion> layout,
        IReadOnlyDictionary<string, JsonElement> submittedAnswers)
    {
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(submittedAnswers);
        if (!fields.Select(field => field.FieldKey).SequenceEqual(layout.Select(question => question.FieldKey),
                StringComparer.Ordinal))
        {
            throw new ArgumentException("The branch order must match the pinned field order.", nameof(layout));
        }

        var destinations = SurveyBranchLayout.ResolveDestinations(layout);
        var fieldsByKey = fields.ToDictionary(field => field.FieldKey, StringComparer.Ordinal);
        if (layout.Any(question => question.Transitions.Any(transition => !transition.Condition.UsesPublishedFields(fieldsByKey))))
        {
            throw new ArgumentException("A branch condition does not match its pinned field definition.", nameof(layout));
        }
        // The caller's dictionary comparer cannot change the meaning of a published key.
        var answers = submittedAnswers.ToDictionary(answer => answer.Key, answer => answer.Value, StringComparer.Ordinal);
        var reachedKeys = new HashSet<string>(StringComparer.Ordinal);
        var reachedOrder = new List<string>();
        var reachedAnswers = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var position = 0;
        while (position < fields.Count)
        {
            var field = fields[position];
            var question = layout[position];
            reachedKeys.Add(field.FieldKey);
            reachedOrder.Add(field.FieldKey);

            if (answers.Remove(field.FieldKey, out var answer))
            {
                if (!field.Accepts(answer))
                {
                    return new SurveyBranchPathResult(reachedOrder.AsReadOnly(), SurveyBranchAnswerError.Invalid, field.FieldKey);
                }

                reachedAnswers.Add(field.FieldKey, answer);
            }
            else if (field.Required)
            {
                return new SurveyBranchPathResult(reachedOrder.AsReadOnly(), SurveyBranchAnswerError.Required, field.FieldKey);
            }

            // A published rule list has priority in its stored order.
            var destination = question.Transitions.FirstOrDefault(transition =>
                transition.Condition.Matches(reachedKeys, reachedAnswers))?.Destination ?? question.Fallback;
            position = destination is null ? position + 1 : destinations[destination];
        }

        return new SurveyBranchPathResult(reachedOrder.AsReadOnly(),
            answers.Count == 0 ? null : SurveyBranchAnswerError.OutsidePath);
    }
}
