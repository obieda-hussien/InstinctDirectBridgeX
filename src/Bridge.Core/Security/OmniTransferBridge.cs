using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bridge.Core.Security;

/// <summary>
/// The protocol between the sidecar and the host for one incoming file.
///
/// The sidecar owns the transport; the host owns the policy, the confirmation gate and the journal. A transfer
/// therefore crosses that boundary four times, once per SDK capability, and this class is the host's side of
/// it: one JSON frame in, one JSON frame out, no state of its own.
///
/// Chunk bytes do not travel in the frame. The sidecar writes the chunk to a file in the staging directory and
/// sends its path; the host checks that the path really is inside the staging directory before it reads a
/// byte. Base64 in a pipe would mean a 4 MB chunk becomes a 5.6 MB line held twice in memory, and a line
/// protocol that big is a way to make the host slow on purpose.
///
/// Frames:
/// <code>
/// {"kind":"transfer","op":"open","transferId":"...","fileName":"...","totalBytes":123,"sha256":"...",
///  "peerId":"phone-1","tier":"trusted_partner"}
/// {"kind":"transfer","op":"chunk","transferId":"...","offset":0,"chunkPath":"...","chunkSha256":"..."}
/// {"kind":"transfer","op":"commit","transferId":"...","fileName":"...","totalBytes":123,"sha256":"..."}
/// {"kind":"transfer","op":"cancel","transferId":"..."}
/// </code>
/// Every reply is <c>{"ok":bool,"code":"...","message":"...","nextOffset":n,"path":"..."}</c>.
/// </summary>
public sealed class OmniTransferBridge
{
    private readonly FileInboxPolicy _policy;
    private readonly ITransferApprovals _approvals;
    private readonly Action<string, string, string>? _journal;

    /// <summary>
    /// How many transfers one peer may open in a minute. A trusted peer is trusted, not unlimited: the quota
    /// bounds what lands, and this bounds how often it can ask, so a peer that opens a hundred transfers to
    /// see what happens is refused rather than queued.
    /// </summary>
    public const int MaxOpensPerMinute = 10;

    private readonly Dictionary<string, Queue<DateTimeOffset>> _opens = new(StringComparer.Ordinal);

    /// <param name="journal">Writes the audit row: (tool, target, detail). The bridge passes its journal; a
    /// test passes a list. A transfer that lands without a row is a transfer nobody can review.</param>
    public OmniTransferBridge(FileInboxPolicy policy, ITransferApprovals approvals, Action<string, string, string>? journal = null)
    {
        _policy = policy;
        _approvals = approvals;
        _journal = journal;
    }

    /// <summary>
    /// Whether a line on the sidecar's stdout is a transfer frame at all.
    ///
    /// The pipe carries three kinds of line: the hello, an identity line on a first run, and transfer frames.
    /// This test decides which one the pump answers, and it is deliberately narrow - anything that is not a
    /// transfer frame is left alone, because the line that must never be swallowed is the hello.
    /// </summary>
    public static bool LooksLikeTransferFrame(string? line) =>
        line is not null
        && line.Contains("\"kind\"", StringComparison.Ordinal)
        && line.Contains("\"transfer\"", StringComparison.Ordinal);

    /// <summary>Answers one frame. A frame that cannot be read is refused, never thrown: a peer must not be
    /// able to take the host down with a malformed line.</summary>
    public string Handle(string line)
    {
        JsonObject? frame;
        try
        {
            frame = JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return Reply("", FileInboxResult.No("bad_frame", "the frame is not JSON"));
        }

        if (frame is null || !string.Equals(Text(frame, "kind"), "transfer", StringComparison.Ordinal))
            return Reply("", FileInboxResult.No("bad_frame", "not a transfer frame"));

        var op = Text(frame, "op");
        var transferId = Text(frame, "transferId");
        // The reply carries the request id back. Without it the sidecar has no way to match an answer to the
        // question it asked, and a transfer waits until it times out with the answer sitting in the pipe.
        var requestId = Text(frame, "id");
        return op switch
        {
            "open" => Reply(requestId, OpenWithLimit(Text(frame, "peerId"), frame, transferId)),
            "chunk" => Reply(requestId, Chunk(frame, transferId)),
            "commit" => Commit(requestId, frame, transferId),
            "cancel" => Reply(requestId, Cancel(transferId)),
            // A capability that is not a transfer but still needs the owner's answer uses the same door: the
            // gate decides, and the sidecar gets an answer it can act on.
            "approve" => Reply(requestId, Approve(Text(frame, "tool"), Text(frame, "target"), Text(frame, "peerId"))),
            _ => Reply(requestId, FileInboxResult.No("unknown_op", "unknown transfer operation"))
        };
    }

    /// <summary>An open, counted against this peer's allowance for the last minute.</summary>
    private FileInboxResult OpenWithLimit(string peerId, JsonObject frame, string transferId)
    {
        var now = DateTimeOffset.UtcNow;
        lock (_opens)
        {
            if (!_opens.TryGetValue(peerId, out var recent))
            {
                recent = new Queue<DateTimeOffset>();
                _opens[peerId] = recent;
            }
            while (recent.Count > 0 && now - recent.Peek() > TimeSpan.FromMinutes(1)) recent.Dequeue();
            if (recent.Count >= MaxOpensPerMinute)
                return FileInboxResult.No("too_many_transfers", "this peer is opening transfers faster than it may");
            recent.Enqueue(now);
        }

        return TransferAdmission.Open(_policy, _approvals, peerId, Text(frame, "tier"),
            transferId, Text(frame, "fileName"), Long(frame, "totalBytes"), Text(frame, "sha256"));
    }

    private FileInboxResult Chunk(JsonObject frame, string transferId)
    {
        var path = Text(frame, "chunkPath");
        if (!InsideStaging(path, out var full))
            return FileInboxResult.No("chunk_path_refused", "a chunk is read from the staging directory and nowhere else");
        if (!File.Exists(full))
            return FileInboxResult.No("chunk_missing", "the chunk file is not there");

        try
        {
            var bytes = File.ReadAllBytes(full);
            return FileInbox.Chunk(_policy, transferId, Long(frame, "offset"), bytes, Text(frame, "chunkSha256"));
        }
        finally
        {
            // The chunk file exists only to carry these bytes across the process boundary.
            try { File.Delete(full); } catch (IOException) { /* the staging sweep takes it */ }
        }
    }

    private string Commit(string requestId, JsonObject frame, string transferId)
    {
        var fileName = Text(frame, "fileName");
        var totalBytes = Long(frame, "totalBytes");
        var result = FileInbox.Commit(_policy, transferId, fileName, totalBytes, Text(frame, "sha256"));
        if (result.Accepted)
        {
            var (tool, target, detail) = TransferAdmission.Journal(Text(frame, "peerId"), fileName, totalBytes, result.Path);
            _journal?.Invoke(tool, target, detail);
        }
        return Reply(requestId, result);
    }

    /// <summary>
    /// Asks the owner about one call, by tool and target. Approved and spent means yes once; anything else
    /// means no, with the request id so the peer can be told what is waiting.
    /// </summary>
    private FileInboxResult Approve(string tool, string target, string peerId)
    {
        if (string.IsNullOrWhiteSpace(tool)) return FileInboxResult.No("bad_request", "an approval names a tool");
        var request = _approvals.Request(tool, target, 0, "", peerId);
        return request is null
            ? FileInboxResult.Yes()
            : FileInboxResult.No("approval_required", request);
    }

    private FileInboxResult Cancel(string transferId)
    {
        FileInbox.Cancel(_policy, transferId);
        return FileInboxResult.Yes();
    }

    /// <summary>A chunk path is accepted only when it resolves inside the staging directory. Comparing the
    /// resolved full path is what makes <c>..\..\Windows\...</c> fail, not a string prefix check.</summary>
    private bool InsideStaging(string path, out string full)
    {
        full = "";
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            var staging = Path.GetFullPath(FileInbox.StagingDirectory(_policy));
            var candidate = Path.GetFullPath(path);
            if (!candidate.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return false;
            full = candidate;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static string Text(JsonObject frame, string name)
    {
        try { return frame[name]?.GetValue<string>() ?? ""; }
        catch (Exception) { return ""; }
    }

    private static long Long(JsonObject frame, string name)
    {
        try { return frame[name]?.GetValue<long>() ?? 0; }
        catch (Exception) { return 0; }
    }

    /// <summary>
    /// The reply, in the shape the SDK's own reply types expect: <c>accepted</c>, <c>nextOffset</c>,
    /// <c>code</c>, <c>message</c>, <c>storedPath</c>. The sidecar passes it straight back to the peer, so a
    /// field named differently here is a transfer that fails to parse on the wire - which is exactly what the
    /// end-to-end test caught.
    /// </summary>
    private static string Reply(string requestId, FileInboxResult result) =>
        new JsonObject
        {
            ["kind"] = "transfer.reply",
            ["id"] = requestId,
            ["accepted"] = result.Accepted,
            ["code"] = result.Code,
            ["message"] = result.Message,
            ["nextOffset"] = result.NextOffset,
            ["storedPath"] = result.Path
        }.ToJsonString();
}
