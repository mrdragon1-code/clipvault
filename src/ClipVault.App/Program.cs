using ClipVault.Core;
using ClipVault.Core.Platform;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.App;

public static class Program
{
    public const string ShellWindowClass = "ClipVault.Shell";
    public const uint WM_SHOW_SETTINGS = WM_APP + 3;
    public const uint WM_QUIT_APP = WM_APP + 4;
    private const string InstanceMutex = @"Local\ClipVault.Instance";

    /// <summary>True when started by the Run key at logon: stay in the tray.</summary>
    public static bool Background { get; private set; }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Contains("--cleanup", StringComparer.OrdinalIgnoreCase))
        {
            // Called by the uninstaller: undo every system change.
            SystemIntegration.RestoreAll();
            return 0;
        }
        Background = args.Contains("--background", StringComparer.OrdinalIgnoreCase);
        bool quit = args.Contains("--quit", StringComparer.OrdinalIgnoreCase);

        using var mutex = new Mutex(initiallyOwned: true, InstanceMutex, out bool first);
        if (!first)
        {
            nint shell = FindWindowExW(0, 0, ShellWindowClass, null);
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
        WinRT.ComWrappersSupport.InitializeComWrappers();
        Application.Start(p =>
        {
            var ctx = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
            SynchronizationContext.SetSynchronizationContext(ctx);
            _ = new App();
        });
        return 0;
    }
}
