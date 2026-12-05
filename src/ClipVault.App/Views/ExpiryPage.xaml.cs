using ClipVault.Core.Localization;
using ClipVault.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace ClipVault.App.Views;

public sealed partial class ExpiryPage : Page, IDisposable
{
    public ExpiryViewModel Vm { get; }

    public ExpiryPage()
    {
        Vm = new ExpiryViewModel(App.Current.Store, App.Current.Vault, new ThreadPoolWorker(),
            count => this.ConfirmAsync(Strings.StricterTitle,
                Strings.StricterBody(count.ToString("N0", AppLanguage.Format)), Strings.ApplyAndDelete));
        InitializeComponent();
    }

    public void Dispose() => Vm.Dispose();
}
