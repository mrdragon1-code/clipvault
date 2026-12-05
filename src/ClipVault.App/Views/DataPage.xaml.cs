using ClipVault.Core;
using ClipVault.Core.Localization;
using ClipVault.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace ClipVault.App.Views;

public sealed partial class DataPage : Page
{
    public DataViewModel Vm { get; } = new(App.Current.Vault, new ThreadPoolWorker(), AppPaths.DataDir, App.Current.Restart);

    public DataPage()
    {
        InitializeComponent();
        Loaded += async (_, _) => await Vm.RefreshAsync();
    }

    private async void OnClearHistory(object sender, RoutedEventArgs e)
    {
        if (await this.ConfirmAsync(Strings.ClearHistoryTitle, Strings.ClearHistoryBody, Strings.ClearHistory))
            await Vm.ClearAsync(keepProtected: true);
    }

    private async void OnClearItems(object sender, RoutedEventArgs e)
    {
        if (await this.ConfirmAsync(Strings.ClearItemsTitle, Strings.ClearItemsBody, Strings.ClearItems))
            await Vm.ClearAsync(keepProtected: false);
    }

    private async void OnResetAll(object sender, RoutedEventArgs e)
    {
        if (await this.ConfirmAsync(Strings.ResetAllTitle, Strings.ResetAllBody, Strings.ResetAllAction, Strings.ResetAllCheck)
            && !Vm.ResetAll())
            await this.NoticeAsync(Strings.ResetAll, Strings.ResetFailed);
    }
}
