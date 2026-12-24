using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Bridge.Mcp.Omni;

/// <summary>
/// Where the OmniLink transport identity lives while the bridge is not running.
///
/// It is a private key, so it is not stored as text. On Windows the bytes are sealed with DPAPI under the
/// current user (<c>CryptProtectData</c>): another account on the same machine cannot read them, the same
/// account on another machine cannot read them, and copying the file somewhere else gains nothing. A JSON
/// file with the key in hex and an ACL on it is not the same thing - an ACL describes who is allowed to
/// open the file, while a backup, a sync client or a support bundle takes the bytes with it.
///
/// On a platform with no DPAPI nothing is written at all: the identity is made per run and never
/// persisted, because a key in a file is exactly what this class exists to avoid.
/// </summary>
public static class OmniIdentityVault
{
    public const string ProtectedFileName = "identity.dpapi";

    /// <summary>The file 1.4.0 and earlier wrote: the private key in hex, protected by an ACL only.</summary>
    public const string LegacyFileName = "identity.json";

    public static string ProtectedPath(string directory) => Path.Combine(directory, ProtectedFileName);

    public static string LegacyPath(string directory) => Path.Combine(directory, LegacyFileName);

    /// <summary>True when this platform can keep a key at rest without writing it in the clear.</summary>
    public static bool Available => OperatingSystem.IsWindows();

    /// <summary>The environment variable that carries the passphrase for the portable store.</summary>
    public const string PortablePassphraseVariable = "BRIDGE_OMNI_IDENTITY_PASSPHRASE";

    /// <summary>
    /// Which store is keeping the identity, in the words the status page uses.
    ///
    /// Decision 1: DPAPI on Windows, the SDK's encrypted store elsewhere, and never both. "ephemeral" is a
    /// real answer, not a failure - it means the key is made per run and not kept, which is what happens on a
    /// platform with no DPAPI and no passphrase to encrypt with.
    /// </summary>
    public static string StoreKind =>
        StoreKindFor(Available, Environment.GetEnvironmentVariable(PortablePassphraseVariable));

    /// <summary>The rule itself, pure, so the choice can be pinned by a test on any platform.</summary>
    public static string StoreKindFor(bool dpapiAvailable, string? passphrase) =>
        dpapiAvailable ? "dpapi"
            : string.IsNullOrWhiteSpace(passphrase) ? "ephemeral"
            : "sdk-encrypted";

    /// <summary>Where the portable store lives, when it is the one in use.</summary>
    public static string PortablePath(string directory) => Path.Combine(directory, "identity.enc");

    /// <summary>
    /// The identity JSON to hand the sidecar, or null when there is none yet. A legacy plaintext file is
    /// sealed and removed on the way: an upgrade must not leave the old one behind.
    /// </summary>
    public static string? Load(string directory)
    {
        if (!Available) return null;
        try
        {
            var protectedPath = ProtectedPath(directory);
            if (File.Exists(protectedPath))
            {
                var plain = Unprotect(File.ReadAllBytes(protectedPath));
                return plain is null ? null : Encoding.UTF8.GetString(plain);
            }

            var legacy = LegacyPath(directory);
            if (!File.Exists(legacy)) return null;
            var json = File.ReadAllText(legacy);
            if (string.IsNullOrWhiteSpace(json)) return null;
            Store(directory, json);
            return json;
        }
        catch (Exception)
        {
            // An unreadable vault is a sidecar that starts with a new identity, not a bridge that fails.
            return null;
        }
    }

    /// <summary>Seals the identity and writes it, replacing any earlier one. Returns false when it cannot.</summary>
    public static bool Store(string directory, string json)
    {
        if (!Available || string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            Directory.CreateDirectory(directory);
            var sealedBytes = Protect(Encoding.UTF8.GetBytes(json));
            if (sealedBytes is null) return false;

            // Written beside the target and moved into place: a half-written key file is a lost identity.
            var target = ProtectedPath(directory);
            var temporary = target + ".tmp";
            File.WriteAllBytes(temporary, sealedBytes);
            File.Move(temporary, target, overwrite: true);
            RemoveLegacy(directory);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Deletes the plaintext identity 1.4.0 wrote. The bytes are overwritten first: deleting a file only
    /// drops its name, and the key is the one thing on this disk that must not survive its own deletion.
    /// </summary>
    public static void RemoveLegacy(string directory)
    {
        var legacy = LegacyPath(directory);
        if (!File.Exists(legacy)) return;
        try
        {
            var length = (int)new FileInfo(legacy).Length;
            using (var stream = new FileStream(legacy, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                stream.Write(new byte[Math.Max(0, length)]);
                stream.Flush(true);
            }
            File.Delete(legacy);
        }
        catch (Exception)
        {
            // Best effort: the sealed copy is already the one that will be read.
        }
    }

    // ---- DPAPI -----------------------------------------------------------------------------------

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

    private static byte[]? Protect(byte[] plain)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var input = new DataBlob { Size = plain.Length, Data = Marshal.AllocHGlobal(plain.Length) };
        var output = default(DataBlob);
        try
        {
            Marshal.Copy(plain, 0, input.Data, plain.Length);
            if (!CryptProtectData(ref input, "Instinct Bridge OmniLink identity", IntPtr.Zero, IntPtr.Zero,
                    IntPtr.Zero, CryptprotectUiForbidden, ref output))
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

    private static byte[]? Unprotect(byte[] sealedBytes)
    {
        if (!OperatingSystem.IsWindows()) return null;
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

/// <summary>The identity line the sidecar prints when it had to make its own key, so the host can seal it.</summary>
public static class OmniIdentityLine
{
    public static string? TryParse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String) return null;
            if (!string.Equals(kind.GetString(), "identity", StringComparison.Ordinal)) return null;
            if (!root.TryGetProperty("json", out var identity)) return null;
            return identity.ValueKind switch
            {
                JsonValueKind.String => identity.GetString(),
                JsonValueKind.Object => identity.GetRawText(),
                _ => null
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
