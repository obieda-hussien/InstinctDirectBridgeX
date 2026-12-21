using System.ComponentModel;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

[McpServerToolType]
public sealed class ProcessTools
{
    private readonly IProcessEngine _processes;

    public ProcessTools(IProcessEngine processes) => _processes = processes;

    [McpServerTool(Name = "process.list"), Description("Running processes with pid, memory, session, window title and executable path where readable.")]
    public async Task<string> List(
        [Description("Optional name substring filter")] string? name_filter = null,
        [Description("Maximum rows")] int max = 200,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var processes = await _processes.ListAsync(name_filter, max, cancellationToken);
        return new { count = processes.Count, processes };
    });

    [McpServerTool(Name = "process.details"), Description("Details for a single process id.")]
    public async Task<string> Details(
        [Description("Process id")] int pid,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var process = await _processes.DetailsAsync(pid, cancellationToken);
        if (process is null) throw new BridgeToolException("process.not_found", "no process with pid " + pid);
        return process;
    });

    [McpServerTool(Name = "process.start"), Description("Starts an executable as the interactive user and returns its pid.")]
    public async Task<string> Start(
        [Description("Executable path")] string file_name,
        [Description("Command-line arguments, quoted as needed")] string? arguments = null,
        [Description("Working directory")] string? working_directory = null,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var process = await _processes.StartAsync(file_name, arguments, working_directory, elevated: false, cancellationToken);
        return process;
    });

    [McpServerTool(Name = "process.start_elevated"), Description("Starts an executable elevated through the UAC helper. Requires the elevated helper to be installed.")]
    public Task<string> StartElevated(
        [Description("Executable path")] string file_name,
        [Description("Command-line arguments")] string? arguments = null,
        [Description("Working directory")] string? working_directory = null,
        CancellationToken cancellationToken = default) => Task.FromResult(ToolResult.Error(
        "process.elevation_unavailable",
        "starting an elevated process needs the UAC helper, which is not wired up in this build"));

    [McpServerTool(Name = "process.kill"), Description("Terminates a process, optionally its whole tree. Refuses to kill the bridge host.")]
    public async Task<string> Kill(
        [Description("Process id")] int pid,
        [Description("Kill the whole process tree")] bool entire_tree = false,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var killed = await _processes.KillAsync(pid, entire_tree, cancellationToken);
        return new { pid, killed };
    });

    [McpServerTool(Name = "process.wait"), Description("Waits for a process to exit and reports whether it exited within the timeout.")]
    public async Task<string> Wait(
        [Description("Process id")] int pid,
        [Description("Timeout in seconds")] int timeout_seconds = 60,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var exited = await _processes.WaitAsync(pid, timeout_seconds, cancellationToken);
        return new { pid, exited };
    });
}
