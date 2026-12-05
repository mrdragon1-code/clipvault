using ClipVault.Core.Localization;
using Microsoft.UI.Xaml.Controls;

namespace ClipVault.App.Views;

public sealed partial class AboutPage : Page
{
    public string VersionText { get; } = Strings.Version(typeof(AboutPage).Assembly.GetName().Version!.ToString(3));

    public AboutPage() => InitializeComponent();
}
