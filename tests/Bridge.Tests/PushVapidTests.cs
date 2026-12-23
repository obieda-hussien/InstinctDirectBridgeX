using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The VAPID half of push: a key pair the bridge owns, a token a push service can check, and a request whose
/// shape is pinned here so a change in it fails a test rather than a phone.
/// </summary>
public class PushVapidTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "vapid-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 23, 19, 0, 0, TimeSpan.Zero);

    public PushVapidTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void A_token_is_a_signed_jwt_for_the_service_being_called()
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        var token = keys.CreateToken("https://fcm.googleapis.com", _now);
        var parts = token.Split('.');
        Assert.Equal(3, parts.Length);

        var header = JsonDocument.Parse(VapidKeys.FromBase64Url(parts[0])).RootElement;
        Assert.Equal("ES256", header.GetProperty("alg").GetString());

        var claims = JsonDocument.Parse(VapidKeys.FromBase64Url(parts[1])).RootElement;
        Assert.Equal("https://fcm.googleapis.com", claims.GetProperty("aud").GetString());
        Assert.True(claims.GetProperty("exp").GetInt64() > _now.ToUnixTimeSeconds());
    }

    [Fact]
    public void The_signature_verifies_with_the_public_half()
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        var token = keys.CreateToken("https://updates.push.services.mozilla.com", _now);
        var parts = token.Split('.');
        var publicPoint = VapidKeys.FromBase64Url(keys.PublicKeyBase64Url);

        using var verifier = ECDsa.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint
            {
                X = publicPoint[1..33],
                Y = publicPoint[33..65]
            }
        });
        var valid = verifier.VerifyData(Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]),
            VapidKeys.FromBase64Url(parts[2]), HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        Assert.True(valid);
    }

    [Fact]
    public void The_public_key_is_an_uncompressed_point()
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        var point = VapidKeys.FromBase64Url(keys.PublicKeyBase64Url);
        Assert.Equal(65, point.Length);
        Assert.Equal(0x04, point[0]);
    }

    [Fact]
    public void The_key_is_sealed_where_the_platform_can_seal_it_and_never_written_where_it_cannot()
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(keys.Persisted);
            var bytes = File.ReadAllBytes(VapidKeys.PathFor(_directory));
            Assert.DoesNotContain(keys.PrivateKeyBase64Url, Encoding.UTF8.GetString(bytes));
            // The same key comes back.
            Assert.Equal(keys.PrivateKeyBase64Url, VapidKeys.LoadOrCreate(_directory).PrivateKeyBase64Url);
            return;
        }
        Assert.False(keys.Persisted);
        Assert.False(File.Exists(VapidKeys.PathFor(_directory)));
    }

    [Fact]
    public void A_push_carries_a_vapid_authorization_a_ttl_and_no_payload()
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        var subscription = new PushSubscription("push-1", "device-1", "https://fcm.googleapis.com/wp/abc", "key", "auth", _now);

        var request = PushSender.Build(subscription, keys, _now);
        Assert.Equal("https://fcm.googleapis.com/wp/abc", request.Endpoint);
        Assert.StartsWith("vapid t=", request.Authorization);
        Assert.Contains("k=" + keys.PublicKeyBase64Url, request.Authorization);
        Assert.Equal(PushSender.TtlSeconds, request.TtlSeconds);
        // One topic, so five events in a minute collapse into one notification.
        Assert.Equal("bridge", request.Topic);
    }
}
