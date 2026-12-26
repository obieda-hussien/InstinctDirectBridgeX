using Bridge.Mcp.Public;
using Bridge.Core.Configuration;
using Bridge.Mcp.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A public address is the state a person must never have to go looking for, and the one they most easily
/// forget. These pin the two rules: it never opens by itself, and it closes by itself.
/// </summary>
public sealed class TunnelExposureTests
{
    [Fact]
    public void TheBridgeNeverOpensTheTunnelAtStartup()
    {
        // Read the supervisor's own source: the failure this guards against is a boot path that starts the
        // tunnel, and no unit test can run the host's startup. A source assertion is blunt and it is the
        // only place the rule can be checked without opening a real public address.
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Mcp", "Runtime", "TunnelSupervisor.cs"));
        Assert.DoesNotContain("automatic: true", source);
        Assert.Contains("not opened at startup", source);
    }

    [Fact]
    public void PressingConnectDoesNotRecordAReconnect()
    {
        // Connecting is a decision about one session. It used to also write the reconnect flag, so the next
        // restart opened a public address with nobody at the keyboard - and the window showed a switch that
        // promised exactly that. Neither exists now.
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Mcp", "Admin", "AdminEndpoints.cs"));
        var start = source.IndexOf("group.MapPost(\"/tunnel/start\"", StringComparison.Ordinal);
        Assert.True(start > 0, "the start route was not found");
        var end = source.IndexOf("group.Map", start + 10, StringComparison.Ordinal);
        var route = source[start..(end < 0 ? source.Length : end)];
        Assert.DoesNotContain("TunnelAutoConnect.Write", route);
    }

    [Fact]
    public void TheWindowOffersNoReconnectSwitch()
    {
        var xaml = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "Bridge.Dashboard", "MainWindow.xaml"));
        Assert.DoesNotContain("Reconnect automatically after a restart", xaml);
        Assert.Contains("The tunnel never opens by itself", xaml);
    }

    [Fact]
    public void APublicAddressClosesItselfWhenTheCapIsSet()
    {
        var options = BridgeOptions.CreateDefault();
        options.Tunnel.AutoCloseHours = 4;
        var tunnel = new TunnelState();
        tunnel.MarkStarted("https://example.ngrok-free.dev");
        var closes = MobilePage.TunnelClosingAt(options, tunnel);
        Assert.NotNull(closes);
        Assert.Equal(tunnel.StartedAt!.Value.AddHours(4), closes!.Value);
    }

    [Fact]
    public void AClosedTunnelHasNoClosingTime()
    {
        var options = BridgeOptions.CreateDefault();
        options.Tunnel.AutoCloseHours = 4;
        var tunnel = new TunnelState();
        Assert.Null(MobilePage.TunnelClosingAt(options, tunnel));
    }

    [Fact]
    public void TheCapCanBeTurnedOffOnPurpose()
    {
        var options = BridgeOptions.CreateDefault();
        options.Tunnel.AutoCloseHours = 0;
        var tunnel = new TunnelState();
        tunnel.MarkStarted("https://example.ngrok-free.dev");
        Assert.Null(MobilePage.TunnelClosingAt(options, tunnel));
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "InstinctDirectBridgeX.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("the repository root was not found");
    }
}
