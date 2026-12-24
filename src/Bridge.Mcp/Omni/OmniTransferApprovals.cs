using Bridge.Core.Security;
using Bridge.Mcp.Security;

namespace Bridge.Mcp.Omni;

/// <summary>
/// The confirmation gate, seen from a file transfer.
///
/// A transfer is a request the owner answers, exactly like a tool call: the same gate, the same journal, the
/// same "one answer, one use" rule. The only difference is the shape of the key - a transfer is identified by
/// its id, its file name, its size and its whole-file hash, so approving one file can never be spent on
/// another that happens to share a name.
/// </summary>
public sealed class OmniTransferApprovals : ITransferApprovals
{
    /// <summary>The tool name a transfer appears under in the gate and in the journal.</summary>
    public const string Tool = "omni.file.receive";

    private readonly ConfirmationGate _gate;

    public OmniTransferApprovals(ConfirmationGate gate) => _gate = gate;

    public bool Enabled => _gate.IsEnabled();

    public string? Request(string transferId, string fileName, long totalBytes, string sha256, string peerId)
    {
        var fingerprint = TransferAdmission.Fingerprint(transferId, fileName, totalBytes, sha256);

        // An approval already given for this exact transfer is spent here, once.
        if (_gate.Consume(Tool, fileName, fingerprint, out _)) return null;

        var pending = _gate.Create(Tool, fileName, fingerprint, peerId);
        return pending.Id;
    }
}
