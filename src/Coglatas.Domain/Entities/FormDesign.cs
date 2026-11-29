using System.Collections.ObjectModel;
using System.Globalization;

namespace Coglatas.Domain.Entities;

public enum FormDesignScope { Default, Tenant, Workspace, Event, Form }
public enum FormDesignMode { Light, Dark }
public enum FormDesignFont { Coglatas, SystemSans, SystemSerif }
public enum FormDesignRadius { None, Small, Medium, Large, ExtraLarge }
public enum FormDesignSpacing { Compact, Comfortable, Spacious }
public enum FormDesignPreset { Standard, School, Event, Business }

public enum FormDesignSetting
{
    Background, Text, ActionBackground, ActionText, Mode, Font, Radius, Spacing, Logo, Header
}

public readonly record struct FormDesignColor(byte Red, byte Green, byte Blue)
{
    public static FormDesignColor Parse(string value)
    {
        if (value is not { Length: 7 } || value[0] != '#' ||
            value.AsSpan(1).IndexOfAnyExcept("0123456789ABCDEFabcdef") >= 0)
        {
            throw new ArgumentException("A form color must be an opaque #RRGGBB value.", nameof(value));
        }

        var rgb = uint.Parse(value.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
        return new FormDesignColor((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    public override string ToString() => $"#{Red:X2}{Green:X2}{Blue:X2}";

    internal double ContrastWith(FormDesignColor other)
    {
        var first = RelativeLuminance();
        var second = other.RelativeLuminance();
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }

    private double RelativeLuminance() =>
        0.2126 * Linearize(Red) + 0.7152 * Linearize(Green) + 0.0722 * Linearize(Blue);

    private static double Linearize(byte channel)
    {
        var value = channel / 255d;
        return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
    }
}

public sealed record FormDesignLayer(
    FormDesignColor? Background = null,
    FormDesignColor? Text = null,
    FormDesignColor? ActionBackground = null,
    FormDesignColor? ActionText = null,
    FormDesignMode? Mode = null,
    FormDesignFont? Font = null,
    FormDesignRadius? Radius = null,
    FormDesignSpacing? Spacing = null,
    FormDesignAsset? Logo = null,
    FormDesignAsset? Header = null);

public sealed record FormDesignTheme(
    FormDesignColor Background,
    FormDesignColor Text,
    FormDesignColor ActionBackground,
    FormDesignColor ActionText,
    FormDesignMode Mode,
    FormDesignFont Font,
    FormDesignRadius Radius,
    FormDesignSpacing Spacing);

public sealed record FormDesignContrastIssue(
    FormDesignSetting Foreground, FormDesignSetting Background, double Ratio, double MinimumRatio);

public sealed record FormDesignPreview(
    FormDesignTheme Theme,
    FormDesignAsset? Logo,
    FormDesignAsset? Header,
    IReadOnlyDictionary<FormDesignSetting, FormDesignScope> Sources,
    IReadOnlyList<FormDesignContrastIssue> ContrastIssues);

public sealed class FormDesignSnapshot
{
    private static readonly FormDesignTheme LightDefaults = new(
        FormDesignColor.Parse("#FFFFFF"), FormDesignColor.Parse("#29374C"), FormDesignColor.Parse("#315BD8"),
        FormDesignColor.Parse("#F0F4FA"), FormDesignMode.Light, FormDesignFont.Coglatas,
        FormDesignRadius.Medium, FormDesignSpacing.Comfortable);

    private static readonly FormDesignTheme DarkDefaults = new(
        FormDesignColor.Parse("#0B141D"), FormDesignColor.Parse("#D6E1F0"), FormDesignColor.Parse("#0669DF"),
        FormDesignColor.Parse("#F2F5FB"), FormDesignMode.Dark, FormDesignFont.Coglatas,
        FormDesignRadius.Medium, FormDesignSpacing.Comfortable);

    private FormDesignSnapshot(FormDesignPreview preview)
    {
        Theme = preview.Theme;
        Logo = preview.Logo;
        Header = preview.Header;
    }

    public FormDesignTheme Theme { get; }
    public FormDesignAsset? Logo { get; }
    public FormDesignAsset? Header { get; }

    public static FormDesignLayer Preset(FormDesignPreset preset)
    {
        var theme = preset switch
        {
            FormDesignPreset.Standard => LightDefaults,
            FormDesignPreset.School => LightDefaults with
            {
                ActionBackground = FormDesignColor.Parse("#087B65"), Spacing = FormDesignSpacing.Spacious
            },
            FormDesignPreset.Event => LightDefaults with
            {
                ActionBackground = FormDesignColor.Parse("#6753BD"), Radius = FormDesignRadius.ExtraLarge
            },
            FormDesignPreset.Business => LightDefaults with
            {
                ActionBackground = FormDesignColor.Parse("#29374C"), Radius = FormDesignRadius.Small
            },
            _ => throw new ArgumentOutOfRangeException(nameof(preset))
        };
        return new FormDesignLayer(theme.Background, theme.Text, theme.ActionBackground, theme.ActionText,
            theme.Mode, theme.Font, theme.Radius, theme.Spacing);
    }

    public static FormDesignSnapshot Publish(
        FormDesignLayer? tenant, FormDesignLayer? workspace, FormDesignLayer? activityEvent, FormDesignLayer? form)
    {
        var preview = Preview(tenant, workspace, activityEvent, form);
        if (preview.ContrastIssues.Count != 0)
        {
            throw new InvalidOperationException("A form design with critical contrast issues cannot be published.");
        }

        return new FormDesignSnapshot(preview);
    }

    public static FormDesignPreview Preview(
        FormDesignLayer? tenant, FormDesignLayer? workspace, FormDesignLayer? activityEvent, FormDesignLayer? form)
    {
        var layers = new[]
        {
            (Scope: FormDesignScope.Form, Layer: form),
            (Scope: FormDesignScope.Event, Layer: activityEvent),
            (Scope: FormDesignScope.Workspace, Layer: workspace),
            (Scope: FormDesignScope.Tenant, Layer: tenant)
        };
        foreach (var (scope, layer) in layers)
        {
            ValidateTokens(layer, scope);
        }

        var sources = new Dictionary<FormDesignSetting, FormDesignScope>();
        var mode = ResolveValue(FormDesignSetting.Mode, FormDesignMode.Light, layer => layer.Mode);
        var defaults = mode == FormDesignMode.Dark ? DarkDefaults : LightDefaults;
        var theme = new FormDesignTheme(
            ResolveValue(FormDesignSetting.Background, defaults.Background, layer => layer.Background),
            ResolveValue(FormDesignSetting.Text, defaults.Text, layer => layer.Text),
            ResolveValue(FormDesignSetting.ActionBackground, defaults.ActionBackground, layer => layer.ActionBackground),
            ResolveValue(FormDesignSetting.ActionText, defaults.ActionText, layer => layer.ActionText),
            mode,
            ResolveValue(FormDesignSetting.Font, defaults.Font, layer => layer.Font),
            ResolveValue(FormDesignSetting.Radius, defaults.Radius, layer => layer.Radius),
            ResolveValue(FormDesignSetting.Spacing, defaults.Spacing, layer => layer.Spacing));

        var logo = Resolve(FormDesignSetting.Logo, (FormDesignAsset?)null, layer => layer.Logo);
        var header = Resolve(FormDesignSetting.Header, (FormDesignAsset?)null, layer => layer.Header);
        return new FormDesignPreview(theme, logo, header,
            new ReadOnlyDictionary<FormDesignSetting, FormDesignScope>(sources), CheckContrast(theme));

        T ResolveValue<T>(FormDesignSetting setting, T fallback, Func<FormDesignLayer, T?> select)
            where T : struct => Resolve<T?>(setting, fallback, select) ?? fallback;

        T Resolve<T>(FormDesignSetting setting, T fallback, Func<FormDesignLayer, T> select)
        {
            foreach (var (scope, layer) in layers)
            {
                if (layer is not null && select(layer) is { } value)
                {
                    sources.Add(setting, scope);
                    return value;
                }
            }

            sources.Add(setting, FormDesignScope.Default);
            return fallback;
        }
    }

    private static void ValidateTokens(FormDesignLayer? layer, FormDesignScope scope)
    {
        if ((layer?.Mode is { } mode && !Enum.IsDefined(mode)) ||
            (layer?.Font is { } font && !Enum.IsDefined(font)) ||
            (layer?.Radius is { } radius && !Enum.IsDefined(radius)) ||
            (layer?.Spacing is { } spacing && !Enum.IsDefined(spacing)))
        {
            throw new ArgumentException($"The {scope} form design contains an unsupported token.");
        }
    }

    private static IReadOnlyList<FormDesignContrastIssue> CheckContrast(FormDesignTheme theme)
    {
        var issues = new List<FormDesignContrastIssue>();
        Check(FormDesignSetting.Text, theme.Text, FormDesignSetting.Background, theme.Background, 4.5);
        Check(FormDesignSetting.ActionText, theme.ActionText, FormDesignSetting.ActionBackground, theme.ActionBackground, 4.5);
        Check(FormDesignSetting.ActionBackground, theme.ActionBackground, FormDesignSetting.Background, theme.Background, 3.0);
        return issues.AsReadOnly();

        void Check(FormDesignSetting foreground, FormDesignColor foregroundColor,
            FormDesignSetting background, FormDesignColor backgroundColor, double minimum)
        {
            var ratio = foregroundColor.ContrastWith(backgroundColor);
            if (ratio < minimum)
            {
                issues.Add(new FormDesignContrastIssue(foreground, background, ratio, minimum));
            }
        }
    }
}
