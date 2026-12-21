using System.ComponentModel;
using System.Text.Json;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

[McpServerToolType]
public sealed class ShellTools
{
    private readonly IShellEngine _shell;

    public ShellTools(IShellEngine shell) => _shell = shell;

    [McpServerTool(Name = "shell.run"), Description("Runs a command line through a real shell (cmd, powershell, pwsh, bash or sh) and returns stdout, stderr, exit code and duration. Output is capped; the process tree is killed on timeout.")]
    public async Task<string> Run(
        [Description("The command line to execute")] string command,
        [Description("cmd, powershell, pwsh, bash, sh, or a full path to a shell. Defaults to the configured shell for this OS.")] string? shell = null,
        [Description("Working directory. Defaults to the bridge process directory.")] string? working_directory = null,
        [Description("Timeout in seconds. Defaults to the configured value.")] int? timeout_seconds = null,
        [Description("Extra environment variables as a JSON object, for example {\"KEY\":\"value\"}")] string? environment_json = null,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        Dictionary<string, string>? environment = null;
        if (!string.IsNullOrWhiteSpace(environment_json))
        {
            try
            {
                environment = JsonSerializer.Deserialize<Dictionary<string, string>>(environment_json!);
            }
            catch (JsonException ex)
            {
                throw new BridgeToolException("shell.bad_environment_json", ex.Message);
            }
        }

        var result = await _shell.RunAsync(new ShellRequest(command, shell, working_directory, timeout_seconds, environment), cancellationToken);
        return new
        {
            exit_code = result.ExitCode,
            stdout = result.Stdout,
            stderr = result.Stderr,
            duration_ms = result.DurationMs,
            timed_out = result.TimedOut,
            truncated = result.Truncated,
            shell = result.Shell,
            working_directory = result.WorkingDirectory
        };
    });

    [McpServerTool(Name = "shell.run_elevated"), Description("Runs a command line in an elevated session through the UAC helper. Requires the elevated helper to be installed.")]
    public Task<string> RunElevated(
        [Description("The command line to execute")] string command,
        [Description("Working directory")] string? working_directory = null,
        [Description("Timeout in seconds")] int? timeout_seconds = null,
        CancellationToken cancellationToken = default) => Task.FromResult(ToolResult.Error(
        "shell.elevation_unavailable",
        "elevated execution needs the UAC helper, which is not wired up in this build"));
}
