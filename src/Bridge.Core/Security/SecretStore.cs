using System.Security.Cryptography;
using System.Text;

namespace Bridge.Core.Security;

/// <summary>
/// Stores one small secret at rest, for the tunnel provider's authtoken.
///
/// The value never goes into the config file, the audit journal, a log line or a command line: a
/// command line is readable by every process on the machine. It lives in one file in the data
/// directory, encrypted with DPAPI on Windows (the key is bound to the user account and never leaves
/// it) and with AES-GCM under a separate 0600 key file elsewhere, where DPAPI does not exist.
/// </summary>
public static class SecretStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("InstinctDirectBridgeX.secret.v1");

    public static void Write(string path, string value)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var payload = OperatingSystem.IsWindows()
            ? Protected(value)
            : AesSealed(path, value, encrypt: true);

        File.WriteAllBytes(path, payload);
        Restrict(path);
    }

    /// <summary>Returns the stored value, or null when nothing is stored or it cannot be read back.</summary>
    public static string? Read(string path)
    {
        if (!File.Exists(path)) return null;
        try
        {
            var payload = File.ReadAllBytes(path);
            return OperatingSystem.IsWindows()
                ? Unprotected(payload)
                : Encoding.UTF8.GetString(AesSealed(path, payload, encrypt: false));
        }
        catch { return null; }
    }

    public static bool Exists(string path) => File.Exists(path) && Read(path) is not null;

    public static void Delete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* the caller reports the outcome */ }
    }

    private static void Restrict(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
    }

    // ---- Windows: DPAPI, current user ----

    private static byte[] Protected(string value)
        => OperatingSystem.IsWindows()
            ? ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser)
            : throw new PlatformNotSupportedException("DPAPI is Windows only; the AES path is used elsewhere");

    private static string? Unprotected(byte[] payload)
        => OperatingSystem.IsWindows()
            ? Encoding.UTF8.GetString(ProtectedData.Unprotect(payload, Entropy, DataProtectionScope.CurrentUser))
            : null;

    // ---- everywhere else: AES-GCM with a key file next to the data directory ----

    private static string KeyPath(string secretPath) => secretPath + ".key";

    private static byte[] AesSealed(string secretPath, string value, bool encrypt)
        => AesSealed(secretPath, Encoding.UTF8.GetBytes(value), encrypt);

    private static byte[] AesSealed(string secretPath, byte[] value, bool encrypt)
    {
        var keyPath = KeyPath(secretPath);
        byte[] key;
        if (encrypt)
        {
            if (!File.Exists(keyPath))
            {
                key = RandomNumberGenerator.GetBytes(32);
                File.WriteAllBytes(keyPath, key);
                Restrict(keyPath);
            }
            else key = File.ReadAllBytes(keyPath);
        }
        else key = File.ReadAllBytes(keyPath);

        using var aes = new AesGcm(key, 16);
        if (encrypt)
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[value.Length];
            var tag = new byte[16];
            aes.Encrypt(nonce, value, cipher, tag);
            var result = new byte[nonce.Length + tag.Length + cipher.Length];
            nonce.CopyTo(result, 0);
            tag.CopyTo(result, nonce.Length);
            cipher.CopyTo(result, nonce.Length + tag.Length);
            return result;
        }

        var nonceIn = value.AsSpan(0, 12);
        var tagIn = value.AsSpan(12, 16);
        var cipherIn = value.AsSpan(28);
        var plain = new byte[cipherIn.Length];
        aes.Decrypt(nonceIn, cipherIn, tagIn, plain);
        return plain;
    }
}
