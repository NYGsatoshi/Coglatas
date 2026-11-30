using System.Globalization;
using System.Numerics;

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
    private const int MaximumDecimalScale = 28;
    private static readonly BigInteger MaximumCoefficient = (BigInteger.One << 96) - 1;
    private static readonly BigInteger[] ScaleFactors = Enumerable.Range(0, MaximumDecimalScale + 1)
        .Select(power => BigInteger.Pow(10, power)).ToArray();

    internal static (decimal Mean, FeedbackNumericStatistics Statistics) Calculate(List<decimal> values)
    {
        values.Sort();
        var frequencies = values.GroupBy(value => value)
            .Select(group => new FeedbackNumericFrequency(Format(group.Key), group.Count()))
            .ToArray();
        var highestFrequency = frequencies.Max(item => item.Responses);
        var modes = frequencies.Where(item => item.Responses == highestFrequency)
            .Select(item => item.Value).ToArray();

        var mean = MeanOf(values);
        return (mean, new FeedbackNumericStatistics(
            Format(mean), Format(Quantile(values, 2)), Format(Quantile(values, 1)),
            Format(Quantile(values, 3)), PopulationDeviation(values), modes, frequencies));
    }

    private static decimal MeanOf(List<decimal> values)
    {
        var sum = BigInteger.Zero;
        foreach (var value in values)
            sum += ToScaledInteger(value);

        return RoundedRatio(sum, values.Count);
    }

    private static decimal Quantile(List<decimal> values, int quarters)
    {
        var rank = (long)(values.Count - 1) * quarters;
        var lowerIndex = (int)(rank / 4);
        var remainder = (int)(rank % 4);
        if (remainder == 0)
            return values[lowerIndex];

        var lower = ToScaledInteger(values[lowerIndex]);
        var upper = ToScaledInteger(values[lowerIndex + 1]);
        return RoundedRatio(lower * (4 - remainder) + upper * remainder, 4);
    }

    private static BigInteger ToScaledInteger(decimal value)
    {
        Span<int> buffer = stackalloc int[4];
        ReadOnlySpan<int> bits = buffer[..decimal.GetBits(value, buffer)];
        var coefficient = ((BigInteger)(uint)bits[2] << 64) | ((BigInteger)(uint)bits[1] << 32) | (uint)bits[0];
        var scale = (bits[3] >> 16) & 0xFF;
        var magnitude = coefficient * ScaleFactors[MaximumDecimalScale - scale];
        return bits[3] < 0 ? -magnitude : magnitude;
    }

    private static decimal RoundedRatio(BigInteger numerator, int denominator)
    {
        var magnitude = BigInteger.Abs(numerator);
        BigInteger divisor = denominator;
        // Round from the original ratio at each scale so there is no intermediate rounding.
        for (var scale = MaximumDecimalScale; scale >= 0; scale--)
        {
            var coefficient = BigInteger.DivRem(magnitude, divisor, out var remainder);
            var comparison = (2 * remainder).CompareTo(divisor);
            if (comparison > 0 || comparison == 0 && !coefficient.IsEven)
                coefficient++;

            if (coefficient <= MaximumCoefficient)
            {
                return new decimal(
                    unchecked((int)(uint)(coefficient & uint.MaxValue)),
                    unchecked((int)(uint)((coefficient >> 32) & uint.MaxValue)),
                    unchecked((int)(uint)(coefficient >> 64)),
                    numerator.Sign < 0,
                    (byte)scale);
            }

            divisor *= 10;
        }

        throw new OverflowException("The numeric summary is outside the decimal range.");
    }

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
