namespace Coglatas.Application.SurveyFeedback;

public sealed record FeedbackNumericFrequency(decimal Value, int Responses);

public sealed record FeedbackNumericStatistics(
    decimal Median,
    decimal LowerQuartile,
    decimal UpperQuartile,
    double PopulationStandardDeviation,
    IReadOnlyList<decimal> Modes,
    IReadOnlyList<FeedbackNumericFrequency> Frequencies)
{
    internal static (decimal Mean, FeedbackNumericStatistics Statistics) Calculate(List<decimal> values)
    {
        values.Sort();
        var frequencies = values.GroupBy(value => value)
            .Select(group => new FeedbackNumericFrequency(group.Key, group.Count()))
            .ToArray();
        var highestFrequency = frequencies.Max(item => item.Responses);
        var modes = frequencies.Where(item => item.Responses == highestFrequency)
            .Select(item => item.Value).ToArray();

        return (MeanOf(values), new FeedbackNumericStatistics(
            Quantile(values, 0.5m), Quantile(values, 0.25m), Quantile(values, 0.75m),
            PopulationDeviation(values), modes, frequencies));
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
        if (lower == upper)
            return lower;

        // Each weighted term stays in decimal range even when the values straddle both extremes.
        return lower * (1 - weight) + upper * weight;
    }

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
