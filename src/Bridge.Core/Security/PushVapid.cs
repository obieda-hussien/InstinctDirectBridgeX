using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>
/// The key pair that lets this bridge send a push, and the signed token that proves the push came from it.
///
/// VAPID is the standard way to do that without an account anywhere: the bridge holds a P-256 key, the
/// browser's push service is handed the public half when the phone subscribes, and every send carries a
/// short-lived ES256 JWT signed with the private half. There is no Firebase project, no server key, and
/// nothing to pay for.
///
/// The private half is sealed with DPAPI like the transport identity. On a platform without DPAPI nothing is
/// persisted and the key is per run - a bridge that cannot keep the key quietly is better than one that
/// writes it to a file.
/// </summary>
public sealed record VapidKeys(string PrivateKeyBase64Url, string PublicKeyBase64Url, bool Persisted)
{
    public const string FileName = "push-vapid.dpapi";
    public const string Subject = "mailto:bridge@localhost";

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, FileName);

    /// <summary>Loads the key pair, making one on first use. <c>Persisted</c> is false where it cannot be kept.</summary>
    public static VapidKeys LoadOrCreate(string dataDirectory)
    {
        if (DpapiBlob.Available)
        {
            var path = PathFor(dataDirectory);
            if (File.Exists(path))
            {
                try
                {
                    var plain = DpapiBlob.Unprotect(File.ReadAllBytes(path));
                    if (plain is not null)
                    {
                        var stored = JsonSerializer.Deserialize<StoredKeys>(Encoding.UTF8.GetString(plain));
                        if (stored is { PrivateKey: { Length: > 0 }, PublicKey: { Length: > 0 } })
                            return new VapidKeys(stored.PrivateKey, stored.PublicKey, true);
                    }
                }
                catch (Exception)
                {
                    // An unreadable vault is a new key pair, not a bridge that fails to start.
                }
            }
        }

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(includePrivateParameters: true);
        var publicPoint = new byte[65];
        publicPoint[0] = 0x04;
        parameters.Q.X!.CopyTo(publicPoint, 1);
        parameters.Q.Y!.CopyTo(publicPoint, 33);

        var created = new VapidKeys(
            PrivateKeyBase64Url: Base64Url(parameters.D!),
            PublicKeyBase64Url: Base64Url(publicPoint),
            Persisted: false);

        if (DpapiBlob.Available)
        {
            var sealedBytes = DpapiBlob.Protect(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new StoredKeys(created.PrivateKeyBase64Url, created.PublicKeyBase64Url))),
                "Instinct Bridge push key");
            if (sealedBytes is not null)
            {
                Directory.CreateDirectory(dataDirectory);
                var temporary = PathFor(dataDirectory) + ".tmp";
                File.WriteAllBytes(temporary, sealedBytes);
                File.Move(temporary, PathFor(dataDirectory), overwrite: true);
                created = created with { Persisted = true };
            }
        }
        return created;
    }

    /// <summary>
    /// The token a push service checks: ES256 over a header and a claim set, with the audience of the service
    /// being called and a life short enough that a leaked one is useless.
    /// </summary>
    public string CreateToken(string audience, DateTimeOffset now, TimeSpan? lifetime = null)
    {
        var header = Base64Url(Encoding.UTF8.GetBytes("{\"typ\":\"JWT\",\"alg\":\"ES256\"}"));
        var claims = Base64Url(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            aud = audience,
            exp = now.Add(lifetime ?? TimeSpan.FromHours(12)).ToUnixTimeSeconds(),
            sub = Subject
        })));
        var signingInput = header + "." + claims;

        using var key = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            D = FromBase64Url(PrivateKeyBase64Url)
        });
        var signature = key.SignData(Encoding.ASCII.GetBytes(signingInput), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return signingInput + "." + Base64Url(signature);
    }

    private sealed record StoredKeys(string PrivateKey, string PublicKey);

    public static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string text)
    {
        var normal = text.Replace('-', '+').Replace('_', '/');
        while (normal.Length % 4 != 0) normal += "=";
        return Convert.FromBase64String(normal);
    }
}
