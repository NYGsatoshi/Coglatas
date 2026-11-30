using System.Text.Json;

namespace Coglatas.Application.SurveyFeedback;

public static class SurveyFeedbackAggregation
{
    public static FeedbackSummary Summarize(FeedbackSummaryInput input)
    {
        var questions = new List<FeedbackQuestionSummary>();
        foreach (var group in input.Values.GroupBy(value => value.FieldKey, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            var first = group.First();
            if (group.Any(value => value.CompatibilityStamp != first.CompatibilityStamp ||
                                   value.FieldType != first.FieldType))
            {
                // A shared key alone is insufficient evidence of semantic compatibility.
                continue;
            }

            var count = 0L;
            var numeric = first.FieldType is "Number" or "Scale" ? new List<decimal>() : null;
            Dictionary<string, long>? distribution = null;
            foreach (var value in group)
            {
                using var document = JsonDocument.Parse(value.ValueJson);
                var answer = document.RootElement;
                if (answer.ValueKind == JsonValueKind.Null)
                {
                    continue;
                }

                if (numeric is not null)
                {
                    if (answer.ValueKind == JsonValueKind.Number && answer.TryGetDecimal(out var number))
                    {
                        numeric.Add(number);
                        count++;
                    }
                    continue;
                }

                count++;
                if (first.FieldType == "SingleChoice" && answer.ValueKind is JsonValueKind.String)
                {
                    Increment(distribution ??= new(StringComparer.Ordinal), answer.GetString()!);
                }
                else if (first.FieldType == "MultipleChoice" && answer.ValueKind is JsonValueKind.Array)
                {
                    distribution ??= new(StringComparer.Ordinal);
                    var options = answer.EnumerateArray()
                        .Where(option => option.ValueKind == JsonValueKind.String)
                        .Select(option => option.GetString()!)
                        .Distinct(StringComparer.Ordinal);
                    foreach (var option in options)
                    {
                        Increment(distribution, option);
                    }
                }
            }

            var summary = numeric is { Count: > 0 } ? FeedbackNumericStatistics.Calculate(numeric) : default;
            // Preserve compatibility and counts while deriving display metadata from visible responses.
            var visible = group.Where(value => !value.IsHidden).ToArray();
            var optionCounts = distribution is null ? null : SummarizeOptions(visible, distribution);
            questions.Add(new FeedbackQuestionSummary(group.Key, count, optionCounts,
                summary.Statistics is not null ? summary.Mean : null,
                FeedbackHistoricalLabels.DistinctLabels(visible.Select(value => value.Label)), summary.Statistics));
        }

        return new FeedbackSummary(input.Count, questions);
    }

    private static FeedbackOptionCount[] SummarizeOptions(IEnumerable<FeedbackValueSnapshot> values,
        Dictionary<string, long> distribution)
    {
        var options = values.Select(value => value.OptionsJson).Distinct(StringComparer.Ordinal)
            .SelectMany(FeedbackHistoricalLabels.ReadOptions)
            .ToLookup(option => option.OptionKey, option => option.Label, StringComparer.Ordinal);
        return distribution.OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => new FeedbackOptionCount(item.Key, item.Value,
                FeedbackHistoricalLabels.DistinctLabels(options[item.Key]))).ToArray();
    }

    internal static decimal AppendToAverage(decimal mean, decimal number, long totalCount) =>
        (mean - mean / totalCount) + number / totalCount;

    private static void Increment(Dictionary<string, long> distribution, string key) =>
        distribution[key] = distribution.GetValueOrDefault(key) + 1;
}
