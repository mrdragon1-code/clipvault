using ClipVault.Core;
using ClipVault.Core.Localization;
using ClipVault.Core.Platform;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.App;

public static class Program
{
    public const uint WM_SHOW_SETTINGS = WM_APP + 3;
    public const uint WM_QUIT_APP = WM_APP + 4;

    /// <summary>True when started by the Run key at logon: stay in the tray.</summary>
    public static bool Background { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
#if SANDBOX
        AppPaths.Profile = AppProfile.Sandbox;
#endif
        if (args.Contains("--cleanup", StringComparer.OrdinalIgnoreCase))
        {
            // Called by the uninstaller: undo every system change.
            if (AppPaths.Profile.ChangesWindows) SystemIntegration.RestoreAll();
            return 0;
        }
        Background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        bool quit = args.Contains("--quit", StringComparer.OrdinalIgnoreCase);

        using var mutex = new Mutex(initiallyOwned: true, AppPaths.Profile.InstanceMutex, out bool first);
        if (!first && args.Contains("--restart", StringComparer.OrdinalIgnoreCase))
        {
            // The copy that asked for the restart is still closing.
            try { first = mutex.WaitOne(TimeSpan.FromSeconds(10)); }
            catch (AbandonedMutexException) { first = true; }
        }
        if (!first)
        {
            nint shell = FindWindowExW(0, 0, AppPaths.Profile.ShellWindowClass, null);
            if (shell != 0) PostMessageW(shell, quit ? WM_QUIT_APP : WM_SHOW_SETTINGS, 0, 0);
            if (quit)
            {
                // Used by the installer: wait until the running copy has released its files.
                try { mutex.WaitOne(TimeSpan.FromSeconds(10)); }
                catch (AbandonedMutexException) { }
            }
            return 0;
        }
        if (quit) return 0;

        Directory.CreateDirectory(AppPaths.DataDir);
        if (!FinishReset()) return 1;
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var ctx = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(ctx);
            _ = new App();
        });
        return 0;
    }

    /// <summary>Erases the data when the last run asked for it, before anything opens it.</summary>
    private static bool FinishReset()
    {
        try
        {
            if (DataReset.RunIfPending(AppPaths.DataDir, () =>
                {
                    if (AppPaths.Profile.ChangesWindows) SystemIntegration.RestoreAll();
                }))
                DiagLog.Write("data-reset");
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            DiagLog.Write("data-reset-failed-" + e.GetType().Name);
            AppLanguage.Use(""); // the saved choice may be gone with the rest
            MessageBoxes.ShowError(Strings.ResetFailed);
            return false;
        }
    }
}
