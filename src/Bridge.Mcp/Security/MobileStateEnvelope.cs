using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bridge.Mcp.Security;

/// <summary>
/// The mobile page's contents, encrypted to a key only the phone holds.
///
/// The tunnel provider terminates TLS for the public side, so everything the page displays passes through
/// it in the clear - the device name, the sessions, the file a waiting request is pointed at, the notes the
/// owner typed. Redaction reduced that; this removes it. The phone registers an ECDH key at pairing, the
/// bridge makes an ephemeral key per response, derives a shared secret, and seals the payload with
/// AES-256-GCM. What the provider sees is a fixed header, a public ephemeral key, and a blob whose size is
/// the only thing it learns.
///
/// ECDH-ES, one shot per response, on purpose: no long-lived shared secret to store on either side, no
/// key rotation to get wrong, and a response that cannot be replayed into a different one because each
/// envelope carries its own ephemeral key and nonce.
/// </summary>
public static class MobileStateEnvelope
{
    public const string Algorithm = "ECDH-ES-256-GCM";

    /// <summary>Bound into the key derivation, so a secret derived here cannot be reused elsewhere.</summary>
    private static readonly byte[] Info = Encoding.UTF8.GetBytes("bridge-mobile-state-v1");

    private const int KeyBytes = 32;
    private const int NonceBytes = 12;
    private const int TagBytes = 16;

    /// <summary>
    /// Reads the phone's public key. Only a point on P-256 is accepted: a key that is not on the curve is
    /// not a weak key, it is not a key at all, and deriving against it is how invalid-curve attacks start.
    /// </summary>
    public static bool TryReadPublicKey(string? json, out ECParameters key)
    {
        key = default;
        if (string.IsNullOrWhiteSpace(json)) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var crv = root.TryGetProperty("crv", out var c) ? c.GetString() : null;
            var x = root.TryGetProperty("x", out var xe) ? xe.GetString() : null;
            var y = root.TryGetProperty("y", out var ye) ? ye.GetString() : null;
            if (!string.Equals(crv, "P-256", StringComparison.Ordinal) || x is null || y is null) return false;

            key = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = FromBase64Url(x), Y = FromBase64Url(y) }
            };

            // Creating the key is what validates it: a point that is not on the curve throws here.
            using var probe = ECDiffieHellman.Create(key);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>The sealed payload as JSON, ready to hand to the page.</summary>
    public static string Seal(string plaintext, ECParameters phoneKey)
    {
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        using var phone = ECDiffieHellman.Create(phoneKey);

        var shared = ephemeral.DeriveRawSecretAgreement(phone.PublicKey);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, KeyBytes, salt: null, info: Info);
        CryptographicOperations.ZeroMemory(shared);

        var nonce = RandomNumberGenerator.GetBytes(NonceBytes);
        var body = Encoding.UTF8.GetBytes(plaintext);
        var cipher = new byte[body.Length];
        var tag = new byte[TagBytes];
        using (var aes = new AesGcm(key, TagBytes))
            aes.Encrypt(nonce, body, cipher, tag);
        CryptographicOperations.ZeroMemory(key);

        var point = ephemeral.ExportParameters(false).Q;
        return JsonSerializer.Serialize(new
        {
            v = 1,
            alg = Algorithm,
            epk = new { kty = "EC", crv = "P-256", x = ToBase64Url(point.X!), y = ToBase64Url(point.Y!) },
            iv = ToBase64Url(nonce),
            // WebCrypto expects the tag appended to the ciphertext, so the envelope carries one blob.
            ct = ToBase64Url([.. cipher, .. tag])
        });
    }

    internal static string ToBase64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    internal static byte[] FromBase64Url(string value)
    {
        var text = value.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(text.PadRight(text.Length + (4 - text.Length % 4) % 4, '='));
    }
}
