using ClipVault.Core.Theming;
using ClipVault.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace ClipVault.App.Views;

public sealed partial class AppearancePage : Page, IDisposable
{
    public AppearanceViewModel Vm { get; } = new(App.Current.Store);

    public AppearancePage() => InitializeComponent();

    public void Dispose() => Vm.Dispose();

    /// <summary>The accent in use; an empty text is the Windows one.</summary>
    public Brush SwatchBrush(string accent) => new SolidColorBrush(ColorOf(accent));

    private static Color ColorOf(string accent) => Rgb.TryParse(accent, out var color)
        ? ThemeService.ToColor(color)
        : (Color)Application.Current.Resources["SystemAccentColor"];

    private void OnAccentOpening(object sender, object e) => Picker.Color = ColorOf(Vm.AccentSwatch);

    private async void OnApplyAccent(object sender, RoutedEventArgs e)
    {
        var c = Picker.Color;
        AccentFlyout.Hide();
        await Vm.SetAccentAsync(new Rgb(c.R, c.G, c.B));
    }

    private async void OnResetAccent(object sender, RoutedEventArgs e) => await Vm.ResetAccentAsync();
}
