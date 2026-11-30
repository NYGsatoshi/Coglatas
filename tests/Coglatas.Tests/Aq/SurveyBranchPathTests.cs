using System.Text.Json;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

public sealed class SurveyBranchPathTests
{
    private static readonly SurveyField[] Fields =
    [
        new("routing", "Routing", SurveyFieldType.Boolean, true, []),
        new("early", "Early answer", SurveyFieldType.Boolean, true, []),
        new("section", "Section answer", SurveyFieldType.Boolean, true, []),
        new("last", "Last answer", SurveyFieldType.Boolean, true, []),
    ];

    private static readonly SurveyBranchLayoutQuestion[] Layout =
    [
        new("routing", "intro",
        [
            new(SurveyBranchCondition.Compare(Fields[0], SurveyBranchComparison.Equal, Boolean(true)),
                SurveyBranchDestination.Section("remaining")),
            new(SurveyBranchCondition.Compare(Fields[0], SurveyBranchComparison.IsPresent),
                SurveyBranchDestination.Question("early")),
        ]),
        new("early", "intro", [], SurveyBranchDestination.Complete),
        new("section", "remaining", []),
        new("last", "remaining", []),
    ];

    [Fact]
    public void OrderedRulesJumpToASectionAndRequireOnlyTheReachedQuestions()
    {
        var result = SurveyBranchPath.ValidateAnswers(Fields, Layout,
            new Dictionary<string, JsonElement> { ["routing"] = Boolean(true), ["section"] = Boolean(true), ["last"] = Boolean(false) });

        Assert.Null(result.Error);
        Assert.Equal(["routing", "section", "last"], result.ReachedFields);
    }

    [Fact]
    public void EarlyCompletionRejectsPreviouslyVisitedAnswersWhenTheRoutingAnswerChanges()
    {
        var answers = new Dictionary<string, JsonElement>
        {
            ["routing"] = Boolean(false), ["early"] = Boolean(true), ["section"] = Boolean(true)
        };

        var result = SurveyBranchPath.ValidateAnswers(Fields, Layout, answers);

        Assert.Equal(SurveyBranchAnswerError.OutsidePath, result.Error);
        Assert.Null(result.FieldKey);
        Assert.Equal(["routing", "early"], result.ReachedFields);
        answers.Remove("section");
        Assert.Null(SurveyBranchPath.ValidateAnswers(Fields, Layout, answers).Error);
    }

    [Fact]
    public void AReachedInvalidOrMissingAnswerIdentifiesItsPublishedField()
    {
        var answers = new Dictionary<string, JsonElement> { ["routing"] = Boolean(true) };
        var missing = SurveyBranchPath.ValidateAnswers(Fields, Layout, answers);
        Assert.Equal(SurveyBranchAnswerError.Required, missing.Error);
        Assert.Equal("section", missing.FieldKey);

        answers["section"] = JsonSerializer.SerializeToElement("invalid boolean");
        var invalid = SurveyBranchPath.ValidateAnswers(Fields, Layout, answers);
        Assert.Equal(SurveyBranchAnswerError.Invalid, invalid.Error);
        Assert.Equal("section", invalid.FieldKey);
        Assert.Equal(["routing", "section"], invalid.ReachedFields);
    }

    [Fact]
    public void RejectsUnknownAnswersByOrdinalIdentityRegardlessOfInputComparer()
    {
        var result = SurveyBranchPath.ValidateAnswers(Fields, Layout,
            new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase)
            {
                ["routing"] = Boolean(false), ["early"] = Boolean(false), ["LAST"] = Boolean(false)
            });

        Assert.Equal(SurveyBranchAnswerError.OutsidePath, result.Error);
        Assert.Null(result.FieldKey);
    }

    [Fact]
    public void AbsentOptionalAnswersCanTakeAConditionalRouteOrTheExplicitFallback()
    {
        SurveyField[] fields = [Fields[0] with { Required = false }, .. Fields[1..]];
        SurveyBranchLayoutQuestion[] layout =
        [
            Layout[0] with
            {
                Transitions = [new(SurveyBranchCondition.Compare(fields[0], SurveyBranchComparison.IsAbsent),
                    SurveyBranchDestination.Question("early"))],
                Fallback = SurveyBranchDestination.Section("remaining"),
            },
            .. Layout[1..]
        ];

        var absent = SurveyBranchPath.ValidateAnswers(fields, layout,
            new Dictionary<string, JsonElement> { ["early"] = Boolean(false) });
        Assert.Null(absent.Error);
        Assert.Equal(["routing", "early"], absent.ReachedFields);

        var present = SurveyBranchPath.ValidateAnswers(fields, layout,
            new Dictionary<string, JsonElement> { ["routing"] = Boolean(false), ["section"] = Boolean(false), ["last"] = Boolean(false) });
        Assert.Null(present.Error);
        Assert.Equal(["routing", "section", "last"], present.ReachedFields);
    }

    [Fact]
    public void ALayoutFromAnotherQuestionOrderOrWithABackwardJumpIsRejected()
    {
        var answers = new Dictionary<string, JsonElement> { ["routing"] = Boolean(true) };
        Assert.Throws<ArgumentException>(() => SurveyBranchPath.ValidateAnswers(
            [Fields[1], Fields[0], .. Fields[2..]], Layout, answers));
        Assert.Throws<ArgumentException>(() => SurveyBranchPath.ValidateAnswers(Fields,
        [
            .. Layout[..3],
            Layout[3] with { Fallback = SurveyBranchDestination.Question("routing") },
        ], answers));
    }

    [Fact]
    public void AConditionCompiledForADifferentDefinitionWithTheSameKeyIsRejected()
    {
        SurveyField[] fields = [Fields[0] with { Type = SurveyFieldType.Text }, .. Fields[1..]];

        var error = Assert.Throws<ArgumentException>(() =>
            SurveyBranchPath.ValidateAnswers(fields, Layout, new Dictionary<string, JsonElement>()));

        Assert.Contains("pinned field definition", error.Message, StringComparison.Ordinal);
    }

    private static JsonElement Boolean(bool value) => JsonSerializer.SerializeToElement(value);
}
