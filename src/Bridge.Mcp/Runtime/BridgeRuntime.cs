using System.Reflection;
using Bridge.Core.Configuration;
using Bridge.Core.Domain;

namespace Bridge.Mcp.Runtime;

/// <summary>Process-wide state the dashboard and the bridge.* tools read.</summary>
public sealed class BridgeRuntime
{
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;
    private readonly object _gate = new();
    private readonly HashSet<string> _sessions = new(StringComparer.Ordinal);
    private int _inFlightMcp;
    private long _connectionsTotal;

    public BridgeRuntime(BridgeOptions options, DeviceInfo device, int schemaVersion)
    {
        Options = options;
        Device = device;
        SchemaVersion = schemaVersion;
        ActiveProfile = options.Security.DefaultProfile;
        BridgeVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
    }

    public BridgeOptions Options { get; }
    public DeviceInfo Device { get; }
    public int SchemaVersion { get; }
    public string BridgeVersion { get; }
    public string ActiveProfile { get; set; }
    public int ToolsTotal { get; set; }
    public int TasksRunning { get; set; }
    public int TasksPending { get; set; }
    public long UptimeSeconds => (long)(DateTimeOffset.UtcNow - _startedAt).TotalSeconds;
    public string ListeningOn { get; set; } = "";
    public string McpEndpoint { get; set; } = "";

    public int ConnectionsActive { get { lock (_gate) return _inFlightMcp; } }
    public long ConnectionsTotal { get { lock (_gate) return _connectionsTotal; } }

    public void EnterMcpRequest() { lock (_gate) { _inFlightMcp++; _connectionsTotal++; } }
    public void ExitMcpRequest() { lock (_gate) { if (_inFlightMcp > 0) _inFlightMcp--; } }

    /// <summary>True the first time a session id is seen; used to log one connection row per MCP session.</summary>
    public bool RegisterSession(string sessionId)
    {
        lock (_gate)
        {
            if (_sessions.Contains(sessionId)) return false;
            if (_sessions.Count > 512) _sessions.Clear();
            _sessions.Add(sessionId);
            return true;
        }
    }
}
