using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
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
        Assert.Contains("\"Corrected score / Original score\",\"2\",\"3\"\r\n", Encoding.UTF8.GetString(aggregate.Value!.Content));
        Assert.Contains("\"Original score\",\"2\"\r\n", Encoding.UTF8.GetString(detail.Value!.Content));
        Assert.Contains("\"Corrected score\",\"4\"\r\n", Encoding.UTF8.GetString(detail.Value.Content));
    }

    [Fact]
    public void AggregateExportUsesAllVisiblePinnedChoiceLabelsAcrossCompatibleVersions()
    {
        var first = Submission();
        var second = Submission();
        var original = new FeedbackCsvAnswer(Guid.NewGuid(), first.Id, Guid.NewGuid(), "reaction", "Reaction",
            SurveyFieldType.SingleChoice, JsonSerializer.Serialize(new[] { new SurveyOption("like", "旧ラベル") }),
            "\"like\"", 1, false);
        var revised = original with
        {
            Id = Guid.NewGuid(), SubmissionId = second.Id, FieldId = Guid.NewGuid(),
            CompatibilityRootFieldId = original.FieldId,
            OptionsJson = JsonSerializer.Serialize(new[] { new SurveyOption("like", "=新ラベル") })
        };
        var hidden = revised with
        {
            Id = Guid.NewGuid(), IsHidden = true,
            OptionsJson = JsonSerializer.Serialize(new[] { new SurveyOption("like", "Hidden label") })
        };
        var source = Snapshot([first, second], [revised, hidden, original]);
        var request = new FeedbackCsvRequest("aggregate", ["choiceLabel", "choiceCount", "eligibleDenominator"]);

        var csv = Format(request, source).Value!;
        var json = Format(request, source, FeedbackExportFormat.Json).Value!;
        var xlsx = Format(request, source, FeedbackExportFormat.Xlsx).Value!;

        Assert.Contains("\"'=新ラベル / 旧ラベル\",\"2\",\"2\"\r\n", Encoding.UTF8.GetString(csv.Content));
        Assert.Equal(csv.SourceDigest, json.SourceDigest);
        Assert.Equal(csv.SourceDigest, xlsx.SourceDigest);
        using var document = JsonDocument.Parse(json.Content);
        var row = Assert.Single(document.RootElement.GetProperty("rows").EnumerateArray());
        Assert.Equal("=新ラベル / 旧ラベル", row.GetProperty("choiceLabel").GetString());
        using var workbookBytes = new MemoryStream(xlsx.Content);
        using var workbook = new ZipArchive(workbookBytes);
        using var sheet = workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var worksheet = XDocument.Load(sheet);
        XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var labelCell = Assert.Single(worksheet.Descendants(x + "c"), cell => cell.Attribute("r")?.Value == "A2");
        Assert.Equal("inlineStr", labelCell.Attribute("t")?.Value);
        Assert.Equal("=新ラベル / 旧ラベル", labelCell.Value);
        Assert.Empty(worksheet.Descendants(x + "f"));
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

    [Fact]
    public void XlsxUsesLiteralTextAndRetainsExactValuesBeyondSpreadsheetPrecision()
    {
        var submission = Submission();
        var text = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "text", "Historical",
            SurveyFieldType.Text, "[]", JsonSerializer.Serialize("=検証（日本語）"), 1, false);
        var number = text with { Id = Guid.NewGuid(), FieldType = SurveyFieldType.Number, ValueJson = "3.5" };
        var precise = number with { Id = Guid.NewGuid(), ValueJson = "79228162514264337593543950335" };
        var flag = text with { Id = Guid.NewGuid(), FieldType = SurveyFieldType.Boolean, ValueJson = "true" };
        var escaped = text with { Id = Guid.NewGuid(), ValueJson = JsonSerializer.Serialize("_x0041_\u0001福😀") };
        var hidden = text with { Id = Guid.NewGuid(), IsHidden = true, ValueJson = "\"Hidden answer\"" };
        var source = Snapshot([submission], [text, number, precise, flag, escaped, hidden]);
        var request = new FeedbackCsvRequest("detail", ["questionLabel", "answerValue"]);

        var xlsx = Format(request, source, FeedbackExportFormat.Xlsx);
        var csv = Format(request, source);

        Assert.True(xlsx.IsSuccess);
        Assert.Equal(csv.Value!.SourceDigest, xlsx.Value!.SourceDigest);
        using var bytes = new MemoryStream(xlsx.Value.Content);
        using var workbook = new ZipArchive(bytes);
        using var manifest = workbook.GetEntry("[Content_Types].xml")!.Open();
        XNamespace manifestNamespace = "http://schemas.openxmlformats.org/package/2006/content-types";
        Assert.Contains(XDocument.Load(manifest).Descendants(manifestNamespace + "Override"), item =>
            item.Attribute("PartName")?.Value == "/xl/workbook.xml" &&
            item.Attribute("ContentType")?.Value == "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        Assert.NotNull(workbook.GetEntry("_rels/.rels"));
        Assert.NotNull(workbook.GetEntry("xl/_rels/workbook.xml.rels"));
        Assert.NotNull(workbook.GetEntry("xl/workbook.xml"));
        using var sheet = workbook.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        var document = XDocument.Load(sheet);
        XNamespace x = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        Assert.Empty(document.Descendants(x + "f"));
        Assert.DoesNotContain("Hidden answer", document.ToString());
        var cells = document.Descendants(x + "c").ToDictionary(cell => cell.Attribute("r")!.Value);
        Assert.Equal("answerValue", cells["B1"].Value);
        Assert.Equal("inlineStr", cells["B2"].Attribute("t")?.Value);
        Assert.Equal("=検証（日本語）", cells["B2"].Value);
        Assert.Equal("3.5", cells["B3"].Element(x + "v")?.Value);
        Assert.Equal("inlineStr", cells["B4"].Attribute("t")?.Value);
        Assert.Equal("79228162514264337593543950335", cells["B4"].Value);
        Assert.Equal("b", cells["B5"].Attribute("t")?.Value);
        Assert.Equal("1", cells["B5"].Element(x + "v")?.Value);
        Assert.Equal("_x005F_x0041__x0001_福😀", cells["B6"].Value);
    }

    [Fact]
    public void XlsxRejectsCellsBeyondSpreadsheetBounds()
    {
        var submission = Submission();
        var answer = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "text", "Text",
            SurveyFieldType.Text, "[]", JsonSerializer.Serialize(new string('a', 32_768)), 1, false);
        var request = new FeedbackCsvRequest("detail", ["answerValue"]);
        var snapshot = Snapshot([submission], [answer]);

        Assert.True(Format(request, snapshot).IsSuccess);
        var rejected = Format(request, snapshot, FeedbackExportFormat.Xlsx);
        Assert.Equal("ExportTooLarge", rejected.ErrorDetail!.Code);
        Assert.Null(rejected.Value);
    }

    [Fact]
    public void PdfWrapsLongJapaneseFeedbackAcrossPagesAndOmitsHiddenText()
    {
        var submission = Submission();
        var answer = "=検証" + new string('表', 2_600) + "末尾";
        var visible = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "comment", "公開時の質問",
            SurveyFieldType.Text, "[]", JsonSerializer.Serialize(answer), 1, false);
        var hidden = visible with { Id = Guid.NewGuid(), IsHidden = true, ValueJson = "\"Hidden answer\"" };
        var source = Snapshot([submission], [visible, hidden]);
        var request = new FeedbackCsvRequest("detail", ["questionLabel", "answerValue"]);

        var result = Format(request, source, FeedbackExportFormat.Pdf);

        Assert.True(result.IsSuccess);
        Assert.Equal(Format(request, source).Value!.SourceDigest, result.Value!.SourceDigest);
        var document = Encoding.ASCII.GetString(result.Value.Content);
        Assert.StartsWith("%PDF-1.4", document);
        Assert.EndsWith("%%EOF\n", document);
        Assert.Contains("/Count 2", document);
        Assert.Contains("/FontDescriptor 5 0 R", document);
        Assert.Contains("5 0 obj\n<< /Type /FontDescriptor /FontName /HeiseiKakuGo-W5", document);
        var text = PdfText(document).ToArray();
        Assert.Contains("公開時の質問", text);
        Assert.DoesNotContain("Hidden answer", text);
        Assert.Equal(answer, string.Concat(text.Where(line => line.Contains('表'))));
    }

    [Fact]
    public void PdfDistinguishesEmptyDataAndMissingCellsAndRejectsRestrictedOrOversizeExports()
    {
        var aggregate = Format(new("aggregate", ["responseCount", "numericMean"]), Snapshot([], []), FeedbackExportFormat.Pdf);
        Assert.True(aggregate.IsSuccess);
        Assert.Contains("numericMean (missing)", PdfText(Encoding.ASCII.GetString(aggregate.Value!.Content)));
        var detail = Format(new("detail", ["answerValue"]), Snapshot([], []), FeedbackExportFormat.Pdf);
        Assert.True(detail.IsSuccess);
        Assert.Contains("No rows", PdfText(Encoding.ASCII.GetString(detail.Value!.Content)));

        var denied = Format(new("detail", ["respondentName"]), Snapshot([], []), FeedbackExportFormat.Pdf);
        Assert.Equal("RestrictedFieldDenied", denied.ErrorDetail!.Code);
        var submission = Submission();
        var answer = new FeedbackCsvAnswer(Guid.NewGuid(), submission.Id, Guid.NewGuid(), "text", "Text",
            SurveyFieldType.Text, "[]", JsonSerializer.Serialize(new string('表', 480_000)), 1, false);
        var request = new FeedbackCsvRequest("detail", ["answerValue"]);
        var source = Snapshot([submission], [answer]);
        Assert.True(Format(request, source).IsSuccess);
        var oversized = Format(request, source, FeedbackExportFormat.Pdf);
        Assert.Equal("ExportTooLarge", oversized.ErrorDetail!.Code);
        Assert.Null(oversized.Value);
    }

    private static IEnumerable<string> PdfText(string document) =>
        Regex.Matches(document, "<([0-9A-F]*)> Tj")
            .Select(match => Encoding.BigEndianUnicode.GetString(Convert.FromHexString(match.Groups[1].Value)));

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
