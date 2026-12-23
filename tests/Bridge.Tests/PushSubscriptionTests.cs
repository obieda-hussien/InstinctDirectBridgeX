using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A push subscription is a URL the bridge will POST to. The tests here are mostly about that sentence: the
/// list of acceptable endpoints is exact, and nothing else about the request can be chosen by the caller.
/// </summary>
public class PushSubscriptionTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "push-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);
    private const string Endpoint = "https://fcm.googleapis.com/wp/abc123";
    private const string Key = "BNcRdreALRFXTkOOUHK1EtK2wtaz5Ry4YfYCA_0QTpQtUbVlUls0VJXg7A8u-Ts1XbjhazAkj7I99e8QcYP7DkM";
    private const string Auth = "tBHItJI5svbpez7KI4CCXg";

    public PushSubscriptionTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void A_browser_subscription_is_stored_once_per_endpoint()
    {
        Assert.NotNull(PushSubscriptionStore.Add(_directory, "device-1", Endpoint, Key, Auth, _now, out _));
        Assert.NotNull(PushSubscriptionStore.Add(_directory, "device-1", Endpoint, Key, Auth, _now, out _));
        Assert.Single(PushSubscriptionStore.ReadAll(_directory));
    }

    [Theory]
    [InlineData("http://fcm.googleapis.com/wp/abc")]                     // not https
    [InlineData("https://127.0.0.1:8787/admin/status")]                   // the bridge itself
    [InlineData("https://169.254.169.254/latest/meta-data")]              // link-local metadata
    [InlineData("https://evil.example.com/push")]                        // not a push service
    [InlineData("https://fcm.googleapis.com.evil.example/push")]         // a suffix that only looks right
    [InlineData("https://fcm.googleapis.com:8443/push")]                 // a custom port
    [InlineData("not a url")]
    [InlineData("")]
    public void Anything_that_is_not_a_browser_push_service_is_refused(string endpoint)
    {
        Assert.NotNull(PushSubscriptionStore.RefusalFor(endpoint));
        Assert.Null(PushSubscriptionStore.Add(_directory, "device-1", endpoint, Key, Auth, _now, out var error));
        Assert.NotEqual("", error);
        Assert.Empty(PushSubscriptionStore.ReadAll(_directory));
    }

    [Fact]
    public void A_subscription_without_a_device_or_keys_is_refused()
    {
        Assert.Null(PushSubscriptionStore.Add(_directory, "", Endpoint, Key, Auth, _now, out _));
        Assert.Null(PushSubscriptionStore.Add(_directory, "device-1", Endpoint, "short", Auth, _now, out _));
        Assert.Null(PushSubscriptionStore.Add(_directory, "device-1", Endpoint, Key, "", _now, out _));
    }

    [Fact]
    public void A_device_has_a_ceiling_and_can_be_forgotten()
    {
        for (var index = 0; index < PushSubscriptionStore.MaxPerDevice; index++)
            Assert.NotNull(PushSubscriptionStore.Add(_directory, "device-1",
                "https://fcm.googleapis.com/wp/" + index, Key, Auth, _now, out _));

        Assert.Null(PushSubscriptionStore.Add(_directory, "device-1", "https://fcm.googleapis.com/wp/extra", Key, Auth, _now, out var error));
        Assert.Contains("as many", error);

        Assert.Equal(PushSubscriptionStore.MaxPerDevice, PushSubscriptionStore.RemoveForDevice(_directory, "device-1"));
        Assert.Empty(PushSubscriptionStore.ReadAll(_directory));
    }
}
