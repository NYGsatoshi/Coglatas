using System.Text;
using System.Text.Json;
using Coglatas.Domain.Entities;

namespace Coglatas.Tests.Aq;

public class SurveyAttemptOrderTests
{
    [Fact]
    public void PublishedAttemptOrderMatchesTheSharedVectors()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "aq-attempt-order.vectors.json");
        var vectors = JsonSerializer.Deserialize<OrderVector[]>(File.ReadAllText(path), JsonSerializerOptions.Web);
        Assert.NotNull(vectors);
        Assert.NotEmpty(vectors);

        foreach (var vector in vectors)
        {
            var kind = Enum.Parse<SurveyShuffleGroupKind>(vector.Kind, ignoreCase: true);
            var first = SurveyAttemptOrder.Order(vector.Version, vector.Seed, kind, vector.GroupKey, vector.Slots);
            var replay = SurveyAttemptOrder.Order(vector.Version, vector.Seed, kind, vector.GroupKey, vector.Slots);
            Assert.True(vector.Expected.SequenceEqual(first.Select(slot => slot.Key)), vector.Name);
            Assert.Equal(first.ToArray(), replay.ToArray());
        }
    }

    [Fact]
    public void UnsupportedVersionsAndGroupsAreRejected()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => SurveyAttemptOrder.Order(2, "seed", SurveyShuffleGroupKind.Questions, "group", []));
        Assert.Throws<ArgumentOutOfRangeException>(() => SurveyAttemptOrder.Order(1, "seed", (SurveyShuffleGroupKind)9, "group", []));
    }

    [Fact]
    public void DuplicateAndAmbiguousKeysAreRejected()
    {
        var kind = SurveyShuffleGroupKind.Questions;
        Assert.Throws<ArgumentException>(() => SurveyAttemptOrder.Order(1, "seed", kind, "group", [new("a"), new("a")]));
        Assert.Throws<ArgumentException>(() => SurveyAttemptOrder.Order(1, "invalid\0seed", kind, "group", []));
        Assert.Throws<EncoderFallbackException>(() => SurveyAttemptOrder.Order(1, "seed", kind, "group", [new("\uD800")]));
    }

    private sealed record OrderVector(
        string Name,
        int Version,
        string Seed,
        string Kind,
        string GroupKey,
        SurveyShuffleSlot[] Slots,
        string[] Expected);
}
