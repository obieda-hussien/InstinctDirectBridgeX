using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Who may send a file, and what has to happen before one lands.
///
/// The owner's rule is that no new write path from a phone exists without a confirmation gate, so these tests
/// pin the three ways the rule can be broken: a paired peer sending files, transfers riding on a switched-off
/// gate, and one approval being spent on a different file.
/// </summary>
public class TransferAdmissionTests
{
    private sealed class Approvals : ITransferApprovals
    {
        public bool Enabled { get; init; } = true;
        public string? Pending { get; init; }
        public List<string> Asked { get; } = new();

        public string? Request(string transferId, string fileName, long totalBytes, string sha256, string peerId)
        {
            Asked.Add(fileName + ":" + transferId);
            return Pending;
        }
    }

    private const string Hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void A_paired_peer_reads_and_does_not_send_files()
    {
        var approvals = new Approvals();
        var (code, message) = TransferAdmission.Check("paired", approvals);

        Assert.Equal("tier_refused", code);
        Assert.Contains("may read", message);
        Assert.Empty(approvals.Asked);
    }

    [Fact]
    public void A_trusted_partner_may_send_when_confirmations_are_on()
    {
        var (code, _) = TransferAdmission.Check("trusted_partner", new Approvals());
        Assert.Equal("", code);
    }

    [Fact]
    public void Transfers_are_refused_when_the_owner_switched_the_gate_off()
    {
        // Switching confirmations off is a preference about being interrupted, not consent to a write path.
        var (code, _) = TransferAdmission.Check("trusted_partner", new Approvals { Enabled = false });
        Assert.Equal("confirmations_off", code);
    }

    [Fact]
    public void An_unapproved_transfer_waits_and_says_which_request_it_is_waiting_on()
    {
        var policy = new FileInboxPolicy { InboxDirectory = Path.Combine(Path.GetTempPath(), "admit-" + Guid.NewGuid().ToString("N")) };
        var approvals = new Approvals { Pending = "req-42" };

        var result = TransferAdmission.Open(policy, approvals, "phone-1", "trusted_partner",
            "t1", "report.pdf", 1024, Hash);

        Assert.False(result.Accepted);
        Assert.Equal("approval_required", result.Code);
        Assert.Contains("req-42", result.Message);
        Assert.Single(approvals.Asked);
        Assert.False(Directory.Exists(policy.InboxDirectory) && Directory.EnumerateFileSystemEntries(policy.InboxDirectory).Any());
    }

    [Fact]
    public void A_name_that_would_be_refused_never_reaches_the_owner_as_a_request()
    {
        var policy = new FileInboxPolicy { InboxDirectory = Path.Combine(Path.GetTempPath(), "admit-" + Guid.NewGuid().ToString("N")) };
        var approvals = new Approvals { Pending = "req-42" };

        var result = TransferAdmission.Open(policy, approvals, "phone-1", "trusted_partner",
            "t1", "payload.exe", 1024, Hash);

        Assert.False(result.Accepted);
        Assert.Equal("name_refused", result.Code);
        Assert.Empty(approvals.Asked);
    }

    [Fact]
    public void An_approved_transfer_opens_at_the_offset_the_staging_file_is_at()
    {
        var policy = new FileInboxPolicy { InboxDirectory = Path.Combine(Path.GetTempPath(), "admit-" + Guid.NewGuid().ToString("N")) };
        try
        {
            var result = TransferAdmission.Open(policy, new Approvals { Pending = null }, "phone-1", "trusted_partner",
                "t1", "report.pdf", 1024, Hash);

            Assert.True(result.Accepted);
            Assert.Equal(0, result.NextOffset);
        }
        finally
        {
            try { Directory.Delete(policy.InboxDirectory, recursive: true); } catch { }
        }
    }

    [Fact]
    public void One_approval_cannot_be_spent_on_a_different_file_with_the_same_name()
    {
        var first = TransferAdmission.Fingerprint("t1", "report.pdf", 1024, Hash);
        var otherBytes = TransferAdmission.Fingerprint("t1", "report.pdf", 2048, Hash);
        var otherName = TransferAdmission.Fingerprint("t1", "invoice.pdf", 1024, Hash);

        Assert.NotEqual(first, otherBytes);
        Assert.NotEqual(first, otherName);
        Assert.Equal(first, TransferAdmission.Fingerprint("t1", "report.pdf", 1024, Hash));
    }
}
