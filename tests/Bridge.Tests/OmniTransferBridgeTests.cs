using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The frame protocol between the sidecar and the host. What matters here is that a frame the host did not
/// expect cannot do anything: a malformed line, an unknown operation, or a chunk path that points outside the
/// staging directory all come back as a refusal, and the host stays up.
/// </summary>
public class OmniTransferBridgeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "xfer-" + Guid.NewGuid().ToString("N"));
    private readonly List<(string Tool, string Target, string Detail)> _journal = new();

    public OmniTransferBridgeTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private sealed class Approvals : ITransferApprovals
    {
        public bool Enabled { get; init; } = true;
        public string? Pending { get; init; }
        public string? Request(string transferId, string fileName, long totalBytes, string sha256, string peerId) => Pending;
    }

    private OmniTransferBridge Bridge(ITransferApprovals? approvals = null) =>
        new(new FileInboxPolicy { InboxDirectory = Path.Combine(_root, "inbox") }, approvals ?? new Approvals(), (tool, target, detail) => _journal.Add((tool, target, detail)));

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private string WriteChunk(OmniTransferBridge bridge, byte[] bytes)
    {
        var staging = FileInbox.StagingDirectory(new FileInboxPolicy { InboxDirectory = Path.Combine(_root, "inbox") });
        Directory.CreateDirectory(staging);
        var path = Path.Combine(staging, "chunk-" + Guid.NewGuid().ToString("N") + ".bin");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static JsonObject Open(string id = "t1", string name = "report.pdf", long size = 5, string? hash = null, string tier = "trusted_partner") =>
        new()
        {
            ["kind"] = "transfer", ["op"] = "open", ["transferId"] = id, ["fileName"] = name,
            ["totalBytes"] = size, ["sha256"] = hash ?? Hash("hello"u8.ToArray()),
            ["peerId"] = "phone-1", ["tier"] = tier
        };

    [Fact]
    public void A_whole_transfer_over_frames_lands_and_writes_one_journal_row()
    {
        var bridge = Bridge();
        var bytes = "hello"u8.ToArray();

        var open = JsonNode.Parse(bridge.Handle(Open().ToJsonString()))!;
        Assert.True(open["accepted"]!.GetValue<bool>());

        var chunkPath = WriteChunk(bridge, bytes);
        var chunk = JsonNode.Parse(bridge.Handle(new JsonObject
        {
            ["kind"] = "transfer", ["op"] = "chunk", ["transferId"] = "t1", ["offset"] = 0,
            ["chunkPath"] = chunkPath, ["chunkSha256"] = Hash(bytes)
        }.ToJsonString()))!;
        Assert.True(chunk["accepted"]!.GetValue<bool>());
        Assert.False(File.Exists(chunkPath)); // the chunk file is consumed

        var commit = JsonNode.Parse(bridge.Handle(new JsonObject
        {
            ["kind"] = "transfer", ["op"] = "commit", ["transferId"] = "t1", ["fileName"] = "report.pdf",
            ["totalBytes"] = 5, ["sha256"] = Hash(bytes), ["peerId"] = "phone-1"
        }.ToJsonString()))!;

        Assert.True(commit["accepted"]!.GetValue<bool>());
        Assert.Equal("hello", File.ReadAllText(commit["storedPath"]!.GetValue<string>()));
        var row = Assert.Single(_journal);
        Assert.Equal("omni.file.receive", row.Tool);
        Assert.Equal("report.pdf", row.Target);
        Assert.Contains("\"peer\":\"phone-1\"", row.Detail);
    }

    [Fact]
    public void A_malformed_frame_is_refused_and_nothing_throws()
    {
        var reply = JsonNode.Parse(Bridge().Handle("{ this is not json"))!;
        Assert.False(reply["accepted"]!.GetValue<bool>());
        Assert.Equal("bad_frame", reply["code"]!.GetValue<string>());
    }

    [Fact]
    public void A_frame_that_is_not_a_transfer_is_refused()
    {
        var reply = JsonNode.Parse(Bridge().Handle("""{"kind":"tool","op":"open"}"""))!;
        Assert.Equal("bad_frame", reply["code"]!.GetValue<string>());
    }

    [Fact]
    public void An_unknown_operation_is_refused()
    {
        var reply = JsonNode.Parse(Bridge().Handle("""{"kind":"transfer","op":"delete-everything","transferId":"t1"}"""))!;
        Assert.Equal("unknown_op", reply["code"]!.GetValue<string>());
    }

    [Fact]
    public void A_chunk_path_outside_the_staging_directory_is_refused()
    {
        var bridge = Bridge();
        var outside = Path.Combine(_root, "secret.txt");
        File.WriteAllText(outside, "not yours");

        var reply = JsonNode.Parse(bridge.Handle(new JsonObject
        {
            ["kind"] = "transfer", ["op"] = "chunk", ["transferId"] = "t1", ["offset"] = 0,
            ["chunkPath"] = outside, ["chunkSha256"] = Hash("not yours"u8.ToArray())
        }.ToJsonString()))!;

        Assert.Equal("chunk_path_refused", reply["code"]!.GetValue<string>());
        Assert.True(File.Exists(outside));
    }

    [Fact]
    public void A_paired_peer_cannot_open_a_transfer()
    {
        var reply = JsonNode.Parse(Bridge().Handle(Open(tier: "paired").ToJsonString()))!;
        Assert.Equal("tier_refused", reply["code"]!.GetValue<string>());
    }

    [Fact]
    public void An_unapproved_transfer_never_reaches_the_inbox()
    {
        var reply = JsonNode.Parse(Bridge(new Approvals { Pending = "req-9" }).Handle(Open().ToJsonString()))!;
        Assert.Equal("approval_required", reply["code"]!.GetValue<string>());
        Assert.Contains("req-9", reply["message"]!.GetValue<string>());
        Assert.Empty(_journal);
    }

    [Fact]
    public void A_commit_without_a_transfer_is_refused()
    {
        var reply = JsonNode.Parse(Bridge().Handle(new JsonObject
        {
            ["kind"] = "transfer", ["op"] = "commit", ["transferId"] = "nothing", ["fileName"] = "report.pdf",
            ["totalBytes"] = 5, ["sha256"] = Hash("hello"u8.ToArray())
        }.ToJsonString()))!;

        Assert.Equal("no_transfer", reply["code"]!.GetValue<string>());
        Assert.Empty(_journal);
    }

    [Theory]
    [InlineData("""{"kind":"hello","peerId":"bridge-x","fingerprint":"abc","port":49371,"protocolVersion":2,"capabilities":[]}""")]
    [InlineData("""{"kind":"identity","json":{"peerId":"bridge-x"}}""")]
    [InlineData("""{"kind":"error","message":"bind failed"}""")]
    [InlineData("")]
    public void A_line_that_is_not_a_transfer_frame_is_left_alone(string line)
    {
        // The pump must never swallow the hello: that is exactly how 1.8.0 lost its sidecar.
        Assert.False(OmniTransferBridge.LooksLikeTransferFrame(line));
    }

    [Fact]
    public void A_transfer_frame_is_recognised()
    {
        Assert.True(OmniTransferBridge.LooksLikeTransferFrame("""{"kind":"transfer","op":"open"}"""));
    }

    [Fact]
    public void An_approval_frame_is_answered_with_yes_when_the_owner_already_approved_it()
    {
        var reply = JsonNode.Parse(Bridge(new Approvals { Pending = null }).Handle(
            """{"kind":"transfer","id":"r1","op":"approve","tool":"omni.folders.list","target":"C:\\Users\\o\\Documents","peerId":"phone-1"}"""))!;

        Assert.True(reply["accepted"]!.GetValue<bool>());
        Assert.Equal("r1", reply["id"]!.GetValue<string>());
    }

    [Fact]
    public void An_approval_frame_says_which_request_is_waiting()
    {
        var reply = JsonNode.Parse(Bridge(new Approvals { Pending = "req-7" }).Handle(
            """{"kind":"transfer","id":"r2","op":"approve","tool":"omni.folders.list","target":"C:\\Users\\o\\Documents","peerId":"phone-1"}"""))!;

        Assert.False(reply["accepted"]!.GetValue<bool>());
        Assert.Equal("approval_required", reply["code"]!.GetValue<string>());
        Assert.Contains("req-7", reply["message"]!.GetValue<string>());
    }

    [Fact]
    public void An_approval_frame_without_a_tool_is_refused()
    {
        var reply = JsonNode.Parse(Bridge().Handle("""{"kind":"transfer","id":"r3","op":"approve"}"""))!;
        Assert.Equal("bad_request", reply["code"]!.GetValue<string>());
    }

    [Fact]
    public void A_peer_cannot_open_transfers_faster_than_it_may()
    {
        var bridge = Bridge();
        FileInboxResult last = FileInboxResult.Yes();
        for (var i = 0; i < OmniTransferBridge.MaxOpensPerMinute; i++)
        {
            var frame = Open(id: "t" + i).ToJsonString();
            var reply = JsonNode.Parse(bridge.Handle(frame))!;
            Assert.True(reply["accepted"]!.GetValue<bool>(), "open " + i + " should be allowed");
        }

        var refused = JsonNode.Parse(bridge.Handle(Open(id: "one-too-many").ToJsonString()))!;
        Assert.False(refused["accepted"]!.GetValue<bool>());
        Assert.Equal("too_many_transfers", refused["code"]!.GetValue<string>());
    }
}
