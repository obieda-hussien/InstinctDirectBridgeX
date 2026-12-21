using Bridge.Core.Domain;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// Single source of truth for the tool surface. Authorization, the dashboard permissions tab and
/// the capability listing all read from here, and a test asserts it matches the registered MCP tools.
/// </summary>
public static class ToolCatalog
{
    public static readonly IReadOnlyList<ToolDescriptor> All = new List<ToolDescriptor>
    {
        new("bridge.status", "Bridge status", "Device, version, uptime, active permission profile and counters.", ToolCategory.Bridge),
        new("bridge.ping", "Ping", "Liveness check that returns pong and the server time.", ToolCategory.Bridge),
        new("bridge.capabilities", "Capabilities", "Every tool this bridge exposes, with category and elevation requirements.", ToolCategory.Bridge),
        new("bridge.health", "Health", "Database, disk and engine readiness checks.", ToolCategory.Bridge),
        new("bridge.audit_tail", "Audit tail", "The most recent audit journal entries.", ToolCategory.Bridge),

        new("system.info", "System info", "OS, CPU count, memory, uptime, user, elevation and .NET version.", ToolCategory.System),
        new("system.drives", "Drives", "Volumes with capacity and free space.", ToolCategory.System),
        new("system.network_adapters", "Network adapters", "Adapters, addresses, gateways, MAC and link speed.", ToolCategory.System),
        new("system.env_get", "Read environment variable", "Reads an environment variable at process, user or machine scope.", ToolCategory.System),
        new("system.env_set", "Set environment variable", "Writes a process or user environment variable.", ToolCategory.System, Mutating: true),
        new("system.env_set_machine", "Set machine environment variable", "Writes a machine-scope environment variable. Requires elevation.", ToolCategory.System, Mutating: true, RequiresElevation: true),
        new("system.services", "Services", "Windows service list with state and start type.", ToolCategory.System),
        new("system.local_time", "Local time", "Local clock, offset and time zone.", ToolCategory.System),

        new("shell.run", "Run command", "Runs a command line through a real shell and returns stdout, stderr and exit code.", ToolCategory.Shell, Mutating: true, LongRunning: true),
        new("shell.run_elevated", "Run command elevated", "Runs a command line in an elevated session through the UAC helper. Requires elevation.", ToolCategory.Shell, Mutating: true, RequiresElevation: true, LongRunning: true),

        new("filesystem.list_directory", "List directory", "Lists files and folders, optionally recursive.", ToolCategory.Filesystem),
        new("filesystem.stat", "Stat path", "Existence, size, timestamps, attributes and optional hash.", ToolCategory.Filesystem),
        new("filesystem.read_text", "Read text file", "Reads a text file with an explicit byte limit and encoding detection.", ToolCategory.Filesystem),
        new("filesystem.read_base64", "Read binary file", "Reads a file as base64 for small binary payloads.", ToolCategory.Filesystem),
        new("filesystem.write_text", "Write text file", "Creates, overwrites or appends a UTF-8 text file.", ToolCategory.Filesystem, Mutating: true),
        new("filesystem.write_base64", "Write binary file", "Writes base64 content to a file.", ToolCategory.Filesystem, Mutating: true),
        new("filesystem.copy", "Copy", "Copies a file or directory tree.", ToolCategory.Filesystem, Mutating: true),
        new("filesystem.move", "Move", "Moves or renames a file or directory.", ToolCategory.Filesystem, Mutating: true),
        new("filesystem.delete", "Delete", "Deletes a file or a directory tree.", ToolCategory.Filesystem, Mutating: true),
        new("filesystem.create_directory", "Create directory", "Creates a directory and any missing parents.", ToolCategory.Filesystem, Mutating: true),
        new("filesystem.search", "Search", "Glob search under a root with a result cap.", ToolCategory.Filesystem),
        new("filesystem.hash", "Hash", "sha256, sha512, sha1 or md5 of a file.", ToolCategory.Filesystem),
        new("filesystem.tail", "Tail", "The last N lines of a text file.", ToolCategory.Filesystem),

        new("process.list", "List processes", "Running processes with memory, session and window title.", ToolCategory.Process),
        new("process.details", "Process details", "One process by pid.", ToolCategory.Process),
        new("process.start", "Start process", "Starts an executable as the interactive user.", ToolCategory.Process, Mutating: true),
        new("process.start_elevated", "Start process elevated", "Starts an executable elevated through the UAC helper. Requires elevation.", ToolCategory.Process, Mutating: true, RequiresElevation: true),
        new("process.kill", "Kill process", "Terminates a process, optionally its whole tree.", ToolCategory.Process, Mutating: true),
        new("process.wait", "Wait for process", "Waits for a process to exit with a timeout.", ToolCategory.Process, LongRunning: true)
    };

    public static ToolDescriptor? Find(string name) => All.FirstOrDefault(t => t.Name == name);
}
