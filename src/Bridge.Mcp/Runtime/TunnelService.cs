using System.Diagnostics;
using System.Text;
using Bridge.Core.Configuration;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Runtime.Tunnels;
using Microsoft.Extensions.Logging;

namespace Bridge.Mcp.Runtime;

/// <summary>What the dashboard and the rate limiter need to know about the tunnel, in one place.</summary>
public sealed class TunnelState
{
    private readonly object _gate = new();
    private bool _running;
    private string? _url;
    private DateTimeOffset? _startedAt;
    private string? _lastError;

    public bool IsRunning { get { lock (_gate) return _running; } }
    public string? PublicUrl { get { lock (_gate) return _url; } }
    public DateTimeOffset? StartedAt { get { lock (_gate) return _startedAt; } }
    public string? LastError { get { lock (_gate) return _lastError; } }

    public void MarkStarted(string url)
    {
        lock (_gate) { _running = true; _url = url; _startedAt = DateTimeOffset.UtcNow; _lastError = null; _reachable = true; }
    }

    public void MarkStopped(string? error = null)
    {
        lock (_gate) { _running = false; _url = null; _startedAt = null; _lastError = error; }
    }

    public void MarkError(string error)
    {
        lock (_gate) { _running = false; _url = null; _startedAt = null; _lastError = error; }
    }

    private bool _crashGuard = true;
    private bool _reachable = true;

    /// <summary>False when the client could not be placed in a kill-on-close job: a crash would leave it up.</summary>
    public bool CrashGuardActive { get { lock (_gate) return _crashGuard; } }

    /// <summary>False when the periodic check found the public address not answering.</summary>
    public bool Reachable { get { lock (_gate) return _reachable; } }

    public void SetCrashGuard(bool active) { lock (_gate) _crashGuard = active; }

    public void MarkReachable()
    {
        lock (_gate) { _reachable = true; }
    }

    public void MarkUnreachable(string reason)
    {
        lock (_gate) { _reachable = false; _lastError = reason; }
    }
}

/// <summary>
/// Runs the outbound tunnel client as a child process and owns its lifetime.
///
/// Outbound only: the bridge still binds 127.0.0.1 and nothing about how it listens changes. The
/// tunnel is the only thing that leaves the machine, and when it dies the bridge is simply
/// unreachable from outside while continuing to work locally.
///
/// The origin hop is verified, not skipped: the tunnel client is pointed at the bridge's own
/// certificate as its CA pool, and the certificate is issued as its own root so that works.
/// </summary>
public sealed class TunnelService : IAsyncDisposable
{

    private readonly BridgeOptions _options;
    private readonly TunnelState _state;
    private readonly AuditJournal _audit;
    private readonly ILogger<TunnelService> _logger;
    private readonly ITunnelProvider _provider;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private ChildProcessGuard? _guard;

    public TunnelService(BridgeOptions options, TunnelState state, AuditJournal audit, ILogger<TunnelService> logger,
        ITunnelProvider provider)
    {
        _options = options;
        _state = state;
        _audit = audit;
        _logger = logger;
        _provider = provider;
    }

    /// <summary>Which provider is running, for the dashboard.</summary>
    public string ProviderName => _provider.Name;

    /// <summary>Whether the provider has what it needs to start, and why not when it does not.</summary>
    public bool IsConfigured => _provider.IsConfigured;
    public string ConfigurationHint => _provider.ConfigurationHint;

    /// <param name="automatic">True when the host started this itself at boot rather than a person
    /// pressing Connect. It changes only what the journal records, because "who opened this machine"
    /// has a different answer in each case.</param>
    public async Task<(bool Ok, string? Url, string? Error)> StartAsync(CancellationToken ct, bool automatic = false)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_process is { HasExited: false } && _state.IsRunning)
                return (true, _state.PublicUrl, null);

            if (!_provider.IsConfigured)
            {
                if (automatic) _audit.Record("host", "tunnel", "auto-start-failed", detail: "no token configured: " + _provider.ConfigurationHint);
                return Fail(_provider.ConfigurationHint);
            }

            var client = _provider.ResolveClient();
            if (client is null)
            {
                if (automatic) _audit.Record("host", "tunnel", "auto-start-failed", detail: "the " + _provider.Name + " client was not found");
                return Fail("the " + _provider.Name + " client was not found. Install it, or set Tunnel:ClientPath " +
                            "to the executable in bridge.config.json.");
            }

            // The tunnel points at a separate loopback port, not at the main one. That port refuses the
            // admin API outright, so a public visitor cannot reach the dashboard token surface at all.
            var origin = "https://127.0.0.1:" + _options.Tunnel.OriginPort;
            var configPath = _provider.WriteConfig(Path.Combine(_options.DataDirectory, "tunnel"));
            if (_provider.IsConfigured && configPath is null && _provider.Name == TunnelProviderFactory.Ngrok)
                return Fail("the stored authtoken could not be read back, so the tunnel was not started");

            var info = _provider.BuildStartInfo(client, origin, configPath);

            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            var url = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            void ReadLine(string? line)
            {
                if (line is null) return;
                _logger.LogInformation("tunnel: {Line}", line);
                var address = _provider.ParsePublicUrl(line);
                if (address is not null) url.TrySetResult(address);
                else
                {
                    var error = NgrokProvider.ParseError(line);
                    if (error is not null) _state.MarkError(error);
                }
            }

            process.OutputDataReceived += (_, e) => ReadLine(e.Data);
            process.ErrorDataReceived += (_, e) => ReadLine(e.Data);
            process.Exited += (_, _) =>
            {
                url.TrySetResult(null);
                if (_state.IsRunning) _state.MarkError("the tunnel client exited on its own");
            };

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            _process = process;

            // Windows: the kernel kills the client if this process dies, so a crash cannot leave the
            // machine reachable. Elsewhere the guard is inactive and StopAsync owns the lifetime.
            _guard?.Dispose();
            _guard = ChildProcessGuard.Create();
            var guarded = _guard.Active && _guard.Attach(process);
            // If this failed, a crash of the bridge would leave the tunnel running, which is the one
            // guarantee the job object exists to give. That is a state the user has to see, not a log line.
            _state.SetCrashGuard(guarded);
            if (!guarded)
                _logger.LogWarning("the tunnel client could not be placed in a kill-on-close job; " +
                                   "a hard crash of the bridge would leave it running");

            var timeout = Task.Delay(TimeSpan.FromSeconds(Math.Clamp(_options.Tunnel.StartTimeoutSeconds, 5, 300)), ct);
            var completed = await Task.WhenAny(url.Task, timeout);
            if (completed != url.Task)
            {
                await StopAsync(ct);
                return Fail("the tunnel client did not report a public address within " +
                            _options.Tunnel.StartTimeoutSeconds + " seconds");
            }

            var publicUrl = await url.Task;
            if (publicUrl is null)
            {
                await StopAsync(ct);
                return Fail("the tunnel client exited before it reported a public address");
            }

            _state.MarkStarted(publicUrl);
            RememberAddress(publicUrl);
            StartHealthWatch(publicUrl);
            // Distinct events on purpose: "a person pressed Connect" and "the host brought it back by
            // itself because the owner had asked for that" are different answers to "who opened this
            // machine", and the journal has to be able to tell them apart.
            _audit.Record(automatic ? "host" : "dashboard", "tunnel", automatic ? "auto-start" : "started",
                target: publicUrl,
                detail: _provider.Name + ": the machine is reachable from the internet"
                          + (automatic ? " (started automatically at host start)" : ""));
            return (true, publicUrl, null);
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Stops the tunnel and confirms it is gone. Not "stop asking it for status": the process tree is
    /// killed, the exit is waited for, and the public address is probed to make sure it no longer
    /// answers. If it still answers, that is reported as a failure rather than hidden.
    /// </summary>
    public async Task<(bool Ok, string? Error)> StopAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            // The address to check is not necessarily the one the state still holds: if the client died on
            // its own, the Exited handler has already cleared it, and that is exactly the case where
            // another ngrok session on the same account could be serving the fixed domain.
            var url = _state.PublicUrl ?? LastKnownAddress;
            var process = _process;
            _process = null;

            if (process is not null)
            {
                try
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await process.WaitForExitAsync(wait.Token);
                }
                catch (Exception error)
                {
                    _state.MarkError("the tunnel client did not stop cleanly: " + error.Message);
                    return (false, error.Message);
                }
                finally { process.Dispose(); }
            }

            _watch?.Cancel();
            _watch = null;
            _guard?.Dispose();
            _guard = null;

            // Probe first, then say it is down. Marking it stopped before the probe would flip IsRunning to
            // false for the length of the probe, and the rate limiter stops trusting forwarding headers
            // while it is false, so a request in that window would be counted against loopback.
            var afterStop = url is null ? null : await ProbeAsync(url, ct);
            if (afterStop is not null && afterStop.StillUp)
            {
                _state.MarkError("the tunnel process stopped but " + url + " still answers; treat the machine as exposed");
                _audit.Record("dashboard", "tunnel", "stop-unconfirmed", target: url,
                    detail: _provider.Name + ": the address still answers after the client was killed");
                return (false, "the public address still answers after the tunnel stopped");
            }

            _state.MarkStopped();
            _audit.Record("dashboard", "tunnel", "stopped", target: url ?? "",
                detail: _provider.Name + ": the public address was released"
                          + (afterStop is null ? "" : " (" + afterStop.Detail + ")"));
            return (true, null);
        }
        finally { _gate.Release(); }
    }

    private static async Task<ProbeResult> ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            // Certificate validation is not skipped anywhere in this product, including this probe.
            // "Still up" means the bridge itself answered: a 2xx /health carrying the bridge's own JSON.
            // A dead quick tunnel does not stop resolving - Cloudflare's edge keeps the hostname and
            // serves an error page (502/530) - so a non-2xx or a body that is not the bridge's health
            // payload means nothing is reachable through that address any more.
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            // ngrok's free plan can inject a browser-warning interstitial on GETs that carry a browser
            // user agent. This probe is not a browser, but it must never be able to read that page and
            // call a healthy tunnel down, so it opts out explicitly.
            using var request = new HttpRequestMessage(HttpMethod.Get, url + "/health");
            request.Headers.TryAddWithoutValidation("ngrok-skip-browser-warning", "1");
            using var response = await client.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return TunnelProbe.Classify((int)response.StatusCode, body);
        }
        catch (HttpRequestException error) when (error.InnerException is System.Security.Authentication.AuthenticationException)
        {
            // Deliberate, do not "fix" this into a false: a TLS failure means something is still serving
            // that name, so the machine may still be reachable and the honest answer is "still up". The
            // probe fails closed. Verification itself is never skipped - this uses default validation.
            return new ProbeResult(ProbeOutcome.BridgeAnswered, null,
                "TLS failed against the address, which means something is still serving it: " + error.Message);
        }
        catch (Exception error)
        {
            // Anything else means nothing came back at all: DNS, connection refused, timeout.
            return new ProbeResult(ProbeOutcome.Unreachable, null, "nothing answered: " + error.GetType().Name);
        }
    }

    private (bool Ok, string? Url, string? Error) Fail(string message)
    {
        _state.MarkError(message);
        _audit.Record("dashboard", "tunnel", "failed", detail: message);
        _logger.LogWarning("tunnel start failed: {Message}", message);
        return (false, null, message);
    }

    private CancellationTokenSource? _watch;

    /// <summary>
    /// While the tunnel is up, ask the public address for /health on a timer. The agent process staying
    /// alive does not mean the edge still routes to it, and without this nobody notices a dead tunnel
    /// until a request fails. The interval is deliberately slow: every probe is one request against the
    /// account's monthly quota, so ten minutes costs about 4,300 a month of the free plan's 20,000.
    /// </summary>
    private void StartHealthWatch(string url)
    {
        _watch?.Cancel();
        _watch = new CancellationTokenSource();
        var token = _watch.Token;
        var interval = TimeSpan.FromMinutes(Math.Clamp(_options.Tunnel.HealthCheckMinutes, 1, 240));

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(interval, token); }
                catch (TaskCanceledException) { return; }

                if (!_state.IsRunning || _state.PublicUrl is null) return;
                var verdict = await ProbeAsync(url, token);
                if (verdict.StillUp) { _state.MarkReachable(); continue; }

                // Two different problems wear the same face from here. An edge refusal with an ERR_NGROK
                // code while the agent is still alive is what an exhausted free plan looks like - the
                // tunnel is up, ngrok's edge is refusing - and telling the user "the tunnel may have
                // dropped" would send them looking in the wrong place.
                var reason = verdict.Outcome == ProbeOutcome.EdgeRefused && _state.IsRunning
                    ? "the public address is being refused at the edge"
                      + (verdict.EdgeCode is null ? "" : " (" + verdict.EdgeCode + ")")
                      + " while the tunnel client is still running. On the free plan that is usually the"
                      + " monthly request or traffic ceiling. The bridge itself is fine and still answers on"
                      + " this machine; check the ngrok dashboard's usage page."
                    : "the public address stopped answering; the tunnel may have dropped";
                _state.MarkUnreachable(reason);
                _audit.Record("dashboard", "tunnel", "unreachable", target: url,
                    detail: _provider.Name + ": " + verdict.Detail);
                return;
            }
        }, token);
    }

    private string AddressFile => Path.Combine(_options.DataDirectory, "tunnel", "last-url.txt");

    /// <summary>The address from the previous run, so the tab can show it before this one starts.</summary>
    public string? LastKnownAddress
    {
        get
        {
            try { return File.Exists(AddressFile) ? File.ReadAllText(AddressFile).Trim() : null; }
            catch { return null; }
        }
    }

    private void RememberAddress(string url)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(AddressFile)!);
            File.WriteAllText(AddressFile, url);
        }
        catch { /* a missing breadcrumb is not a reason to fail a start */ }
    }

    /// <summary>Whether a tunnel client binary was found where the host expects it.</summary>
    public bool ClientAvailable => _provider.ResolveClient() is not null;

    /// <summary>Where the client was found, so the window can say it instead of telling the user to
    /// download something that is already there.</summary>
    public string? ClientPath => _provider.ResolveClient();

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(CancellationToken.None); } catch { /* shutdown */ }
        _guard?.Dispose();
        _guard = null;
        _gate.Dispose();
    }
}
