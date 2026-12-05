using ClipVault.Core.Localization;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

public enum ShortcutProblem
{
    WinVBlocked,
    TakenKeptPrevious,
    Taken,
}

/// <summary>Why <paramref name="Key"/> could not be registered.</summary>
public sealed record ShortcutIssue(ShortcutProblem Problem, Hotkey Key)
{
    public string Text => Problem switch
    {
        ShortcutProblem.WinVBlocked => Strings.ShortcutWinVBlocked,
        ShortcutProblem.TakenKeptPrevious => Strings.ShortcutTakenKeptPrevious(Key.ToString()),
        _ => Strings.ShortcutTaken(Key.ToString()),
    };
}

/// <summary>A shortcut such as "Win+V" or "Ctrl+Shift+V".</summary>
public readonly record struct Hotkey(bool Win, bool Ctrl, bool Alt, bool Shift, uint Vk)
{
    public static readonly Hotkey Default = new(true, false, false, false, VK_V);

    /// <summary>True for the chord Windows reserves for its own clipboard history; it needs the keyboard hook.</summary>
    public bool IsWinV => this == Default;

    public uint Modifiers => (Win ? MOD_WIN : 0) | (Ctrl ? MOD_CONTROL : 0) | (Alt ? MOD_ALT : 0) | (Shift ? MOD_SHIFT : 0);

    public static bool TryParse(string? text, out Hotkey hotkey)
    {
        hotkey = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        bool win = false, ctrl = false, alt = false, shift = false;
        uint vk = 0;
        foreach (string raw in text.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "win": win = true; break;
                case "ctrl" or "control": ctrl = true; break;
                case "alt": alt = true; break;
                case "shift": shift = true; break;
                default:
                    if (vk != 0) return false;
                    vk = KeyFromName(raw);
                    if (vk == 0) return false;
                    break;
            }
        }
        // A bare key or Shift+key would block normal typing.
        if (vk == 0 || !(win || ctrl || alt)) return false;
        hotkey = new Hotkey(win, ctrl, alt, shift, vk);
        return true;
    }

    private static uint KeyFromName(string name)
    {
        string n = name.ToUpperInvariant();
        if (n.Length == 1 && n[0] is >= 'A' and <= 'Z' or >= '0' and <= '9') return n[0];
        if (n.Length is 2 or 3 && n[0] == 'F' && int.TryParse(n.AsSpan(1), out int f) && f is >= 1 and <= 24) return (uint)(0x6F + f);
        return n switch
        {
            "SPACE" => 0x20,
            "INSERT" or "INS" => 0x2D,
            "`" or "OEM3" => 0xC0,
            "." => 0xBE,
            "," => 0xBC,
            _ => 0,
        };
    }

    public override string ToString()
    {
        var parts = new List<string>(5);
        if (Ctrl) parts.Add("Ctrl");
        if (Alt) parts.Add("Alt");
        if (Shift) parts.Add("Shift");
        if (Win) parts.Insert(0, "Win");
        parts.Add(Vk switch
        {
            >= 'A' and <= 'Z' or >= '0' and <= '9' => ((char)Vk).ToString(),
            >= 0x70 and <= 0x87 => "F" + (Vk - 0x6F),
            0x20 => "Space",
            0x2D => "Insert",
            0xC0 => "`",
            0xBE => ".",
            0xBC => ",",
            _ => $"0x{Vk:X2}",
        });
        return string.Join('+', parts);
    }
}
