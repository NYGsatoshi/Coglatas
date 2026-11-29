using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Coglatas.Domain.Entities;

public enum SurveyShuffleGroupKind
{
    Questions,
    Choices
}

public sealed record SurveyShuffleSlot(string Key, bool IsFixed = false);

public static class SurveyAttemptOrder
{
    public const int CurrentAlgorithmVersion = 1;
    private static readonly UTF8Encoding Utf8 = new(false, true);

    /// <summary>Orders movable slots within one published group. Fixed slots keep their canonical indices.</summary>
    public static IReadOnlyList<SurveyShuffleSlot> Order(
        int algorithmVersion,
        string seed,
        SurveyShuffleGroupKind groupKind,
        string groupKey,
        IReadOnlyList<SurveyShuffleSlot> canonicalSlots)
    {
        if (algorithmVersion != CurrentAlgorithmVersion)
            throw new ArgumentOutOfRangeException(nameof(algorithmVersion));

        ValidatePart(seed);
        ValidatePart(groupKey);
        ArgumentNullException.ThrowIfNull(canonicalSlots);
        var kind = groupKind switch
        {
            SurveyShuffleGroupKind.Questions => "questions",
            SurveyShuffleGroupKind.Choices => "choices",
            _ => throw new ArgumentOutOfRangeException(nameof(groupKind))
        };
        var version = algorithmVersion.ToString(CultureInfo.InvariantCulture);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var slot in canonicalSlots)
        {
            ValidatePart(slot.Key);
            if (!keys.Add(slot.Key))
                throw new ArgumentException("Shuffle slots must have distinct keys.", nameof(canonicalSlots));
        }

        var movable = canonicalSlots.Where(slot => !slot.IsFixed)
            .OrderBy(slot => SortKey(version, seed, kind, groupKey, slot.Key), StringComparer.Ordinal)
            .ThenBy(slot => slot.Key, StringComparer.Ordinal)
            .ToArray();

        var next = 0;
        return Array.AsReadOnly(canonicalSlots.Select(slot => slot.IsFixed ? slot : movable[next++]).ToArray());
    }

    private static string SortKey(params string[] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Span<byte> length = stackalloc byte[sizeof(ulong)];
        foreach (var part in parts)
        {
            var bytes = Utf8.GetBytes(part);
            BinaryPrimitives.WriteUInt64BigEndian(length, (ulong)bytes.LongLength);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void ValidatePart(string part)
    {
        ArgumentException.ThrowIfNullOrEmpty(part);
        _ = Utf8.GetByteCount(part);
    }
}
