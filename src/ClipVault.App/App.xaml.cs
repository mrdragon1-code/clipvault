using System.Diagnostics;
using System.Security.Cryptography;
using ClipVault.Core;
using ClipVault.Core.Localization;
using ClipVault.Core.Platform;
using ClipVault.Core.Security;
using ClipVault.Core.Theming;
using ClipVault.Core.Vault;
using ClipVault.Core.ViewModels;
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
    private string _activeShortcut = ""; // the stored text of the working shortcut
    private Timer? _purgeTimer;
    private PopupWindow? _popup;
    private SettingsWindow? _settingsWindow;

    public Vault Vault { get; private set; } = null!;
    public PasteService Paste { get; private set; } = null!;
    public SettingsStore Store { get; private set; } = null!;
    public Settings Settings => Store.Current;
    /// <summary>Null when the shortcut works.</summary>
    public ShortcutIssue? ShortcutIssue { get; private set; }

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
            MessageBoxes.ShowError(Strings.StartupFailed);
            Exit();
        }
    }

    private void Start()
    {
        AppLanguage.Use(""); // follows Windows until the saved choice can be read
        if (!OpenVault()) return;
        Store = new SettingsStore(Vault, new ThreadPoolWorker());
        Store.Changed += OnSettingsChanged;
        AppLanguage.Use(Settings.Language);
        ThemeService.Apply(Look.From(Settings));

        _shell = new MessageThread(AppPaths.Profile.ShellWindowClass, "ClipVault shell");
        _shell.Error += e => DiagLog.Write("shell-error-" + e.GetType().Name);
        _shell.AddHandler((msg, _, _) =>
        {
            if (msg == Program.WM_SHOW_SETTINGS) _ui.TryEnqueue(ShowSettings);
            else if (msg == Program.WM_QUIT_APP) _ui.TryEnqueue(Shutdown);
            else return null;
            return 0;
        });
        Paste = new PasteService(_shell);

        _monitor = new ClipboardMonitor(_shell, Vault) { Paused = Settings.Paused };
        _monitor.Diagnostic += DiagLog.Write;
        _monitor.Captured += _ => _ui.TryEnqueue(() => _popup?.OnCaptured());

        string icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        _tray = new TrayIcon(_shell, icon, TrayTip()) { IsPaused = () => Settings.Paused };
        _tray.Command += c => _ui.TryEnqueue(() => OnTray(c));

        _popup = new PopupWindow();
        ApplySystemSettings(Settings);
        ApplyShortcut(Settings.Hotkey);

        // Expired items are already hidden from the list; this removes them. Inserts enforce the limits.
        _purgeTimer = new Timer(_ => SafePurge(), null, TimeSpan.Zero, TimeSpan.FromMinutes(1));

        if (!Program.Background) ShowSettings();
    }

    private bool OpenVault()
    {
        try
        {
#if SANDBOX
            bool isNew = !File.Exists(AppPaths.Database);
#endif
            byte[] key = KeyStore.LoadOrCreate(AppPaths.KeyFile);
            try { Vault = Vault.Open(AppPaths.Database, key); }
            finally { CryptographicOperations.ZeroMemory(key); }
#if SANDBOX
            // A test copy must not start collecting what is copied on this PC.
            if (isNew)
            {
                var paused = Vault.GetSettings();
                paused.Paused = true;
                Vault.SetSettings(paused);
            }
#endif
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

    private string TrayTip()
    {
        string name = AppPaths.Profile.ChangesWindows ? "ClipVault" : "ClipVault (sandbox)";
        return Settings.Paused ? Strings.TrayTipPaused(name) : Strings.TrayTipOpen(name, Settings.Hotkey);
    }

    private void OnTray(TrayCommand c)
    {
        switch (c)
        {
            case TrayCommand.Open: ShowPopup(); break;
            case TrayCommand.Settings: ShowSettings(); break;
            case TrayCommand.TogglePause: _ = Store.UpdateAsync(s => s.Paused = !s.Paused); break;
            case TrayCommand.Exit: Shutdown(); break;
        }
    }

    public void ShowPopup() => _popup?.ShowAtCursor();

    public void ShowSettings()
    {
        _settingsWindow ??= NewSettingsWindow("general");
        _settingsWindow.Activate();
    }

    private SettingsWindow NewSettingsWindow(string section)
    {
        var window = new SettingsWindow(section);
        window.Closed += (_, _) =>
        {
            if (_settingsWindow == window) _settingsWindow = null;
        };
        return window;
    }

    /// <summary>Accent, theme and row size reach only new windows, so the open ones are replaced.</summary>
    private void RecreateWindows()
    {
        _popup?.CloseForExit();
        _popup = new PopupWindow();
        _popup.SetTheme(ThemeOf(Settings));
        if (_settingsWindow is not { } old) return;
        _settingsWindow = NewSettingsWindow(old.CurrentSection);
        _settingsWindow.AppWindow.MoveAndResize(new(old.AppWindow.Position.X, old.AppWindow.Position.Y,
            old.AppWindow.Size.Width, old.AppWindow.Size.Height));
        _settingsWindow.Activate();
        old.Close();
    }

    /// <summary>Applies what lives on the Windows side after every saved change.</summary>
    private void OnSettingsChanged(Settings before, Settings now)
    {
        if (_monitor != null) _monitor.Paused = now.Paused;
        ApplySystemSettings(now);
        var look = Look.From(now);
        if (look != Look.From(before))
        {
            ThemeService.Apply(look);
            _ui.TryEnqueue(RecreateWindows); // not while the control that made the change is still busy
        }
        if (before.Hotkey != now.Hotkey && !ApplyShortcut(now.Hotkey) && (_winV != null || _hotkey != null))
        {
            // Keep settings truthful: the previous shortcut is the one still working.
            string working = _activeShortcut;
            _ = Store.UpdateAsync(s => { if (s.Hotkey == now.Hotkey) s.Hotkey = working; });
        }
        _tray?.SetTip(TrayTip());
    }

    private void ApplySystemSettings(Settings s)
    {
        try
        {
            if (AppPaths.Profile.ChangesWindows)
            {
                string exe = Environment.ProcessPath!;
                if (s.StartWithWindows != SystemIntegration.IsStartupEnabled(exe)) SystemIntegration.SetStartup(s.StartWithWindows, exe);
                if (s.DisableWindowsHistory != SystemIntegration.IsWindowsHistoryDisabledByUs())
                    SystemIntegration.SetWindowsHistoryDisabled(s.DisableWindowsHistory);
            }
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException)
        {
            DiagLog.Write("registry-failed-" + e.GetType().Name);
        }
        _popup?.SetTheme(ThemeOf(s));
        _settingsWindow?.SetTheme(ThemeOf(s));
    }

    internal static ElementTheme ThemeOf(Settings s) =>
        s.Theme switch { "light" => ElementTheme.Light, "dark" => ElementTheme.Dark, _ => ElementTheme.Default };

    /// <summary>
    /// Registers the new shortcut first and only then releases the old one, so a shortcut that another app
    /// already owns leaves the previous one working. Returns false (and keeps the old one) on failure.
    /// </summary>
    private bool ApplyShortcut(string text)
    {
        if (!Hotkey.TryParse(text, out var key)) key = Hotkey.Default;
        // Win+V is taken with a keyboard hook; a test copy leaves it to the installed app.
        if (key.IsWinV && !AppPaths.Profile.ChangesWindows) Hotkey.TryParse("Ctrl+Alt+Shift+V", out key);
        if (key == _activeKey && (_winV != null || _hotkey != null))
        {
            _activeShortcut = text;
            return true; // nothing to change
        }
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
            ShortcutIssue = new(key.IsWinV ? ShortcutProblem.WinVBlocked
                : hadOne ? ShortcutProblem.TakenKeptPrevious : ShortcutProblem.Taken, key);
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
        _activeShortcut = text;
        ShortcutIssue = null;
        return true;
    }

    /// <summary>Starts a new copy, which waits for this one to leave, then quits.</summary>
    public void Restart()
    {
        Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--restart") { UseShellExecute = false });
        Shutdown();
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
