using ClipVault.App.Views;
using ClipVault.Core.Localization;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace ClipVault.App;

/// <summary>Every change is saved right away; there is no Save button to forget.</summary>
public sealed partial class SettingsWindow : Window
{
    /// <summary>The tag of the section on screen.</summary>
    public string CurrentSection => (Nav.SelectedItem as NavigationViewItem)?.Tag as string ?? "general";

    public SettingsWindow(string section = "general")
    {
        InitializeComponent();
        Title = Strings.SettingsWindowTitle;
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico"));
        PlaceCentered();
        ThemeService.Dress(this, Root, new MicaBackdrop());
        SetTheme(App.ThemeOf(App.Current.Settings));
        Nav.SelectedItem = Nav.MenuItems.OfType<NavigationViewItem>().First(i => (string)i.Tag == section);
        Closed += (_, _) => Leave();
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
        int w = Math.Min((int)(900 * scale), area.Width), h = Math.Min((int)(720 * scale), area.Height);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y + (area.Height - h) / 2, w, h));
    }

    private void OnSection(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        Leave();
        Section.Children.Clear();
        Section.Children.Add(args.SelectedItemContainer?.Tag switch
        {
            "appearance" => new AppearancePage(),
            "capture" => new CapturePage(),
            "privacy" => new PrivacyPage(),
            "expiry" => new ExpiryPage(),
            "data" => new DataPage(),
            "about" => new AboutPage(),
            _ => (Page)new GeneralPage(),
        });
        Scroller.ChangeView(null, 0, null, disableAnimation: true);
    }

    /// <summary>The page being left stops following the settings.</summary>
    private void Leave()
    {
        foreach (var page in Section.Children.OfType<IDisposable>()) page.Dispose();
    }
}
