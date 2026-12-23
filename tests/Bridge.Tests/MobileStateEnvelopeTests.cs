using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The page's contents are sealed to a key only the phone holds. The test plays the phone: it makes an
/// ECDH key, hands the public half over the way the page does, and opens the envelope the way the page's
/// script does - same derivation, same AEAD, same appending of the tag to the ciphertext. If this passes
/// and the browser test passes, both ends agree on a format nobody wrote down in prose.
/// </summary>
public sealed class MobileStateEnvelopeTests
{
    private static (ECDiffieHellman Phone, string PublicJwk) MakePhone()
    {
        var phone = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var q = phone.ExportParameters(false).Q;
        var jwk = JsonSerializer.Serialize(new
        {
            kty = "EC",
            crv = "P-256",
            x = MobileStateEnvelope.ToBase64Url(q.X!),
            y = MobileStateEnvelope.ToBase64Url(q.Y!)
        });
        return (phone, jwk);
    }

    [Fact]
    public void The_page_the_bridge_seals_opens_with_the_phones_key_and_nothing_else()
    {
        using var phone = MakePhone().Phone;
        var jwk = JsonSerializer.Serialize(new
        {
            kty = "EC", crv = "P-256",
            x = MobileStateEnvelope.ToBase64Url(phone.ExportParameters(false).Q.X!),
            y = MobileStateEnvelope.ToBase64Url(phone.ExportParameters(false).Q.Y!)
        });

        Assert.True(MobileStateEnvelope.TryReadPublicKey(jwk, out var parsed));
        var envelope = MobileStateEnvelope.Seal("<h1>this machine</h1>", parsed);

        using var document = JsonDocument.Parse(envelope);
        var root = document.RootElement;
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal(MobileStateEnvelope.Algorithm, root.GetProperty("alg").GetString());
        // Nothing readable in the envelope itself: the payload is the only place the text could be.
        Assert.DoesNotContain("this machine", envelope);

        var epk = root.GetProperty("epk");
        using var bridgeKey = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = MobileStateEnvelope.FromBase64Url(epk.GetProperty("x").GetString()!),
                Y = MobileStateEnvelope.FromBase64Url(epk.GetProperty("y").GetString()!)
            }
        });

        var shared = phone.DeriveRawSecretAgreement(bridgeKey.PublicKey);
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt: null,
            info: Encoding.UTF8.GetBytes("bridge-mobile-state-v1"));

        var blob = MobileStateEnvelope.FromBase64Url(root.GetProperty("ct").GetString()!);
        var nonce = MobileStateEnvelope.FromBase64Url(root.GetProperty("iv").GetString()!);
        var cipher = blob[..^16];
        var tag = blob[^16..];
        var plain = new byte[cipher.Length];
        using (var aes = new AesGcm(key, 16)) aes.Decrypt(nonce, cipher, tag, plain);

        Assert.Equal("<h1>this machine</h1>", Encoding.UTF8.GetString(plain));
    }

    [Fact]
    public void Another_phones_key_does_not_open_it()
    {
        using var mine = MakePhone().Phone;
        using var other = MakePhone().Phone;
        var jwk = JsonSerializer.Serialize(new
        {
            kty = "EC", crv = "P-256",
            x = MobileStateEnvelope.ToBase64Url(mine.ExportParameters(false).Q.X!),
            y = MobileStateEnvelope.ToBase64Url(mine.ExportParameters(false).Q.Y!)
        });
        Assert.True(MobileStateEnvelope.TryReadPublicKey(jwk, out var parsed));
        var envelope = MobileStateEnvelope.Seal("<h1>secret</h1>", parsed);

        using var document = JsonDocument.Parse(envelope);
        var root = document.RootElement;
        var epk = root.GetProperty("epk");
        using var bridgeKey = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = MobileStateEnvelope.FromBase64Url(epk.GetProperty("x").GetString()!),
                Y = MobileStateEnvelope.FromBase64Url(epk.GetProperty("y").GetString()!)
            }
        });

        var wrongShared = other.DeriveRawSecretAgreement(bridgeKey.PublicKey);
        var wrongKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, wrongShared, 32, salt: null,
            info: Encoding.UTF8.GetBytes("bridge-mobile-state-v1"));
        var blob = MobileStateEnvelope.FromBase64Url(root.GetProperty("ct").GetString()!);
        var nonce = MobileStateEnvelope.FromBase64Url(root.GetProperty("iv").GetString()!);
        var plain = new byte[blob.Length - 16];

        using var aes = new AesGcm(wrongKey, 16);
        Assert.ThrowsAny<CryptographicException>(() => aes.Decrypt(nonce, blob[..^16], blob[^16..], plain));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("{\"kty\":\"EC\",\"crv\":\"P-384\",\"x\":\"AA\",\"y\":\"AA\"}")]
    [InlineData("{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"AAAA\",\"y\":\"AAAA\"}")]
    public void A_key_that_is_not_a_point_on_P256_is_refused(string jwk)
    {
        Assert.False(MobileStateEnvelope.TryReadPublicKey(jwk, out _));
    }
}
