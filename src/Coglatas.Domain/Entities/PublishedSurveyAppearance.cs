using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coglatas.Domain.Entities;

/// <summary>
/// Optional companion to one immutable Event survey publication. Store it with its schema in the same transaction.
/// </summary>
public sealed class PublishedSurveyAppearance
{
    private const int ThemeFormatVersion = 1;
    private const int DescriptionFormatVersion = 2;
    private const int PublicThemeFormatVersion = 3;
    private const int MaximumDescriptionLength = 4_000;
    private const int MaximumSnapshotBytes = 8_192;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static readonly JsonSerializerOptions StorageOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private readonly Snapshot _snapshot;

    private PublishedSurveyAppearance(Snapshot snapshot) => _snapshot = snapshot;

    public FormDesignTheme Theme => _snapshot.Theme;
    public string? DescriptionMarkdown => _snapshot.DescriptionMarkdown;
    public bool RenderTheme => _snapshot.RenderTheme;

    public static (PublishedSurveySchema Schema, PublishedSurveyAppearance Appearance) Compose(
        SurveyTarget target, FormVersion common, TargetQuestionSetVersion additional, string versionRef,
        DateTimeOffset publishedAt, FormDesignLayer? tenant, FormDesignLayer? workspace,
        FormDesignLayer? activityEvent, FormDesignLayer? form, string? descriptionMarkdown = null, bool renderTheme = false)
    {
        var design = FormDesignSnapshot.Publish(tenant, workspace, activityEvent, form);
        if (design.Logo is not null || design.Header is not null)
        {
            throw new InvalidOperationException("Survey images require protected publication asset resolution.");
        }

        var description = NormalizeDescription(descriptionMarkdown);
        var schema = PublishedSurveySchema.Compose(target, common, additional, versionRef, publishedAt);
        var appearance = new PublishedSurveyAppearance(new Snapshot(
            renderTheme ? PublicThemeFormatVersion : description is null ? ThemeFormatVersion : DescriptionFormatVersion,
            schema.TenantId, target.EventId, schema.SurveyTargetId, schema.Id, design.Theme, description, renderTheme));
        schema.SetNewAppearance(appearance);
        return (schema, appearance);
    }

    public static void CarryForward(SurveyTarget target, PublishedSurveySchema previous, PublishedSurveySchema next)
    {
        if (previous.AppearanceSnapshotJson is not { } json)
            return;
        if (next.SurveyTargetId != target.Id || next.TenantId != target.TenantId)
            throw new ArgumentException("A survey appearance can only be carried to another publication of the same target.", nameof(next));
        var appearance = ReadSnapshot(target, previous, json);
        next.SetNewAppearance(new PublishedSurveyAppearance(appearance._snapshot with { PublishedSchemaId = next.Id }));
    }

    public string WriteSnapshot()
    {
        var json = JsonSerializer.Serialize(_snapshot, StorageOptions);
        RequireSnapshotSize(json);
        return json;
    }

    public static PublishedSurveyAppearance ReadSnapshot(SurveyTarget target, PublishedSurveySchema schema, string json)
    {
        RequireSnapshotSize(json);
        var stored = JsonSerializer.Deserialize<Snapshot>(json, StorageOptions);
        if (stored is null || stored.Theme is not { } theme ||
            target.TenantId != schema.TenantId || target.Id != schema.SurveyTargetId ||
            stored.TenantId != schema.TenantId || stored.EventId != target.EventId ||
            stored.TargetId != schema.SurveyTargetId || stored.PublishedSchemaId != schema.Id)
        {
            throw new InvalidOperationException("The appearance snapshot does not match this Event survey publication.");
        }

        var validFormat = stored.FormatVersion switch
        {
            ThemeFormatVersion => !stored.RenderTheme && stored.DescriptionMarkdown is null,
            DescriptionFormatVersion => !stored.RenderTheme && stored.DescriptionMarkdown is { } description &&
                string.Equals(NormalizeDescription(description), description, StringComparison.Ordinal),
            PublicThemeFormatVersion => stored.RenderTheme &&
                string.Equals(NormalizeDescription(stored.DescriptionMarkdown), stored.DescriptionMarkdown, StringComparison.Ordinal),
            _ => false
        };
        if (!validFormat)
            throw new InvalidOperationException("The appearance snapshot does not match its format.");

        // Validate the stored values as a complete layer so current inherited defaults cannot change the result.
        var design = FormDesignSnapshot.Publish(null, null, null, new FormDesignLayer(
            theme.Background, theme.Text, theme.ActionBackground, theme.ActionText, theme.Mode,
            theme.Font, theme.Radius, theme.Spacing));
        return new PublishedSurveyAppearance(stored with { Theme = design.Theme });
    }

    private static string? NormalizeDescription(string? description)
    {
        if (description is null)
            return null;
        if (description.Length > MaximumDescriptionLength || description.Contains('\0'))
            throw new ArgumentException("The survey description exceeds its length limit or contains a null character.", nameof(description));

        _ = StrictUtf8.GetByteCount(description);
        var normalized = description.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        return string.IsNullOrWhiteSpace(normalized) ? null : normalized;
    }

    private static void RequireSnapshotSize(string json)
    {
        if (StrictUtf8.GetByteCount(json) is 0 or > MaximumSnapshotBytes)
            throw new ArgumentException("The serialized appearance exceeds its storage size limit.", nameof(json));
    }

    private sealed record Snapshot(int FormatVersion, Guid TenantId, Guid EventId, Guid TargetId,
        Guid PublishedSchemaId, FormDesignTheme Theme,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DescriptionMarkdown = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool RenderTheme = false);
}
