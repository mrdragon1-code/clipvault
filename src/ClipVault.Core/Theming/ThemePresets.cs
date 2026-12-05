using ClipVault.Core.Vault;

namespace ClipVault.Core.Theming;

/// <summary>A ready theme. A null color leaves what Windows would use.</summary>
public sealed record ThemePreset(string Id, Rgb? Accent, Rgb? Light, Rgb? Dark);

public static class ThemePresets
{
    public static IReadOnlyList<ThemePreset> All { get; } =
    [
        new("windows", null, null, null),
        new("graphite", new(0x4F, 0x6D, 0x8A), new(0xEC, 0xEE, 0xF0), new(0x1C, 0x1E, 0x21)),
        new("paper", new(0x8C, 0x5E, 0x2A), new(0xF6, 0xF2, 0xE9), new(0x21, 0x1F, 0x1B)),
        new("ink", new(0x45, 0x57, 0xB2), new(0xEE, 0xF0, 0xF6), new(0x16, 0x1A, 0x24)),
        new("forest", new(0x37, 0x74, 0x4A), new(0xEE, 0xF3, 0xEE), new(0x17, 0x1F, 0x19)),
        new("terracotta", new(0xA8, 0x51, 0x2F), new(0xF7, 0xEF, 0xEA), new(0x22, 0x1B, 0x18)),
    ];

    public static ThemePreset Find(string id) => All.FirstOrDefault(p => p.Id == id) ?? All[0];
}

/// <summary>
/// What the windows need to look as chosen. Light or dark mode is not part of it: that one changes on open
/// windows, everything here is applied to new ones.
/// </summary>
/// <param name="Accent">Null keeps the Windows accent.</param>
/// <param name="Light">Window background in light mode.</param>
/// <param name="Dark">Window background in dark mode.</param>
/// <param name="Tint">How much of the background is painted over the backdrop, from 0 to 1.</param>
/// <param name="Backdrop">"auto" keeps each window's own.</param>
public sealed record Look(AccentShades? Accent, Rgb Light, Rgb Dark, double Tint, string Backdrop, bool Compact)
{
    public const double TintOverBackdrop = 0.8;

    private static readonly Rgb WindowsLight = new(0xF3, 0xF3, 0xF3);
    private static readonly Rgb WindowsDark = new(0x20, 0x20, 0x20);

    public static Look From(Settings s)
    {
        var preset = ThemePresets.Find(s.Preset);
        var light = preset.Light ?? WindowsLight;
        var dark = preset.Dark ?? WindowsDark;
        Rgb? accent = Rgb.TryParse(s.Accent, out var chosen) ? chosen : preset.Accent;
        double tint = s.Backdrop == "solid" ? 1 : preset.Light is null ? 0 : TintOverBackdrop;
        return new(accent is { } a ? AccentShades.From(a, dark, light) : null, light, dark, tint, s.Backdrop,
            s.Density == "compact");
    }
}
