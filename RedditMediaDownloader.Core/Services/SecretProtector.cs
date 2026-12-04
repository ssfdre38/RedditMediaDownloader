using System.Runtime.InteropServices;
using System.Text;

namespace RedditMediaDownloader.Core.Services;

/// <summary>
/// Encrypts sensitive tokens/secrets at rest using Windows DPAPI (CurrentUser scope).
/// </summary>
public static class SecretProtector
{
    private const string Prefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x01;

    public static string Protect(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
            return string.Empty;

        if (!OperatingSystem.IsWindows())
            return plainText;

        var bytes = Encoding.UTF8.GetBytes(plainText);
        var inBlob = new DataBlob();
        var outBlob = new DataBlob();

        try
        {
            inBlob.cbData = bytes.Length;
            inBlob.pbData = Marshal.AllocHGlobal(bytes.Length);
            Marshal.Copy(bytes, 0, inBlob.pbData, bytes.Length);

            if (!CryptProtectData(ref inBlob, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return string.Empty;

            var encrypted = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, encrypted, 0, outBlob.cbData);
            return Prefix + Convert.ToBase64String(encrypted);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    public static string Unprotect(string? protectedText)
    {
        if (string.IsNullOrWhiteSpace(protectedText))
            return string.Empty;

        if (!protectedText.StartsWith(Prefix, StringComparison.Ordinal))
            return protectedText;

        if (!OperatingSystem.IsWindows())
            return string.Empty;

        byte[] encrypted;
        try
        {
            encrypted = Convert.FromBase64String(protectedText[Prefix.Length..]);
        }
        catch
        {
            return string.Empty;
        }

        var inBlob = new DataBlob();
        var outBlob = new DataBlob();

        try
        {
            inBlob.cbData = encrypted.Length;
            inBlob.pbData = Marshal.AllocHGlobal(encrypted.Length);
            Marshal.Copy(encrypted, 0, inBlob.pbData, encrypted.Length);

            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                return string.Empty;

            var plainBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (inBlob.pbData != IntPtr.Zero) Marshal.FreeHGlobal(inBlob.pbData);
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
