using System.ComponentModel;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

[McpServerToolType]
public sealed class BridgeTools
{
    private readonly BridgeRuntime _runtime;
    private readonly BridgeDatabase _db;
    private readonly AuditJournal _audit;
    private readonly ISystemEngine _system;

    public BridgeTools(BridgeRuntime runtime, BridgeDatabase db, AuditJournal audit, ISystemEngine system)
    {
        _runtime = runtime;
        _db = db;
        _audit = audit;
        _system = system;
    }

    [McpServerTool(Name = "bridge.ping"), Description("Liveness check. Returns pong, the server time and the device name.")]
    public string Ping() => ToolResult.Guard(() => new
    {
        message = "pong",
        server_time = DateTimeOffset.UtcNow.ToString("O"),
        device = _runtime.Device.Name,
        version = _runtime.BridgeVersion
    });

    [McpServerTool(Name = "bridge.status"), Description("Bridge and device status: version, uptime, active permission profile, schema version, tool count and connection counters.")]
    public string Status() => ToolResult.Guard(() => new
    {
        bridge_version = _runtime.BridgeVersion,
        process_id = Environment.ProcessId,
        uptime_seconds = _runtime.UptimeSeconds,
        active_profile = _runtime.ActiveProfile,
        schema_version = _runtime.SchemaVersion,
        tools_total = _runtime.ToolsTotal,
        listening_on = _runtime.ListeningOn,
        mcp_endpoint = _runtime.McpEndpoint,
        connections_active = _runtime.ConnectionsActive,
        connections_total = _runtime.ConnectionsTotal,
        device = new
        {
            id = _runtime.Device.Id,
            name = _runtime.Device.Name,
            os = _runtime.Device.Os,
            os_version = _runtime.Device.OsVersion,
            architecture = _runtime.Device.Architecture,
            user = _runtime.Device.UserName,
            elevated = _runtime.Device.IsElevated
        }
    });

    [McpServerTool(Name = "bridge.capabilities"), Description("Lists every tool this bridge exposes with its category, whether it mutates state and whether it needs elevation.")]
    public string Capabilities([Description("Optional category filter: Bridge, System, Shell, Filesystem, Process, Desktop, Applications, Tasks, Network")] string? category = null) => ToolResult.Guard(() =>
    {
        var tools = ToolCatalog.All.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(category) &&
            Enum.TryParse<Bridge.Core.Domain.ToolCategory>(category, true, out var parsed))
            tools = tools.Where(t => t.Category == parsed);

        return new
        {
            count = tools.Count(),
            categories = Enum.GetNames<Bridge.Core.Domain.ToolCategory>(),
            tools = tools.Select(t => new
            {
                name = t.Name,
                title = t.Title,
                description = t.Description,
                category = t.Category.ToString(),
                mutating = t.Mutating,
                requires_elevation = t.RequiresElevation,
                long_running = t.LongRunning
            })
        };
    });

    [McpServerTool(Name = "bridge.health"), Description("Readiness checks for the database, the data directory and the engines.")]
    public string Health() => ToolResult.Guard(() =>
    {
        var checks = new List<object>();
        var ok = true;

        try
        {
            using var conn = _db.Open();
            Sql.ScalarLong(conn, "SELECT 1;");
            checks.Add(new { name = "database", ok = true, detail = _db.DatabasePath });
        }
        catch (Exception ex)
        {
            ok = false;
            checks.Add(new { name = "database", ok = false, detail = ex.Message });
        }

        try
        {
            var dataDir = _runtime.Options.DataDirectory;
            var root = Path.GetPathRoot(Path.GetFullPath(dataDir)) ?? dataDir;
            var drive = new DriveInfo(root);
            checks.Add(new { name = "disk", ok = true, detail = dataDir, free_bytes = drive.AvailableFreeSpace });
        }
        catch (Exception ex)
        {
            ok = false;
            checks.Add(new { name = "disk", ok = false, detail = ex.Message });
        }

        try
        {
            var info = _system.GetInfo();
            checks.Add(new { name = "system_engine", ok = true, detail = info.OsDescription });
        }
        catch (Exception ex)
        {
            ok = false;
            checks.Add(new { name = "system_engine", ok = false, detail = ex.Message });
        }

        return new { healthy = ok, checks };
    });

    [McpServerTool(Name = "bridge.audit_tail"), Description("The most recent audit journal entries, newest first.")]
    public string AuditTail([Description("How many entries to return (1-500)")] int limit = 50) => ToolResult.Guard(() =>
    {
        var entries = _audit.Tail(Math.Clamp(limit, 1, 500));
        return new
        {
            count = entries.Count,
            entries = entries.Select(e => new
            {
                ts = e.Ts.ToString("O"),
                actor = e.Actor,
                action = e.Action,
                tool = e.ToolName,
                target = e.Target,
                decision = e.Decision,
                detail = e.Detail
            })
        };
    });
}
