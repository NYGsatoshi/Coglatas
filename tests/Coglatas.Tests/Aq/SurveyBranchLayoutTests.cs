using System.Text.Json;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

public sealed class SurveyBranchLayoutTests
{
    [Fact]
    public void AcceptsSectionJumpEarlyCompletionAndImplicitFallthrough()
    {
        var questions = new SurveyBranchLayoutQuestion[]
        {
            new("start", "intro", [new(Answered("start"), SurveyBranchDestination.Section("details"))]),
            new("optional", "intro", []),
            new("details-start", "details", [new(Answered("start"), SurveyBranchDestination.Complete)]),
            new("details-end", "details", []),
        };

        SurveyBranchLayout.Validate(questions);
    }

    [Fact]
    public void ADependencySkippedByOnePathCannotBeReadAtTheirJoin()
    {
        var questions = new SurveyBranchLayoutQuestion[]
        {
            new("start", null, [new(Answered("start"), SurveyBranchDestination.Question("join"))]),
            new("skippable", null, []),
            new("join", null, [new(Answered("skippable"), SurveyBranchDestination.Complete)]),
        };

        var error = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(questions));

        Assert.Contains("'skippable' is not reached on every path to 'join'", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("future")]
    [InlineData("unknown")]
    public void CannotReadAnUnknownOrLaterQuestion(string dependency)
    {
        var questions = new SurveyBranchLayoutQuestion[]
        {
            new("start", null, [new(Answered(dependency), SurveyBranchDestination.Complete)]),
            new("future", null, []),
        };

        var error = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(questions));

        Assert.Contains("not reached on every path", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SectionDestinationUsesTheFirstQuestionInTheEffectiveOrder()
    {
        var questions = new SurveyBranchLayoutQuestion[]
        {
            new("first", "section", []),
            new("second", "section", [], SurveyBranchDestination.Section("section")),
        };

        var error = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(questions));

        Assert.Contains("from 'second' to 'first' must go forward", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAnExplicitSelfEdge()
    {
        var error = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(
            [new("first", null, [new(Answered("first"), SurveyBranchDestination.Question("first"))])]));

        Assert.Contains("must go forward", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsAMissingDestinationAndAnUnreachableQuestion()
    {
        var missing = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(
            [new("first", null, [], SurveyBranchDestination.Section("missing"))]));
        Assert.Contains("destination 'missing' does not exist", missing.Message, StringComparison.Ordinal);

        var unreachable = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(
            [new("first", null, [], SurveyBranchDestination.Complete), new("second", null, [])]));
        Assert.Contains("Question 'second' is unreachable", unreachable.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RejectsDuplicateQuestionsAndSplitSectionIdentities()
    {
        var duplicate = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(
            [new("first", null, []), new("first", null, [])]));
        Assert.Contains("Question 'first' occurs twice", duplicate.Message, StringComparison.Ordinal);

        var split = Assert.Throws<ArgumentException>(() => SurveyBranchLayout.Validate(
            [new("first", "section", []), new("second", null, []), new("third", "section", [])]));
        Assert.Contains("Section 'section' is split", split.Message, StringComparison.Ordinal);
    }

    private static SurveyBranchCondition Answered(string key) =>
        SurveyBranchCondition.Compare(new SurveyField(key, "Question", SurveyFieldType.Boolean, false, []),
            SurveyBranchComparison.Equal, JsonSerializer.SerializeToElement(true));
}
