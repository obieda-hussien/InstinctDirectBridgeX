using Bridge.Core.Configuration;
using Bridge.Core.Security;
using Bridge.Mcp.Runtime.Tunnels;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The provider contract, tested where it can be: the address is recognised in the client's own log
/// format, the command line verifies the origin certificate instead of accepting it, and the authtoken
/// is kept out of the command line and out of anything that is printed.
/// </summary>
public sealed class NgrokProviderTests : IDisposable
{
    private readonly string _directory;
    private readonly BridgeOptions _options;

    public NgrokProviderTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-ngrok-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
        _options = new BridgeOptions
        {
            DataDirectory = _directory,
            Tunnel = new TunnelOptions { Provider = "ngrok" }
        };
    }

    [Fact]
    public void The_public_address_is_read_from_the_agents_json_log()
    {
        var provider = new NgrokProvider(_options);
        var line = "{\"t\":\"2026-12-21T21:00:00Z\",\"lvl\":\"info\",\"msg\":\"started tunnel\",\"obj\":\"tunnels.start\",\"name\":\"command_line\",\"addr\":\"https://quiet-lamp-42.ngrok-free.dev\",\"url\":\"https://quiet-lamp-42.ngrok-free.dev\"}";
        Assert.Equal("https://quiet-lamp-42.ngrok-free.dev", provider.ParsePublicUrl(line));
    }

    [Fact]
    public void Ordinary_log_lines_are_not_mistaken_for_an_address()
    {
        var provider = new NgrokProvider(_options);
        Assert.Null(provider.ParsePublicUrl("{\"lvl\":\"info\",\"msg\":\"client session established\"}"));
        Assert.Null(provider.ParsePublicUrl(""));
        Assert.Null(provider.ParsePublicUrl("t=2026-12-21 lvl=info msg=\"starting web service\" addr=[::]:4040"));
    }

    [Fact]
    public void An_error_line_is_recognised_so_a_rejected_token_is_reported()
    {
        var error = NgrokProvider.ParseError("{\"lvl\":\"eror\",\"err\":\"authentication failed: Your account is limited to 1 simultaneous session\",\"msg\":\"failed to start tunnel\"}");
        Assert.NotNull(error);
        Assert.Contains("authentication failed", error);
        Assert.Null(NgrokProvider.ParseError("{\"lvl\":\"info\",\"msg\":\"nothing wrong\"}"));
    }

    [Fact]
    public void The_origin_certificate_is_verified_with_our_own_ca()
    {
        var provider = new NgrokProvider(_options);
        var info = provider.BuildStartInfo("ngrok.exe", "https://127.0.0.1:8788", null);

        Assert.Contains("https://127.0.0.1:8788", info.Arguments);
        Assert.Contains("--upstream-tls-verify ", info.Arguments);
        Assert.Contains("--upstream-tls-verify-cas", info.Arguments);
        Assert.Contains("bridge.crt", info.Arguments);
        Assert.DoesNotContain("skip", info.Arguments, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("--log-format json", info.Arguments);
    }

    [Fact]
    public void The_authtoken_never_reaches_the_command_line()
    {
        var provider = new NgrokProvider(_options);
        SecretStore.Write(Path.Combine(_directory, "secrets", "ngrok.authtoken"), "2xTOKENvalueForTestsOnly0000000000");
        Assert.True(provider.IsConfigured);

        var configPath = provider.WriteConfig(Path.Combine(_directory, "tunnel"));
        Assert.NotNull(configPath);
        Assert.Contains("authtoken", File.ReadAllText(configPath!));

        var info = provider.BuildStartInfo("ngrok.exe", "https://127.0.0.1:8788", configPath);
        Assert.DoesNotContain("2xTOKENvalueForTestsOnly", info.Arguments);
        Assert.Contains("--config", info.Arguments);
    }

    [Fact]
    public void Without_a_token_it_says_so_instead_of_starting()
    {
        var provider = new NgrokProvider(_options);
        Assert.False(provider.IsConfigured);
        Assert.Contains("authtoken", provider.ConfigurationHint);
        Assert.Null(provider.WriteConfig(Path.Combine(_directory, "tunnel")));
    }

    [Fact]
    public void The_stored_token_round_trips_and_is_not_plaintext_on_disk()
    {
        var path = Path.Combine(_directory, "secrets", "ngrok.authtoken");
        SecretStore.Write(path, "2xTOKENvalueForTestsOnly0000000000");

        Assert.Equal("2xTOKENvalueForTestsOnly0000000000", SecretStore.Read(path));
        var raw = File.ReadAllBytes(path);
        Assert.DoesNotContain("2xTOKENvalueForTestsOnly", System.Text.Encoding.UTF8.GetString(raw));

        SecretStore.Delete(path);
        Assert.Null(SecretStore.Read(path));
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }
}
