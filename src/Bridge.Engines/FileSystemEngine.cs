using System.Security.Cryptography;
using System.Text;
using Bridge.Core.Configuration;

namespace Bridge.Engines;

public interface IFileSystemEngine
{
    Task<IReadOnlyList<FileEntryInfo>> ListDirectoryAsync(string path, bool recursive, bool includeHidden, int maxEntries, CancellationToken ct);
    Task<FileStatInfo> StatAsync(string path, bool includeHash, CancellationToken ct);
    Task<FileReadResult> ReadTextAsync(string path, int maxBytes, CancellationToken ct);
    Task<string> ReadBase64Async(string path, int maxBytes, CancellationToken ct);
    Task<long> WriteTextAsync(string path, string content, bool append, bool createDirectories, CancellationToken ct);
    Task<long> WriteBase64Async(string path, string base64, bool createDirectories, CancellationToken ct);
    Task CopyAsync(string source, string destination, bool overwrite, bool recursive, CancellationToken ct);
    Task MoveAsync(string source, string destination, bool overwrite, CancellationToken ct);
    Task<bool> DeleteAsync(string path, bool recursive, CancellationToken ct);
    Task CreateDirectoryAsync(string path, CancellationToken ct);
    Task<IReadOnlyList<FileEntryInfo>> SearchAsync(string root, string pattern, int maxResults, CancellationToken ct);
    Task<string> HashAsync(string path, string algorithm, CancellationToken ct);
    Task<FileReadResult> TailAsync(string path, int lines, CancellationToken ct);
}

/// <summary>File operations with an explicit root allow-list so a tool call cannot wander outside the configured scope.</summary>
public sealed class FileSystemEngine : IFileSystemEngine
{
    private readonly ExecutionOptions _options;

    public FileSystemEngine(ExecutionOptions options) => _options = options;

    public string ResolveReadPath(string path) => Resolve(path, write: false);
    public string ResolveWritePath(string path) => Resolve(path, write: true);

    private string Resolve(string path, bool write)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new BridgeToolException("fs.empty_path", "path must not be empty");

        string full;
        try { full = Path.GetFullPath(path); }
        catch (Exception ex) { throw new BridgeToolException("fs.invalid_path", ex.Message); }

        var roots = (write ? _options.FilesystemWriteRoots : _options.FilesystemReadRoots)
            .Where(r => !string.IsNullOrWhiteSpace(r))
            .Select(r => Path.GetFullPath(r))
            .ToArray();

        if (roots.Length == 0)
        {
            if (_options.AllowDriveWideFilesystem) return full;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var temp = Path.GetTempPath();
            roots = new[] { Path.GetFullPath(home), Path.GetFullPath(temp) };
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var root in roots)
        {
            var normalizedRoot = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (full.Equals(root.TrimEnd(Path.DirectorySeparatorChar), comparison) || full.StartsWith(normalizedRoot, comparison))
                return full;
        }

        throw new BridgeToolException("fs.outside_allowed_roots",
            $"path is outside the configured {(write ? "write" : "read")} roots: {full}");
    }

    public Task<IReadOnlyList<FileEntryInfo>> ListDirectoryAsync(string path, bool recursive, bool includeHidden, int maxEntries, CancellationToken ct)
    {
        var root = ResolveReadPath(path);
        if (!Directory.Exists(root))
            throw new BridgeToolException("fs.not_a_directory", "directory does not exist: " + root);

        var results = new List<FileEntryInfo>();
        maxEntries = Math.Clamp(maxEntries, 1, 20_000);
        var option = recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;

        foreach (var entry in EnumerateSafe(root, option, includeHidden, ct))
        {
            if (results.Count >= maxEntries) break;
            results.Add(Describe(entry));
        }
        return Task.FromResult<IReadOnlyList<FileEntryInfo>>(results);
    }

    /// <summary>Walks the tree entry by entry, skipping directories we cannot read instead of failing the whole call.</summary>
    private static IEnumerable<string> EnumerateSafe(string root, SearchOption option, bool includeHidden, CancellationToken ct)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();

            IEnumerable<string> files;
            IEnumerable<string> directories;
            try
            {
                files = Directory.EnumerateFiles(current);
                directories = option == SearchOption.AllDirectories ? Directory.EnumerateDirectories(current) : Array.Empty<string>();
            }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }

            foreach (var dir in directories)
            {
                if (!includeHidden && IsHidden(dir)) continue;
                yield return dir;
                pending.Push(dir);
            }
            foreach (var file in files)
            {
                if (!includeHidden && IsHidden(file)) continue;
                yield return file;
            }
        }
    }

    private static bool IsHidden(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) info = null;
            if (info is not null && info.Attributes.HasFlag(FileAttributes.Hidden)) return true;
            var name = Path.GetFileName(path);
            return name.StartsWith(".", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    private static FileEntryInfo Describe(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                var di = new DirectoryInfo(path);
                return new FileEntryInfo(di.FullName, di.Name, true, 0, di.LastWriteTimeUtc.ToString("O"), di.Attributes.ToString());
            }
            var fi = new FileInfo(path);
            return new FileEntryInfo(fi.FullName, fi.Name, false, fi.Exists ? fi.Length : 0,
                fi.Exists ? fi.LastWriteTimeUtc.ToString("O") : "", fi.Exists ? fi.Attributes.ToString() : null);
        }
        catch (Exception ex)
        {
            return new FileEntryInfo(path, Path.GetFileName(path), false, 0, "", "unreadable: " + ex.GetType().Name);
        }
    }

    public async Task<FileStatInfo> StatAsync(string path, bool includeHash, CancellationToken ct)
    {
        var full = ResolveReadPath(path);
        if (Directory.Exists(full))
        {
            var di = new DirectoryInfo(full);
            return new FileStatInfo(di.FullName, true, true, 0, di.CreationTimeUtc.ToString("O"), di.LastWriteTimeUtc.ToString("O"), null, false);
        }
        if (!File.Exists(full))
            return new FileStatInfo(full, false, false, 0, null, null, null, false);

        var fi = new FileInfo(full);
        string? hash = null;
        if (includeHash && fi.Length <= 512L * 1024 * 1024)
            hash = await HashAsync(full, "sha256", ct).ConfigureAwait(false);
        return new FileStatInfo(fi.FullName, true, false, fi.Length, fi.CreationTimeUtc.ToString("O"),
            fi.LastWriteTimeUtc.ToString("O"), hash, fi.IsReadOnly);
    }

    public async Task<FileReadResult> ReadTextAsync(string path, int maxBytes, CancellationToken ct)
    {
        var full = ResolveReadPath(path);
        if (!File.Exists(full)) throw new BridgeToolException("fs.not_found", "file does not exist: " + full);
        maxBytes = Math.Clamp(maxBytes <= 0 ? 1_048_576 : maxBytes, 1, 64 * 1024 * 1024);

        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        var length = stream.Length;
        var take = (int)Math.Min(length, maxBytes);
        var buffer = new byte[take];
        var read = 0;
        while (read < take)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, take - read), ct).ConfigureAwait(false);
            if (n <= 0) break;
            read += n;
        }
        var encoding = DetectEncoding(buffer, read);
        var text = encoding.GetString(buffer, 0, read);
        return new FileReadResult(full, text, read, length > take, encoding.WebName);
    }

    private static Encoding DetectEncoding(byte[] buffer, int length)
    {
        if (length >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF) return new UTF8Encoding(true);
        if (length >= 2 && buffer[0] == 0xFF && buffer[1] == 0xFE) return Encoding.Unicode;
        if (length >= 2 && buffer[0] == 0xFE && buffer[1] == 0xFF) return Encoding.BigEndianUnicode;
        return new UTF8Encoding(false);
    }

    public async Task<string> ReadBase64Async(string path, int maxBytes, CancellationToken ct)
    {
        var full = ResolveReadPath(path);
        if (!File.Exists(full)) throw new BridgeToolException("fs.not_found", "file does not exist: " + full);
        maxBytes = Math.Clamp(maxBytes <= 0 ? 4 * 1024 * 1024 : maxBytes, 1, 64 * 1024 * 1024);
        var length = new FileInfo(full).Length;
        if (length > maxBytes)
            throw new BridgeToolException("fs.too_large", $"file is {length} bytes, above the {maxBytes} byte limit for inline base64");
        var bytes = await File.ReadAllBytesAsync(full, ct).ConfigureAwait(false);
        return Convert.ToBase64String(bytes);
    }

    public async Task<long> WriteTextAsync(string path, string content, bool append, bool createDirectories, CancellationToken ct)
    {
        var full = ResolveWritePath(path);
        EnsureParent(full, createDirectories);
        var bytes = new UTF8Encoding(false).GetBytes(content ?? "");
        await using var stream = new FileStream(full, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        return bytes.Length;
    }

    public async Task<long> WriteBase64Async(string path, string base64, bool createDirectories, CancellationToken ct)
    {
        var full = ResolveWritePath(path);
        EnsureParent(full, createDirectories);
        byte[] bytes;
        try { bytes = Convert.FromBase64String(base64 ?? ""); }
        catch (FormatException) { throw new BridgeToolException("fs.invalid_base64", "content_base64 is not valid base64"); }
        await using var stream = new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.Read, 64 * 1024, useAsync: true);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
        return bytes.Length;
    }

    private static void EnsureParent(string fullPath, bool createDirectories)
    {
        var parent = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(parent)) return;
        if (Directory.Exists(parent)) return;
        if (!createDirectories)
            throw new BridgeToolException("fs.parent_missing", "parent directory does not exist: " + parent);
        Directory.CreateDirectory(parent);
    }

    public Task CopyAsync(string source, string destination, bool overwrite, bool recursive, CancellationToken ct)
    {
        var from = ResolveReadPath(source);
        var to = ResolveWritePath(destination);

        if (Directory.Exists(from))
        {
            if (!recursive) throw new BridgeToolException("fs.directory_copy_requires_recursive", "copying a directory requires recursive=true");
            EnsureParent(to, true);
            var sourceRoot = from.TrimEnd(Path.DirectorySeparatorChar);
            var targetRoot = to.TrimEnd(Path.DirectorySeparatorChar);
            foreach (var file in EnumerateSafe(sourceRoot, SearchOption.AllDirectories, true, ct))
            {
                if (Directory.Exists(file)) continue;
                var relative = Path.GetRelativePath(sourceRoot, file);
                var target = Path.Combine(targetRoot, relative);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target, overwrite);
            }
            return Task.CompletedTask;
        }

        if (!File.Exists(from)) throw new BridgeToolException("fs.not_found", "source does not exist: " + from);
        EnsureParent(to, true);
        File.Copy(from, to, overwrite);
        return Task.CompletedTask;
    }

    public Task MoveAsync(string source, string destination, bool overwrite, CancellationToken ct)
    {
        var from = ResolveWritePath(source);
        var to = ResolveWritePath(destination);
        EnsureParent(to, true);

        if (File.Exists(to) && !overwrite)
            throw new BridgeToolException("fs.destination_exists", "destination exists and overwrite=false: " + to);
        if (File.Exists(to)) File.Delete(to);

        if (Directory.Exists(from)) Directory.Move(from, to);
        else if (File.Exists(from)) File.Move(from, to, overwrite);
        else throw new BridgeToolException("fs.not_found", "source does not exist: " + from);
        return Task.CompletedTask;
    }

    public Task<bool> DeleteAsync(string path, bool recursive, CancellationToken ct)
    {
        var full = ResolveWritePath(path);
        if (Directory.Exists(full))
        {
            var entries = Directory.EnumerateFileSystemEntries(full).Take(2).ToArray();
            if (entries.Length > 0 && !recursive)
                throw new BridgeToolException("fs.directory_not_empty", "directory is not empty; pass recursive=true to delete it");
            Directory.Delete(full, recursive);
            return Task.FromResult(true);
        }
        if (File.Exists(full))
        {
            File.Delete(full);
            return Task.FromResult(true);
        }
        return Task.FromResult(false);
    }

    public Task CreateDirectoryAsync(string path, CancellationToken ct)
    {
        var full = ResolveWritePath(path);
        Directory.CreateDirectory(full);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<FileEntryInfo>> SearchAsync(string root, string pattern, int maxResults, CancellationToken ct)
    {
        var full = ResolveReadPath(root);
        if (!Directory.Exists(full)) throw new BridgeToolException("fs.not_a_directory", "search root does not exist: " + full);
        var effective = string.IsNullOrWhiteSpace(pattern) ? "*" : pattern;
        maxResults = Math.Clamp(maxResults, 1, 5000);

        var results = new List<FileEntryInfo>();
        foreach (var entry in EnumerateSafe(full, SearchOption.AllDirectories, true, ct))
        {
            if (results.Count >= maxResults) break;
            var name = Path.GetFileName(entry);
            if (!Matches(name, effective)) continue;
            results.Add(Describe(entry));
        }
        return Task.FromResult<IReadOnlyList<FileEntryInfo>>(results);
    }

    /// <summary>Supports the simple glob shapes a tool caller uses: * and ? only, no regex injection.</summary>
    private static bool Matches(string name, string pattern)
    {
        if (pattern is "*" or "*.*") return true;
        var regex = "^" + System.Text.RegularExpressions.Regex.Escape(pattern)
            .Replace("\\*", ".*", StringComparison.Ordinal)
            .Replace("\\?", ".", StringComparison.Ordinal) + "$";
        return System.Text.RegularExpressions.Regex.IsMatch(name, regex,
            OperatingSystem.IsWindows() ? System.Text.RegularExpressions.RegexOptions.IgnoreCase : System.Text.RegularExpressions.RegexOptions.None);
    }

    public async Task<string> HashAsync(string path, string algorithm, CancellationToken ct)
    {
        var full = ResolveReadPath(path);
        if (!File.Exists(full)) throw new BridgeToolException("fs.not_found", "file does not exist: " + full);
        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        HashAlgorithm hasher = (algorithm ?? "sha256").ToLowerInvariant() switch
        {
            "sha256" => SHA256.Create(),
            "sha1" => SHA1.Create(),
            "md5" => MD5.Create(),
            "sha512" => SHA512.Create(),
            var other => throw new BridgeToolException("fs.unknown_hash", "unsupported hash algorithm: " + other)
        };
        using (hasher)
        {
            var hash = await hasher.ComputeHashAsync(stream, ct).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
    }

    public async Task<FileReadResult> TailAsync(string path, int lines, CancellationToken ct)
    {
        var full = ResolveReadPath(path);
        if (!File.Exists(full)) throw new BridgeToolException("fs.not_found", "file does not exist: " + full);
        lines = Math.Clamp(lines <= 0 ? 100 : lines, 1, 20_000);

        await using var stream = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true);
        var length = stream.Length;
        const int window = 512 * 1024;
        var take = (int)Math.Min(length, window);
        stream.Seek(-take, SeekOrigin.End);
        var buffer = new byte[take];
        var read = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
        var text = new UTF8Encoding(false).GetString(buffer, 0, read);
        var all = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var slice = all.Length <= lines ? all : all[^lines..];
        return new FileReadResult(full, string.Join('\n', slice), read, length > take, "utf-8");
    }
}
