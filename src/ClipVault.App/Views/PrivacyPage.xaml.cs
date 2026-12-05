using ClipVault.Core.ViewModels;
using ClipVault.Core.Vault;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace ClipVault.App.Views;

public sealed partial class PrivacyPage : Page, IDisposable
{
    public PrivacyViewModel Vm { get; } = new(App.Current.Store, Vault.SensitiveApps());

    public PrivacyPage() => InitializeComponent();

    public void Dispose() => Vm.Dispose();

    private async void OnNewAppKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != VirtualKey.Enter) return;
        e.Handled = true;
        await Vm.AddAppAsync();
    }

    private async void OnAddApp(object sender, RoutedEventArgs e) => await Vm.AddAppAsync();

    private async void OnRemoveApp(object sender, RoutedEventArgs e)
    {
        if ((sender as Button)?.Tag is string name) await Vm.RemoveAppAsync(name);
    }
}
