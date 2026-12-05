using System.Text.Json;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

public sealed class SurveyBranchConditionTests
{
    [Fact]
    public void LogicalGroupsRejectEmptyAndNullConditions()
    {
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.All());
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Any([null]));
    }

    [Fact]
    public void NumericComparisonUsesDecimalAndAllowsAnUnalignedThreshold()
    {
        var field = Field("rating", SurveyFieldType.Scale, new SurveyFieldConstraints(Minimum: 1, Maximum: 5, Step: 0.5m));
        var greater = SurveyBranchCondition.Compare(field, SurveyBranchComparison.GreaterThan, Json("2.2"));
        var atMost = SurveyBranchCondition.Compare(field, SurveyBranchComparison.AtMost, Json("2.5"));
        var answers = new Dictionary<string, JsonElement> { ["rating"] = Json("2.5") };

        Assert.True(SurveyBranchCondition.All(greater, atMost).Matches(Reached("rating"), answers));

        answers["rating"] = Json("2.2");
        Assert.Throws<ArgumentException>(() => greater.Matches(Reached("rating"), answers));
    }

    [Fact]
    public void AbsenceOnlyMatchesReachedQuestionsWithoutAnAnswer()
    {
        var field = Field("consent", SurveyFieldType.Boolean);
        var absent = SurveyBranchCondition.Compare(field, SurveyBranchComparison.IsAbsent);
        var present = SurveyBranchCondition.Compare(field, SurveyBranchComparison.IsPresent);
        var notTrue = SurveyBranchCondition.Compare(field, SurveyBranchComparison.NotEqual, Json("true"));
        var answers = new Dictionary<string, JsonElement>();

        Assert.Throws<InvalidOperationException>(() => absent.Matches(Reached(), answers));
        Assert.True(absent.Matches(Reached("consent"), answers));
        Assert.False(notTrue.Matches(Reached("consent"), answers));
        answers["consent"] = Json("null");
        Assert.True(absent.Matches(Reached("consent"), answers));
        answers["consent"] = Json("false");
        Assert.False(absent.Matches(Reached("consent"), answers));
        Assert.True(present.Matches(Reached("consent"), answers));
        Assert.True(notTrue.Matches(Reached("consent"), answers));
    }

    [Fact]
    public void ReachedBlankResponsesMatchAbsenceWithoutMakingTypedZeroMissing()
    {
        var text = SurveyBranchCondition.Compare(Field("comment", SurveyFieldType.Text), SurveyBranchComparison.IsAbsent);
        var field = new SurveyField("choice", "Question", SurveyFieldType.MultipleChoice, false, [new("first", "First")]);
        var choices = SurveyBranchCondition.Compare(field, SurveyBranchComparison.IsAbsent);
        var number = SurveyBranchCondition.Compare(Field("count", SurveyFieldType.Number), SurveyBranchComparison.IsPresent);
        var all = SurveyBranchCondition.All(text, choices, number);
        var answers = new Dictionary<string, JsonElement>
        {
            ["comment"] = Json("\"   \""),
            ["choice"] = Json("[]"),
            ["count"] = Json("0"),
        };
        Assert.True(all.Matches(Reached("comment", "choice", "count"), answers));
        answers["count"] = Json("\"\"");
        Assert.Throws<ArgumentException>(() => all.Matches(Reached("comment", "choice", "count"), answers));
    }

    [Fact]
    public void NestedGroupsTrackEveryDependencyBeforeEvaluating()
    {
        var first = SurveyBranchCondition.Compare(Field("flag", SurveyFieldType.Boolean),
            SurveyBranchComparison.Equal, Json("true"));
        var missing = SurveyBranchCondition.Compare(Field("comment", SurveyFieldType.Text), SurveyBranchComparison.IsAbsent);
        var second = SurveyBranchCondition.Compare(Field("count", SurveyFieldType.Number),
            SurveyBranchComparison.AtLeast, Json("0"));
        var operands = new[] { first, SurveyBranchCondition.All(missing, second) };
        var fork = SurveyBranchCondition.Any(operands);
        operands[0] = second;
        var answers = new Dictionary<string, JsonElement> { ["flag"] = Json("true"), ["count"] = Json("0") };
        Assert.Equal(["flag", "comment", "count"], fork.Dependencies);

        Assert.Throws<InvalidOperationException>(() => fork.Matches(Reached("flag", "count"), answers));
        Assert.True(fork.Matches(Reached("flag", "comment", "count"), answers));
        answers["flag"] = Json("false");
        Assert.True(fork.Matches(Reached("flag", "comment", "count"), answers));
        answers["comment"] = Json("\"given\"");
        Assert.False(fork.Matches(Reached("flag", "comment", "count"), answers));
    }

    [Theory]
    [InlineData(SurveyFieldType.SingleChoice, "\"first\"")]
    [InlineData(SurveyFieldType.MultipleChoice, "[\"second\",\"first\"]")]
    public void OptionMembershipPinsOptionKeysAndOperandLifetime(SurveyFieldType fieldType, string answer)
    {
        var options = new List<SurveyOption> { new("first", "Same label"), new("second", "Same label") };
        var field = new SurveyField("choice", "Question", fieldType, false, options);
        SurveyBranchCondition compiled;
        using (var document = JsonDocument.Parse("\"first\""))
        {
            compiled = SurveyBranchCondition.Compare(field, SurveyBranchComparison.ContainsOption, document.RootElement);
        }
        options.Clear();

        Assert.True(compiled.Matches(Reached("choice"), new Dictionary<string, JsonElement> { ["choice"] = Json(answer) }));
    }

    [Fact]
    public void CompilationRejectsUnsupportedOperatorsAndMismatchedOperands()
    {
        var text = Field("message", SurveyFieldType.Text);
        var date = Field("day", SurveyFieldType.Date);
        var choice = new SurveyField("choice", "Question", SurveyFieldType.SingleChoice, false, [new("first", "First")]);

        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Compare(text, SurveyBranchComparison.LessThan, Json("\"z\"")));
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Compare(text, SurveyBranchComparison.Equal, Json("10")));
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Compare(text, SurveyBranchComparison.Equal, Json("\" \"")));
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Compare(text, SurveyBranchComparison.IsPresent, Json("null")));
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Compare(date, SurveyBranchComparison.Equal, Json("\"2026-2-1\"")));
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Compare(choice, SurveyBranchComparison.ContainsOption, Json("\"First\"")));
        Assert.Throws<ArgumentOutOfRangeException>(() => SurveyBranchCondition.Compare(text, (SurveyBranchComparison)999));
        Assert.Throws<ArgumentException>(() => SurveyBranchCondition.Any());
    }

    private static SurveyField Field(string key, SurveyFieldType type, SurveyFieldConstraints? constraints = null) =>
        new(key, "Question", type, false, [], constraints);

    private static JsonElement Json(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }

    private static HashSet<string> Reached(params string[] keys) => new(keys, StringComparer.Ordinal);
}
