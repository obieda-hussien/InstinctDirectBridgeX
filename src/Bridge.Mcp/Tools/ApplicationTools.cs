using System.ComponentModel;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

[McpServerToolType]
public sealed class ApplicationTools
{
    private readonly IServiceProvider _services;

    public ApplicationTools(IServiceProvider services) => _services = services;

    private IApplicationsEngine Engine => _services.GetService<IApplicationsEngine>()
        ?? throw new BridgeToolException("applications.unavailable", "this host has no applications engine (non-Windows build)");

    [McpServerTool(Name = "applications.list_installed"), Description("Installed applications from the registry uninstall keys with version, publisher and install location.")]
    public async Task<string> ListInstalled(
        [Description("Optional name substring filter")] string? filter = null,
        [Description("Maximum rows")] int max = 300,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var apps = await Engine.ListInstalledAsync(filter, max, cancellationToken);
            return new { count = apps.Count, applications = apps };
        });

    [McpServerTool(Name = "applications.list_start_menu"), Description("Start Menu shortcuts with their resolved target where readable.")]
    public async Task<string> ListStartMenu(
        [Description("Optional name substring filter")] string? filter = null,
        [Description("Maximum rows")] int max = 300,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var apps = await Engine.ListStartMenuAsync(filter, max, cancellationToken);
            return new { count = apps.Count, applications = apps };
        });

    [McpServerTool(Name = "applications.launch"), Description("Launches an application by name (shell-resolved) or by full path, and returns its pid when one is created.")]
    public async Task<string> Launch(
        [Description("Executable path or a shell-resolvable name such as notepad")] string name_or_path,
        [Description("Command-line arguments")] string? arguments = null,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var pid = await Engine.LaunchAsync(name_or_path, arguments, cancellationToken);
            return new { name_or_path, pid };
        });
}
