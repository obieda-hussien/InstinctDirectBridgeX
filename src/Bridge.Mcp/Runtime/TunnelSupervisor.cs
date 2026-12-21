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

    public TunnelSupervisor(TunnelService tunnel, BridgeOptions options, ILogger<TunnelSupervisor> logger)
    {
        _tunnel = tunnel;
        _options = options;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (!_options.Tunnel.Enabled)
        {
            _logger.LogInformation("tunnel: off (the bridge is reachable on this machine only)");
            return;
        }

        var result = await _tunnel.StartAsync(cancellationToken);
        if (result.Ok) _logger.LogWarning("tunnel: reachable from the internet at {Url}", result.Url);
        else _logger.LogWarning("tunnel: did not start - {Error}", result.Error);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var (ok, error) = await _tunnel.StopAsync(CancellationToken.None);
        if (ok) _logger.LogInformation("tunnel: stopped and the public address no longer answers");
        else _logger.LogError("tunnel: stop could not be confirmed - {Error}", error);
    }
}
