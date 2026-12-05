using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using ClipVault.Core.Interop;
using static ClipVault.Core.Interop.VaultNative;

namespace ClipVault.Core.Vault;

public sealed class VaultException(int code) : Exception(Describe(code))
{
    public int Code { get; } = code;
    public bool IsWrongKey => Code == ErrWrongKey;
    public bool IsNotFound => Code == ErrNotFound;

    // Static texts only: errors never carry clipboard content.
    private static string Describe(int code) => code switch
    {
        ErrInvalidArg => "Invalid argument",
        ErrUtf8 => "Invalid UTF-8",
        ErrWrongKey => "Wrong key or damaged database",
        ErrIo => "Disk error",
        ErrNotFound => "Item not found",
        ErrPanic => "Internal failure in core",
        ErrJson => "Invalid settings",
        _ => $"Core error {code}",
    };
}

internal sealed class VaultHandle() : SafeHandle(nint.Zero, ownsHandle: true)
{
    public override bool IsInvalid => handle == nint.Zero;

    public void Set(nint h) => SetHandle(h);

    protected override bool ReleaseHandle()
    {
        cv_close(handle);
        return true;
    }
}

/// <summary>
/// Thread-safe facade over the Rust core. Calls are serialised inside Rust; keep them off the UI thread
/// when they may be slow (image ingest, clear all).
/// </summary>
public sealed unsafe class Vault : IDisposable
{
    private readonly VaultHandle _h;
    private readonly TimeProvider _clock;

    private Vault(VaultHandle h, TimeProvider clock)
    {
        _h = h;
        _clock = clock;
    }

    /// <summary>Throws <see cref="InvalidOperationException"/> if the DLL does not match this build.</summary>
    public static void EnsureAbi()
    {
        uint v = cv_abi_version();
        if (v != AbiVersion)
            throw new InvalidOperationException($"clipvault_ffi ABI {v}, expected {AbiVersion}");
    }

    /// <param name="key">32 bytes. The caller should clear it after this call.</param>
    public static Vault Open(string path, ReadOnlySpan<byte> key, TimeProvider? clock = null)
    {
        EnsureAbi();
        byte[] p = Encoding.UTF8.GetBytes(path);
        var h = new VaultHandle();
        int rc;
        nint raw;
        fixed (byte* pp = p)
        fixed (byte* kp = key)
            rc = cv_open(pp, (nuint)p.Length, kp, (nuint)key.Length, out raw);
        Check(rc);
        h.Set(raw);
        return new Vault(h, clock ?? TimeProvider.System);
    }

    private long Now => _clock.GetUtcNow().ToUnixTimeMilliseconds();

    private int TzOffsetMin => (int)_clock.LocalTimeZone.GetUtcOffset(_clock.GetUtcNow()).TotalMinutes;

    private static void Check(int rc)
    {
        if (rc != Ok) throw new VaultException(rc);
    }

    private T Use<T>(Func<nint, T> f)
    {
        bool added = false;
        _h.DangerousAddRef(ref added);
        try { return f(_h.DangerousGetHandle()); }
        finally { if (added) _h.DangerousRelease(); }
    }

    private static IngestResult Map(CvIngestResult r) =>
        new((IngestStatus)r.Status, r.Status == (int)IngestStatus.Filtered ? (SecretKind)r.Detail : SecretKind.None, r.Id);

    private static byte[]? Utf8OrNull(string? s) => string.IsNullOrEmpty(s) ? null : Encoding.UTF8.GetBytes(s);

    public IngestResult IngestText(string text, string? app) => Use(db =>
    {
        byte[] t = Encoding.UTF8.GetBytes(text);
        byte[]? a = Utf8OrNull(app);
        CvIngestResult r;
        fixed (byte* tp = t)
        fixed (byte* ap = a)
            Check(cv_ingest_text(db, tp, (nuint)t.Length, ap, (nuint)(a?.Length ?? 0), Now, out r));
        return Map(r);
    });

    public IngestResult IngestImage(ReadOnlySpan<byte> data, ImageFormat format, string? app)
    {
        byte[]? a = Utf8OrNull(app);
        bool added = false;
        _h.DangerousAddRef(ref added);
        try
        {
            CvIngestResult r;
            fixed (byte* dp = data)
            fixed (byte* ap = a)
                Check(cv_ingest_image(_h.DangerousGetHandle(), dp, (nuint)data.Length, (int)format, ap, (nuint)(a?.Length ?? 0), Now, out r));
            return Map(r);
        }
        finally { if (added) _h.DangerousRelease(); }
    }

    public IngestResult IngestFiles(IEnumerable<string> paths, string? app) => Use(db =>
    {
        byte[] p = Encoding.UTF8.GetBytes(string.Join('\n', paths));
        byte[]? a = Utf8OrNull(app);
        CvIngestResult r;
        fixed (byte* pp = p)
        fixed (byte* ap = a)
            Check(cv_ingest_files(db, pp, (nuint)p.Length, ap, (nuint)(a?.Length ?? 0), Now, out r));
        return Map(r);
    });

    public ItemPage Query(string query, Tab tab, int offset, int limit) => Use(db =>
    {
        byte[] q = Encoding.UTF8.GetBytes(query);
        CvBuf buf;
        fixed (byte* qp = q)
            Check(cv_query(db, qp, (nuint)q.Length, (int)tab, (uint)offset, (uint)limit, Now, TzOffsetMin, out buf));
        return JsonSerializer.Deserialize(Take(buf), VaultJson.Default.ItemPage)!;
    });

    /// <summary>Full text, or newline separated paths for files and videos.</summary>
    public (ItemKind Kind, string Content) GetContent(long id) => Use(db =>
    {
        Check(cv_get_content(db, id, out int kind, out CvBuf buf));
        return ((ItemKind)kind, Encoding.UTF8.GetString(Take(buf)));
    });

    public byte[] GetThumbnail(long id) => Use(db =>
    {
        Check(cv_get_thumb(db, id, out CvBuf buf));
        return Take(buf);
    });

    public byte[] GetImage(long id, ImageFormat format) => Use(db =>
    {
        Check(cv_get_image(db, id, (int)format, out CvBuf buf));
        return Take(buf);
    });

    public void SetPinned(long id, bool pinned) => Use(db => { Check(cv_set_pinned(db, id, pinned ? (byte)1 : (byte)0, Now)); return 0; });

    public void Touch(long id) => Use(db => { Check(cv_touch(db, id, Now)); return 0; });

    public void Delete(long id) => Use(db => { Check(cv_delete(db, id)); return 0; });

    /// <summary>The item follows the rule of its category again.</summary>
    public void UseDefaultExpiry(long id) => SetExpiry(id, -1);

    /// <summary>The item stays until deleted: the same as pinning it.</summary>
    public void KeepForever(long id) => SetExpiry(id, 0);

    /// <summary>The item is deleted after <paramref name="time"/>, even if it is a note; a pin is removed.</summary>
    public void ExpireAfter(long id, TimeSpan time) => SetExpiry(id, Now + (long)time.TotalMilliseconds);

    private void SetExpiry(long id, long expiry) => Use(db => { Check(cv_set_expiry(db, id, expiry, Now)); return 0; });

    public VaultStats GetStats() => Use(db =>
    {
        Check(cv_stats(db, Now, out CvBuf buf));
        return JsonSerializer.Deserialize(Take(buf), VaultJson.Default.VaultStats)!;
    });

    /// <summary>How many visible items would be deleted if these rules replaced the current ones.</summary>
    public ulong PreviewRetention(RetentionSettings rules) => Use(db =>
    {
        byte[] j = JsonSerializer.SerializeToUtf8Bytes(rules, VaultJson.Default.RetentionSettings);
        ulong n;
        fixed (byte* jp = j)
            Check(cv_preview_retention(db, jp, (nuint)j.Length, Now, out n));
        return n;
    });

    /// <summary>The list of sensitive apps shipped with the program.</summary>
    public static IReadOnlyList<SensitiveCategory> SensitiveApps()
    {
        EnsureAbi();
        Check(cv_sensitive_apps(out CvBuf buf));
        return JsonSerializer.Deserialize(Take(buf), VaultJson.Default.IReadOnlyListSensitiveCategory)!;
    }

    public ulong ClearAll(bool keepPinnedAndNotes) => Use(db =>
    {
        Check(cv_clear_all(db, keepPinnedAndNotes ? (byte)1 : (byte)0, out ulong n));
        return n;
    });

    /// <param name="id">null creates a new note.</param>
    public long UpsertNote(long? id, string title, string body) => Use(db =>
    {
        byte[] t = Encoding.UTF8.GetBytes(title);
        byte[] b = Encoding.UTF8.GetBytes(body);
        long outId;
        fixed (byte* tp = t)
        fixed (byte* bp = b)
            Check(cv_upsert_note(db, id ?? 0, tp, (nuint)t.Length, bp, (nuint)b.Length, Now, out outId));
        return outId;
    });

    public ulong Purge() => Use(db =>
    {
        Check(cv_purge(db, Now, out ulong n));
        return n;
    });

    public Settings GetSettings() => Use(db =>
    {
        Check(cv_get_settings(db, out CvBuf buf));
        return JsonSerializer.Deserialize(Take(buf), VaultJson.Default.Settings)!;
    });

    /// <summary>Stores settings (Rust clamps values) and applies retention right away.</summary>
    public void SetSettings(Settings s) => Use(db =>
    {
        byte[] j = JsonSerializer.SerializeToUtf8Bytes(s, VaultJson.Default.Settings);
        fixed (byte* jp = j)
            Check(cv_set_settings(db, jp, (nuint)j.Length, Now));
        return 0;
    });

    public void Dispose() => _h.Dispose();
}
