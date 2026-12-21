using System.ComponentModel;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

[McpServerToolType]
public sealed class SystemTools
{
    private readonly ISystemEngine _system;
    private readonly IServiceProvider _services;

    public SystemTools(ISystemEngine system, IServiceProvider services)
    {
        _system = system;
        _services = services;
    }

    [McpServerTool(Name = "system.info"), Description("Operating system, version, architecture, user, elevation, CPU count, memory, uptime, time zone and .NET version.")]
    public string Info() => ToolResult.Guard(() => _system.GetInfo());

    [McpServerTool(Name = "system.drives"), Description("Volumes with total and free space.")]
    public string Drives() => ToolResult.Guard(() => new
    {
        count = _system.GetDrives().Count,
        drives = _system.GetDrives()
    });

    [McpServerTool(Name = "system.network_adapters"), Description("Network adapters with addresses, gateways, MAC and link speed.")]
    public string NetworkAdapters() => ToolResult.Guard(() => new
    {
        count = _system.GetNetworkAdapters().Count,
        adapters = _system.GetNetworkAdapters()
    });

    [McpServerTool(Name = "system.env_get"), Description("Reads an environment variable. scope is process, user or machine.")]
    public string EnvGet(
        [Description("Variable name")] string name,
        [Description("process, user or machine")] string scope = "process") => ToolResult.Guard(() => new
        {
            name,
            scope,
            value = _system.GetEnvironmentVariable(name, scope)
        });

    [McpServerTool(Name = "system.env_set"), Description("Sets a process- or user-scope environment variable. Machine scope has its own tool and needs elevation.")]
    public string EnvSet(
        [Description("Variable name")] string name,
        [Description("Value, or null to remove")] string? value = null,
        [Description("process or user")] string scope = "user") => ToolResult.Guard(() =>
    {
        if (string.Equals(scope, "machine", StringComparison.OrdinalIgnoreCase))
            throw new BridgeToolException("system.use_env_set_machine", "machine scope must go through system.env_set_machine, which is audited as elevated");
        _system.SetEnvironmentVariable(name, value, scope);
        return new { name, scope, value, applied = true };
    });

    [McpServerTool(Name = "system.env_set_machine"), Description("Sets a machine-scope environment variable through the elevated helper. The first call shows a UAC consent prompt.")]
    public async Task<string> EnvSetMachine(
        [Description("Variable name")] string name,
        [Description("Value, or null to remove")] string? value = null,
        CancellationToken cancellationToken = default) => await ToolResult.GuardAsync(async () =>
    {
        var elevation = _services.GetService<IElevationService>();
        if (elevation is null || !elevation.IsAvailable)
            throw new BridgeToolException("elevation.unavailable", "this host cannot elevate (non-Windows build)");

        await elevation.SetMachineEnvironmentAsync(name, value, cancellationToken);
        return new { name, scope = "machine", value, applied = true, elevated = true };
    });

    [McpServerTool(Name = "system.services"), Description("Windows services with state and start type. Windows only.")]
    public string Services(
        [Description("Optional name or display-name filter")] string? filter = null,
        [Description("Maximum rows")] int max = 200) => ToolResult.Guard(() => new
    {
        count = _system.GetServices(filter, max).Count,
        services = _system.GetServices(filter, max)
    });

    [McpServerTool(Name = "system.local_time"), Description("Local clock, UTC offset and time zone identifier.")]
    public string LocalTime() => ToolResult.Guard(() => new
    {
        local_time = DateTimeOffset.Now.ToString("O"),
        utc_time = DateTimeOffset.UtcNow.ToString("O"),
        offset = TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now).ToString(),
        time_zone = TimeZoneInfo.Local.Id,
        day_light = TimeZoneInfo.Local.IsDaylightSavingTime(DateTimeOffset.Now)
    });
}
