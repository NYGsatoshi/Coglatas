using System.Text;
using System.Text.Json;
using Coglatas.Application.Common;
using Coglatas.Application.Security.Redaction;
using Coglatas.Application.SurveyFeedback.Csv;
using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

public sealed class FeedbackCsvFormatterTests
{
    [Fact]
    public void DetailExcludesHiddenAnswersAndProtectsTextAtColumnBoundaries()
    {
        var submission = Submission();
        var visible = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "comment",
            "@review", SurveyFieldType.Text, "[]", JsonSerializer.Serialize(" \t=55,\"included\"\nnext"), 1, false);
        var hidden = visible with { Id = Guid.NewGuid(), ValueJson = "\"private comment\"", IsHidden = true };
        var number = visible with
        {
            Id = Guid.NewGuid(),
            FieldKey = "score",
            Label = "Score",
            FieldType = SurveyFieldType.Number,
            ValueJson = "-3"
        };

        var result = Format(new("detail", ["questionKey", "questionLabel", "answerValue"]),
            Snapshot([submission], [visible, hidden, number]));

        Assert.True(result.IsSuccess);
        Assert.Equal(Encoding.UTF8.GetPreamble(), result.Value!.Content[..3]);
        var csv = Encoding.UTF8.GetString(result.Value.Content);
        Assert.Contains("\"comment\",\"'@review\",\"' \t=55,\"\"included\"\"\nnext\"\r\n", csv);
        Assert.Contains("\"score\",\"Score\",\"-3\"\r\n", csv);
        Assert.DoesNotContain("private comment", csv);
    }

    [Fact]
    public void AggregateUsesPinnedLabelsAndOmitsIncompatibleQuestionVersions()
    {
        var first = Submission();
        var second = Submission();
        var options = JsonSerializer.Serialize(new[] { new SurveyOption("a", "+Selected") });
        var choice = new FeedbackCsvAnswer(Guid.NewGuid(), first.Id, Guid.NewGuid(), "stableChoice", "Common",
            SurveyFieldType.SingleChoice, options, "\"a\"", 1, false);
        var incompatible = new FeedbackCsvAnswer(Guid.NewGuid(), first.Id, Guid.NewGuid(), "changedQuestion", "Earlier",
            SurveyFieldType.Text, "[]", "\"first\"", 1, false);
        var alternate = incompatible with { Id = Guid.NewGuid(), SubmissionId = second.Id, FieldId = Guid.NewGuid(), Label = "Later" };

        var result = Format(new("aggregate",
                ["questionKey", "responseCount", "eligibleDenominator", "choiceLabel", "choiceCount"]),
            Snapshot([first, second], [choice, incompatible, alternate]));

        Assert.True(result.IsSuccess);
        var csv = Encoding.UTF8.GetString(result.Value!.Content);
        Assert.Contains("\"stableChoice\",\"2\",\"1\",\"'+Selected\",\"1\"\r\n", csv);
        Assert.DoesNotContain("changedQuestion", csv);
        Assert.DoesNotContain("first", csv);
    }

    [Fact]
    public void CompatibleCorrectionCombinesAggregateWhileDetailKeepsHistoricalLabels()
    {
        var first = Submission();
        var second = Submission();
        var original = new FeedbackCsvAnswer(Guid.NewGuid(), first.Id, Guid.NewGuid(), "score", "Original score",
            SurveyFieldType.Number, "[]", "2", 1, false);
        var correction = original with
        {
            Id = Guid.NewGuid(), SubmissionId = second.Id, FieldId = Guid.NewGuid(),
            Label = "Corrected score", ValueJson = "4", CompatibilityRootFieldId = original.FieldId
        };
        var source = Snapshot([first, second], [original, correction]);
        var aggregate = Format(new("aggregate", ["questionLabel", "eligibleDenominator", "numericMean"]), source);
        var detail = Format(new("detail", ["questionLabel", "answerValue"]), source);

        Assert.True(aggregate.IsSuccess);
        Assert.True(detail.IsSuccess);
        Assert.Contains("\"Original score\",\"2\",\"3\"\r\n", Encoding.UTF8.GetString(aggregate.Value!.Content));
        Assert.Contains("\"Original score\",\"2\"\r\n", Encoding.UTF8.GetString(detail.Value!.Content));
        Assert.Contains("\"Corrected score\",\"4\"\r\n", Encoding.UTF8.GetString(detail.Value.Content));
    }

    [Fact]
    public void AggregateMeanKeepsInvariantFixedPointForTinyDecimalValues()
    {
        var first = Submission();
        var second = Submission();
        var original = new FeedbackCsvAnswer(Guid.NewGuid(), first.Id, Guid.NewGuid(), "precise", "Precise score",
            SurveyFieldType.Number, "[]", "1e-28", 1, false);
        var other = original with { Id = Guid.NewGuid(), SubmissionId = second.Id, ValueJson = "3e-28" };

        var result = Format(new("aggregate", ["numericMean"]), Snapshot([first, second], [original, other]));

        Assert.True(result.IsSuccess);
        Assert.Equal("\uFEFF\"numericMean\"\r\n\"0.0000000000000000000000000002\"\r\n", Encoding.UTF8.GetString(result.Value!.Content));
    }

    [Fact]
    public void PermissionSensitiveColumnsAndTotalBoundsFailClosed()
    {
        var restricted = Format(new("detail", ["respondentName"]), Snapshot([], []));
        Assert.Equal("RestrictedFieldDenied", restricted.ErrorDetail!.Code);

        var submission = Submission();
        var largeAnswer = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "text", "Text",
            SurveyFieldType.Text, "[]", JsonSerializer.Serialize(new string('x', 2 * 1024 * 1024)), 1, false);
        var oversized = Format(new("detail", ["answerValue"]), Snapshot([submission], [largeAnswer]));
        Assert.Equal("ExportTooLarge", oversized.ErrorDetail!.Code);
        Assert.Null(oversized.Value);
    }

    [Fact]
    public void SourceFingerprintChangesAcrossStopAndVisibilityEpochsEvenForUnchangedBytes()
    {
        var submission = Submission();
        var target = new FeedbackCsvTarget(Guid.NewGuid(), 1, false);
        var answer = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "comment", "Text",
            SurveyFieldType.Text, "[]", "\"visible text\"", 1, false);
        var snapshot = Snapshot([submission], [answer]) with { Targets = [target] };
        var request = new FeedbackCsvRequest("detail", ["questionKey"]);

        var earlier = Format(request, snapshot).Value!;
        var stoppedAndReopened = Format(request,
            snapshot with { EventSettingsVersion = snapshot.EventSettingsVersion + 2 }).Value!;
        var hiddenAndRestored = Format(request,
            snapshot with { Answers = [answer with { VisibilityVersionNo = 3 }] }).Value!;

        Assert.Equal(earlier.Content, stoppedAndReopened.Content);
        Assert.Equal(earlier.Content, hiddenAndRestored.Content);
        Assert.NotEqual(earlier.SourceDigest, stoppedAndReopened.SourceDigest);
        Assert.NotEqual(earlier.SourceDigest, hiddenAndRestored.SourceDigest);
    }

    [Fact]
    public void JsonDetailPreservesTypedHistoricalCellsAndOmitsHiddenAnswers()
    {
        var submission = Submission();
        var text = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "comment", "当時の質問",
            SurveyFieldType.Text, "[]", JsonSerializer.Serialize("=日本語の回答"), 1, false);
        var hidden = text with { Id = Guid.NewGuid(), IsHidden = true, ValueJson = "\"Hidden text\"" };
        var number = text with { Id = Guid.NewGuid(), FieldKey = "rating", FieldType = SurveyFieldType.Number, ValueJson = "3.5" };
        var flag = text with { Id = Guid.NewGuid(), FieldKey = "done", FieldType = SurveyFieldType.Boolean, ValueJson = "false" };
        var choices = text with { Id = Guid.NewGuid(), FieldKey = "choices", FieldType = SurveyFieldType.MultipleChoice, ValueJson = "[\"first\",\"second\"]" };
        var source = Snapshot([submission], [text, hidden, number, flag, choices]);
        var request = new FeedbackCsvRequest("detail", ["questionLabel", "answerValue"]);

        var result = Format(request, source, FeedbackExportFormat.Json);
        var csv = Format(request, source);

        Assert.True(result.IsSuccess);
        Assert.Equal(csv.Value!.SourceDigest, result.Value!.SourceDigest);
        using var document = JsonDocument.Parse(result.Value.Content);
        var json = document.RootElement;
        Assert.Equal(1, json.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("detail", json.GetProperty("mode").GetString());
        Assert.Equal("UTC", json.GetProperty("timeZone").GetString());
        Assert.Equal(["questionLabel", "answerValue"], json.GetProperty("columns").EnumerateArray()
            .Select(item => item.GetString()));
        var rows = json.GetProperty("rows");
        Assert.Equal(4, rows.GetArrayLength());
        Assert.Equal("当時の質問", rows[0].GetProperty("questionLabel").GetString());
        Assert.Equal("=日本語の回答", rows[0].GetProperty("answerValue").GetString());
        Assert.Equal(3.5m, rows[1].GetProperty("answerValue").GetDecimal());
        Assert.False(rows[2].GetProperty("answerValue").GetBoolean());
        Assert.Equal(["first", "second"], rows[3].GetProperty("answerValue").EnumerateArray().Select(item => item.GetString()));
        Assert.All(rows.EnumerateArray(), row =>
            Assert.Equal(["questionLabel", "answerValue"], row.EnumerateObject().Select(property => property.Name)));
    }

    [Fact]
    public void JsonAggregateRepresentsEmptyCountersAndMissingCells()
    {
        var result = Format(new("aggregate", ["responseCount", "numericMean"]),
            Snapshot([], []), FeedbackExportFormat.Json);

        Assert.True(result.IsSuccess);
        using var document = JsonDocument.Parse(result.Value!.Content);
        var row = Assert.Single(document.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal(0, row.GetProperty("responseCount").GetInt64());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("numericMean").ValueKind);
    }

    [Fact]
    public void JsonEnforcesIdentityAndPackageBoundsIndependentlyOfCsv()
    {
        var denied = Format(new("detail", ["respondentName"]), Snapshot([], []), FeedbackExportFormat.Json);
        Assert.Equal("RestrictedFieldDenied", denied.ErrorDetail!.Code);

        var submission = Submission();
        var answer = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "text", "Text",
            SurveyFieldType.Text, "[]", JsonSerializer.Serialize(new string('表', 400_000)), 1, false);
        var snapshot = Snapshot([submission], [answer]);
        var request = new FeedbackCsvRequest("detail", ["answerValue"]);

        Assert.True(Format(request, snapshot).IsSuccess);
        var oversized = Format(request, snapshot, FeedbackExportFormat.Json);
        Assert.Equal("ExportTooLarge", oversized.ErrorDetail!.Code);
        Assert.Null(oversized.Value);
    }

    private static Result<FeedbackCsvFile> Format(
        FeedbackCsvRequest request, FeedbackCsvSnapshot source, FeedbackExportFormat format = FeedbackExportFormat.Csv) =>
        FeedbackCsvFormatter.Format(request, source, new CanonicalRedactionService(),
            new AuthorizationContext(Guid.NewGuid(), Guid.NewGuid(), "SurveyFeedback", RedactionPurpose.ExportBuild,
                "request-test", RedactionAuthorizationState.Allowed, FieldAccessPolicySnapshot.ThroughConfidential), format);

    private static FeedbackCsvSubmission Submission() => new(Guid.NewGuid(), DateTimeOffset.UnixEpoch, 1);

    private static FeedbackCsvSnapshot Snapshot(
        IReadOnlyList<FeedbackCsvSubmission> submissions, IReadOnlyList<FeedbackCsvAnswer> answers) =>
        new(1, 1, 1, [], submissions, answers);
}
