using Coglatas.Application.SurveyFeedback;

namespace Coglatas.Tests.Aq;

public class FeedbackNumericStatisticsTests
{
    [Fact]
    public void NumericSummaryUsesValidValuesAndReportsTiedModes()
    {
        var question = Summarize("1", "1", "1", "1", "3", "5", "5", "5", "5", "null", "\"invalid\"");

        Assert.Equal(9, question.Denominator);
        Assert.Equal(3m, question.Mean);
        var statistics = Assert.IsType<FeedbackNumericStatistics>(question.Statistics);
        Assert.Equal(3m, statistics.Median);
        Assert.Equal(1m, statistics.LowerQuartile);
        Assert.Equal(5m, statistics.UpperQuartile);
        Assert.Equal(Math.Sqrt(32d / 9), statistics.PopulationStandardDeviation, 12);
        Assert.Equal([1m, 5m], statistics.Modes);
        Assert.Equal([
            new FeedbackNumericFrequency(1m, 4),
            new FeedbackNumericFrequency(3m, 1),
            new FeedbackNumericFrequency(5m, 4)
        ], statistics.Frequencies);
    }

    [Fact]
    public void QuartilesInterpolateAndAnEmptyNumericProjectionHasNoStatistics()
    {
        var statistics = Assert.IsType<FeedbackNumericStatistics>(Summarize("4", "2", "1", "3").Statistics);
        Assert.Equal(2.5m, statistics.Median);
        Assert.Equal(1.75m, statistics.LowerQuartile);
        Assert.Equal(3.25m, statistics.UpperQuartile);

        var empty = Summarize("null", "\"invalid\"");
        Assert.Equal(0, empty.Denominator);
        Assert.Null(empty.Mean);
        Assert.Null(empty.Statistics);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public void IdenticalValuesAtTheDecimalLimitKeepZeroDeviation(int count)
    {
        var question = Summarize(Enumerable.Repeat("79228162514264337593543950335", count).ToArray());
        var statistics = Assert.IsType<FeedbackNumericStatistics>(question.Statistics);
        Assert.Equal(count, question.Denominator);
        Assert.Equal(decimal.MaxValue, question.Mean);
        Assert.Equal(decimal.MaxValue, statistics.Median);
        Assert.Equal(decimal.MaxValue, statistics.LowerQuartile);
        Assert.Equal(decimal.MaxValue, statistics.UpperQuartile);
        Assert.Equal(0d, statistics.PopulationStandardDeviation);
        Assert.Equal(new FeedbackNumericFrequency(decimal.MaxValue, count), Assert.Single(statistics.Frequencies));
    }

    [Fact]
    public void OppositeDecimalExtremesDoNotOverflowThePopulationDeviation()
    {
        var question = Summarize("-79228162514264337593543950335", "79228162514264337593543950335");
        var statistics = Assert.IsType<FeedbackNumericStatistics>(question.Statistics);
        Assert.Equal(0m, question.Mean);
        Assert.Equal(0m, statistics.Median);
        Assert.Equal((double)decimal.MaxValue, statistics.PopulationStandardDeviation);
    }

    private static FeedbackQuestionSummary Summarize(params string[] values) =>
        Assert.Single(SurveyFeedbackAggregation.Summarize(new FeedbackSummaryInput(values.Length,
            values.Select(value => new FeedbackValueSnapshot(Guid.NewGuid(), "rating", "Number", "original", value, false))
                .ToArray())).Questions);
}
