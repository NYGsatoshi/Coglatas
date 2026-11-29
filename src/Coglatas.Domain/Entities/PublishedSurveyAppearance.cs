using System.Text.Json;
using System.Text.Json.Serialization;

namespace Coglatas.Domain.Entities;

/// <summary>
/// Optional companion to one immutable Event survey publication. Store it with its schema in the same transaction.
/// </summary>
public sealed class PublishedSurveyAppearance
{
    private const int CurrentFormatVersion = 1;

    private static readonly JsonSerializerOptions StorageOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    private readonly Snapshot snapshot;

    private PublishedSurveyAppearance(Snapshot snapshot) => this.snapshot = snapshot;

    public FormDesignTheme Theme => snapshot.Theme;

    public static (PublishedSurveySchema Schema, PublishedSurveyAppearance Appearance) Compose(
        SurveyTarget target, FormVersion common, TargetQuestionSetVersion additional, string versionRef,
        DateTimeOffset publishedAt, FormDesignLayer? tenant, FormDesignLayer? workspace,
        FormDesignLayer? activityEvent, FormDesignLayer? form)
    {
        var design = FormDesignSnapshot.Publish(tenant, workspace, activityEvent, form);
        if (design.Logo is not null || design.Header is not null)
        {
            throw new InvalidOperationException("Survey images require protected publication asset resolution.");
        }

        var schema = PublishedSurveySchema.Compose(target, common, additional, versionRef, publishedAt);
        var appearance = new PublishedSurveyAppearance(new Snapshot(CurrentFormatVersion,
            schema.TenantId, target.EventId, schema.SurveyTargetId, schema.Id, design.Theme));
        schema.SetNewAppearance(appearance);
        return (schema, appearance);
    }

    public string WriteSnapshot() => JsonSerializer.Serialize(snapshot, StorageOptions);

    public static PublishedSurveyAppearance ReadSnapshot(SurveyTarget target, PublishedSurveySchema schema, string json)
    {
        var stored = JsonSerializer.Deserialize<Snapshot>(json, StorageOptions);
        if (stored is null || stored.FormatVersion != CurrentFormatVersion || stored.Theme is not { } theme ||
            target.TenantId != schema.TenantId || target.Id != schema.SurveyTargetId ||
            stored.TenantId != schema.TenantId || stored.EventId != target.EventId ||
            stored.TargetId != schema.SurveyTargetId || stored.PublishedSchemaId != schema.Id)
        {
            throw new InvalidOperationException("The appearance snapshot does not match this Event survey publication.");
        }

        // Validate the stored values as a complete layer so current inherited defaults cannot change the result.
        var design = FormDesignSnapshot.Publish(null, null, null, new FormDesignLayer(
            theme.Background, theme.Text, theme.ActionBackground, theme.ActionText, theme.Mode,
            theme.Font, theme.Radius, theme.Spacing));
        return new PublishedSurveyAppearance(stored with { Theme = design.Theme });
    }

    private sealed record Snapshot(int FormatVersion, Guid TenantId, Guid EventId, Guid TargetId,
        Guid PublishedSchemaId, FormDesignTheme Theme);
}
