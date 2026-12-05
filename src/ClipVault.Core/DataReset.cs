using System.Security;

namespace ClipVault.Core;

/// <summary>
/// Erases everything ClipVault keeps on this PC. The running copy only leaves a request and restarts; the new one
/// deletes the files before opening any of them. The request is removed last, so an interrupted reset starts over.
/// </summary>
public static class DataReset
{
    private const string PendingFile = "reset.pending";

    /// <summary>In the order they go: without the key what is left of the database cannot be read.</summary>
    private static readonly string[] Prefixes = ["key.bin", "vault.db", "events.log"];

    public static void Request(string dataDir) => File.WriteAllBytes(Path.Combine(dataDir, PendingFile), []);

    /// <summary>Does nothing without a request. If a file cannot be deleted it throws and the request stays.</summary>
    /// <param name="restoreSystem">Undoes the changes made to Windows settings. If Windows refuses, that is only
    /// logged: it can refuse for good, and the app must still start.</param>
    /// <returns>True when a reset was carried out.</returns>
    public static bool RunIfPending(string dataDir, Action restoreSystem)
    {
        string request = Path.Combine(dataDir, PendingFile);
        if (!File.Exists(request)) return false;
        string[] files = Directory.GetFiles(dataDir);
        foreach (string prefix in Prefixes)
            foreach (string file in files.Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                File.Delete(file);
        try { restoreSystem(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or SecurityException)
        {
            DiagLog.Write("data-reset-restore-failed-" + e.GetType().Name);
        }
        File.Delete(request);
        return true;
    }
}
