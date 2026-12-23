using System.Runtime.InteropServices;

namespace Bridge.Core.Security;

/// <summary>
/// The operating system's own protection for a secret at rest, on Windows: <c>CryptProtectData</c> under the
/// current user. Another account on the same machine cannot read what it produces, and neither can the same
/// account on another machine, which is exactly the property an ACL does not have.
///
/// On a platform without DPAPI nothing is written: <see cref="Available"/> is false and every caller has to
/// decide what to do instead, because "a file with a key in it" is the thing this exists to avoid.
/// </summary>
public static class DpapiBlob
{
    private const int CryptprotectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(ref DataBlob dataIn, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(ref DataBlob dataIn, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, ref DataBlob dataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);

    public static bool Available => OperatingSystem.IsWindows();

    public static byte[]? Protect(byte[] plain, string purpose)
    {
        if (!Available || plain.Length == 0) return null;
        var input = new DataBlob { Size = plain.Length, Data = Marshal.AllocHGlobal(plain.Length) };
        var output = default(DataBlob);
        try
        {
            Marshal.Copy(plain, 0, input.Data, plain.Length);
            if (!CryptProtectData(ref input, purpose, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptprotectUiForbidden, ref output))
                return null;
            var sealedBytes = new byte[output.Size];
            Marshal.Copy(output.Data, sealedBytes, 0, output.Size);
            return sealedBytes;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }

    public static byte[]? Unprotect(byte[] sealedBytes)
    {
        if (!Available || sealedBytes.Length == 0) return null;
        var input = new DataBlob { Size = sealedBytes.Length, Data = Marshal.AllocHGlobal(sealedBytes.Length) };
        var output = default(DataBlob);
        try
        {
            Marshal.Copy(sealedBytes, 0, input.Data, sealedBytes.Length);
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    CryptprotectUiForbidden, ref output))
                return null;
            var plain = new byte[output.Size];
            Marshal.Copy(output.Data, plain, 0, output.Size);
            return plain;
        }
        finally
        {
            Marshal.FreeHGlobal(input.Data);
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }
}
