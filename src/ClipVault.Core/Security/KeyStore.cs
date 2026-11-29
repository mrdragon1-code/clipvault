using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace ClipVault.Core.Security;

/// <summary>
/// Database key: 32 random bytes, stored only as a DPAPI (current user) blob. The key never leaves this
/// machine and user account; another account or a copied file cannot decrypt it.
/// </summary>
public static unsafe partial class KeyStore
{
    public const int KeyLength = 32;

    // Ties the blob to this purpose, so other DPAPI blobs of the same user cannot be swapped in.
    private static ReadOnlySpan<byte> Entropy => "ClipVault.DatabaseKey.v1"u8;

    /// <summary>Loads the key, creating and saving a new one when the file does not exist.</summary>
    /// <exception cref="CryptographicException">The blob exists but cannot be decrypted (other user, damage).</exception>
    public static byte[] LoadOrCreate(string path)
    {
        if (File.Exists(path))
        {
            byte[] key = Unprotect(File.ReadAllBytes(path));
            if (key.Length != KeyLength)
            {
                CryptographicOperations.ZeroMemory(key);
                throw new CryptographicException("Key file has an unexpected length");
            }
            return key;
        }

        byte[] fresh = RandomNumberGenerator.GetBytes(KeyLength);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string tmp = path + ".tmp";
        File.WriteAllBytes(tmp, Protect(fresh));
        File.Move(tmp, path, overwrite: false);
        return fresh;
    }

    public static byte[] Protect(ReadOnlySpan<byte> data) => Crypt(data, protect: true);

    public static byte[] Unprotect(ReadOnlySpan<byte> blob) => Crypt(blob, protect: false);

    private static byte[] Crypt(ReadOnlySpan<byte> input, bool protect)
    {
        fixed (byte* inp = input)
        fixed (byte* ent = Entropy)
        {
            var inBlob = new DataBlob { cbData = (uint)input.Length, pbData = inp };
            var entBlob = new DataBlob { cbData = (uint)Entropy.Length, pbData = ent };
            DataBlob outBlob = default;
            bool ok = protect
                ? CryptProtectData(&inBlob, null, &entBlob, null, null, CRYPTPROTECT_UI_FORBIDDEN, &outBlob)
                : CryptUnprotectData(&inBlob, null, &entBlob, null, null, CRYPTPROTECT_UI_FORBIDDEN, &outBlob);
            if (!ok)
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            try
            {
                return new ReadOnlySpan<byte>(outBlob.pbData, (int)outBlob.cbData).ToArray();
            }
            finally
            {
                // Wipe the plaintext copy owned by the OS before freeing it.
                if (!protect) new Span<byte>(outBlob.pbData, (int)outBlob.cbData).Clear();
                LocalFree((nint)outBlob.pbData);
            }
        }
    }

    private const uint CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public byte* pbData;
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(DataBlob* pDataIn, char* szDataDescr, DataBlob* pOptionalEntropy,
        void* pvReserved, void* pPromptStruct, uint dwFlags, DataBlob* pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(DataBlob* pDataIn, char** ppszDataDescr, DataBlob* pOptionalEntropy,
        void* pvReserved, void* pPromptStruct, uint dwFlags, DataBlob* pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);
}
