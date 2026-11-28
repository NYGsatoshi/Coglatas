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
        Assert.Equal("3", statistics.Median);
        Assert.Equal("1", statistics.LowerQuartile);
        Assert.Equal("5", statistics.UpperQuartile);
        Assert.Equal(Math.Sqrt(32d / 9), statistics.PopulationStandardDeviation, 12);
        Assert.Equal(["1", "5"], statistics.Modes);
        Assert.Equal([
            new FeedbackNumericFrequency("1", 4),
            new FeedbackNumericFrequency("3", 1),
            new FeedbackNumericFrequency("5", 4)
        ], statistics.Frequencies);
    }

    [Fact]
    public void QuartilesInterpolateAndAnEmptyNumericProjectionHasNoStatistics()
    {
        var statistics = Assert.IsType<FeedbackNumericStatistics>(Summarize("4", "2", "1", "3").Statistics);
        Assert.Equal("2.5", statistics.Median);
        Assert.Equal("1.75", statistics.LowerQuartile);
        Assert.Equal("3.25", statistics.UpperQuartile);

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
        Assert.Equal("79228162514264337593543950335", statistics.Median);
        Assert.Equal("79228162514264337593543950335", statistics.LowerQuartile);
        Assert.Equal("79228162514264337593543950335", statistics.UpperQuartile);
        Assert.Equal(0d, statistics.PopulationStandardDeviation);
        Assert.Equal(new FeedbackNumericFrequency("79228162514264337593543950335", count), Assert.Single(statistics.Frequencies));
    }

    [Fact]
    public void OppositeDecimalExtremesDoNotOverflowThePopulationDeviation()
    {
        var question = Summarize("-79228162514264337593543950335", "79228162514264337593543950335");
        var statistics = Assert.IsType<FeedbackNumericStatistics>(question.Statistics);
        Assert.Equal(0m, question.Mean);
        Assert.Equal("0", statistics.Median);
        Assert.Equal((double)decimal.MaxValue, statistics.PopulationStandardDeviation);
    }

    [Fact]
    public void DecimalWireValuesRemainDistinctBeyondTheBrowserIntegerRange()
    {
        var statistics = Assert.IsType<FeedbackNumericStatistics>(
            Summarize("9007199254740992", "9007199254740993").Statistics);
        Assert.Equal("9007199254740992.5", statistics.Mean);
        Assert.Equal("9007199254740992.5", statistics.Median);
        Assert.Equal(["9007199254740992", "9007199254740993"], statistics.Modes);
        Assert.Equal(statistics.Modes, statistics.Frequencies.Select(item => item.Value));
    }

    [Fact]
    public void OppositeExtremesPreserveARepresentableFractionalMedian()
    {
        var statistics = Assert.IsType<FeedbackNumericStatistics>(
            Summarize("-79228162514264337593543950334", "79228162514264337593543950335").Statistics);
        Assert.Equal("0.5", statistics.Median);
        var negative = Assert.IsType<FeedbackNumericStatistics>(
            Summarize("-79228162514264337593543950335", "79228162514264337593543950334").Statistics);
        Assert.Equal("-0.5", negative.Median);
    }

    [Fact]
    public void MeanPreservesSmallResidualsAfterExtremeValuesCancel()
    {
        var statistics = Assert.IsType<FeedbackNumericStatistics>(Summarize(
            "-79228162514264337593543950335", "-79228162514264337593543950335", "1",
            "79228162514264337593543950335", "79228162514264337593543950335").Statistics);
        Assert.Equal("0.2", statistics.Mean);
    }

    private static FeedbackQuestionSummary Summarize(params string[] values) =>
        Assert.Single(SurveyFeedbackAggregation.Summarize(new FeedbackSummaryInput(values.Length,
            values.Select(value => new FeedbackValueSnapshot(Guid.NewGuid(), "rating", "Number", "original", value, false))
                .ToArray())).Questions);
}
