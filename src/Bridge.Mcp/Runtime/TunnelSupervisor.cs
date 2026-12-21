using Bridge.Core.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// Owns the tunnel for the lifetime of the host: starts it only when the user has switched it on in
/// config, and tears it down on every shutdown path the host can observe.
///
/// The shutdown half is the kill switch. It runs on a normal exit, on a service stop, on Ctrl+C and on
/// an unhandled exception that reaches the host, and it does not stop asking until StopAsync has
/// confirmed the public address is gone. A hard crash is covered separately by ChildProcessGuard, where
/// the kernel does the killing because our code no longer can.
/// </summary>
public sealed class TunnelSupervisor : IHostedService
{
    private readonly TunnelService _tunnel;
    private readonly BridgeOptions _options;
    private readonly ILogger<TunnelSupervisor> _logger;
    private readonly Bridge.Core.Logging.AuditJournal _audit;

    public TunnelSupervisor(TunnelService tunnel, BridgeOptions options, ILogger<TunnelSupervisor> logger,
        Bridge.Core.Logging.AuditJournal audit)
    {
        _tunnel = tunnel;
        _options = options;
        _logger = logger;
        _audit = audit;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Two ways to ask for the tunnel at boot: the config switch, or the owner having connected it by
        // hand at least once (TunnelAutoConnect). The second is what makes the machine reachable after a
        // restart or an installer upgrade without anybody at the keyboard - and it can only ever be on
        // for a machine that was exposed on purpose.
        var autoConnect = TunnelAutoConnect.Read(_options.DataDirectory);
        if (!_options.Tunnel.Enabled && !autoConnect)
        {
            _logger.LogInformation("tunnel: off (the bridge is reachable on this machine only)");
            return;
        }

        // One attempt, no retry loop: a failed reconnect is reported in the journal and in the window,
        // not hammered into the log every few seconds.
        var result = await _tunnel.StartAsync(cancellationToken, automatic: true);
        if (result.Ok)
        {
            _logger.LogWarning("tunnel: reconnected automatically, reachable from the internet at {Url}", result.Url);
        }
        else
        {
            _logger.LogWarning("tunnel: did not reconnect automatically - {Error}", result.Error);
            _audit.Record("host", "tunnel", "auto-start-failed", detail: result.Error ?? "unknown");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var (ok, error) = await _tunnel.StopAsync(CancellationToken.None);
        if (ok) _logger.LogInformation("tunnel: stopped and the public address no longer answers");
        else _logger.LogError("tunnel: stop could not be confirmed - {Error}", error);
    }
}
