using System.Text.Json;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

public sealed class SurveyBranchSnapshotTests
{
    private const string Metadata = """
        {
          "version": 1,
          "questions": [
            {"fieldKey":"rating","transitions":[
              {"condition":{"kind":"comparison","fieldKey":"rating","comparison":"atLeast","operand":3.00},
               "destination":{"kind":"complete"}}
            ]},
            {"fieldKey":"details","sectionKey":"more","transitions":[]}
          ]
        }
        """;
    private const string Common = """[{"fieldKey":"rating","label":"Rating","type":"number","required":true,"options":[]}]""";
    private const string Additional = """[{"fieldKey":"details","label":"Details","type":"text","required":true,"options":[]}]""";

    [Theory]
    [InlineData("[]", "[]", "adb346577a53f48e0f0847b045d4b8a94a207400e9804a38aeba234d4740cd2c")]
    [InlineData("[{\"label\":\"旧版\"}]", "[ ]", "8b9d6e6f950b37be5f6c68e264a5184acf52191f0113f437969f470e7a76152f")]
    public void PreservesLegacyDigestBytes(string common, string additional, string expected) =>
        Assert.Equal(expected, PublishedSurveySchema.ComputeDigest(common, additional));

    [Fact]
    public void NormalizesMetadataAndBindsOrderedRulesToASeparateDigest()
    {
        var fields = PublishedSurveySchema.ReadFields(Common, Additional);
        var original = SurveyBranchSnapshot.Read(Metadata, fields);
        var roundTrip = SurveyBranchSnapshot.Read(original.Json, fields);
        var equivalent = SurveyBranchSnapshot.Read(Metadata.Replace("3.00", "30e-1", StringComparison.Ordinal), fields);
        var changed = SurveyBranchSnapshot.Read(Metadata.Replace("3.00", "4", StringComparison.Ordinal), fields);

        Assert.Equal(original.Json, roundTrip.Json);
        Assert.Equal(original.Json, equivalent.Json);
        var digest = PublishedSurveySchema.ComputeDigest(Common, Additional, original);
        Assert.Equal(digest, PublishedSurveySchema.ComputeDigest(Common, Additional, equivalent));
        Assert.NotEqual(digest, PublishedSurveySchema.ComputeDigest(Common, Additional, changed));
        Assert.NotEqual(digest, PublishedSurveySchema.ComputeDigest(Common, Additional));
        Assert.Throws<ArgumentException>(() =>
            PublishedSurveySchema.ComputeDigest(Common.Replace("Rating", "Updated rating", StringComparison.Ordinal), Additional, original));
    }

    [Fact]
    public void ReplaysTheValidatedPathFromImmutablePublishedFields()
    {
        var fields = PublishedSurveySchema.ReadFields(Common, Additional).ToArray();
        var compiled = SurveyBranchSnapshot.Read(Metadata, fields);
        fields[0] = fields[0] with { Type = SurveyFieldType.Text };
        var answers = new Dictionary<string, JsonElement> { ["rating"] = JsonSerializer.SerializeToElement(4) };

        Assert.Null(compiled.ValidateAnswers(answers).Error);
        answers["details"] = JsonSerializer.SerializeToElement("outside");
        Assert.Equal(SurveyBranchAnswerError.OutsidePath, compiled.ValidateAnswers(answers).Error);
        answers["rating"] = JsonSerializer.SerializeToElement(2);
        Assert.Null(compiled.ValidateAnswers(answers).Error);
    }

    [Fact]
    public void VerifiesStoredRoundTripsBeforeReturningTheCompiledRules()
    {
        var fields = PublishedSurveySchema.ReadFields(Common, Additional);
        var published = SurveyBranchSnapshot.Read(Metadata, fields);
        var digest = PublishedSurveySchema.ComputeDigest(Common, Additional, published);
        var restored = PublishedSurveySchema.ReadBranchSnapshot(Common, Additional,
            Metadata.Replace("3.00", "30e-1", StringComparison.Ordinal), digest);

        Assert.NotNull(restored);
        Assert.Equal(published.Json, restored.Json);
        var answers = new Dictionary<string, JsonElement> { ["rating"] = JsonSerializer.SerializeToElement(3) };
        Assert.Equal(["rating"], restored.ValidateAnswers(answers).ReachedFields);
        Assert.Null(restored.ValidateAnswers(answers).Error);
    }

    [Fact]
    public void VerifiesLegacyWithoutBranchMetadataAndRejectsEitherDigestDowngrade()
    {
        var branches = SurveyBranchSnapshot.Read(Metadata, PublishedSurveySchema.ReadFields(Common, Additional));
        var legacy = PublishedSurveySchema.ComputeDigest(Common, Additional);
        var branched = PublishedSurveySchema.ComputeDigest(Common, Additional, branches);

        Assert.Null(PublishedSurveySchema.ReadBranchSnapshot(Common, Additional, null, legacy));
        Assert.Throws<InvalidOperationException>(() =>
            PublishedSurveySchema.ReadBranchSnapshot(Common, Additional, null, branched));
        Assert.Throws<InvalidOperationException>(() =>
            PublishedSurveySchema.ReadBranchSnapshot(Common, Additional, branches.Json, legacy));
    }

    [Fact]
    public void RejectsCorruptStoredRulesAndMismatchedFieldBytes()
    {
        var branches = SurveyBranchSnapshot.Read(Metadata, PublishedSurveySchema.ReadFields(Common, Additional));
        var digest = PublishedSurveySchema.ComputeDigest(Common, Additional, branches);

        Assert.Throws<InvalidOperationException>(() => PublishedSurveySchema.ReadBranchSnapshot(Common, Additional,
            Metadata.Replace("3.00", "4", StringComparison.Ordinal), digest));
        Assert.Throws<InvalidOperationException>(() => PublishedSurveySchema.ReadBranchSnapshot(
            Common.Replace("Rating", "Another label", StringComparison.Ordinal), Additional, branches.Json, digest));
        Assert.Throws<InvalidOperationException>(() =>
            PublishedSurveySchema.ReadBranchSnapshot(Common, Additional + " ", branches.Json, digest));
        Assert.Throws<JsonException>(() =>
            PublishedSurveySchema.ReadBranchSnapshot(Common, Additional, "{", digest));
    }

    [Theory]
    [InlineData("\"version\": 1", "\"version\": 2", typeof(ArgumentException))]
    [InlineData("\"fieldKey\":\"details\"", "\"fieldKey\":\"rating\"", typeof(ArgumentException))]
    [InlineData("\"comparison\":\"atLeast\"", "\"comparison\":\"script\"", typeof(JsonException))]
    [InlineData("\"operand\":3.00", "\"operand\":[]", typeof(ArgumentException))]
    [InlineData("\"kind\":\"complete\"", "\"kind\":\"question\",\"key\":\"rating\"", typeof(ArgumentException))]
    public void RejectsInvalidVersionDefinitionsAndGraphs(string oldValue, string newValue, Type exceptionType)
    {
        var fields = PublishedSurveySchema.ReadFields(Common, Additional);
        Assert.Throws(exceptionType, () => SurveyBranchSnapshot.Read(
            Metadata.Replace(oldValue, newValue, StringComparison.Ordinal), fields));
    }

    [Fact]
    public void RejectsDuplicateUnknownAndOversizeJsonBeforeCompilation()
    {
        var fields = PublishedSurveySchema.ReadFields(Common, Additional);
        Assert.Throws<JsonException>(() => SurveyBranchSnapshot.Read(
            Metadata.Replace("\"version\": 1", "\"version\": 1,\"version\": 1", StringComparison.Ordinal), fields));
        Assert.Throws<JsonException>(() => SurveyBranchSnapshot.Read(
            Metadata.Replace("\"version\": 1", "\"version\": 1,\"extra\":true", StringComparison.Ordinal), fields));
        Assert.Throws<ArgumentException>(() => SurveyBranchSnapshot.Read(Metadata + new string(' ', 64 * 1024), fields));
    }

    [Fact]
    public void AcceptsDisjointNumericBoundsAndPreservesTheirRuntimeResults()
    {
        var snapshot = ReadOutgoing("""
            {"kind":"comparison","fieldKey":"rating","comparison":"lessThan","operand":3}
            """, """
            {"kind":"comparison","fieldKey":"rating","comparison":"atLeast","operand":3.00}
            """);

        Assert.Null(ValidateRating(snapshot, 2).Error);
        Assert.Equal(["prior", "rating"], ValidateRating(snapshot, 2).ReachedFields);
        Assert.Equal(SurveyBranchAnswerError.Required, ValidateRating(snapshot, 3).Error);
        Assert.Equal(["prior", "rating", "details"], ValidateRating(snapshot, 3).ReachedFields);
    }

    [Fact]
    public void RejectsOverlappingBoundariesWithTheSourceAndRulePositions()
    {
        var error = Assert.Throws<ArgumentException>(() => ReadOutgoing("""
            {"kind":"comparison","fieldKey":"rating","comparison":"atMost","operand":3}
            """, """
            {"kind":"comparison","fieldKey":"rating","comparison":"atLeast","operand":3.00}
            """));

        Assert.Contains("Transitions 1 and 2 for 'rating' are not provably disjoint", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void SupportsProofThroughAllAlternativesOfAnOrAndOneConflictingConjunct()
    {
        var snapshot = ReadOutgoing("""
            {"kind":"any","children":[
              {"kind":"comparison","fieldKey":"rating","comparison":"equal","operand":1},
              {"kind":"comparison","fieldKey":"rating","comparison":"equal","operand":2}
            ]}
            """, """
            {"kind":"all","children":[
              {"kind":"comparison","fieldKey":"prior","comparison":"isPresent"},
              {"kind":"comparison","fieldKey":"rating","comparison":"greaterThan","operand":2}
            ]}
            """);

        Assert.Null(ValidateRating(snapshot, 1).Error);
        Assert.Equal(["prior", "rating", "details"], ValidateRating(snapshot, 4).ReachedFields);
    }

    [Fact]
    public void AcceptsExplicitAbsenceAndPresenceAsDisjoint()
    {
        var snapshot = ReadOutgoing("""
            {"kind":"comparison","fieldKey":"prior","comparison":"isAbsent"}
            """, """
            {"kind":"comparison","fieldKey":"prior","comparison":"isPresent"}
            """);
        Assert.Null(ValidateRating(snapshot, 3).Error);
    }

    [Fact]
    public void RejectsRulesOnDifferentFieldsWhenTheConditionsCanShareAnAnswerSet()
    {
        Assert.Throws<ArgumentException>(() => ReadOutgoing("""
            {"kind":"comparison","fieldKey":"rating","comparison":"atLeast","operand":1}
            """, """
            {"kind":"comparison","fieldKey":"prior","comparison":"isPresent"}
            """));
    }

    [Fact]
    public void RejectsUnprovedDisjointnessEvenWhenAConjunctionMayBeImpossible()
    {
        Assert.Throws<ArgumentException>(() => ReadOutgoing("""
            {"kind":"all","children":[
              {"kind":"comparison","fieldKey":"rating","comparison":"lessThan","operand":1},
              {"kind":"comparison","fieldKey":"rating","comparison":"atLeast","operand":1}
            ]}
            """, """
            {"kind":"comparison","fieldKey":"rating","comparison":"isPresent"}
            """));
    }

    [Theory]
    [InlineData(SurveyFieldType.SingleChoice, true)]
    [InlineData(SurveyFieldType.MultipleChoice, false)]
    public void DistinguishesSingleChoiceAndMultipleChoiceMembership(SurveyFieldType type, bool isDisjoint)
    {
        var snapshot = """
            {"version":1,"questions":[
              {"fieldKey":"options","transitions":[
                {"condition":{"kind":"comparison","fieldKey":"options","comparison":"containsOption","operand":"a"},
                 "destination":{"kind":"complete"}},
                {"condition":{"kind":"comparison","fieldKey":"options","comparison":"containsOption","operand":"b"},
                 "destination":{"kind":"complete"}}
              ]}
            ]}
            """;
        SurveyField[] fields = [new("options", "Options", type, true, [new("a", "A"), new("b", "B")])];

        if (isDisjoint)
            Assert.NotNull(SurveyBranchSnapshot.Read(snapshot, fields));
        else
            Assert.Throws<ArgumentException>(() => SurveyBranchSnapshot.Read(snapshot, fields));
    }

    private static SurveyBranchSnapshot ReadOutgoing(string first, string second) =>
        SurveyBranchSnapshot.Read($$$"""
            {"version":1,"questions":[
              {"fieldKey":"prior","transitions":[]},
              {"fieldKey":"rating","transitions":[
                {"condition":{{{first}}},"destination":{"kind":"complete"}},
                {"condition":{{{second}}},"destination":{"kind":"question","key":"details"}}
              ]},
              {"fieldKey":"details","transitions":[]}
            ]}
            """, [new("prior", "Prior", SurveyFieldType.Boolean, false, []),
            .. PublishedSurveySchema.ReadFields(Common, Additional)]);

    private static SurveyBranchPathResult ValidateRating(SurveyBranchSnapshot snapshot, int rating) =>
        snapshot.ValidateAnswers(new Dictionary<string, JsonElement> { ["rating"] = JsonSerializer.SerializeToElement(rating) });
}
