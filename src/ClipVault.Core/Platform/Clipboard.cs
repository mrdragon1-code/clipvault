using System.Runtime.InteropServices;
using System.Text;
using ClipVault.Core.Vault;
using static ClipVault.Core.Interop.Win32;

namespace ClipVault.Core.Platform;

public abstract record ClipContent;
public sealed record TextClip(string Text) : ClipContent;
public sealed record ImageClip(byte[] Data, ImageFormat Format) : ClipContent;
public sealed record FilesClip(IReadOnlyList<string> Paths) : ClipContent;

public enum ReadOutcome
{
    Ok,
    /// <summary>A password manager or similar marked the content as not for history.</summary>
    Excluded,
    /// <summary>Written by ClipVault itself (a paste).</summary>
    Self,
    /// <summary>No supported format.</summary>
    Unsupported,
    /// <summary>Another process kept the clipboard open.</summary>
    Locked,
    TooLarge,
}

public readonly record struct ClipRead(ReadOutcome Outcome, ClipContent? Content, string? SourceApp);

/// <summary>Registered clipboard format ids, resolved once.</summary>
public static class ClipFormats
{
    /// <summary>Presence alone means "do not record" (documented by Microsoft for clipboard monitors).</summary>
    public static readonly uint ExcludeFromMonitor = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    /// <summary>DWORD 0 means "keep out of history".</summary>
    public static readonly uint CanIncludeInHistory = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    /// <summary>DWORD 0 means "do not sync to the cloud"; set on our own writes.</summary>
    public static readonly uint CanUploadToCloud = RegisterClipboardFormatW("CanUploadToCloudClipboard");
    /// <summary>Legacy marker still set by some password managers.</summary>
    public static readonly uint ViewerIgnore = RegisterClipboardFormatW("Clipboard Viewer Ignore");
    public static readonly uint Png = RegisterClipboardFormatW("PNG");
    public static readonly uint Self = RegisterClipboardFormatW("ClipVault.Self");
}

public static class ExclusionPolicy
{
    /// <param name="canIncludeValue">DWORD of CanIncludeInClipboardHistory, null when the format is absent or unreadable.</param>
    public static bool IsExcluded(bool hasExcludeFormat, bool hasViewerIgnore, uint? canIncludeValue) =>
        hasExcludeFormat || hasViewerIgnore || canIncludeValue == 0;
}

/// <summary>Raw clipboard access. Call only from a thread that owns <c>owner</c>.</summary>
public static unsafe class ClipboardIo
{
    /// <summary>Anything bigger is skipped without copying (a 4K screenshot DIB is about 33 MB).</summary>
    public const long MaxReadBytes = 256L * 1024 * 1024;
    /// <summary>The core keeps at most 8 MB of UTF-8 text; 32 MB of UTF-16 covers that with room to spare.</summary>
    public const long MaxTextReadBytes = 32L * 1024 * 1024;

    public static bool TryOpen(nint owner, int attempts = 8)
    {
        int delay = 5;
        for (int i = 0; i < attempts; i++)
        {
            if (OpenClipboard(owner)) return true;
            Thread.Sleep(delay);
            delay = Math.Min(delay * 2, 80);
        }
        return false;
    }

    public static ClipRead Read(nint owner)
    {
        if (!TryOpen(owner)) return new(ReadOutcome.Locked, null, null);
        try
        {
            if (IsClipboardFormatAvailable(ClipFormats.Self)) return new(ReadOutcome.Self, null, null);

            uint? canInclude = null;
            if (IsClipboardFormatAvailable(ClipFormats.CanIncludeInHistory))
            {
                byte[]? b = ReadGlobal(ClipFormats.CanIncludeInHistory, 16);
                if (b is { Length: >= 4 }) canInclude = BitConverter.ToUInt32(b, 0);
            }
            if (ExclusionPolicy.IsExcluded(
                    IsClipboardFormatAvailable(ClipFormats.ExcludeFromMonitor),
                    IsClipboardFormatAvailable(ClipFormats.ViewerIgnore),
                    canInclude))
                return new(ReadOutcome.Excluded, null, null);

            string? app = OwnerApp();
            if (app != null && IsSelf(app)) return new(ReadOutcome.Self, null, null);

            // Files first (Explorer also offers text), then text (Office also offers pictures), then images.
            if (IsClipboardFormatAvailable(CF_HDROP))
            {
                var files = ReadFiles();
                if (files.Count > 0) return new(ReadOutcome.Ok, new FilesClip(files), app);
            }
            if (IsClipboardFormatAvailable(CF_UNICODETEXT))
            {
                nint h = GetClipboardData(CF_UNICODETEXT);
                if (h != 0 && (long)GlobalSize(h) > MaxTextReadBytes) return new(ReadOutcome.TooLarge, null, app);
                string? text = ReadText(h);
                if (!string.IsNullOrEmpty(text)) return new(ReadOutcome.Ok, new TextClip(text), app);
            }
            foreach (var (fmt, kind) in new[] { (ClipFormats.Png, ImageFormat.Png), (CF_DIB, ImageFormat.Dib), (CF_DIBV5, ImageFormat.Dib) })
            {
                if (!IsClipboardFormatAvailable(fmt)) continue;
                byte[]? data = ReadGlobal(fmt, MaxReadBytes);
                if (data == null) return new(ReadOutcome.TooLarge, null, app);
                if (data.Length > 0) return new(ReadOutcome.Ok, new ImageClip(data, kind), app);
            }
            return new(ReadOutcome.Unsupported, null, app);
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Returns null when the block exceeds <paramref name="max"/>; empty when unavailable.</summary>
    private static byte[]? ReadGlobal(uint format, long max)
    {
        nint h = GetClipboardData(format);
        if (h == 0) return [];
        long size = (long)GlobalSize(h);
        if (size > max) return null;
        void* p = GlobalLock(h);
        if (p == null) return [];
        try { return new ReadOnlySpan<byte>(p, (int)size).ToArray(); }
        finally { GlobalUnlock(h); }
    }

    private static string? ReadText(nint h)
    {
        if (h == 0) return null;
        int maxChars = (int)((long)GlobalSize(h) / 2);
        char* p = (char*)GlobalLock(h);
        if (p == null) return null;
        try
        {
            var span = new ReadOnlySpan<char>(p, maxChars);
            int nul = span.IndexOf('\0');
            return new string(nul >= 0 ? span[..nul] : span);
        }
        finally { GlobalUnlock(h); }
    }

    private static List<string> ReadFiles()
    {
        var list = new List<string>();
        nint h = GetClipboardData(CF_HDROP);
        if (h == 0) return list;
        uint count = DragQueryFileW(h, 0xFFFFFFFF, null, 0);
        for (uint i = 0; i < count && i < 10_000; i++)
        {
            uint len = DragQueryFileW(h, i, null, 0);
            if (len == 0) continue;
            char[] buf = new char[len + 1];
            fixed (char* b = buf)
            {
                uint got = DragQueryFileW(h, i, b, len + 1);
                list.Add(new string(b, 0, (int)got));
            }
        }
        return list;
    }

    private static string? OwnerApp()
    {
        nint owner = GetClipboardOwner();
        string? app = owner != 0 ? ProcessNameOf(owner) : null;
        // Many apps use delayed rendering or no owner window; the foreground app is the best guess then.
        return app ?? ProcessNameOf(GetForegroundWindow());
    }

    public static string? ProcessNameOf(nint hwnd)
    {
        if (hwnd == 0) return null;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0) return null;
        nint proc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (proc == 0) return null;
        try
        {
            char* buf = stackalloc char[1024];
            uint size = 1024;
            return QueryFullProcessImageNameW(proc, 0, buf, ref size)
                ? Path.GetFileName(new string(buf, 0, (int)size)).ToLowerInvariant()
                : null;
        }
        finally { CloseHandle(proc); }
    }

    private static readonly string SelfExe = (Path.GetFileName(Environment.ProcessPath) ?? "clipvault.exe").ToLowerInvariant();

    private static bool IsSelf(string app) => app == SelfExe;

    /// <summary>
    /// Writes text or files for a paste, tagged so our own monitor ignores it and Windows neither records nor
    /// uploads a second copy.
    /// </summary>
    public static bool Write(nint owner, ClipContent content)
    {
        if (!TryOpen(owner)) return false;
        try
        {
            if (!EmptyClipboard()) return false;
            bool ok = content switch
            {
                TextClip t => SetText(t.Text),
                FilesClip f => SetFiles(f.Paths),
                _ => false,
            };
            SetBytes(ClipFormats.Self, [1]);
            SetDword(ClipFormats.CanIncludeInHistory, 0);
            SetDword(ClipFormats.CanUploadToCloud, 0);
            return ok;
        }
        finally
        {
            CloseClipboard();
        }
    }

    /// <summary>Writes an image as both CF_DIB (every app) and PNG (keeps transparency).</summary>
    public static bool WriteImage(nint owner, byte[] png, byte[] dib)
    {
        if (!TryOpen(owner)) return false;
        try
        {
            if (!EmptyClipboard()) return false;
            bool ok = SetBytes(CF_DIB, dib);
            SetBytes(ClipFormats.Png, png);
            SetBytes(ClipFormats.Self, [1]);
            SetDword(ClipFormats.CanIncludeInHistory, 0);
            SetDword(ClipFormats.CanUploadToCloud, 0);
            return ok;
        }
        finally
        {
            CloseClipboard();
        }
    }

    private static bool SetDword(uint fmt, uint v) => SetBytes(fmt, BitConverter.GetBytes(v));

    private static bool SetText(string s)
    {
        byte[] b = new byte[(s.Length + 1) * 2];
        Encoding.Unicode.GetBytes(s, b);
        return SetBytes(CF_UNICODETEXT, b);
    }

    /// <summary>CF_HDROP: DROPFILES header followed by a double-NUL terminated list of wide paths.</summary>
    private static bool SetFiles(IReadOnlyList<string> paths)
    {
        const int header = 20; // DROPFILES: pFiles, pt.x, pt.y, fNC, fWide
        string list = string.Join('\0', paths) + "\0\0";
        byte[] b = new byte[header + list.Length * 2];
        BitConverter.GetBytes(header).CopyTo(b, 0);
        BitConverter.GetBytes(1).CopyTo(b, 16); // fWide
        Encoding.Unicode.GetBytes(list, 0, list.Length, b, header);
        return SetBytes(CF_HDROP, b);
    }

    private static bool SetBytes(uint fmt, ReadOnlySpan<byte> data)
    {
        nint h = GlobalAlloc(GMEM_MOVEABLE, (nuint)Math.Max(1, data.Length));
        if (h == 0) return false;
        void* p = GlobalLock(h);
        if (p == null)
        {
            GlobalFree(h);
            return false;
        }
        data.CopyTo(new Span<byte>(p, data.Length));
        GlobalUnlock(h);
        if (SetClipboardData(fmt, h) == 0)
        {
            GlobalFree(h); // ownership moves to the system only on success
            return false;
        }
        return true;
    }
}
