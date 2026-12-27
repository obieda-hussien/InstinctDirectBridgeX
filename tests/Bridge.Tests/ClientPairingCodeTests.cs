using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The plaintext copy of a client pairing code: it exists so the owner can hand one line to an agent instead
/// of assembling four, and it has to disappear the moment it is worth nothing - a code that is shown after it
/// was redeemed is a code the owner copies and pastes into an error he cannot explain.
/// </summary>
public sealed class ClientPairingCodeTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "client-code-" + Guid.NewGuid().ToString("N"));

    public ClientPairingCodeTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void A_code_is_shown_while_it_lives_and_never_after()
    {
        var now = DateTimeOffset.UtcNow;
        ClientPairingCodeStore.Mint(_directory, "0123456789abcdef01", now.AddMinutes(5));

        var live = ClientPairingCodeStore.Read(_directory, now);
        Assert.NotNull(live);
        Assert.Equal("0123456789abcdef01", live!.Code);

        // The same file, five minutes later: nothing to show, and nothing that pretends otherwise.
        Assert.Null(ClientPairingCodeStore.Read(_directory, now.AddMinutes(6)));
    }

    [Fact]
    public void Redeeming_or_replacing_it_leaves_nothing_behind()
    {
        var now = DateTimeOffset.UtcNow;
        ClientPairingCodeStore.Mint(_directory, "aaaaaaaaaaaaaaaaaa", now.AddMinutes(5));
        ClientPairingCodeStore.Clear(_directory);
        Assert.Null(ClientPairingCodeStore.Read(_directory, now));

        // A second mint replaces the first, so the page never shows a code that is no longer the one /pair
        // would accept.
        ClientPairingCodeStore.Mint(_directory, "bbbbbbbbbbbbbbbbbb", now.AddMinutes(5));
        ClientPairingCodeStore.Mint(_directory, "cccccccccccccccccc", now.AddMinutes(5));
        Assert.Equal("cccccccccccccccccc", ClientPairingCodeStore.Read(_directory, now)!.Code);
    }

    [Fact]
    public void The_line_the_owner_pastes_is_the_document_and_the_code()
    {
        var options = Bridge.Core.Configuration.BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        var now = DateTimeOffset.UtcNow;
        ClientPairingCodeStore.Mint(_directory, "0123456789abcdef01", now.AddMinutes(5));

        var line = Bridge.Mcp.Public.MobilePage.SetupLine(options, "https://192.168.1.7:8788", throughTunnel: false, now);
        Assert.Contains("https://192.168.1.7:8788/install.md", line);
        Assert.Contains("0123456789abcdef01", line);
        Assert.Contains("one use", line);

        // Through the tunnel a provider reads the traffic, so the live code is not put on the page at all.
        Assert.Equal("", Bridge.Mcp.Public.MobilePage.SetupLine(options, "https://example.ngrok-free.dev", true, now));
        // And with no live code there is nothing to hand over.
        ClientPairingCodeStore.Clear(_directory);
        Assert.Equal("", Bridge.Mcp.Public.MobilePage.SetupLine(options, "https://192.168.1.7:8788", false, now));
    }
}
