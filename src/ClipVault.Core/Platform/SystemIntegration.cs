using Microsoft.Win32;

namespace ClipVault.Core.Platform;

/// <summary>
/// Per-user registry changes. Every change is recorded under HKCU\Software\ClipVault so
/// <see cref="RestoreAll"/> (run by the uninstaller) can put things back exactly as they were.
/// </summary>
public static class SystemIntegration
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "ClipVault";
    private const string ClipboardKey = @"Software\Microsoft\Clipboard";
    private const string HistoryValue = "EnableClipboardHistory";
    private const string OwnKey = @"Software\ClipVault";
    private const string SavedHistoryValue = "SavedEnableClipboardHistory";
    /// <summary>Marks "the value did not exist before we touched it".</summary>
    private const int Absent = -1;

    /// <summary>Root for tests; production uses the current user hive.</summary>
    internal static RegistryKey Root { get; set; } = Registry.CurrentUser;

    public static bool IsStartupEnabled(string exePath)
    {
        using var k = Root.OpenSubKey(RunKey);
        return k?.GetValue(RunValue) is string v && v.Contains(exePath, StringComparison.OrdinalIgnoreCase);
    }

    public static void SetStartup(bool enabled, string exePath)
    {
        using var k = Root.CreateSubKey(RunKey);
        if (enabled) k.SetValue(RunValue, $"\"{exePath}\" --background");
        else k.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    /// <summary>Turns the built-in history off (remembering the old value) or restores it.</summary>
    public static void SetWindowsHistoryDisabled(bool disabled)
    {
        using var own = Root.CreateSubKey(OwnKey);
        using var clip = Root.CreateSubKey(ClipboardKey);
        object? saved = own.GetValue(SavedHistoryValue);
        if (disabled)
        {
            if (saved == null)
                own.SetValue(SavedHistoryValue, clip.GetValue(HistoryValue) is int cur ? cur : Absent, RegistryValueKind.DWord);
            clip.SetValue(HistoryValue, 0, RegistryValueKind.DWord);
        }
        else if (saved is int old)
        {
            if (old == Absent) clip.DeleteValue(HistoryValue, throwOnMissingValue: false);
            else clip.SetValue(HistoryValue, old, RegistryValueKind.DWord);
            own.DeleteValue(SavedHistoryValue, throwOnMissingValue: false);
        }
    }

    public static bool IsWindowsHistoryDisabledByUs()
    {
        using var k = Root.OpenSubKey(OwnKey);
        return k?.GetValue(SavedHistoryValue) != null;
    }

    /// <summary>Undoes everything: startup entry, Windows history setting, own key.</summary>
    public static void RestoreAll()
    {
        using (var k = Root.OpenSubKey(RunKey, writable: true))
            k?.DeleteValue(RunValue, throwOnMissingValue: false);
        SetWindowsHistoryDisabled(false);
        Root.DeleteSubKeyTree(OwnKey, throwOnMissingSubKey: false);
    }
}
