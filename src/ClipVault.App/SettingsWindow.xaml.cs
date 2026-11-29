using System.Collections.ObjectModel;
using ClipVault.Core;
using ClipVault.Core.Platform;
using ClipVault.Core.Vault;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;

namespace ClipVault.App;

/// <summary>Every change is saved right away; there is no Save button to forget.</summary>
public sealed partial class SettingsWindow : Window
{
    private readonly ObservableCollection<string> _apps = [];
    private bool _loading;
    private string _hotkeyBeforeEdit = "";

    private static App App => App.Current;

    public SettingsWindow()
    {
        InitializeComponent();
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        PlaceCentered();
        Apps.ItemsSource = _apps;
        Load(App.Settings);
        SetTheme(App.Settings.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default });
        App.SettingsChanged += OnExternalChange;
        Closed += (_, _) => App.SettingsChanged -= OnExternalChange;
    }

    public void SetTheme(ElementTheme theme)
    {
        Root.RequestedTheme = theme;
        // The system title bar does not follow XAML themes by itself.
        AppWindow.TitleBar.PreferredTheme = theme switch
        {
            ElementTheme.Light => TitleBarTheme.Light,
            ElementTheme.Dark => TitleBarTheme.Dark,
            _ => TitleBarTheme.UseDefaultAppMode,
        };
    }

    /// <summary>Normal (not maximized) window, centred on the primary screen and never larger than it.</summary>
    private void PlaceCentered()
    {
        if (AppWindow.Presenter is OverlappedPresenter p) p.Restore();
        double scale = Core.Interop.Win32.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        var area = DisplayArea.Primary.WorkArea;
        int w = Math.Min((int)(760 * scale), area.Width), h = Math.Min((int)(820 * scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    private void OnExternalChange() => DispatcherQueue.TryEnqueue(() => Load(App.Settings));

    private void Load(Settings s)
    {
        _loading = true;
        try
        {
            StartWithWindows.IsOn = s.StartWithWindows;
            DisableHistory.IsOn = s.DisableWindowsHistory;
            Paused.IsOn = s.Paused;
            Theme.SelectedIndex = s.Theme switch { "light" => 1, "dark" => 2, _ => 0 };
            Hotkey.Text = s.Hotkey;
            ShowHotkeyError(App.ShortcutProblem);

            CapText.IsChecked = s.Capture.Text;
            CapLinks.IsChecked = s.Capture.Links;
            CapImages.IsChecked = s.Capture.Images;
            CapFiles.IsChecked = s.Capture.Files;
            CapVideos.IsChecked = s.Capture.Videos;

            FiltPasswords.IsChecked = s.Filters.Passwords;
            FiltTokens.IsChecked = s.Filters.Tokens;
            FiltApiKeys.IsChecked = s.Filters.ApiKeys;
            FiltCards.IsChecked = s.Filters.Cards;
            FiltIbans.IsChecked = s.Filters.Ibans;

            var r = s.Retention;
            DaysText.Value = r.TextDays;
            DaysLinks.Value = r.LinkDays;
            DaysImages.Value = r.ImageDays;
            DaysFiles.Value = r.FileDays;
            DaysVideos.Value = r.VideoDays;
            MaxItems.Value = r.MaxItems;
            MaxMb.Value = r.MaxBytes / (1024 * 1024);
            MaxImageMb.Value = s.MaxImageBytes / (1024 * 1024);

            _apps.Clear();
            foreach (var a in s.ExcludedApps) _apps.Add(a);
            UpdateStats();
        }
        finally
        {
            _loading = false;
        }
    }

    private Settings Collect()
    {
        var s = App.Settings.Clone();
        s.StartWithWindows = StartWithWindows.IsOn;
        s.DisableWindowsHistory = DisableHistory.IsOn;
        s.Paused = Paused.IsOn;
        s.Theme = (Theme.SelectedItem as ComboBoxItem)?.Tag as string ?? "system";
        s.Hotkey = Hotkey.Text;
        s.Capture = new CaptureSettings
        {
            Text = CapText.IsChecked == true,
            Links = CapLinks.IsChecked == true,
            Images = CapImages.IsChecked == true,
            Files = CapFiles.IsChecked == true,
            Videos = CapVideos.IsChecked == true,
        };
        s.Filters = new FilterSettings
        {
            Passwords = FiltPasswords.IsChecked == true,
            Tokens = FiltTokens.IsChecked == true,
            ApiKeys = FiltApiKeys.IsChecked == true,
            Cards = FiltCards.IsChecked == true,
            Ibans = FiltIbans.IsChecked == true,
        };
        s.Retention = new RetentionSettings
        {
            TextDays = Num(DaysText, s.Retention.TextDays),
            LinkDays = Num(DaysLinks, s.Retention.LinkDays),
            ImageDays = Num(DaysImages, s.Retention.ImageDays),
            FileDays = Num(DaysFiles, s.Retention.FileDays),
            VideoDays = Num(DaysVideos, s.Retention.VideoDays),
            MaxItems = Num(MaxItems, s.Retention.MaxItems),
            MaxBytes = (ulong)Num(MaxMb, (uint)(s.Retention.MaxBytes >> 20)) << 20,
        };
        s.MaxImageBytes = (ulong)Num(MaxImageMb, (uint)(s.MaxImageBytes >> 20)) << 20;
        s.ExcludedApps = [.. _apps];
        return s;

        // An emptied box keeps the previous value instead of saving NaN.
        static uint Num(NumberBox b, uint fallback) =>
            double.IsNaN(b.Value) ? fallback : (uint)Math.Clamp(Math.Round(b.Value), 0, uint.MaxValue);
    }

    private void Save()
    {
        if (_loading) return;
        try
        {
            App.SaveSettings(Collect());
        }
        catch (VaultException e)
        {
            DiagLog.Write($"settings-save-failed:{e.Code}");
        }
        ShowHotkeyError(App.ShortcutProblem);
        UpdateStats();
    }

    private void OnChanged(object sender, RoutedEventArgs e) => Save();
    private void OnThemeChanged(object sender, SelectionChangedEventArgs e) => Save();
    private async void OnNumberChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (_loading) return;
        var next = Collect();
        if (DeletesMore(App.Settings.Retention, next.Retention))
        {
            bool confirmed;
            try
            {
                confirmed = await ConfirmStricterRetention();
            }
            catch (Exception)
            {
                confirmed = false; // another dialog is open: do nothing destructive
            }
            if (!confirmed)
            {
                Load(App.Settings); // put the previous values back
                return;
            }
        }
        Save();
    }

    /// <summary>True when the new values would remove items right away that the old ones kept.</summary>
    private static bool DeletesMore(RetentionSettings old, RetentionSettings next)
    {
        static bool Stricter(ulong o, ulong n) => n != 0 && (o == 0 || n < o); // 0 = never / unlimited
        return Stricter(old.TextDays, next.TextDays) || Stricter(old.LinkDays, next.LinkDays)
            || Stricter(old.ImageDays, next.ImageDays) || Stricter(old.FileDays, next.FileDays)
            || Stricter(old.VideoDays, next.VideoDays) || Stricter(old.MaxItems, next.MaxItems)
            || Stricter(old.MaxBytes, next.MaxBytes);
    }

    private async Task<bool> ConfirmStricterRetention()
    {
        var dlg = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = "Applicare il nuovo limite?",
            Content = "Le voci che non rientrano più nel limite vengono eliminate subito e non si possono recuperare. Voci fissate e note restano.",
            PrimaryButtonText = "Applica ed elimina",
            CloseButtonText = "Annulla",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = Root.ActualTheme,
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary;
    }

    // ---------- shortcut ----------

    private void OnHotkeyFocus(object sender, RoutedEventArgs e)
    {
        _hotkeyBeforeEdit = Hotkey.Text;
        HotkeyHint.Text = "Premi la combinazione adesso. Esc annulla.";
    }

    private void OnHotkeyBlur(object sender, RoutedEventArgs e) =>
        HotkeyHint.Text = "Seleziona il campo e premi la combinazione. Win+V sostituisce quella di Windows.";

    private void OnHotkeyKeyDown(object sender, KeyRoutedEventArgs e)
    {
        e.Handled = true;
        if (e.Key == VirtualKey.Escape)
        {
            Hotkey.Text = _hotkeyBeforeEdit;
            Root.Focus(FocusState.Programmatic);
            return;
        }
        if (e.Key is VirtualKey.Tab) { e.Handled = false; return; }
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
        string text = string.Join('+', parts);
        if (!Core.Platform.Hotkey.TryParse(text, out var parsed))
        {
            ShowHotkeyError("Usa almeno Ctrl, Alt o Win insieme a una lettera, un numero o un tasto F.");
            return;
        }
        Hotkey.Text = parsed.ToString();
        Save();
    }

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

    private void OnResetHotkey(object sender, RoutedEventArgs e)
    {
        Hotkey.Text = Core.Platform.Hotkey.Default.ToString();
        Save();
    }

    private void ShowHotkeyError(string text)
    {
        HotkeyError.Text = text;
        HotkeyError.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------- excluded apps ----------

    private void OnNewAppKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            AddApp();
            e.Handled = true;
        }
    }

    private void OnAddApp(object sender, RoutedEventArgs e) => AddApp();

    private void AddApp()
    {
        string name = NewApp.Text.Trim().Trim('"');
        name = Path.GetFileName(name).ToLowerInvariant();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            NewAppError.Text = "Scrivi il nome del file del programma, per esempio keepassxc.exe.";
            NewAppError.Visibility = Visibility.Visible;
            return;
        }
        if (!name.EndsWith(".exe", StringComparison.Ordinal)) name += ".exe";
        NewAppError.Visibility = Visibility.Collapsed;
        if (!_apps.Contains(name)) _apps.Add(name);
        NewApp.Text = "";
        Save();
    }

    private void OnRemoveApp(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string name)
        {
            _apps.Remove(name);
            Save();
        }
    }

    // ---------- data ----------

    private void UpdateStats()
    {
        try
        {
            ulong n = App.Vault.Query("", Tab.All, 0, 1).Total;
            Stats.Text = $"{n} voci salvate in {AppPaths.DataDir}";
        }
        catch (VaultException)
        {
            Stats.Text = "";
        }
    }

    private async void OnClearHistory(object sender, RoutedEventArgs e) =>
        await ConfirmAndClear(
            "Cancellare la cronologia?",
            "Vengono eliminate tutte le voci tranne quelle fissate e le note. Non si può annullare.",
            "Cancella la cronologia", keepProtected: true);

    private async void OnClearEverything(object sender, RoutedEventArgs e) =>
        await ConfirmAndClear(
            "Cancellare tutto?",
            "Vengono eliminate tutte le voci, comprese quelle fissate e le note. Non si può annullare.",
            "Cancella tutto", keepProtected: false);

    private async Task ConfirmAndClear(string title, string body, string action, bool keepProtected)
    {
        var dlg = new ContentDialog
        {
            XamlRoot = Root.XamlRoot,
            Title = title,
            Content = body,
            PrimaryButtonText = action,
            CloseButtonText = "Annulla",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = Root.ActualTheme,
        };
        if (await dlg.ShowAsync() != ContentDialogResult.Primary) return;
        try
        {
            await Task.Run(() => App.Vault.ClearAll(keepProtected));
        }
        catch (VaultException ex)
        {
            DiagLog.Write($"clear-failed:{ex.Code}");
        }
        UpdateStats();
    }
}
