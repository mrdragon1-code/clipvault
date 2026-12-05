using System.Globalization;
using ClipVault.Core.Localization;
using ClipVault.Core.Platform;

namespace ClipVault.Core.ViewModels;

/// <summary>An entry of the language list; an empty tag follows Windows.</summary>
public sealed record LanguageChoice(string Tag, string Name)
{
    public override string ToString() => Name;
}

public sealed class GeneralViewModel(SettingsStore store, Func<ShortcutIssue?> shortcutIssue, Action restart)
    : SettingsPageViewModel(store)
{
    private string _typingError = "";

    public bool StartWithWindows
    {
        get => Current.StartWithWindows;
        set => Change(value, Current.StartWithWindows, s => s.StartWithWindows = value);
    }

    public bool DisableWindowsHistory
    {
        get => Current.DisableWindowsHistory;
        set => Change(value, Current.DisableWindowsHistory, s => s.DisableWindowsHistory = value);
    }

    public string Shortcut => Current.Hotkey;

    /// <summary>Why the shortcut just typed, or the one stored, does not work; empty when all is well.</summary>
    public string ShortcutError => _typingError.Length > 0 ? _typingError : shortcutIssue()?.Text ?? "";

    public bool HasShortcutError => ShortcutError.Length > 0;

    public async Task SetShortcutAsync(string text)
    {
        if (Hotkey.TryParse(text, out var key))
        {
            _typingError = "";
            await SaveAsync(s => s.Hotkey = key.ToString());
        }
        else
        {
            _typingError = Strings.ShortcutNeedsModifier;
        }
        Reload();
    }

    public IReadOnlyList<LanguageChoice> LanguageChoices { get; } =
    [
        new("", Strings.FollowWindows),
        .. Languages.Shipped.Select(l => new LanguageChoice(l.Tag, NativeName(l.Tag)))
            .OrderBy(c => c.Name, StringComparer.InvariantCultureIgnoreCase),
    ];

    public int LanguageIndex
    {
        get => Math.Max(0, LanguageChoices.ToList().FindIndex(c => c.Tag == Current.Language));
        set
        {
            if (value >= 0 && value < LanguageChoices.Count && value != LanguageIndex)
                _ = ChangeLanguageAsync(LanguageChoices[value].Tag);
        }
    }

    /// <summary>Windows and texts built at start keep the old language, so the app starts again.</summary>
    private async Task ChangeLanguageAsync(string tag)
    {
        await SaveAsync(s => s.Language = tag);
        if (Current.Language == tag) restart();
    }

    private static string NativeName(string tag)
    {
        var culture = CultureInfo.GetCultureInfo(tag);
        return char.ToUpper(culture.NativeName[0], culture) + culture.NativeName[1..];
    }
}
