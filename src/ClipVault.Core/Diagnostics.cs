namespace ClipVault.Core;

public static class AppPaths
{
    public static string DataDir { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ClipVault");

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
    internal static string Path { get; set; } = AppPaths.LogFile;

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
