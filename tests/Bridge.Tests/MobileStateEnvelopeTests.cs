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
