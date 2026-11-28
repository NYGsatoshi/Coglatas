using System.Globalization;

namespace Coglatas.Application.SurveyFeedback;

public sealed record FeedbackNumericFrequency(string Value, int Responses);

public sealed record FeedbackNumericStatistics(
    string Mean,
    string Median,
    string LowerQuartile,
    string UpperQuartile,
    double PopulationStandardDeviation,
    IReadOnlyList<string> Modes,
    IReadOnlyList<FeedbackNumericFrequency> Frequencies)
{
    internal static (decimal Mean, FeedbackNumericStatistics Statistics) Calculate(List<decimal> values)
    {
        values.Sort();
        var frequencies = values.GroupBy(value => value)
            .Select(group => new { Value = Format(group.Key), Responses = group.Count() })
            .ToArray();
        var highestFrequency = frequencies.Max(item => item.Responses);
        var modes = frequencies.Where(item => item.Responses == highestFrequency)
            .Select(item => item.Value).ToArray();

        var mean = MeanOf(values);
        return (mean, new FeedbackNumericStatistics(
            Format(mean), Format(Quantile(values, 0.5m)), Format(Quantile(values, 0.25m)),
            Format(Quantile(values, 0.75m)), PopulationDeviation(values), modes,
            frequencies.Select(item => new FeedbackNumericFrequency(item.Value, item.Responses)).ToArray()));
    }

    private static decimal MeanOf(List<decimal> values)
    {
        try
        {
            return values.Average();
        }
        catch (OverflowException)
        {
            var mean = values[0];
            for (var index = 1; index < values.Count; index++)
                mean = SurveyFeedbackAggregation.AppendToAverage(mean, values[index], index + 1);
            return mean;
        }
    }

    private static decimal Quantile(List<decimal> values, decimal fraction)
    {
        var rank = (values.Count - 1) * fraction;
        var lowerIndex = (int)rank;
        var weight = rank - lowerIndex;
        if (weight == 0)
            return values[lowerIndex];

        var lower = values[lowerIndex];
        var upper = values[lowerIndex + 1];
        var midpoint = Midpoint(lower, upper);
        return weight switch
        {
            0.25m => Midpoint(lower, midpoint),
            0.5m => midpoint,
            _ => Midpoint(midpoint, upper)
        };
    }

    private static decimal Midpoint(decimal lower, decimal upper) =>
        lower < 0 && upper > 0 ? (lower + upper) / 2 : lower + (upper - lower) / 2;

    private static string Format(decimal value) => value.ToString("G29", CultureInfo.InvariantCulture);

    private static double PopulationDeviation(List<decimal> values)
    {
        var runningMean = 0d;
        var squaredDeviation = 0d;
        for (var index = 0; index < values.Count; index++)
        {
            var offset = Difference(values[index], values[0]);
            var delta = offset - runningMean;
            runningMean += delta / (index + 1);
            squaredDeviation += delta * (offset - runningMean);
        }

        return Math.Sqrt(Math.Max(0, squaredDeviation / values.Count));
    }

    private static double Difference(decimal value, decimal origin)
    {
        try
        {
            // Subtract before converting so nearby large decimal values stay distinguishable.
            return (double)(value - origin);
        }
        catch (OverflowException)
        {
            // Double can represent the full range between opposite decimal extremes.
            return (double)value - (double)origin;
        }
    }
}
