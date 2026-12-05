using System.Runtime.InteropServices;

// Native DLLs load only from next to our assembly (clipvault_ffi) or System32 (Windows), never from PATH
// or the current directory.
[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]

namespace ClipVault.Core.Interop;

/// <summary>Bindings for clipvault_ffi.dll. Must match core/clipvault_ffi/src/lib.rs (see <see cref="AbiVersion"/>).</summary>
internal static unsafe partial class VaultNative
{
    private const string Dll = "clipvault_ffi";
    public const uint AbiVersion = 2;

    public const int Ok = 0;
    public const int ErrInvalidArg = -1;
    public const int ErrUtf8 = -2;
    public const int ErrWrongKey = -3;
    public const int ErrIo = -4;
    public const int ErrNotFound = -5;
    public const int ErrInternal = -6;
    public const int ErrPanic = -7;
    public const int ErrJson = -8;

    [StructLayout(LayoutKind.Sequential)]
    public struct CvBuf
    {
        public byte* Ptr;
        public nuint Len;
        public nuint Cap;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct CvIngestResult
    {
        public int Status;
        public int Detail;
        public long Id;
    }

    [LibraryImport(Dll)] public static partial uint cv_abi_version();
    [LibraryImport(Dll)] public static partial void cv_buf_free(CvBuf buf);
    [LibraryImport(Dll)] public static partial int cv_open(byte* path, nuint pathLen, byte* key, nuint keyLen, out nint db);
    [LibraryImport(Dll)] public static partial void cv_close(nint db);

    [LibraryImport(Dll)]
    public static partial int cv_ingest_text(nint db, byte* text, nuint len, byte* app, nuint appLen, long nowMs, out CvIngestResult result);

    [LibraryImport(Dll)]
    public static partial int cv_ingest_image(nint db, byte* data, nuint len, int format, byte* app, nuint appLen, long nowMs, out CvIngestResult result);

    [LibraryImport(Dll)]
    public static partial int cv_ingest_files(nint db, byte* paths, nuint len, byte* app, nuint appLen, long nowMs, out CvIngestResult result);

    [LibraryImport(Dll)]
    public static partial int cv_query(nint db, byte* q, nuint qLen, int tab, uint offset, uint limit, long nowMs, int tzOffsetMin, out CvBuf json);

    [LibraryImport(Dll)] public static partial int cv_get_content(nint db, long id, out int kind, out CvBuf text);
    [LibraryImport(Dll)] public static partial int cv_get_thumb(nint db, long id, out CvBuf png);
    [LibraryImport(Dll)] public static partial int cv_get_image(nint db, long id, int format, out CvBuf data);
    [LibraryImport(Dll)] public static partial int cv_set_pinned(nint db, long id, byte pinned, long nowMs);
    [LibraryImport(Dll)] public static partial int cv_touch(nint db, long id, long nowMs);
    [LibraryImport(Dll)] public static partial int cv_delete(nint db, long id);
    [LibraryImport(Dll)] public static partial int cv_clear_all(nint db, byte keepProtected, out ulong removed);
    [LibraryImport(Dll)] public static partial int cv_set_expiry(nint db, long id, long expiry, long nowMs);
    [LibraryImport(Dll)] public static partial int cv_stats(nint db, long nowMs, out CvBuf json);
    [LibraryImport(Dll)] public static partial int cv_preview_retention(nint db, byte* json, nuint len, long nowMs, out ulong count);
    [LibraryImport(Dll)] public static partial int cv_sensitive_apps(out CvBuf json);

    [LibraryImport(Dll)]
    public static partial int cv_upsert_note(nint db, long id, byte* title, nuint titleLen, byte* body, nuint bodyLen, long nowMs, out long outId);

    [LibraryImport(Dll)] public static partial int cv_purge(nint db, long nowMs, out ulong removed);
    [LibraryImport(Dll)] public static partial int cv_get_settings(nint db, out CvBuf json);
    [LibraryImport(Dll)] public static partial int cv_set_settings(nint db, byte* json, nuint len, long nowMs);

    /// <summary>Copies a Rust buffer into managed memory and frees it.</summary>
    public static byte[] Take(CvBuf buf)
    {
        try
        {
            return buf.Ptr == null ? [] : new ReadOnlySpan<byte>(buf.Ptr, checked((int)buf.Len)).ToArray();
        }
        finally
        {
            cv_buf_free(buf);
        }
    }
}
