using System.ComponentModel;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

[McpServerToolType]
public sealed class FileSystemTools
{
    private readonly IFileSystemEngine _fs;

    public FileSystemTools(IFileSystemEngine fs) => _fs = fs;

    [McpServerTool(Name = "filesystem.list_directory"), Description("Lists files and directories under a path, optionally recursive, with size and last-write time.")]
    public async Task<string> ListDirectory(
        [Description("Directory path")] string path,
        [Description("Recurse into subdirectories")] bool recursive = false,
        [Description("Include hidden entries")] bool include_hidden = false,
        [Description("Maximum entries to return")] int max_entries = 500,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var entries = await _fs.ListDirectoryAsync(path, recursive, include_hidden, max_entries, cancellationToken);
        return new { path, count = entries.Count, entries };
    });

    [McpServerTool(Name = "filesystem.stat"), Description("Existence, type, size, timestamps, attributes and an optional SHA-256 of a path.")]
    public async Task<string> Stat(
        [Description("Path to inspect")] string path,
        [Description("Also compute SHA-256 for files up to 512 MB")] bool include_hash = false,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
        (object?)await _fs.StatAsync(path, include_hash, cancellationToken));

    [McpServerTool(Name = "filesystem.read_text"), Description("Reads a text file as UTF-8/UTF-16 with an explicit byte limit and reports whether the result was truncated.")]
    public async Task<string> ReadText(
        [Description("File path")] string path,
        [Description("Maximum bytes to read (default 1 MiB)")] int max_bytes = 1048576,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
        (object?)await _fs.ReadTextAsync(path, max_bytes, cancellationToken));

    [McpServerTool(Name = "filesystem.read_base64"), Description("Reads a file as base64 for small binary payloads such as images or certificates.")]
    public async Task<string> ReadBase64(
        [Description("File path")] string path,
        [Description("Maximum bytes (default 4 MiB)")] int max_bytes = 4194304,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var content = await _fs.ReadBase64Async(path, max_bytes, cancellationToken);
        return new { path, byte_length = content.Length * 3 / 4, content_base64 = content };
    });

    [McpServerTool(Name = "filesystem.write_text"), Description("Writes a UTF-8 text file, overwriting or appending. Creates parent directories when asked.")]
    public async Task<string> WriteText(
        [Description("File path")] string path,
        [Description("File content")] string content,
        [Description("Append instead of overwrite")] bool append = false,
        [Description("Create missing parent directories")] bool create_directories = true,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var bytes = await _fs.WriteTextAsync(path, content, append, create_directories, cancellationToken);
        return new { path, bytes_written = bytes, append };
    });

    [McpServerTool(Name = "filesystem.write_base64"), Description("Writes base64 content to a file, creating parent directories when asked.")]
    public async Task<string> WriteBase64(
        [Description("File path")] string path,
        [Description("Base64 content")] string content_base64,
        [Description("Create missing parent directories")] bool create_directories = true,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var bytes = await _fs.WriteBase64Async(path, content_base64, create_directories, cancellationToken);
        return new { path, bytes_written = bytes };
    });

    [McpServerTool(Name = "filesystem.copy"), Description("Copies a file or a directory tree.")]
    public async Task<string> Copy(
        [Description("Source path")] string source,
        [Description("Destination path")] string destination,
        [Description("Overwrite existing files")] bool overwrite = false,
        [Description("Required when copying a directory")] bool recursive = false,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        await _fs.CopyAsync(source, destination, overwrite, recursive, cancellationToken);
        return new { source, destination, copied = true };
    });

    [McpServerTool(Name = "filesystem.move"), Description("Moves or renames a file or directory.")]
    public async Task<string> Move(
        [Description("Source path")] string source,
        [Description("Destination path")] string destination,
        [Description("Overwrite an existing destination file")] bool overwrite = false,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        await _fs.MoveAsync(source, destination, overwrite, cancellationToken);
        return new { source, destination, moved = true };
    });

    [McpServerTool(Name = "filesystem.delete"), Description("Deletes a file, or a directory tree when recursive is true.")]
    public async Task<string> Delete(
        [Description("Path to delete")] string path,
        [Description("Required for non-empty directories")] bool recursive = false,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var deleted = await _fs.DeleteAsync(path, recursive, cancellationToken);
        return new { path, deleted };
    });

    [McpServerTool(Name = "filesystem.create_directory"), Description("Creates a directory and any missing parents.")]
    public async Task<string> CreateDirectory(
        [Description("Directory path")] string path,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        await _fs.CreateDirectoryAsync(path, cancellationToken);
        return new { path, created = true };
    });

    [McpServerTool(Name = "filesystem.search"), Description("Glob search for files and folders under a root, with a result cap.")]
    public async Task<string> Search(
        [Description("Directory to search")] string root,
        [Description("Glob pattern such as *.log or config.*")] string pattern = "*",
        [Description("Maximum results")] int max_results = 200,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var results = await _fs.SearchAsync(root, pattern, max_results, cancellationToken);
        return new { root, pattern, count = results.Count, results };
    });

    [McpServerTool(Name = "filesystem.hash"), Description("Computes sha256, sha512, sha1 or md5 of a file.")]
    public async Task<string> Hash(
        [Description("File path")] string path,
        [Description("sha256, sha512, sha1 or md5")] string algorithm = "sha256",
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var hash = await _fs.HashAsync(path, algorithm, cancellationToken);
        return new { path, algorithm, hash };
    });

    [McpServerTool(Name = "filesystem.tail"), Description("Returns the last N lines of a text file without reading the whole file.")]
    public async Task<string> Tail(
        [Description("File path")] string path,
        [Description("Number of lines")] int lines = 100,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
        (object?)await _fs.TailAsync(path, lines, cancellationToken));
}
