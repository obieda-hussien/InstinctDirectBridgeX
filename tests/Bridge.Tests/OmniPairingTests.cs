using System.Text;
using Bridge.Core.Configuration;
using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Pairing a peer is a decision the owner makes. These tests pin the three things that make that true:
/// nothing pins a key on its own, the pin appears only when he approves that fingerprint, and the
/// transport key is never written as text.
/// </summary>
public class OmniPairingTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "omni-pairing-" + Guid.NewGuid().ToString("N"));

    public OmniPairingTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* a test that leaves a file behind fails nothing else */ }
    }

    private const string Fingerprint = "9f2c1b7e4d8a3c6f0e5b2a9d7c4f1e8b3a6d0c9f2b5e8a1d4c7f0b3e6a9d2c5f";
    private const string OtherFingerprint = "1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f809";

    [Fact]
    public void An_empty_pin_file_pins_nothing()
    {
        // The defect this replaces: an empty pin file meant "trust the first peer that arrives". Reading
        // the store must never create a pin, and an empty one must stay empty.
        Assert.Empty(OmniPeerStore.Pinned(_directory));
        Assert.Empty(OmniPeerStore.Pending(_directory));
        Assert.False(File.Exists(OmniPeerStore.PinsPath(_directory)));
    }

    [Fact]
    public void A_refused_peer_is_listed_and_a_pin_appears_only_when_the_owner_approves_it()
    {
        // What the sidecar writes when a stranger connects: a line in the pending list, and no pin.
        File.WriteAllText(OmniPeerStore.PendingPath(_directory),
            Fingerprint + "\tphone-1\t2026-12-23T10:00:00Z\t2026-12-23T10:04:00Z\t3\n");

        var pending = OmniPeerStore.Pending(_directory);
        Assert.Single(pending);
        Assert.Equal(Fingerprint, pending[0].Fingerprint);
        Assert.Equal("phone-1", pending[0].PeerId);
        Assert.Equal(3, pending[0].Attempts);
        Assert.Empty(OmniPeerStore.Pinned(_directory));

        Assert.True(OmniPeerStore.Approve(_directory, Fingerprint, out var error), error);

        Assert.Equal(new[] { Fingerprint }, OmniPeerStore.Pinned(_directory));
        Assert.Empty(OmniPeerStore.Pending(_directory));
        // The answer is written down with the tier it was approved at: a pin with no record of what it
        // allows is a change nobody can account for.
        Assert.Equal(Fingerprint + "\tpaired", File.ReadAllText(OmniPeerStore.PinsPath(_directory)).Trim());
    }

    [Fact]
    public void Approving_is_case_insensitive_and_idempotent()
    {
        Assert.True(OmniPeerStore.Approve(_directory, Fingerprint.ToUpperInvariant(), out _));
        Assert.True(OmniPeerStore.Approve(_directory, Fingerprint, out _));
        Assert.Single(OmniPeerStore.Pinned(_directory));
    }

    [Fact]
    public void A_refusal_is_remembered_and_stops_being_a_question()
    {
        File.WriteAllText(OmniPeerStore.PendingPath(_directory),
            OtherFingerprint + "\tstranger\t2026-12-23T10:00:00Z\t2026-12-23T10:00:00Z\t1\n");

        Assert.True(OmniPeerStore.Reject(_directory, OtherFingerprint, out var error), error);

        Assert.Equal(new[] { OtherFingerprint }, OmniPeerStore.Rejected(_directory));
        Assert.Empty(OmniPeerStore.Pending(_directory));
        Assert.Empty(OmniPeerStore.Pinned(_directory));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-fingerprint")]
    [InlineData("9f2c1b7e")]
    [InlineData("9f2c1b7e4d8a3c6f0e5b2a9d7c4f1e8b3a6d0c9f2b5e8a1d4c7f0b3e6a9d2c5z")]
    public void A_thing_that_is_not_a_sha256_fingerprint_is_refused(string value)
    {
        Assert.False(OmniPeerStore.IsFingerprint(value));
        Assert.False(OmniPeerStore.Approve(_directory, value, out var error));
        Assert.Contains("fingerprint", error);
        Assert.Empty(OmniPeerStore.Pinned(_directory));
    }

    [Fact]
    public void The_transport_key_is_never_written_as_text()
    {
        var identity = "{\"peerId\":\"bridge-x\",\"role\":\"DESKTOP\",\"privateKeyPkcs8Hex\":\"abcdef\",\"publicKeyX509Hex\":\"1234\"}";
        OmniIdentityVault.Store(_directory, identity);

        // A legacy plaintext identity from 1.4.0 is removed, not left beside the sealed one.
        File.WriteAllText(OmniIdentityVault.LegacyPath(_directory), identity);
        OmniIdentityVault.RemoveLegacy(_directory);
        Assert.False(File.Exists(OmniIdentityVault.LegacyPath(_directory)));

        if (!OperatingSystem.IsWindows())
        {
            // No DPAPI, so nothing is persisted at all: a key in a file is the thing being avoided, and a
            // weaker container would only change which file it is in.
            Assert.False(OmniIdentityVault.Available);
            Assert.Null(OmniIdentityVault.Load(_directory));
            Assert.False(File.Exists(OmniIdentityVault.ProtectedPath(_directory)));
            Assert.False(OmniIdentityVault.Store(_directory, identity));
            return;
        }

        // Windows: sealed under this user, and unreadable as text by anything that just reads the file.
        Assert.True(OmniIdentityVault.Store(_directory, identity));
        var bytes = File.ReadAllBytes(OmniIdentityVault.ProtectedPath(_directory));
        Assert.DoesNotContain("privateKeyPkcs8Hex", Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain("abcdef", Encoding.UTF8.GetString(bytes));
        Assert.Equal(identity, OmniIdentityVault.Load(_directory));
    }

    [Fact]
    public void The_identity_line_is_read_from_the_sidecars_startup_output()
    {
        var json = "{\"peerId\":\"bridge-x\",\"role\":\"DESKTOP\",\"privateKeyPkcs8Hex\":\"abcdef\",\"publicKeyX509Hex\":\"1234\"}";
        var line = "{\"kind\":\"identity\",\"json\":" + json + "}";

        Assert.Equal(json, OmniIdentityLine.TryParse(line));
        // Anything that is not that line is not one: the hello, an error, a fragment of JSON.
        Assert.Null(OmniIdentityLine.TryParse("{\"kind\":\"hello\",\"fingerprint\":\"abc\"}"));
        Assert.Null(OmniIdentityLine.TryParse("{\"kind\":\"error\",\"message\":\"nope\"}"));
        Assert.Null(OmniIdentityLine.TryParse("not json"));
        Assert.Null(OmniIdentityLine.TryParse(""));
    }

    [Fact]
    public void The_peer_store_lives_where_the_sidecar_looks_for_it()
    {
        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        var directory = OmniPeerStore.DirectoryFor(options);

        Assert.Equal(Path.Combine(_directory, "omni"), directory);
        Assert.EndsWith("pinned-fingerprints.txt", OmniPeerStore.PinsPath(directory));
        Assert.EndsWith("pending-peers.txt", OmniPeerStore.PendingPath(directory));
        Assert.EndsWith("rejected-fingerprints.txt", OmniPeerStore.RejectedPath(directory));
    }
}
