using ClipVault.Core.Theming;
using ClipVault.Core.ViewModels;
using ClipVault.Core.Vault;

namespace ClipVault.Tests;

public sealed class ThemingTests
{
    private static Rgb Hex(string text)
    {
        Assert.True(Rgb.TryParse(text, out var color), text);
        return color;
    }

    [Fact]
    public void Colors_are_read_and_written_as_hex()
    {
        Assert.Equal(new Rgb(0x3B, 0x82, 0xA0), Hex("#3b82a0"));
        Assert.Equal("#3B82A0", Hex("#3b82a0").ToString());
        foreach (string bad in new[] { "", "3B82A0", "#3B82A", "#3B82AG", "#3B82A0FF" })
            Assert.False(Rgb.TryParse(bad, out _), bad);
    }

    [Fact]
    public void Contrast_follows_the_wcag_formula()
    {
        Assert.Equal(21, Rgb.Contrast(Rgb.Black, Rgb.White), 2);
        Assert.Equal(1, Rgb.Contrast(Hex("#777777"), Hex("#777777")), 2);
        Assert.Equal(4.48, Rgb.Contrast(Rgb.White, Hex("#777777")), 2);
    }

    public static TheoryData<string, string> Pairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var preset in ThemePresets.All)
            foreach (string accent in new[] { "", "#000000", "#FFFFFF", "#FFFF00", "#0000FF", "#808080", "#FF0000", "#00FF00" })
                data.Add(preset.Id, accent);
        return data;
    }

    /// <summary>WinUI fills accent buttons with Light2 and writes black on them in the dark theme, Dark1 and
    /// white in the light one; accent text is Light3 in the dark theme and Dark2 in the light one.</summary>
    [Theory]
    [MemberData(nameof(Pairs))]
    public void Every_accent_stays_readable_on_every_preset(string id, string accent)
    {
        var look = Look.From(new Settings { Preset = id, Accent = accent });
        if (look.Accent is not { } shades)
        {
            Assert.Equal(("windows", ""), (id, accent)); // only then the Windows accent is left alone
            return;
        }
        Readable(shades.Light2, Rgb.Black);
        Readable(shades.Light2, look.Dark);
        Readable(shades.Light3, look.Dark);
        Readable(shades.Dark1, Rgb.White);
        Readable(shades.Dark1, look.Light);
        Readable(shades.Dark2, look.Light);

        static void Readable(Rgb a, Rgb b) => Assert.True(Rgb.Contrast(a, b) >= 4.5, $"{a} on {b}: {Rgb.Contrast(a, b):0.00}");
    }

    [Fact]
    public void Text_is_readable_on_every_preset_background()
    {
        foreach (var preset in ThemePresets.All)
        {
            var look = Look.From(new Settings { Preset = preset.Id });
            // WinUI's secondary text: black at 62% on light, white at 77% on dark.
            Assert.True(Rgb.Contrast(look.Light.Mix(Rgb.Black, 0.62), look.Light) >= 4.5, preset.Id);
            Assert.True(Rgb.Contrast(look.Dark.Mix(Rgb.White, 0.77), look.Dark) >= 4.5, preset.Id);
        }
    }

    [Fact]
    public void A_look_comes_from_preset_accent_backdrop_and_density()
    {
        var plain = Look.From(new Settings());
        Assert.Equal((null, 0.0, "auto", false), (plain.Accent, plain.Tint, plain.Backdrop, plain.Compact));
        var solid = Look.From(new Settings { Backdrop = "solid", Density = "compact" });
        Assert.Equal((1.0, "solid", true), (solid.Tint, solid.Backdrop, solid.Compact));
        var forest = Look.From(new Settings { Preset = "forest" });
        Assert.Equal(Look.TintOverBackdrop, forest.Tint);
        Assert.Equal(ThemePresets.Find("forest").Accent, forest.Accent!.Base);
        Assert.Equal(Hex("#FF0000"), Look.From(new Settings { Preset = "forest", Accent = "#FF0000" }).Accent!.Base);
        Assert.Equal("windows", ThemePresets.Find("no-such").Id);
        Assert.Equal(Look.From(new Settings { Preset = "paper" }), Look.From(new Settings { Preset = "paper" }));
        Assert.NotEqual(Look.From(new Settings { Preset = "paper" }), Look.From(new Settings { Preset = "ink" }));
        Assert.Equal(Look.From(new Settings()), Look.From(new Settings { Theme = "dark", Paused = true }));
    }

    [Fact]
    public async Task The_appearance_page_saves_each_choice()
    {
        using var dir = new TempDir();
        using var vault = Vault.Open(dir.File("v.db"), Enumerable.Repeat((byte)7, 32).ToArray());
        using var page = new AppearanceViewModel(new SettingsStore(vault, new NowWorker()));
        Assert.Equal(["windows", "graphite", "paper", "ink", "forest", "terracotta"], page.PresetChoices.Select(c => c.Id));
        Assert.Equal((0, 0, 0, 0), (page.ModeIndex, page.PresetIndex, page.BackdropIndex, page.DensityIndex));
        Assert.Equal(("", false), (page.AccentSwatch, page.HasCustomAccent));

        page.ModeIndex = 2;
        page.PresetIndex = 2;
        page.BackdropIndex = 3;
        page.DensityIndex = 1;
        page.PresetIndex = -1; // a list being refilled
        var s = vault.GetSettings();
        Assert.Equal(("dark", "paper", "solid", "compact"), (s.Theme, s.Preset, s.Backdrop, s.Density));
        Assert.Equal(ThemePresets.Find("paper").Accent!.Value.ToString(), page.AccentSwatch);

        await page.SetAccentAsync(Hex("#C02060"));
        Assert.Equal(("#C02060", true), (page.AccentSwatch, page.HasCustomAccent));
        Assert.Equal("#C02060", vault.GetSettings().Accent);
        await page.ResetAccentAsync();
        Assert.False(page.HasCustomAccent);
        Assert.Equal("", vault.GetSettings().Accent);
    }
}
