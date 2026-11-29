using Coglatas.Domain.Entities;

namespace Coglatas.Tests.Aq;

public sealed class FormDesignTests
{
    [Fact]
    public void EachSettingInheritsFromItsNearestExplicitScope()
    {
        var tenant = new FormDesignLayer(Font: FormDesignFont.SystemSerif,
            Spacing: FormDesignSpacing.Compact, Radius: FormDesignRadius.None);
        var workspace = new FormDesignLayer(Spacing: FormDesignSpacing.Spacious, Radius: FormDesignRadius.Small);
        var activityEvent = new FormDesignLayer(Radius: FormDesignRadius.Large, Mode: FormDesignMode.Dark);
        var form = new FormDesignLayer(Radius: FormDesignRadius.ExtraLarge);

        var preview = FormDesignSnapshot.Preview(tenant, workspace, activityEvent, form);

        Assert.Equal(FormDesignFont.SystemSerif, preview.Theme.Font);
        Assert.Equal(FormDesignSpacing.Spacious, preview.Theme.Spacing);
        Assert.Equal(FormDesignMode.Dark, preview.Theme.Mode);
        Assert.Equal(FormDesignRadius.ExtraLarge, preview.Theme.Radius);
        Assert.Equal("#0B141D", preview.Theme.Background.ToString());
        Assert.Equal(FormDesignScope.Tenant, preview.Sources[FormDesignSetting.Font]);
        Assert.Equal(FormDesignScope.Workspace, preview.Sources[FormDesignSetting.Spacing]);
        Assert.Equal(FormDesignScope.Event, preview.Sources[FormDesignSetting.Mode]);
        Assert.Equal(FormDesignScope.Form, preview.Sources[FormDesignSetting.Radius]);
        Assert.Equal(FormDesignScope.Default, preview.Sources[FormDesignSetting.Background]);
        Assert.Empty(preview.ContrastIssues);

        var cleared = FormDesignSnapshot.Preview(tenant, workspace, activityEvent, form with { Radius = null });
        Assert.Equal(FormDesignRadius.Large, cleared.Theme.Radius);
        Assert.Equal(FormDesignScope.Event, cleared.Sources[FormDesignSetting.Radius]);

        var eventIndependent = FormDesignSnapshot.Preview(tenant, workspace, null, null);
        Assert.Equal(FormDesignRadius.Small, eventIndependent.Theme.Radius);
        Assert.Equal(FormDesignScope.Workspace, eventIndependent.Sources[FormDesignSetting.Radius]);
        Assert.Equal(FormDesignMode.Light, eventIndependent.Theme.Mode);
    }

    [Theory]
    [InlineData(FormDesignPreset.Standard, "#315BD8")]
    [InlineData(FormDesignPreset.School, "#087B65")]
    [InlineData(FormDesignPreset.Event, "#6753BD")]
    [InlineData(FormDesignPreset.Business, "#29374C")]
    public void BuiltInPresetsSelectAccessiblePalettes(FormDesignPreset preset, string actionColor)
    {
        var parent = new FormDesignLayer(Mode: FormDesignMode.Dark, Background: FormDesignColor.Parse("#000000"));
        var layer = FormDesignSnapshot.Preset(preset);
        var snapshot = FormDesignSnapshot.Publish(parent, null, null, layer);

        Assert.Equal(FormDesignMode.Light, snapshot.Theme.Mode);
        Assert.Equal("#FFFFFF", snapshot.Theme.Background.ToString());
        Assert.Equal(actionColor, snapshot.Theme.ActionBackground.ToString());
    }

    [Fact]
    public void PreviewExplainsEffectiveContrastAndPublicationRejectsTheSameDesign()
    {
        var white = FormDesignColor.Parse("#FFFFFF");
        var tenant = new FormDesignLayer(Background: white);
        var form = new FormDesignLayer(Text: FormDesignColor.Parse("#777777"),
            ActionBackground: white, ActionText: white);

        var issues = FormDesignSnapshot.Preview(tenant, null, null, form).ContrastIssues;

        Assert.Collection(issues,
            issue =>
            {
                Assert.Equal(FormDesignSetting.Text, issue.Foreground);
                Assert.Equal(FormDesignSetting.Background, issue.Background);
                Assert.InRange(issue.Ratio, 4.47, 4.49);
                Assert.Equal(4.5, issue.MinimumRatio);
            },
            issue => Assert.Equal(FormDesignSetting.ActionText, issue.Foreground),
            issue =>
            {
                Assert.Equal(FormDesignSetting.ActionBackground, issue.Foreground);
                Assert.Equal(3, issue.MinimumRatio);
            });
        Assert.Throws<InvalidOperationException>(() => FormDesignSnapshot.Publish(tenant, null, null, form));

        var corrected = new FormDesignLayer(Text: FormDesignColor.Parse("#767676"));
        Assert.Equal("#767676", FormDesignSnapshot.Publish(tenant, null, null, corrected).Theme.Text.ToString());
    }

    [Theory]
    [InlineData("rgb(1,2,3)")]
    [InlineData("#123")]
    [InlineData("#12345678")]
    [InlineData("#12345\0")]
    [InlineData("#FFFFFg")]
    [InlineData("url(https://example.test/a)")]
    public void CustomColorsRejectValuesOutsideOpaqueRgb(string input) =>
        Assert.Throws<ArgumentException>(() => FormDesignColor.Parse(input));

    [Fact]
    public void AFormLayerRejectsAnUnrecognizedDesignToken() =>
        Assert.Throws<ArgumentException>(() => FormDesignSnapshot.Preview(null, null, null,
            new FormDesignLayer(Font: (FormDesignFont)999)));

    [Fact]
    public void PublicationFreezesTheThemeAndExactAssetContent()
    {
        var logo = new FormDesignAsset(Guid.NewGuid(), new string('A', 64), false, " School crest ");
        var header = new FormDesignAsset(Guid.NewGuid(), new string('b', 64), true, null,
            new FormDesignCrop(0.1m, 0.2m, 0.9m, 0.8m), FormDesignImagePlacement.Start);
        var tenant = new FormDesignLayer(Logo: logo, Radius: FormDesignRadius.Medium);
        var activityEvent = new FormDesignLayer(Header: header);
        var preview = FormDesignSnapshot.Preview(tenant, null, activityEvent, null);
        var first = FormDesignSnapshot.Publish(tenant, null, activityEvent, null);
        var updatedAsset = new FormDesignAsset(logo.FileObjectId, new string('c', 64), false, "School crest");
        var later = FormDesignSnapshot.Publish(tenant with { Logo = updatedAsset, Radius = FormDesignRadius.Large },
            null, null, null);

        Assert.Equal(FormDesignScope.Tenant, preview.Sources[FormDesignSetting.Logo]);
        Assert.Equal(FormDesignScope.Event, preview.Sources[FormDesignSetting.Header]);
        Assert.Equal(logo, first.Logo);
        Assert.Equal(header, first.Header);
        Assert.Equal(new string('a', 64), first.Logo!.ContentSha256);
        Assert.Equal("School crest", first.Logo.AlternativeText);
        Assert.Equal(FormDesignRadius.Medium, first.Theme.Radius);
        Assert.Equal(updatedAsset, later.Logo);
        Assert.Equal(FormDesignRadius.Large, later.Theme.Radius);
        Assert.Null(later.Header);
    }

    [Fact]
    public void AssetRequiresPinnedContentAndAccessibleMetadata()
    {
        var id = Guid.NewGuid();
        var digest = new string('a', 64);
        Assert.Throws<ArgumentException>(() => new FormDesignAsset(Guid.Empty, digest, true, null));
        Assert.Throws<ArgumentException>(() => new FormDesignAsset(id, new string('z', 64), true, null));
        Assert.Throws<ArgumentException>(() => new FormDesignAsset(id, digest, false, " "));
        Assert.Throws<ArgumentException>(() => new FormDesignAsset(id, digest, true, "School crest"));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FormDesignAsset(id, digest, true, null, placement: (FormDesignImagePlacement)999));
        Assert.Throws<ArgumentException>(() => new FormDesignCrop(0.2m, 0, 0.9m, 1));
        Assert.Throws<ArgumentException>(() => new FormDesignCrop(0, 0, 1, 0));
    }
}
