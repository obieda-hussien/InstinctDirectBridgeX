using Bridge.Core.Configuration;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The reserved domain is the one tunnel setting a person types into the window, so it is checked where
/// it is decided: what the box accepts, what the config file keeps, and what happens to a file this build
/// cannot read. None of it needs a live tunnel.
/// </summary>
public sealed class TunnelHostnameTests : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "bridge-hostname-" + Guid.NewGuid().ToString("n"));

    public void Dispose()
    {
        try { Directory.Delete(_directory, true); } catch (Exception) { }
    }

    [Theory]
    [InlineData("abc.ngrok-free.dev", "abc.ngrok-free.dev")]
    [InlineData("  ABC.Ngrok-Free.DEV  ", "abc.ngrok-free.dev")]
    [InlineData("https://abc.ngrok-free.dev/", "abc.ngrok-free.dev")]
    [InlineData("http://abc.ngrok-free.dev/some/path?x=1", "abc.ngrok-free.dev")]
    [InlineData("abc.ngrok-free.dev.", "abc.ngrok-free.dev")]
    public void A_pasted_address_is_reduced_to_the_host_name(string input, string expected)
    {
        var (hostname, error) = TunnelHostname.Normalize(input);
        Assert.Null(error);
        Assert.Equal(expected, hostname);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://")]
    [InlineData("localhost")]
    [InlineData("abc")]
    [InlineData("-abc.ngrok-free.dev")]
    [InlineData("abc-.ngrok-free.dev")]
    [InlineData("abc.ngrok-free.dev:8080")]
    [InlineData("1.2.3.4")]
    [InlineData("a b.ngrok-free.dev")]
    public void Anything_that_is_not_a_domain_is_refused_with_a_reason(string input)
    {
        var (hostname, error) = TunnelHostname.Normalize(input);
        Assert.Null(hostname);
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void Saving_a_domain_persists_it_and_clearing_removes_it()
    {
        var path = BridgeConfigWriter.SetTunnelPublicHostname(_directory, "abc.ngrok-free.dev");
        Assert.True(File.Exists(path));
        Assert.Equal("abc.ngrok-free.dev", BridgeConfigLoader.Load(_directory).Tunnel.PublicHostname);

        BridgeConfigWriter.SetTunnelPublicHostname(_directory, null);
        Assert.Equal("", BridgeConfigLoader.Load(_directory).Tunnel.PublicHostname);
    }

    [Fact]
    public void Saving_keeps_every_other_setting_in_the_file()
    {
        BridgeConfigLoader.WriteDefaultConfigIfMissing(_directory);
        BridgeConfigWriter.SetTunnelPublicHostname(_directory, "abc.ngrok-free.dev");

        var options = BridgeConfigLoader.Load(_directory);
        Assert.Equal("abc.ngrok-free.dev", options.Tunnel.PublicHostname);
        Assert.Equal("ngrok", options.Tunnel.Provider);
        Assert.Equal(8787, options.Server.Port);
        Assert.False(options.Mobile.Enabled);
        Assert.Contains("\"Server\"", File.ReadAllText(BridgePaths.ConfigPath(_directory)));
    }

    [Fact]
    public void An_unreadable_config_is_left_alone_instead_of_replaced()
    {
        Directory.CreateDirectory(_directory);
        var path = BridgeConfigLoader.WriteDefaultConfigIfMissing(_directory);
        File.WriteAllText(path, "{ this is not json");

        Assert.Throws<InvalidOperationException>(() =>
            BridgeConfigWriter.SetTunnelPublicHostname(_directory, "abc.ngrok-free.dev"));

        // The owner's file is still exactly what it was: a failed save must not eat the other settings.
        Assert.Equal("{ this is not json", File.ReadAllText(path));
    }

    [Fact]
    public void The_shipped_default_is_empty_so_no_domain_is_assumed()
        => Assert.Equal("", BridgeOptions.CreateDefault().Tunnel.PublicHostname);
}
