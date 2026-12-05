using ClipVault.Core.Theming;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace ClipVault.App;

/// <summary>
/// Puts the chosen look on the app's resources and windows. Windows keeps its own colors in high contrast:
/// the accent shades are not used there and the window tint has its own entry in App.xaml.
/// </summary>
internal static class ThemeService
{
    private static Look _look = Look.From(new());

    /// <summary>Takes effect on windows created afterwards.</summary>
    public static void Apply(Look look)
    {
        bool newAccent = look.Accent != _look.Accent;
        _look = look;
        var resources = Application.Current.Resources;
        var a = look.Accent;
        foreach (var (key, shade) in new (string, Rgb?)[]
        {
            ("SystemAccentColor", a?.Base),
            ("SystemAccentColorLight1", a?.Light1), ("SystemAccentColorLight2", a?.Light2), ("SystemAccentColorLight3", a?.Light3),
            ("SystemAccentColorDark1", a?.Dark1), ("SystemAccentColorDark2", a?.Dark2), ("SystemAccentColorDark3", a?.Dark3),
        })
        {
            if (shade is { } color) resources[key] = ToColor(color);
            else resources.Remove(key);
        }
        // Control brushes keep the accent they were first built with, so they are loaded again.
        if (newAccent) resources.MergedDictionaries[0] = new XamlControlsResources();

        Tint("Light", look.Light);
        Tint("Dark", look.Dark);
        resources["RowIconSize"] = look.Compact ? 32.0 : 40.0;
        resources["RowTitleLines"] = look.Compact ? 1 : 2;
        resources["RowMinHeight"] = look.Compact ? 48.0 : 56.0;
        resources["RowPadding"] = new Thickness(0, look.Compact ? 0 : 4, 0, look.Compact ? 0 : 4);
    }

    /// <summary>Backdrop, title bar and reading direction of a window whose root is painted with WindowTintBrush.</summary>
    /// <param name="own">The backdrop this window uses when none is chosen.</param>
    public static void Dress(Window window, FrameworkElement root, SystemBackdrop own)
    {
        window.SystemBackdrop = _look.Backdrop switch
        {
            "mica" => new MicaBackdrop(),
            "acrylic" => new DesktopAcrylicBackdrop(),
            "solid" => null,
            _ => own,
        };
        ReadingDirection.Apply(window, root);
        PaintTitleBar();
        root.Loaded += (_, _) => PaintTitleBar();
        root.ActualThemeChanged += (_, _) => PaintTitleBar();

        void PaintTitleBar()
        {
            Color? color = _look.Tint > 0 && !new AccessibilitySettings().HighContrast
                ? ToColor(root.ActualTheme == ElementTheme.Dark ? _look.Dark : _look.Light)
                : null; // the system's own
            var bar = window.AppWindow.TitleBar;
            bar.BackgroundColor = bar.InactiveBackgroundColor = color;
            bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = color;
        }
    }

    public static Color ToColor(Rgb c) => Color.FromArgb(255, c.R, c.G, c.B);

    private static void Tint(string theme, Rgb color)
    {
        var dictionary = (ResourceDictionary)Application.Current.Resources.ThemeDictionaries[theme];
        ((SolidColorBrush)dictionary["WindowTintBrush"]).Color =
            Color.FromArgb((byte)Math.Round(255 * _look.Tint), color.R, color.G, color.B);
    }
}
