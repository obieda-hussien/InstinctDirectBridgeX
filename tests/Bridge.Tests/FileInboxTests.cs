using System.Security.Cryptography;
using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The destination policy for incoming files. Every test here is a way a receiver that writes files can be
/// made to write the wrong one: a name that climbs out of the inbox, a name Windows reads as a device, an
/// extension that turns "a file arrived" into "something ran", a second file that quietly replaced the first,
/// a chunk that does not match its hash, or a commit that claims a file the bytes do not back up.
/// </summary>
public class FileInboxTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "inbox-" + Guid.NewGuid().ToString("N"));

    public FileInboxTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* nothing else uses it */ }
    }

    private FileInboxPolicy Policy(long maxFileBytes = 1024 * 1024) => new()
    {
        InboxDirectory = Path.Combine(_root, "inbox"),
        MaxFileBytes = maxFileBytes
    };

    private static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    [Theory]
    [InlineData("..\\..\\Windows\\System32\\cmd.exe")]
    [InlineData("../../etc/passwd")]
    [InlineData("C:\\Users\\obieda\\secret.txt")]
    [InlineData("report.txt:stream")]
    [InlineData("bad\u0007name.txt")]
    [InlineData(".hidden")]
    [InlineData("trailing. ")]
    [InlineData("CON.txt")]
    [InlineData("LPT1")]
    [InlineData("setup.exe")]
    [InlineData("run.bat")]
    [InlineData("script.ps1")]
    [InlineData("")]
    public void A_name_that_is_trying_something_is_refused_not_repaired(string name)
    {
        Assert.NotNull(FileInbox.NameRefusal(name));
    }

    [Theory]
    [InlineData("report.pdf")]
    [InlineData("photo (2).jpg")]
    [InlineData("notes - copy.txt")]
    [InlineData("archive.tar.gz")]
    public void An_ordinary_name_is_accepted(string name)
    {
        Assert.Null(FileInbox.NameRefusal(name));
    }

    [Fact]
    public void A_second_file_with_the_same_name_does_not_replace_the_first()
    {
        var policy = Policy();
        Directory.CreateDirectory(policy.InboxDirectory);
        File.WriteAllText(Path.Combine(policy.InboxDirectory, "report.pdf"), "first");

        var destination = FileInbox.DestinationFor(policy, "report.pdf");

        Assert.Equal(Path.Combine(policy.InboxDirectory, "report (2).pdf"), destination);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public void A_file_larger_than_the_policy_is_refused_before_a_byte_is_written()
    {
        var policy = Policy(maxFileBytes: 10);
        var open = FileInbox.Open(policy, "t1", "big.bin", 11, Hash(new byte[11]));

        Assert.False(open.Accepted);
        Assert.Equal("too_large", open.Code);
        Assert.False(Directory.Exists(FileInbox.StagingDirectory(policy)) &&
                     Directory.EnumerateFiles(FileInbox.StagingDirectory(policy)).Any());
    }

    [Fact]
    public void A_chunk_that_does_not_match_its_hash_writes_nothing()
    {
        var policy = Policy();
        var open = FileInbox.Open(policy, "t1", "photo.jpg", 6, Hash("abcdef"u8.ToArray()));
        Assert.True(open.Accepted);

        var result = FileInbox.Chunk(policy, "t1", 0, "abc"u8.ToArray(), Hash("xyz"u8.ToArray()));

        Assert.False(result.Accepted);
        Assert.Equal("chunk_hash_mismatch", result.Code);
        var part = Path.Combine(FileInbox.StagingDirectory(policy), "t1.part");
        Assert.False(File.Exists(part) && new FileInfo(part).Length > 0);
    }

    [Fact]
    public void A_chunk_at_the_wrong_offset_is_refused_and_says_where_the_receiver_is()
    {
        var policy = Policy();
        var all = "abcdef"u8.ToArray();
        FileInbox.Open(policy, "t1", "photo.jpg", 6, Hash(all));
        FileInbox.Chunk(policy, "t1", 0, all[..3], Hash(all[..3]));

        var result = FileInbox.Chunk(policy, "t1", 0, all[..3], Hash(all[..3]));

        Assert.False(result.Accepted);
        Assert.Equal("wrong_offset", result.Code);
        Assert.Equal(3, result.NextOffset);
    }

    [Fact]
    public void A_resume_starts_where_the_staging_file_actually_is()
    {
        var policy = Policy();
        var all = "abcdef"u8.ToArray();
        FileInbox.Open(policy, "t1", "photo.jpg", 6, Hash(all));
        FileInbox.Chunk(policy, "t1", 0, all[..3], Hash(all[..3]));

        // The peer reconnects and asks to open the same transfer again.
        var again = FileInbox.Open(policy, "t1", "photo.jpg", 6, Hash(all));

        Assert.True(again.Accepted);
        Assert.Equal(3, again.NextOffset);
    }

    [Fact]
    public void A_complete_transfer_lands_under_its_own_name()
    {
        var policy = Policy();
        var all = "hello inbox"u8.ToArray();
        FileInbox.Open(policy, "t1", "note.txt", all.Length, Hash(all));
        FileInbox.Chunk(policy, "t1", 0, all, Hash(all));

        var commit = FileInbox.Commit(policy, "t1", "note.txt", all.Length, Hash(all));

        Assert.True(commit.Accepted);
        Assert.Equal(Path.Combine(policy.InboxDirectory, "note.txt"), commit.Path);
        Assert.Equal("hello inbox", File.ReadAllText(commit.Path));
        Assert.False(File.Exists(Path.Combine(FileInbox.StagingDirectory(policy), "t1.part")));
    }

    [Fact]
    public void A_commit_whose_bytes_do_not_match_the_announced_hash_lands_nothing()
    {
        var policy = Policy();
        var all = "hello inbox"u8.ToArray();
        FileInbox.Open(policy, "t1", "note.txt", all.Length, Hash(all));
        FileInbox.Chunk(policy, "t1", 0, all, Hash(all));

        var commit = FileInbox.Commit(policy, "t1", "note.txt", all.Length, Hash("something else"u8.ToArray()));

        Assert.False(commit.Accepted);
        Assert.Equal("hash_mismatch", commit.Code);
        Assert.False(File.Exists(Path.Combine(policy.InboxDirectory, "note.txt")));
        // The staging file goes with it: resuming a file that is already wrong is resuming a wrong file.
        Assert.False(File.Exists(Path.Combine(FileInbox.StagingDirectory(policy), "t1.part")));
    }

    [Fact]
    public void A_commit_before_the_last_chunk_says_how_much_arrived()
    {
        var policy = Policy();
        var all = "abcdef"u8.ToArray();
        FileInbox.Open(policy, "t1", "note.txt", 6, Hash(all));
        FileInbox.Chunk(policy, "t1", 0, all[..3], Hash(all[..3]));

        var commit = FileInbox.Commit(policy, "t1", "note.txt", 6, Hash(all));

        Assert.False(commit.Accepted);
        Assert.Equal("incomplete", commit.Code);
    }

    [Fact]
    public void Cancelling_a_transfer_leaves_no_part_file_and_nothing_in_the_inbox()
    {
        var policy = Policy();
        var all = "abcdef"u8.ToArray();
        FileInbox.Open(policy, "t1", "note.txt", 6, Hash(all));
        FileInbox.Chunk(policy, "t1", 0, all[..3], Hash(all[..3]));

        FileInbox.Cancel(policy, "t1");

        Assert.False(File.Exists(Path.Combine(FileInbox.StagingDirectory(policy), "t1.part")));
        Assert.False(File.Exists(Path.Combine(policy.InboxDirectory, "note.txt")));
    }

    [Fact]
    public void A_transfer_id_that_is_not_an_id_is_refused()
    {
        var policy = Policy();
        Assert.False(FileInbox.Open(policy, "../escape", "note.txt", 3, Hash("abc"u8.ToArray())).Accepted);
        Assert.False(FileInbox.Open(policy, "", "note.txt", 3, Hash("abc"u8.ToArray())).Accepted);
    }

    [Fact]
    public void A_name_longer_than_a_name_may_be_is_refused()
    {
        Assert.NotNull(FileInbox.NameRefusal(new string('a', 201) + ".txt"));
        Assert.Null(FileInbox.NameRefusal(new string('a', 190) + ".txt"));
    }

    [Fact]
    public void A_zero_byte_file_is_refused_rather_than_stored()
    {
        // An empty file is not a transfer: it is a manifest with nothing behind it, and accepting one would
        // put a 0-byte file in the inbox that the owner cannot tell from a truncated one.
        var policy = Policy();
        var open = FileInbox.Open(policy, "t1", "empty.txt", 0, Hash(Array.Empty<byte>()));

        Assert.False(open.Accepted);
        Assert.Equal("size_refused", open.Code);
    }

    [Fact]
    public void The_journal_line_is_json_the_dashboard_can_read_back()
    {
        var detail = FileInbox.JournalDetail("phone-1", "report final.pdf", 4096, "/inbox/report final.pdf");
        using var parsed = System.Text.Json.JsonDocument.Parse(detail);

        Assert.Equal("phone-1", parsed.RootElement.GetProperty("peer").GetString());
        Assert.Equal("report final.pdf", parsed.RootElement.GetProperty("file").GetString());
        Assert.Equal(4096, parsed.RootElement.GetProperty("bytes").GetInt64());
        Assert.Equal("/inbox/report final.pdf", parsed.RootElement.GetProperty("path").GetString());
    }

    [Fact]
    public void Staged_bytes_count_against_the_inbox_limit()
    {
        // Otherwise a peer opens transfers it never finishes and fills the disk without one file landing.
        var limited = new FileInboxPolicy
        {
            InboxDirectory = Path.Combine(_root, "limited-inbox"),
            MaxFileBytes = 1024 * 1024,
            MaxInboxBytes = 1500
        };
        var all = new byte[1024];
        FileInbox.Open(limited, "t1", "one.bin", all.Length, Hash(all));
        FileInbox.Chunk(limited, "t1", 0, all, Hash(all));

        var second = FileInbox.Open(limited, "t2", "two.bin", all.Length, Hash(all));

        Assert.False(second.Accepted);
        Assert.Equal("inbox_full", second.Code);
    }

    [Fact]
    public void An_abandoned_staged_transfer_is_dropped_after_a_day()
    {
        var policy = Policy();
        var all = "abcdef"u8.ToArray();
        FileInbox.Open(policy, "t1", "note.txt", 6, Hash(all));
        FileInbox.Chunk(policy, "t1", 0, all[..3], Hash(all[..3]));
        var part = Path.Combine(FileInbox.StagingDirectory(policy), "t1.part");
        Assert.True(File.Exists(part));

        // A day later, nobody is coming back for it.
        Assert.Equal(0, FileInbox.PruneStaging(policy, DateTimeOffset.UtcNow.AddHours(2), TimeSpan.FromHours(24)));
        Assert.Equal(1, FileInbox.PruneStaging(policy, DateTimeOffset.UtcNow.AddDays(2), TimeSpan.FromHours(24)));
        Assert.False(File.Exists(part));
    }
}
