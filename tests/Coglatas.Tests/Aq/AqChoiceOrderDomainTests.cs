using Coglatas.Domain.Entities;
using Coglatas.Domain.Enums;

namespace Coglatas.Tests.Aq;

public sealed class AqChoiceOrderDomainTests
{
    [Fact]
    public void ChoiceOrderIsAnImmutablePresentationSettingWithAnUnchangedAnswerContract()
    {
        var specification = FormDefinition.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, null,
            FormPurpose.Survey, "Synthetic survey");
        var publishedAt = DateTimeOffset.UtcNow;
        var choice = new SurveyField("choice", "Choose", SurveyFieldType.SingleChoice, true,
            [new("left", "Left"), new("right", "Right")]);
        var original = FormVersion.Publish(specification, 1, [choice], publishedAt);
        var originalSnapshot = original.SnapshotJson;
        var configured = choice with
        {
            Constraints = new SurveyFieldConstraints(ChoiceOrderVersion: SurveyAttemptOrder.CurrentAlgorithmVersion),
        };
        var version = FormVersion.PublishCorrection(specification, original, 2, [configured], publishedAt, "Vary order");

        Assert.Equal(originalSnapshot, original.SnapshotJson);
        Assert.DoesNotContain("choiceOrderVersion", original.SnapshotJson, StringComparison.Ordinal);
        Assert.Contains("\"choiceOrderVersion\":1", version.SnapshotJson, StringComparison.Ordinal);
        Assert.NotEqual(PublishedSurveySchema.ComputeDigest(original.SnapshotJson, "[]"),
            PublishedSurveySchema.ComputeDigest(version.SnapshotJson, "[]"));
        var previous = Assert.Single(original.Fields);
        var current = Assert.Single(version.Fields);
        Assert.Equal(previous.Id, current.CompatibilityRootFieldId);
        Assert.Equal(1, current.ToSurveyField().Constraints!.ChoiceOrderVersion);
        Assert.False(previous.IsCompatibleCorrectionOf(configured with { Required = false }));
    }
}
