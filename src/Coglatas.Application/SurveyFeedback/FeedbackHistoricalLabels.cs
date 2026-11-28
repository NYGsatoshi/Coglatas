using System.Text.Json;
using Coglatas.Domain.Entities;

namespace Coglatas.Application.SurveyFeedback;

internal static class FeedbackHistoricalLabels
{
    private static readonly JsonSerializerOptions SnapshotOptions = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<string?>? ForAnswer(FeedbackValueSnapshot answer, JsonElement value)
    {
        string?[] keys;
        if (answer.FieldType == "SingleChoice" && value.ValueKind == JsonValueKind.String)
        {
            keys = [value.GetString()];
        }
        else if (answer.FieldType == "MultipleChoice" && value.ValueKind == JsonValueKind.Array)
        {
            keys = value.EnumerateArray().Select(item =>
                item.ValueKind == JsonValueKind.String ? item.GetString() : null).ToArray();
        }
        else
        {
            return null;
        }

        var options = ReadOptions(answer.OptionsJson);
        return keys.Select(key => options.FirstOrDefault(option => option.OptionKey == key)?.Label).ToArray();
    }

    public static SurveyOption[] ReadOptions(string? json) =>
        json is null ? [] : JsonSerializer.Deserialize<SurveyOption[]>(json, SnapshotOptions) ?? [];

    public static IReadOnlyList<string>? DistinctLabels(IEnumerable<string?> labels)
    {
        var result = labels.Where(label => !string.IsNullOrWhiteSpace(label)).Select(label => label!)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return result.Length == 0 ? null : result;
    }
}
