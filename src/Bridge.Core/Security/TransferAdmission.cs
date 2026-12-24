using System.Security.Cryptography;
using System.Text;

namespace Bridge.Core.Security;

/// <summary>
/// Where a transfer's approval comes from. The bridge answers this with its confirmation gate; a test answers
/// it with a fake, which is the point of the seam: the rule about who may write a file must be testable
/// without a database or a phone.
/// </summary>
public interface ITransferApprovals
{
    /// <summary>Whether the owner has confirmations switched on at all.</summary>
    bool Enabled { get; }

    /// <summary>
    /// Ask about one transfer. Returns the id of the request the owner has to answer, or null when this exact
    /// transfer is already approved and the approval has been used up.
    /// </summary>
    string? Request(string transferId, string fileName, long totalBytes, string sha256, string peerId);
}

/// <summary>
/// The door a transfer has to come through: the tier it needs, the approval it needs, and the inbox it lands
/// in.
///
/// Decision 5 said file transfer is taken from the SDK; the owner's standing rule is that no new write path
/// from a phone exists without a confirmation gate and an audit trail. A file arriving is exactly such a
/// write path, so it is admitted here and nowhere else:
/// <list type="bullet">
/// <item>Only a <c>trusted_partner</c> peer may send a file. A paired peer reads; it does not write.</item>
/// <item>Confirmations must be on. If the owner switched the gate off, transfers are refused rather than
/// waved through - switching the gate off is not consent to a write path.</item>
/// <item>Every transfer is a request the owner answers, keyed by the file and its hash, so approving
/// "report.pdf" does not approve a different file with the same name.</item>
/// </list>
/// The bytes themselves are <see cref="FileInbox"/>'s business.
/// </summary>
public static class TransferAdmission
{
    public const string RequiredTier = "trusted_partner";

    /// <summary>A stable key for "this exact transfer", so one approval cannot be spent on another file.</summary>
    public static string Fingerprint(string transferId, string fileName, long totalBytes, string sha256) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            (transferId ?? "") + "\n" + (fileName ?? "") + "\n" + totalBytes + "\n" + (sha256 ?? "").ToLowerInvariant())));

    /// <summary>
    /// May this transfer start? Returns the refusal code and message, or an empty code when it may.
    /// </summary>
    public static (string Code, string Message) Check(string? tier, ITransferApprovals approvals)
    {
        if (!string.Equals(tier, RequiredTier, StringComparison.Ordinal))
            return ("tier_refused", "this peer may read, but it may not send files");
        if (!approvals.Enabled)
            return ("confirmations_off", "file transfers need confirmations on: switch them on in the dashboard");
        return ("", "");
    }

    /// <summary>
    /// The whole first step: the tier, the gate, then the inbox's own rules. A refusal here costs the peer
    /// nothing but the answer, which is why every check happens before a byte is accepted.
    /// </summary>
    public static FileInboxResult Open(
        FileInboxPolicy policy,
        ITransferApprovals approvals,
        string peerId,
        string? peerTier,
        string transferId,
        string fileName,
        long totalBytes,
        string sha256)
    {
        var (code, message) = Check(peerTier, approvals);
        if (code.Length > 0) return FileInboxResult.No(code, message);

        // The inbox's rules first, so a name that is going to be refused is refused before the owner is
        // interrupted by a request about it.
        var refusal = FileInbox.NameRefusal(fileName);
        if (refusal is not null) return FileInboxResult.No("name_refused", refusal);

        var approval = approvals.Request(transferId, fileName, totalBytes, sha256, peerId);
        if (approval is not null)
            return FileInboxResult.No("approval_required", "waiting for the owner to approve " + fileName + " (" + approval + ")");

        return FileInbox.Open(policy, transferId, fileName, totalBytes, sha256);
    }

    /// <summary>The journal line for a transfer that landed. Never the bytes, never a hash of the owner's data.</summary>
    public static (string Tool, string Target, string Detail) Journal(
        string peerId, string fileName, long bytes, string path) =>
        ("omni.file.receive", fileName, FileInbox.JournalDetail(peerId, fileName, bytes, path));
}
