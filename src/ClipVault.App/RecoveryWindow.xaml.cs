using Microsoft.UI.Xaml;

namespace ClipVault.App;

public sealed partial class RecoveryWindow : Window
{
    private readonly Action _reset;

    public RecoveryWindow(Action reset)
    {
        InitializeComponent();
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
            Error.Text = "Non riesco a spostare i file. Chiudi altri programmi che li usano e riprova.";
            Error.Visibility = Visibility.Visible;
        }
        catch (Exception ex)
        {
            ClipVault.Core.DiagLog.Write("reset-failed-" + ex.GetType().Name);
            Error.Text = "Il nuovo archivio non si apre. Riavvia il PC e riprova; se non basta, reinstalla ClipVault.";
            Error.Visibility = Visibility.Visible;
        }
    }

    private void OnExit(object sender, RoutedEventArgs e) => Application.Current.Exit();
}
