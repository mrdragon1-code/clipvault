using ClipVault.Core.Localization;
using Microsoft.UI.Xaml;
using WinRT.Interop;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.App;

/// <summary>Mirrors a window for languages read from right to left.</summary>
internal static class ReadingDirection
{
    public static void Apply(Window window, FrameworkElement root)
    {
        if (!AppLanguage.IsRightToLeft) return;
        // The window style mirrors the caption buttons, the property the content.
        nint hwnd = WindowNative.GetWindowHandle(window);
        SetWindowLongPtrW(hwnd, GWL_EXSTYLE, GetWindowLongPtrW(hwnd, GWL_EXSTYLE) | WS_EX_LAYOUTRTL);
        root.FlowDirection = FlowDirection.RightToLeft;
    }
}
