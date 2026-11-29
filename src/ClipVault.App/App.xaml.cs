using System.Security.Cryptography;
using ClipVault.Core;
using ClipVault.Core.Platform;
using ClipVault.Core.Security;
using ClipVault.Core.Vault;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace ClipVault.App;

public partial class App : Application
{
    public static new App Current => (App)Application.Current;

    private readonly DispatcherQueue _ui = DispatcherQueue.GetForCurrentThread();
    private MessageThread? _shell;
    private ClipboardMonitor? _monitor;
    private TrayIcon? _tray;
    private WinVHook? _winV;
    private RegisteredHotkey? _hotkey;
    private Hotkey _activeKey;
    private Timer? _purgeTimer;
    private PopupWindow? _popup;
    private SettingsWindow? _settingsWindow;

    public Vault Vault { get; private set; } = null!;
    public PasteService Paste { get; private set; } = null!;
    public Settings Settings { get; private set; } = new();
    /// <summary>Empty when the shortcut works; otherwise a short reason for the settings page.</summary>
    public string ShortcutProblem { get; private set; } = "";
    public event Action? SettingsChanged;

    public App()
    {
        InitializeComponent();
        // The popup is only hidden, never closed; the tray "Esci" ends the process.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        UnhandledException += (_, e) =>
        {
            DiagLog.Write("unhandled-" + e.Exception.GetType().Name);
            e.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        try
        {
            Start();
        }
        catch (Exception e)
        {
            // Without this the process would stay alive with no UI and hold the single-instance mutex.
            DiagLog.Write("startup-failed-" + e.GetType().Name);
            Core.Interop.Win32.MessageBoxW(0,
                "ClipVault non riesce ad avviarsi. Prova a riavviare il PC; se succede ancora, reinstalla l'app. " +
                "La tua cronologia cifrata resta dov'è.", "ClipVault", 0x10);
            Exit();
        }
    }

    private void Start()
    {
        if (!OpenVault()) return;

        _shell = new MessageThread(Program.ShellWindowClass, "ClipVault shell");
        _shell.Error += e => DiagLog.Write("shell-error-" + e.GetType().Name);
        _shell.AddHandler((msg, _, _) =>
        {
            if (msg == Program.WM_SHOW_SETTINGS) _ui.TryEnqueue(ShowSettings);
            else if (msg == Program.WM_QUIT_APP) _ui.TryEnqueue(Shutdown);
            else return null;
            return 0;
        });
        Paste = new PasteService(_shell);
        Settings = Vault.GetSettings();

        _monitor = new ClipboardMonitor(_shell, Vault) { Paused = Settings.Paused };
        _monitor.Diagnostic += DiagLog.Write;
        _monitor.Captured += _ => _ui.TryEnqueue(() => _popup?.OnCaptured());

        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        _tray = new TrayIcon(_shell, icon, TrayTip()) { IsPaused = () => Settings.Paused };
        _tray.Command += c => _ui.TryEnqueue(() => OnTray(c));

        _popup = new PopupWindow();
        ApplySystemSettings(Settings);
        ApplyShortcut(Settings.Hotkey);

        // Retention: at start and then hourly; inserts enforce count and size limits immediately.
        _purgeTimer = new Timer(_ => SafePurge(), null, TimeSpan.Zero, TimeSpan.FromHours(1));

        if (!Program.Background) ShowSettings();
    }

    private bool OpenVault()
    {
        try
        {
            byte[] key = KeyStore.LoadOrCreate(AppPaths.KeyFile);
            try { Vault = Vault.Open(AppPaths.Database, key); }
            finally { CryptographicOperations.ZeroMemory(key); }
            return true;
        }
        catch (Exception e) when (e is CryptographicException or VaultException { IsWrongKey: true })
        {
            DiagLog.Write("vault-open-failed-" + e.GetType().Name);
            // The key cannot open the database (other Windows account, restored backup, damage).
            new RecoveryWindow(ResetVault).Activate();
            return false;
        }
    }

    /// <summary>Moves the unreadable files aside and starts with an empty vault.</summary>
    private void ResetVault()
    {
        string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        foreach (string f in new[] { AppPaths.Database, AppPaths.Database + "-wal", AppPaths.Database + "-shm", AppPaths.KeyFile })
            if (File.Exists(f)) File.Move(f, $"{f}.unreadable-{stamp}");
        DiagLog.Write("vault-reset");
        Start();
    }

    private void SafePurge()
    {
        try { Vault.Purge(); }
        catch (VaultException e) { DiagLog.Write($"purge-failed:{e.Code}"); }
    }

    private string TrayTip() => Settings.Paused ? "ClipVault, cattura in pausa" : $"ClipVault, {Settings.Hotkey} per aprire";

    private void OnTray(TrayCommand c)
    {
        switch (c)
        {
            case TrayCommand.Open: ShowPopup(); break;
            case TrayCommand.Settings: ShowSettings(); break;
            case TrayCommand.TogglePause:
                var s = Settings.Clone();
                s.Paused = !s.Paused;
                SaveSettings(s);
                break;
            case TrayCommand.Exit: Shutdown(); break;
        }
    }

    public void ShowPopup() => _popup?.ShowAtCursor();

    public void ShowSettings()
    {
        if (_settingsWindow == null)
        {
            _settingsWindow = new SettingsWindow();
            _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        }
        _settingsWindow.Activate();
    }

    /// <summary>Stores settings (Rust clamps them) and applies what lives on the Windows side.</summary>
    public void SaveSettings(Settings s)
    {
        var old = Settings;
        Vault.SetSettings(s);
        Settings = Vault.GetSettings();
        if (_monitor != null) _monitor.Paused = Settings.Paused;
        ApplySystemSettings(Settings);
        if (old.Hotkey != Settings.Hotkey && !ApplyShortcut(Settings.Hotkey))
        {
            // Keep settings truthful: the previous shortcut is the one still working.
            var keep = Settings.Clone();
            keep.Hotkey = old.Hotkey;
            Vault.SetSettings(keep);
            Settings = Vault.GetSettings();
        }
        _tray?.SetTip(TrayTip());
        SettingsChanged?.Invoke();
    }

    private void ApplySystemSettings(Settings s)
    {
        try
        {
            string exe = Environment.ProcessPath!;
            if (s.StartWithWindows != SystemIntegration.IsStartupEnabled(exe)) SystemIntegration.SetStartup(s.StartWithWindows, exe);
            if (s.DisableWindowsHistory != SystemIntegration.IsWindowsHistoryDisabledByUs())
                SystemIntegration.SetWindowsHistoryDisabled(s.DisableWindowsHistory);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            DiagLog.Write("registry-failed-" + e.GetType().Name);
        }
        var theme = s.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };
        _popup?.SetTheme(theme);
        _settingsWindow?.SetTheme(theme);
    }

    /// <summary>
    /// Registers the new shortcut first and only then releases the old one, so a shortcut that another app
    /// already owns leaves the previous one working. Returns false (and keeps the old one) on failure.
    /// </summary>
    private bool ApplyShortcut(string text)
    {
        if (!Hotkey.TryParse(text, out var key)) key = Hotkey.Default;
        if (key == _activeKey && (_winV != null || _hotkey != null)) return true; // nothing to change
        bool hadOne = _winV != null || _hotkey != null;
        WinVHook? newHook = null;
        RegisteredHotkey? newHotkey = null;
        try
        {
            if (key.IsWinV)
            {
                // Disposing first is required here: the hook thread's window class name is fixed.
                _winV?.Dispose();
                _winV = null;
                newHook = new WinVHook();
                newHook.Pressed += () => _ui.TryEnqueue(ShowPopup);
            }
            else
            {
                newHotkey = new RegisteredHotkey(_shell!, key);
                newHotkey.Pressed += () => _ui.TryEnqueue(ShowPopup);
            }
        }
        catch (Exception e)
        {
            ShortcutProblem = key.IsWinV
                ? "Windows non ha permesso di intercettare Win+V. Riprova o riavvia ClipVault."
                : hadOne
                    ? $"{key} è già usata da un'altra app. Resta attiva la scorciatoia precedente."
                    : $"{key} è già usata da un'altra app. Scegline un'altra nelle impostazioni.";
            DiagLog.Write("shortcut-failed-" + e.GetType().Name);
            return false;
        }
        if (newHook != null)
        {
            _hotkey?.Dispose();
            _hotkey = null;
            _winV = newHook;
        }
        else
        {
            _hotkey?.Dispose();
            _winV?.Dispose();
            _winV = null;
            _hotkey = newHotkey;
        }
        _activeKey = key;
        ShortcutProblem = "";
        return true;
    }

    public void Shutdown()
    {
        _purgeTimer?.Dispose();
        _winV?.Dispose();
        _hotkey?.Dispose();
        _monitor?.Dispose();
        _tray?.Dispose();
        _shell?.Dispose();
        _popup?.CloseForExit();
        _settingsWindow?.Close();
        Vault.Dispose();
        Exit();
    }
}
