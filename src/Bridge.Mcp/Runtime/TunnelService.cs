using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Bridge.Core.Configuration;
using Bridge.Core.Logging;
using Bridge.Core.Security;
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
        lock (_gate) { _running = true; _url = url; _startedAt = DateTimeOffset.UtcNow; _lastError = null; }
    }

    public void MarkStopped(string? error = null)
    {
        lock (_gate) { _running = false; _url = null; _startedAt = null; _lastError = error; }
    }

    public void MarkError(string error)
    {
        lock (_gate) { _running = false; _url = null; _startedAt = null; _lastError = error; }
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
    private static readonly Regex UrlPattern = new(@"https://[a-z0-9-]+\.trycloudflare\.com", RegexOptions.Compiled);

    private readonly BridgeOptions _options;
    private readonly TunnelState _state;
    private readonly AuditJournal _audit;
    private readonly ILogger<TunnelService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private ChildProcessGuard? _guard;

    public TunnelService(BridgeOptions options, TunnelState state, AuditJournal audit, ILogger<TunnelService> logger)
    {
        _options = options;
        _state = state;
        _audit = audit;
        _logger = logger;
    }

    public async Task<(bool Ok, string? Url, string? Error)> StartAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_process is { HasExited: false } && _state.IsRunning)
                return (true, _state.PublicUrl, null);

            var client = ResolveClient();
            if (client is null)
                return Fail("the tunnel client was not found next to the bridge (expected cloudflared.exe)");

            var certificate = CertificateStore.Ensure(BridgePaths.CertificateDirectory(_options.DataDirectory));
            var pem = CertificateStore.EnsurePem(BridgePaths.CertificateDirectory(_options.DataDirectory), certificate);
            var scheme = _options.Server.RequireHttps ? "https" : "http";
            // The tunnel points at a separate loopback port, not at the main one. That port refuses the
            // admin API outright, so a public visitor cannot reach the dashboard token surface at all.
            var origin = scheme + "://127.0.0.1:" + _options.Tunnel.OriginPort;

            var arguments = new StringBuilder();
            arguments.Append("tunnel --url ").Append(origin);
            arguments.Append(" --no-autoupdate");
            if (_options.Server.RequireHttps) arguments.Append(" --origin-ca-pool \"").Append(pem).Append('"');
            if (!string.IsNullOrWhiteSpace(_options.Tunnel.ExtraArguments)) arguments.Append(' ').Append(_options.Tunnel.ExtraArguments);

            var info = new ProcessStartInfo(client, arguments.ToString())
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            var process = new Process { StartInfo = info, EnableRaisingEvents = true };
            var url = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

            void ReadLine(string? line)
            {
                if (line is null) return;
                _logger.LogInformation("tunnel: {Line}", line);
                var match = UrlPattern.Match(line);
                if (match.Success) url.TrySetResult(match.Value);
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
            if (_guard.Active && !_guard.Attach(process))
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
            _audit.Record("dashboard", "tunnel", "started", target: publicUrl, detail: "the machine is reachable from the internet");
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
            var url = _state.PublicUrl;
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

            _guard?.Dispose();
            _guard = null;
            _state.MarkStopped();
            _audit.Record("dashboard", "tunnel", "stopped", target: url ?? "", detail: "the public address was released");

            if (url is not null)
            {
                var stillUp = await ProbeAsync(url, ct);
                if (stillUp)
                {
                    _state.MarkError("the tunnel process stopped but " + url + " still answers; treat the machine as exposed");
                    return (false, "the public address still answers after the tunnel stopped");
                }
            }
            return (true, null);
        }
        finally { _gate.Release(); }
    }

    private static async Task<bool> ProbeAsync(string url, CancellationToken ct)
    {
        try
        {
            // Certificate validation is not skipped anywhere in this product, including this probe.
            // "Still up" means the bridge itself answered: a 2xx /health carrying the bridge's own JSON.
            // A dead quick tunnel does not stop resolving - Cloudflare's edge keeps the hostname and
            // serves an error page (502/530) - so a non-2xx or a body that is not the bridge's health
            // payload means nothing is reachable through that address any more.
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            using var response = await client.GetAsync(url + "/health", ct);
            if (!response.IsSuccessStatusCode) return false;
            var body = await response.Content.ReadAsStringAsync(ct);
            return body.Contains("\"status\":\"ok\"", StringComparison.Ordinal);
        }
        catch (HttpRequestException error) when (error.InnerException is System.Security.Authentication.AuthenticationException)
        {
            return true;
        }
        catch { return false; }
    }

    private (bool Ok, string? Url, string? Error) Fail(string message)
    {
        _state.MarkError(message);
        _audit.Record("dashboard", "tunnel", "failed", detail: message);
        _logger.LogWarning("tunnel start failed: {Message}", message);
        return (false, null, message);
    }

    /// <summary>Whether a tunnel client binary was found where the host expects it.</summary>
    public bool ClientAvailable => ResolveClient() is not null;

    private string? ResolveClient()
    {
        if (!string.IsNullOrWhiteSpace(_options.Tunnel.ClientPath) && File.Exists(_options.Tunnel.ClientPath))
            return _options.Tunnel.ClientPath;
        foreach (var name in new[] { "cloudflared.exe", "cloudflared" })
        {
            var candidate = Path.Combine(AppContext.BaseDirectory, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(CancellationToken.None); } catch { /* shutdown */ }
        _guard?.Dispose();
        _guard = null;
        _gate.Dispose();
    }
}
