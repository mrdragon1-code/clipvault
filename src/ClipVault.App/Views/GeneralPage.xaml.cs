using ClipVault.Core.Localization;
using ClipVault.Core.Platform;
using ClipVault.Core.ViewModels;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace ClipVault.App.Views;

public sealed partial class GeneralPage : Page, IDisposable
{
    public GeneralViewModel Vm { get; } =
        new(App.Current.Store, () => App.Current.ShortcutIssue, App.Current.Restart);

    public GeneralPage() => InitializeComponent();

    public void Dispose() => Vm.Dispose();

    private void OnShortcutFocus(object sender, RoutedEventArgs e) => ShortcutCard.Description = Strings.ShortcutRecording;

    private void OnShortcutBlur(object sender, RoutedEventArgs e) => ShortcutCard.Description = Strings.ShortcutHint;

    private async void OnShortcutKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Tab) return;
        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            ShortcutReset.Focus(FocusState.Programmatic);
            return;
        }
        if (e.Key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or VirtualKey.LeftWindows
            or VirtualKey.RightWindows or VirtualKey.LeftControl or VirtualKey.RightControl
            or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftMenu or VirtualKey.RightMenu)
            return;

        var parts = new List<string>(5);
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) parts.Add("Win");
        if (Down(VirtualKey.Control)) parts.Add("Ctrl");
        if (Down(VirtualKey.Menu)) parts.Add("Alt");
        if (Down(VirtualKey.Shift)) parts.Add("Shift");
        parts.Add(KeyName(e.Key));
        await Vm.SetShortcutAsync(string.Join('+', parts));
    }

    private async void OnResetShortcut(object sender, RoutedEventArgs e) =>
        await Vm.SetShortcutAsync(Hotkey.Default.ToString());

    private static bool Down(VirtualKey k) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(CoreVirtualKeyStates.Down);

    private static string KeyName(VirtualKey k) => k switch
    {
        >= VirtualKey.A and <= VirtualKey.Z => ((char)k).ToString(),
        >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((char)k).ToString(),
        >= VirtualKey.F1 and <= VirtualKey.F24 => "F" + (k - VirtualKey.F1 + 1),
        VirtualKey.Space => "Space",
        VirtualKey.Insert => "Insert",
        _ => k.ToString(),
    };
}
