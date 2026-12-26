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

    private readonly TunnelState _state;

    public TunnelSupervisor(TunnelService tunnel, TunnelState state, BridgeOptions options,
        ILogger<TunnelSupervisor> logger, Bridge.Core.Logging.AuditJournal audit)
    {
        _tunnel = tunnel;
        _state = state;
        _options = options;
        _logger = logger;
        _audit = audit;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // The bridge never opens the tunnel by itself. Not at boot, not after an upgrade, not because it
        // was open last time.
        //
        // It used to: a recorded TunnelAutoConnect brought the machine back onto the internet with nobody at
        // the keyboard, which is how an owner ends up reachable from a hotel room he left three days ago.
        // A public address is a decision a person makes with a click, every time, and it says so in the
        // journal and in the window.
        var autoConnect = TunnelAutoConnect.Read(_options.DataDirectory);
        if (autoConnect || _options.Tunnel.Enabled)
        {
            _logger.LogWarning("tunnel: not opened at startup. It was on last time; press Connect to open it again.");
            _audit.Record("host", "tunnel", "not-started",
                detail: "the tunnel was on last time and was not reopened automatically; it needs a press");
        }
        else
        {
            _logger.LogInformation("tunnel: off (the bridge is reachable on this machine only)");
        }
        _ = CloseWhenItHasBeenOpenTooLong(CancellationToken.None);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var (ok, error) = await _tunnel.StopAsync(CancellationToken.None);
        if (ok) _logger.LogInformation("tunnel: stopped and the public address no longer answers");
        else _logger.LogError("tunnel: stop could not be confirmed - {Error}", error);
    }

    /// <summary>
    /// The clock on a public address. Every half minute it asks whether the tunnel has been open longer than
    /// the cap, and closes it if it has. The cap exists because leaving a machine on the internet by
    /// accident is the failure this product can least afford, and forgetting to press Disconnect is not a
    /// decision - it is an oversight with a public address attached to it.
    /// </summary>
    private async Task CloseWhenItHasBeenOpenTooLong(CancellationToken stoppingToken)
    {
        var cap = TimeSpan.FromHours(Math.Max(0, _options.Tunnel.AutoCloseHours));
        if (cap <= TimeSpan.Zero) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            try
            {
                if (!_state.IsRunning) continue;
                var started = _state.StartedAt;
                if (started is null) continue;
                if (DateTimeOffset.UtcNow - started.Value < cap) continue;
                _logger.LogWarning("tunnel: open for {Hours}h, closing it by itself", _options.Tunnel.AutoCloseHours);
                _audit.Record("host", "tunnel", "auto-closed",
                    detail: "the public address was open for " + _options.Tunnel.AutoCloseHours + "h and was closed");
                await StopAsync(stoppingToken);
            }
            catch (Exception error)
            {
                _logger.LogDebug(error, "tunnel: the auto-close check failed; the next one tries again");
            }
        }
    }
}
