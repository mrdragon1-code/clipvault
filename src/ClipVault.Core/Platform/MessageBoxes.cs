using ClipVault.Core.Localization;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

/// <summary>The plain Windows message, for failures before or without any window of the app.</summary>
public static class MessageBoxes
{
    private const uint ErrorIcon = 0x10, RightAligned = 0x80000, ReadsRightToLeft = 0x100000;

    public static void ShowError(string text) => MessageBoxW(0, text, "ClipVault", ErrorFlags(AppLanguage.IsRightToLeft));

    internal static uint ErrorFlags(bool rightToLeft) => ErrorIcon | (rightToLeft ? RightAligned | ReadsRightToLeft : 0);
}
