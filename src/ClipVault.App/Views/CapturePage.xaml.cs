using ClipVault.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace ClipVault.App.Views;

public sealed partial class CapturePage : Page, IDisposable
{
    public CaptureViewModel Vm { get; } = new(App.Current.Store);

    public CapturePage() => InitializeComponent();

    public void Dispose() => Vm.Dispose();
}
