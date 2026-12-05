namespace ClipVault.Core;

/// <summary>
/// The names that tell one running copy apart from another. The sandbox (debug builds) shares nothing with the
/// installed app and leaves Windows settings alone.
/// </summary>
public sealed record AppProfile(string DataFolder, string InstanceMutex, string ShellWindowClass, bool ChangesWindows)
{
    public static AppProfile Real { get; } = new("ClipVault", @"Local\ClipVault.Instance", "ClipVault.Shell", true);

    public static AppProfile Sandbox { get; } =
        new("ClipVault.Sandbox", @"Local\ClipVault.Sandbox.Instance", "ClipVault.Sandbox.Shell", false);

    public string DataDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), DataFolder);
}

public static class AppPaths
{
    /// <summary>Set once, first thing in Main.</summary>
    public static AppProfile Profile { get; set; } = AppProfile.Real;

    public static string DataDir => Profile.DataDir;
    public static string Database => Path.Combine(DataDir, "vault.db");
    public static string KeyFile => Path.Combine(DataDir, "key.bin");
    public static string LogFile => Path.Combine(DataDir, "events.log");
}

/// <summary>
/// Event log for troubleshooting. Accepts only fixed event codes (letters, digits, '-', ':'), so clipboard
/// content can never end up in it, even by mistake. Size is capped.
/// </summary>
public static class DiagLog
{
    private const long MaxBytes = 256 * 1024;
    private static readonly Lock Gate = new();
    private static string? _path;
    internal static string Path { get => _path ?? AppPaths.LogFile; set => _path = value; }

    public static void Write(string code)
    {
        if (!IsSafe(code)) code = "invalid-event-code";
        try
        {
            lock (Gate)
            {
                var fi = new FileInfo(Path);
                if (fi.Exists && fi.Length > MaxBytes)
                    File.Move(Path, Path + ".old", overwrite: true);
                File.AppendAllText(Path, $"{DateTime.UtcNow:O} {code}{Environment.NewLine}");
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static bool IsSafe(string code) =>
        code.Length is > 0 and <= 64 && code.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or ':' or '_');
}
