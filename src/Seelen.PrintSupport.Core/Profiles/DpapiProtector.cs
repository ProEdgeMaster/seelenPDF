using System.Runtime.InteropServices;
using System.Text;

namespace Seelen.PrintSupport.Core.Profiles;

/// <summary>Protects profile passwords at rest using per-user Windows DPAPI (crypt32.dll, never plaintext on disk).</summary>
public static class DpapiProtector
{
    private const string Prefix = "dpapi:";
    private const uint CryptprotectUiForbidden = 0x1;

    public static string? Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return null;
        var inputBytes = Encoding.UTF8.GetBytes(plain);
        var inPtr = Marshal.AllocHGlobal(inputBytes.Length);
        try
        {
            Marshal.Copy(inputBytes, 0, inPtr, inputBytes.Length);
            var inBlob = new DataBlob { cbData = inputBytes.Length, pbData = inPtr };
            if (!CryptProtectData(ref inBlob, null, nint.Zero, nint.Zero, nint.Zero, CryptprotectUiForbidden, out var outBlob))
                return null;
            try
            {
                var outBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, outBytes, 0, outBlob.cbData);
                return Prefix + Convert.ToBase64String(outBytes);
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Array.Clear(inputBytes);
            Marshal.FreeHGlobal(inPtr);
        }
    }

    public static string? Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (!value.StartsWith(Prefix, StringComparison.Ordinal)) return value;
        byte[] cipher;
        try { cipher = Convert.FromBase64String(value[Prefix.Length..]); }
        catch (FormatException) { return null; }

        var inPtr = Marshal.AllocHGlobal(cipher.Length);
        try
        {
            Marshal.Copy(cipher, 0, inPtr, cipher.Length);
            var inBlob = new DataBlob { cbData = cipher.Length, pbData = inPtr };
            if (!CryptUnprotectData(ref inBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, CryptprotectUiForbidden, out var outBlob))
                return null;
            try
            {
                var plainBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
                var result = Encoding.UTF8.GetString(plainBytes);
                Array.Clear(plainBytes);
                return result;
            }
            finally
            {
                LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inPtr);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);
}
