using ClipVault.Core.Localization;
using Microsoft.UI.Xaml;

namespace ClipVault.App;

public sealed partial class RecoveryWindow : Window
{
    private readonly Action _reset;

    public RecoveryWindow(Action reset)
    {
        InitializeComponent();
        ReadingDirection.Apply(this, Root);
        _reset = reset;
        AppWindow.Resize(new Windows.Graphics.SizeInt32(640, 360));
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        try
        {
            _reset();
            Close();
        }
        catch (IOException)
        {
            Error.Text = Strings.RecoveryMoveFailed;
            Error.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ClipVault.Core.DiagLog.Write("reset-failed-" + ex.GetType().Name);
            Error.Text = Strings.RecoveryOpenFailed;
            Error.Visibility = Visibility.Visible;
        }
    }

    private void OnExit(object sender, RoutedEventArgs e) => Application.Current.Exit();
}
