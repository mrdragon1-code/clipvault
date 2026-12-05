using ClipVault.Core.Localization;
using ClipVault.Core.Theming;

namespace ClipVault.Core.ViewModels;

/// <summary>An entry of the theme list.</summary>
public sealed record PresetChoice(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class AppearanceViewModel(SettingsStore store) : SettingsPageViewModel(store)
{
    private static readonly string[] Modes = ["system", "light", "dark"];
    private static readonly string[] Backdrops = ["auto", "mica", "acrylic", "solid"];
    private static readonly string[] Densities = ["comfortable", "compact"];

    public int ModeIndex
    {
        get => IndexIn(Modes, Current.Theme);
        set => Pick(Modes, value, Current.Theme, (s, v) => s.Theme = v);
    }

    public IReadOnlyList<PresetChoice> PresetChoices { get; } =
        [.. ThemePresets.All.Select(p => new PresetChoice(p.Id, PresetName(p.Id)))];

    public int PresetIndex
    {
        get => IndexIn(Ids, Current.Preset);
        set => Pick(Ids, value, Current.Preset, (s, v) => s.Preset = v);
    }

    /// <summary>The accent in use as "#RRGGBB", empty when it is the Windows one.</summary>
    public string AccentSwatch =>
        HasCustomAccent ? Current.Accent : ThemePresets.Find(Current.Preset).Accent?.ToString() ?? "";

    public string AccentName => HasCustomAccent ? Current.Accent : Strings.AccentFromTheme;

    public bool HasCustomAccent => Current.Accent.Length > 0;

    public Task SetAccentAsync(Rgb color) => SaveAsync(s => s.Accent = color.ToString());

    public Task ResetAccentAsync() => SaveAsync(s => s.Accent = "");

    public int BackdropIndex
    {
        get => IndexIn(Backdrops, Current.Backdrop);
        set => Pick(Backdrops, value, Current.Backdrop, (s, v) => s.Backdrop = v);
    }

    public int DensityIndex
    {
        get => IndexIn(Densities, Current.Density);
        set => Pick(Densities, value, Current.Density, (s, v) => s.Density = v);
    }

    private static string[] Ids { get; } = [.. ThemePresets.All.Select(p => p.Id)];

    private static int IndexIn(string[] values, string value) => Math.Max(0, Array.IndexOf(values, value));

    /// <summary>A list being filled reports -1: nothing to save then.</summary>
    private void Pick(string[] values, int index, string current, Action<Vault.Settings, string> write)
    {
        if (index >= 0 && index < values.Length) Change(values[index], current, s => write(s, values[index]));
    }

    private static string PresetName(string id) => id switch
    {
        "graphite" => Strings.PresetGraphite,
        "paper" => Strings.PresetPaper,
        "ink" => Strings.PresetInk,
        "forest" => Strings.PresetForest,
        "terracotta" => Strings.PresetTerracotta,
        _ => "Windows",
    };
}
