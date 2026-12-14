using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace LauncherVI.Ai;

/// <summary>
/// Encrypts and decrypts user BYOK API keys at rest using Windows DPAPI
/// (<c>crypt32.dll</c> <c>CryptProtectData</c>/<c>CryptUnprotectData</c>)
/// scoped to <c>CurrentUser</c> with <c>CRYPTPROTECT_UI_FORBIDDEN</c>.
/// Zero external NuGet dependencies.
/// </summary>
internal static class LauncherAiSecretStore
{
    private const uint CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LauncherVI.AiSecretStore.v1");

    internal static string ProtectToBase64(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        byte[] input = Encoding.UTF8.GetBytes(plaintext);
        byte[] protectedBytes = ProtectBytes(input);
        Array.Clear(input, 0, input.Length);
        return Convert.ToBase64String(protectedBytes);
    }

    internal static string UnprotectFromBase64(string? protectedBase64)
    {
        if (string.IsNullOrWhiteSpace(protectedBase64))
            return string.Empty;

        try
        {
            byte[] cipher = Convert.FromBase64String(protectedBase64.Trim());
            if (cipher.Length == 0)
                return string.Empty;
            byte[] plain = UnprotectBytes(cipher);
            try
            {
                return Encoding.UTF8.GetString(plain);
            }
            finally
            {
                Array.Clear(plain, 0, plain.Length);
            }
        }
        catch (Exception ex) when (ex is FormatException or Win32Exception or CryptographicSecretException)
        {
            return string.Empty;
        }
    }

    internal static string MaskKey(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
            return string.Empty;
        string trimmed = plaintext.Trim();
        if (trimmed.Length <= 8)
            return "••••";
        string prefix = trimmed.Length >= 12 ? trimmed[..3] : string.Empty;
        string suffix = trimmed[^4..];
        return $"{prefix}••••{suffix}";
    }

    internal static byte[] ProtectBytes(byte[] plainBytes)
    {
        if (plainBytes.Length == 0)
            return Array.Empty<byte>();

        GCHandle inputHandle = GCHandle.Alloc(plainBytes, GCHandleType.Pinned);
        GCHandle entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        DATA_BLOB outputBlob = default;
        try
        {
            var inputBlob = new DATA_BLOB
            {
                cbData = plainBytes.Length,
                pbData = inputHandle.AddrOfPinnedObject()
            };
            var entropyBlob = new DATA_BLOB
            {
                cbData = Entropy.Length,
                pbData = entropyHandle.AddrOfPinnedObject()
            };

            if (!CryptProtectData(
                ref inputBlob,
                szDataDescr: null,
                ref entropyBlob,
                pvReserved: nint.Zero,
                pPromptStruct: nint.Zero,
                dwFlags: CryptProtectUiForbidden,
                out outputBlob))
            {
                throw new CryptographicSecretException("DPAPI CryptProtectData failed.", Marshal.GetLastWin32Error());
            }

            if (outputBlob.pbData == nint.Zero || outputBlob.cbData <= 0)
                return Array.Empty<byte>();

            byte[] result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (outputBlob.pbData != nint.Zero)
                LocalFree(outputBlob.pbData);
            if (entropyHandle.IsAllocated)
                entropyHandle.Free();
            if (inputHandle.IsAllocated)
                inputHandle.Free();
        }
    }

    internal static byte[] UnprotectBytes(byte[] protectedBytes)
    {
        if (protectedBytes.Length == 0)
            return Array.Empty<byte>();

        GCHandle inputHandle = GCHandle.Alloc(protectedBytes, GCHandleType.Pinned);
        GCHandle entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
        DATA_BLOB outputBlob = default;
        try
        {
            var inputBlob = new DATA_BLOB
            {
                cbData = protectedBytes.Length,
                pbData = inputHandle.AddrOfPinnedObject()
            };
            var entropyBlob = new DATA_BLOB
            {
                cbData = Entropy.Length,
                pbData = entropyHandle.AddrOfPinnedObject()
            };

            if (!CryptUnprotectData(
                ref inputBlob,
                ppszDataDescr: nint.Zero,
                ref entropyBlob,
                pvReserved: nint.Zero,
                pPromptStruct: nint.Zero,
                dwFlags: CryptProtectUiForbidden,
                out outputBlob))
            {
                throw new CryptographicSecretException("DPAPI CryptUnprotectData failed.", Marshal.GetLastWin32Error());
            }

            if (outputBlob.pbData == nint.Zero || outputBlob.cbData <= 0)
                return Array.Empty<byte>();

            byte[] result = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, result, 0, outputBlob.cbData);
            return result;
        }
        finally
        {
            if (outputBlob.pbData != nint.Zero)
                LocalFree(outputBlob.pbData);
            if (entropyHandle.IsAllocated)
                entropyHandle.Free();
            if (inputHandle.IsAllocated)
                inputHandle.Free();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        ref DATA_BLOB pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    internal sealed class CryptographicSecretException(string message, int win32Error)
        : Win32Exception(win32Error, message);
}
