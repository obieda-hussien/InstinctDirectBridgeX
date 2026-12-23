using Bridge.Core.Domain;
using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A pin says who, and now it says how much: the tier the owner approved decides the capability set. These
/// tests pin the file format both ways round, because an upgrade must not lose a pairing that was approved
/// before tiers existed.
/// </summary>
public class OmniTierTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "tiers-" + Guid.NewGuid().ToString("N"));
    private const string Fingerprint = "9f2c1b7e4d8a3c6f0e5b2a9d7c4f1e8b3a6d0c9f2b5e8a1d4c7f0b3e6a9d2c5f";

    public OmniTierTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void An_approval_writes_the_tier_beside_the_key()
    {
        Assert.True(OmniPeerStore.Approve(_directory, Fingerprint, out var error, OmniPeerTier.TrustedPartner), error);
        var line = File.ReadAllText(OmniPeerStore.PinsPath(_directory)).Trim();
        Assert.Equal(Fingerprint + "\ttrusted_partner", line);

        var peer = Assert.Single(OmniPeerStore.PinnedPeers(_directory));
        Assert.Equal(OmniPeerTier.TrustedPartner, peer.Tier);
        Assert.Equal("trusted_partner", peer.TierName);
    }

    [Fact]
    public void A_pin_written_before_tiers_still_pairs()
    {
        // 1.5.0 wrote one fingerprint per line. That is a PAIRED peer, not an unreadable line.
        File.WriteAllText(OmniPeerStore.PinsPath(_directory), Fingerprint + "\n");
        var peer = Assert.Single(OmniPeerStore.PinnedPeers(_directory));
        Assert.Equal(OmniPeerTier.Paired, peer.Tier);
        Assert.Equal(new[] { Fingerprint }, OmniPeerStore.Pinned(_directory));
    }

    [Fact]
    public void Approving_again_replaces_the_tier_instead_of_adding_a_line()
    {
        OmniPeerStore.Approve(_directory, Fingerprint, out _, OmniPeerTier.Paired);
        OmniPeerStore.Approve(_directory, Fingerprint, out _, OmniPeerTier.TrustedPartner);
        Assert.Single(OmniPeerStore.PinnedPeers(_directory));
        Assert.Equal(OmniPeerTier.TrustedPartner, OmniPeerStore.PinnedPeers(_directory)[0].Tier);
    }

    [Fact]
    public void The_derived_code_travels_with_the_pending_peer()
    {
        File.WriteAllText(OmniPeerStore.PendingPath(_directory),
            Fingerprint + "\tphone-1\t2026-12-23T10:00:00Z\t2026-12-23T10:04:00Z\t2\t482913\n");
        var pending = Assert.Single(OmniPeerStore.Pending(_directory));
        Assert.Equal("482913", pending.PairingCode);
    }

    [Fact]
    public void A_pending_line_without_a_code_is_still_readable()
    {
        File.WriteAllText(OmniPeerStore.PendingPath(_directory),
            Fingerprint + "\tphone-1\t2026-12-23T10:00:00Z\t2026-12-23T10:04:00Z\t1\n");
        Assert.Equal("", Assert.Single(OmniPeerStore.Pending(_directory)).PairingCode);
    }

    [Fact]
    public void Only_top_level_tasks_in_a_final_state_are_news()
    {
        var now = DateTimeOffset.UtcNow;
        TaskRecord Task(string id, TaskState state, string? parent = null) =>
            new(id, parent, now, now, state, "shell.run", "{}", null, 0, 3, null, null, null, null, null,
                null, null, 60);

        var finished = PushNotifier.FinishedNow(new[]
        {
            Task("task-1", TaskState.Completed),
            Task("task-2", TaskState.Failed),
            Task("task-3", TaskState.Running),
            Task("task-4", TaskState.Completed, parent: "task-1"),
            Task("task-5", TaskState.Canceled)
        });

        Assert.Equal(3, finished.Count);
        Assert.Contains("task-1:Completed", finished);
        Assert.Contains("task-2:Failed", finished);
        Assert.Contains("task-5:Canceled", finished);
        Assert.DoesNotContain(finished, key => key.StartsWith("task-3"));
        Assert.DoesNotContain(finished, key => key.StartsWith("task-4"));
    }
}
