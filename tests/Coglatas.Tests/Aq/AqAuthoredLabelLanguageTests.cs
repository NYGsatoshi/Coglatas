using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

public sealed class AqAuthoredLabelLanguageTests
{
    [Fact]
    public void TranslationCorrectionPreservesOptionKeysAndPreviousPublication()
    {
        var definition = FormDefinition.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null,
            FormPurpose.Survey, "Synthetic survey");
        var now = DateTimeOffset.UtcNow;
        var choice = new SurveyField("weather", "天気", SurveyFieldType.SingleChoice, true, [new("sky", "空")]);
        var prior = FormVersion.Publish(definition, 1, [choice], now);
        var translated = choice with
        {
            Constraints = new SurveyFieldConstraints(LabelTranslations: new(En: "Weather")),
            Options = [new("sky", "空", new(En: "Sky"))],
        };
        var corrected = FormVersion.PublishCorrection(definition, prior, 2, [translated], now, "Add English labels");

        Assert.DoesNotContain("labelTranslations", prior.SnapshotJson, StringComparison.Ordinal);
        Assert.NotEqual(PublishedSurveySchema.ComputeDigest(prior.SnapshotJson, "[]"),
            PublishedSurveySchema.ComputeDigest(corrected.SnapshotJson, "[]"));
        var originalField = Assert.Single(prior.Fields);
        var correctedField = Assert.Single(corrected.Fields);
        Assert.Equal(originalField.Id, correctedField.CompatibilityRootFieldId);
        var reloaded = correctedField.ToSurveyField();
        Assert.Equal("Weather", reloaded.Constraints!.LabelTranslations!.En);
        var option = Assert.Single(reloaded.Options);
        Assert.Equal("sky", option.OptionKey);
        Assert.Equal("空", option.Label);
        Assert.Equal("Sky", option.LabelTranslations!.En);
    }

    [Fact]
    public void PublicationRejectsEmptyAndOversizedTranslations()
    {
        var definition = FormDefinition.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null,
            FormPurpose.Survey, "Synthetic survey");
        var text = new SurveyField("comment", "Comment", SurveyFieldType.Text, false, [],
            new SurveyFieldConstraints(LabelTranslations: new(En: " ")));
        var choice = new SurveyField("weather", "Weather", SurveyFieldType.SingleChoice, true,
            [new("sky", "Sky", new(En: new string('a', 1001)))]);

        Assert.Throws<ArgumentException>(() => FormVersion.Publish(definition, 1, [text], DateTimeOffset.UtcNow));
        Assert.Throws<ArgumentException>(() => FormVersion.Publish(definition, 1, [choice], DateTimeOffset.UtcNow));
    }
}
