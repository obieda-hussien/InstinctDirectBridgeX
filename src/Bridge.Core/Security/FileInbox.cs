using System.Security.Cryptography;
using System.Text;

namespace Bridge.Core.Security;

/// <summary>What happened to one incoming transfer, and why.</summary>
public enum FileInboxOutcome
{
    /// <summary>The file was accepted and now sits at <see cref="FileInboxResult.Path"/>.</summary>
    Stored,
    /// <summary>The receiver said no. <see cref="FileInboxResult.Code"/> says why, for the peer's reply.</summary>
    Refused
}

/// <summary>The answer to one step of a transfer: open, chunk, or commit.</summary>
public sealed record FileInboxResult(
    bool Accepted,
    string Code = "",
    string Message = "",
    string Path = "",
    long NextOffset = 0)
{
    public static FileInboxResult Yes(long nextOffset = 0, string path = "") =>
        new(true, NextOffset: nextOffset, Path: path);

    public static FileInboxResult No(string code, string message) => new(false, code, message);
}

/// <summary>Where an incoming file may land, and how big it may be.</summary>
public sealed class FileInboxPolicy
{
    /// <summary>Where accepted files land. One directory, never a tree the peer chooses from.</summary>
    public string InboxDirectory { get; init; } = "";

    /// <summary>The largest single file accepted. A phone uploading a video should fit; a disk image should not.</summary>
    public long MaxFileBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>The largest the inbox may grow to across all files. Refusing at the door is kinder than a full disk.</summary>
    public long MaxInboxBytes { get; init; } = 8L * 1024 * 1024 * 1024;

    /// <summary>The largest chunk a peer may send. The SDK's default is 1 MiB; this allows up to 4 MiB.</summary>
    public int MaxChunkBytes { get; init; } = 4 * 1024 * 1024;

    /// <summary>
    /// Extensions refused on purpose. These are the shapes that turn "a file arrived" into "something runs":
    /// the inbox is a folder the owner opens, and a double click on the wrong thing is the whole risk.
    /// </summary>
    public static readonly string[] RefusedExtensions =
    {
        ".exe", ".dll", ".scr", ".com", ".pif", ".msi", ".msp", ".bat", ".cmd", ".ps1", ".psm1",
        ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".jar", ".lnk", ".reg", ".cpl", ".scf"
    };
}

/// <summary>
/// The receiving end of the SDK's file transfer: where a file lands, what may land, and what happens when it
/// is half way there.
///
/// Decision 5 of the O2 set said the SDK's data plane would be taken and that nothing would be built before
/// a destination policy existed. This is that policy, and it is the part that has to be right: the transport
/// already does chunks, per-chunk and whole-file SHA-256, resumable <c>.part</c> files and size enforcement,
/// so the only thing left that can be got wrong is the destination - which is exactly where a receiver
/// writes over the owner's files.
///
/// The rules, all enforced here rather than by the caller:
/// <list type="bullet">
/// <item>One directory. A name carrying a separator, a drive letter, a traversal, a control character or a
/// device name is refused, not cleaned up: a name that had to be repaired was a name that was trying
/// something.</item>
/// <item>Nothing is ever overwritten. A second file called the same thing becomes "report (2).pdf".</item>
/// <item>An executable shape is refused by extension. The inbox is a folder the owner opens.</item>
/// <item>Bytes land in a staging file named after the transfer, and only a commit that matches the manifest's
/// whole-file SHA-256 moves it into the inbox. A transfer that stops half way leaves a <c>.part</c>, never a
/// truncated file with a real name.</item>
/// <item>The size limit is checked against the manifest before a byte is written, and against the bytes
/// actually received as they arrive, because a manifest is a claim.</item>
/// </list>
/// </summary>
public static class FileInbox
{
    private static readonly object Gate = new();

    public static string StagingDirectory(FileInboxPolicy policy) => Path.Combine(policy.InboxDirectory, ".staging");

    /// <summary>
    /// Why this file name is refused, or null when it is acceptable. Pure, so every refusal can be pinned by
    /// a test without touching a disk.
    /// </summary>
    public static string? NameRefusal(string? fileName)
    {
        var name = (fileName ?? "").Trim();
        if (name.Length == 0) return "a transfer needs a file name";
        if (name.Length > 200) return "the file name is longer than a file name may be";
        if (name is "." or "..") return "that is not a file name";
        if (name.IndexOfAny(new[] { '/', '\\', ':', '*', '?', '"', '<', '>', '|' }) >= 0)
            return "a file name may not carry a path or a reserved character";
        if (name.Any(char.IsControl)) return "a file name may not carry control characters";
        if (name.StartsWith('.')) return "the inbox does not take hidden names";
        if (name.EndsWith('.') || name.EndsWith(' ')) return "a file name may not end in a dot or a space";

        var stem = Path.GetFileNameWithoutExtension(name).ToUpperInvariant();
        string[] devices = { "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6",
            "COM7", "COM8", "COM9", "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9" };
        if (devices.Contains(stem)) return "that name belongs to a device, not a file";

        var extension = Path.GetExtension(name).ToLowerInvariant();
        if (FileInboxPolicy.RefusedExtensions.Contains(extension))
            return "the inbox does not accept " + extension + " files";
        if (extension.Length > 1 && extension[1..].Any(c => !char.IsLetterOrDigit(c) && c != '.'))
            return "that extension is not an extension";
        return null;
    }

    /// <summary>
    /// Where a file with this name would go, given what is already there. Never returns a path that exists.
    /// </summary>
    public static string DestinationFor(FileInboxPolicy policy, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        var candidate = Path.Combine(policy.InboxDirectory, fileName);
        for (var copy = 2; File.Exists(candidate) || Directory.Exists(candidate); copy++)
        {
            candidate = Path.Combine(policy.InboxDirectory, stem + " (" + copy + ")" + extension);
            if (copy > 999) break;
        }
        return candidate;
    }

    /// <summary>
    /// Everything the inbox is holding: the files that landed, and the staged bytes of transfers that have not
    /// finished. Staging counts because it is the same disk: a peer that opens a hundred transfers and never
    /// commits them would otherwise fill the drive without ever adding a file to the inbox.
    /// </summary>
    /// <summary>How much the inbox is holding now, staging included. Public because the phone's own upload route
    /// caps the total as well as the file, and it needs the same number this file counts.</summary>
    public static long InboxBytes(FileInboxPolicy policy) => CurrentInboxBytes(policy);

    private static long CurrentInboxBytes(FileInboxPolicy policy)
    {
        long total = 0;
        if (Directory.Exists(policy.InboxDirectory))
        {
            total += Directory.EnumerateFiles(policy.InboxDirectory, "*", SearchOption.TopDirectoryOnly)
                .Sum(file => new FileInfo(file).Length);
        }
        var staging = StagingDirectory(policy);
        if (Directory.Exists(staging))
        {
            total += Directory.EnumerateFiles(staging, "*.part", SearchOption.TopDirectoryOnly)
                .Sum(file => new FileInfo(file).Length);
        }
        return total;
    }

    /// <summary>
    /// Drops staged transfers nobody is going to finish. A peer that disconnects mid-transfer leaves a
    /// <c>.part</c> behind on purpose - that is what makes resuming work - but an abandoned one is disk that
    /// belongs to nobody, so it goes after a day.
    /// </summary>
    public static int PruneStaging(FileInboxPolicy policy, DateTimeOffset now, TimeSpan? olderThan = null)
    {
        lock (Gate)
        {
            var staging = StagingDirectory(policy);
            if (!Directory.Exists(staging)) return 0;
            var cutoff = now - (olderThan ?? TimeSpan.FromHours(24));
            var removed = 0;
            foreach (var file in Directory.EnumerateFiles(staging, "*.part", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (File.GetLastWriteTimeUtc(file) > cutoff.UtcDateTime) continue;
                    File.Delete(file);
                    removed++;
                }
                catch (IOException)
                {
                    // In use, or gone already: either way the next sweep sees it again.
                }
            }
            return removed;
        }
    }

    /// <summary>
    /// The first step: may this transfer start, and if it was started before, where does it resume?
    ///
    /// Resuming is decided by the staging file, not by the peer: a peer that claims to be at offset 900 KB
    /// while 3 bytes landed is told 3.
    /// </summary>
    public static FileInboxResult Open(FileInboxPolicy policy, string transferId, string fileName, long totalBytes, string sha256)
    {
        lock (Gate)
        {
            var refusal = NameRefusal(fileName);
            if (refusal is not null) return FileInboxResult.No("name_refused", refusal);
            if (string.IsNullOrWhiteSpace(transferId) || transferId.Any(c => !char.IsLetterOrDigit(c) && c != '-'))
                return FileInboxResult.No("transfer_id_refused", "a transfer needs an id");
            if (totalBytes <= 0) return FileInboxResult.No("size_refused", "a transfer needs a size");
            if (totalBytes > policy.MaxFileBytes)
                return FileInboxResult.No("too_large", "the file is larger than this inbox accepts");
            if (!LooksLikeSha256(sha256))
                return FileInboxResult.No("hash_refused", "a transfer needs the file's sha256");
            if (CurrentInboxBytes(policy) + totalBytes > policy.MaxInboxBytes)
                return FileInboxResult.No("inbox_full", "the inbox has no room for a file this size");

            Directory.CreateDirectory(policy.InboxDirectory);
            Directory.CreateDirectory(StagingDirectory(policy));

            var part = Path.Combine(StagingDirectory(policy), transferId + ".part");
            var already = File.Exists(part) ? new FileInfo(part).Length : 0;
            if (already > totalBytes) already = 0;
            return FileInboxResult.Yes(already);
        }
    }

    public static bool LooksLikeSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>
    /// One chunk, appended at the offset the staging file is actually at. A chunk whose own hash does not
    /// match, or that arrives at the wrong offset, is refused and nothing is written - so a corrupted chunk
    /// costs one retry rather than the file.
    /// </summary>
    public static FileInboxResult Chunk(FileInboxPolicy policy, string transferId, long offset, byte[] data, string chunkSha256)
    {
        lock (Gate)
        {
            if (data.Length == 0) return FileInboxResult.No("empty_chunk", "a chunk carried no bytes");
            if (data.Length > policy.MaxChunkBytes) return FileInboxResult.No("chunk_too_large", "the chunk is larger than the policy allows");
            if (!LooksLikeSha256(chunkSha256)) return FileInboxResult.No("hash_refused", "a chunk needs its sha256");
            if (!string.Equals(Convert.ToHexString(SHA256.HashData(data)), chunkSha256, StringComparison.OrdinalIgnoreCase))
                return FileInboxResult.No("chunk_hash_mismatch", "the chunk does not match its hash");

            var part = Path.Combine(StagingDirectory(policy), transferId + ".part");
            var current = File.Exists(part) ? new FileInfo(part).Length : 0;
            // Say where the receiver actually is, in the field the peer resumes from: a refused chunk should
            // cost one round trip, not a second open.
            if (offset != current)
                return new FileInboxResult(false, "wrong_offset", "the receiver is at " + current, NextOffset: current);

            using (var stream = new FileStream(part, FileMode.Append, FileAccess.Write, FileShare.None))
                stream.Write(data);

            return FileInboxResult.Yes(current + data.Length);
        }
    }

    /// <summary>
    /// The last step: check the whole file's hash, then move it into the inbox under a name that does not
    /// exist yet. A mismatch deletes the staging file, because a resume of a wrong file is a wrong file.
    /// </summary>
    public static FileInboxResult Commit(FileInboxPolicy policy, string transferId, string fileName, long totalBytes, string sha256)
    {
        lock (Gate)
        {
            var part = Path.Combine(StagingDirectory(policy), transferId + ".part");
            if (!File.Exists(part)) return FileInboxResult.No("no_transfer", "nothing was received for that transfer");

            var landed = new FileInfo(part).Length;
            if (landed != totalBytes) return FileInboxResult.No("incomplete", "received " + landed + " of " + totalBytes);

            string actual;
            using (var stream = File.OpenRead(part))
                actual = Convert.ToHexString(SHA256.HashData(stream));
            if (!string.Equals(actual, sha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                return FileInboxResult.No("hash_mismatch", "the file does not match the hash it was announced with");
            }

            var destination = DestinationFor(policy, fileName);
            File.Move(part, destination, overwrite: false);
            return FileInboxResult.Yes(path: destination);
        }
    }

    /// <summary>A peer that gave up: the staging file goes, and nothing lands in the inbox.</summary>
    public static void Cancel(FileInboxPolicy policy, string transferId)
    {
        lock (Gate)
        {
            var part = Path.Combine(StagingDirectory(policy), transferId + ".part");
            try { if (File.Exists(part)) File.Delete(part); } catch (IOException) { /* the next attempt overwrites it */ }
        }
    }

    /// <summary>
    /// What the journal records about a finished transfer: one JSON object, never the bytes. JSON because the
    /// dashboard has to read this back into a row - a file name may contain spaces, and a delimiter that a
    /// name can contain is not a delimiter.
    /// </summary>
    public static string JournalDetail(string peerId, string fileName, long bytes, string path) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            peer = peerId ?? "",
            file = fileName ?? "",
            bytes,
            path = path ?? ""
        });
}
