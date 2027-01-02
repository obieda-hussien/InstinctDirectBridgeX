using System.Diagnostics;
using System.Net.Http;
using System.Security.Cryptography;
using Bridge.Core.Configuration;
using Microsoft.Extensions.Logging;

namespace Bridge.Mcp.Core;

/// <summary>
/// The Rust core as the host runs it: a child process the host starts, waits for, and stops with itself.
///
/// Both cores ship in one installer, so "the core is down" is a state the host creates rather than a mystery the owner
/// meets as a failed message. That is the whole reason this exists: the host starts the core at boot with a token it
/// generated and a port it picked, waits for `/core/health`, and only then serves chat through it. When the core cannot
/// be started - a dashboard-only build has no core binary beside it - the host says so once and keeps serving the
/// conversation itself, which is the honest default rather than a broken door.
///
/// The token is generated here and never written to a config file: it lives in this process, in the child's environment,
/// and in nothing that survives a restart.
/// </summary>
public sealed class CoreProcess : IDisposable
{
    private readonly Process? _process;
    private readonly Bridge.Mcp.Runtime.ChildProcessGuard? _guard;
    private readonly ILogger _logger;
    private int _stopped;

    public CoreOptions Options { get; }

    /// <summary>Whether the core answered its health line and is being used.</summary>
    public bool IsRunning { get; }

    /// <summary>Why the core is not running, when it is not. Empty when it is.</summary>
    public string NotStarted { get; }

    /// <summary>
    /// Raised once, with the exit code, when a core this host started goes away. The tunnel client is the core's child, so
    /// this is the moment the machine stops being reachable from the internet - and the moment no surface may keep
    /// offering the address it had.
    /// </summary>
    public event Action<int?>? Exited;

    /// <summary>Raises the exit to whoever is listening. Called from the one place that sees the process go.</summary>
    private void RaiseExited(int? code)
    {
        try { Exited?.Invoke(code); } catch (Exception) { /* a subscriber that throws must not take the host down */ }
    }

    private CoreProcess(Process? process, CoreOptions options, bool running, string notStarted, ILogger logger,
        Bridge.Mcp.Runtime.ChildProcessGuard? guard = null)
    {
        _process = process;
        _guard = guard;
        Options = options;
        IsRunning = running;
        NotStarted = notStarted;
        _logger = logger;
    }

    /// <summary>
    /// A core the host did not start: the config names a door, so the host uses it as given. This is the shape a test
    /// harness and a hand-run core both take, and the reason the host does not overwrite a configured door with one it
    /// failed to start itself.
    /// </summary>
    public static CoreProcess External(CoreOptions options, ILogger logger) =>
        new(null, options, options.IsConfigured, "", logger);

    /// <summary>Where the core binary sits in an installed bridge: beside the host that starts it.</summary>
    public static string DefaultBinaryPath()
    {
        // A path named in the environment wins: the CI job that builds the core puts it somewhere the tests can find,
        // and a developer running a debug build does the same. Otherwise it is the installed layout, beside the host.
        var named = Environment.GetEnvironmentVariable("BRIDGE_CORE_BINARY");
        if (!string.IsNullOrWhiteSpace(named)) return named!;
        return Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "bridge-core.exe" : "bridge-core");
    }

    /// <summary>
    /// Starts the core and waits for its health line. Never throws for a missing binary, a port that will not open or a
    /// child that dies at once: each of those is a sentence and a host that carries on.
    /// </summary>
    public static CoreProcess Start(BridgeOptions options, ILogger logger, string? adminToken = null, string? binary = null, int healthSeconds = 8)
    {
        var path = binary ?? DefaultBinaryPath();
        var disabled = new CoreOptions();
        if (!File.Exists(path))
        {
            var sentence = "the Rust core binary is not beside the host (looked for " + path + ")";
            logger.LogWarning("{Sentence}: the host is serving the conversation itself", sentence);
            return new CoreProcess(null, disabled, false, sentence, logger);
        }

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        // A free port is free until the next process takes it. The core exits at once when it cannot listen, so a start
        // that fails that way is retried on another port rather than reported as a core that will not run - the race is
        // real on a machine running two bridges, and a retry is cheaper than a sentence that blames the wrong thing.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
        var port = BridgeConfigLoader.FreePort((options.Core.Port <= 0 ? 8799 : options.Core.Port) + (attempt - 1) * 7,
            new[] { options.Server.Port, options.Tunnel.OriginPort, options.Mobile.LanPort });

        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        start.Environment["BRIDGE_CORE_TOKEN"] = token;
        // The admin door's key is the dashboard's token, which the host already owns. Handing the same value to the core
        // means the secret has one owner and one store: the core never reads the DPAPI blob it would otherwise have to be
        // taught to open, and rotating the token in the host is enough.
        if (!string.IsNullOrWhiteSpace(adminToken)) start.Environment["BRIDGE_CORE_ADMIN_TOKEN"] = adminToken;
        start.Environment["BRIDGE_CORE_PORT"] = port.ToString();
        // The product's version, so a tool that answers "which version is this bridge" answers with the one the owner
        // installed rather than the version of the Rust crate, which is 0.1.0 and always will be.
        start.Environment["BRIDGE_CORE_VERSION"] =
            System.Reflection.Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
        start.Environment["BRIDGE_CORE_DATA"] = options.DataDirectory;

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("the process did not start");
        }
        catch (Exception exception)
        {
            var sentence = "the Rust core could not be started: " + exception.GetType().Name + ": " + exception.Message;
            logger.LogWarning("{Sentence}: the host is serving the conversation itself", sentence);
            return new CoreProcess(null, disabled, false, sentence, logger);
        }

        // A child whose output nobody reads blocks on a full pipe, and a core that stops writing its own log is a core
        // that looks hung. Its lines go to the host's log, where the owner's support bundle already looks.
        process.OutputDataReceived += (_, line) => { if (!string.IsNullOrWhiteSpace(line.Data)) logger.LogInformation("core: {Line}", line.Data); };
        process.ErrorDataReceived += (_, line) => { if (!string.IsNullOrWhiteSpace(line.Data)) logger.LogWarning("core: {Line}", line.Data); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        // A core that dies is the cause of every call after it, and until now nothing said so: the next phone page simply
        // failed with "the Rust core is not answering" and the reason was nowhere. This logs the exit and its code once,
        // as a warning, so the next failure of that kind explains itself instead of being re-diagnosed from scratch.
        process.EnableRaisingEvents = true;
        // This factory is static and the event belongs to the instance it is about to build, so the handler reaches the
        // instance through this slot. A core that dies before the slot is filled is one the health check below refuses,
        // and then nothing is running to report: the "not running" answer is already the right one.
        CoreProcess? created = null;
        process.Exited += (_, _) =>
        {
            int? code = null;
            try { code = process.ExitCode; } catch (Exception) { /* already gone */ }
            logger.LogWarning("The Rust core exited (code {Code}); calls that need it will say it is not answering", code);
            // Anything the core was running went with it. The tunnel client is its child and is killed by the kernel when
            // the core's job closes, so a core that has exited is a machine that is off the internet - and the surfaces
            // that offer a public address read this rather than a cached "running" that nothing can vouch for.
            created?.RaiseExited(code);
        };

        // The kernel owns the child's lifetime, not this code: a host that is killed from Task Manager, or crashes, never
        // runs a shutdown, and a core left behind holds a port and the conversation's database open. The same guard the
        // tunnel client uses, for the same reason. The installer's own test found this: it kills the host and asserts
        // nothing from the install directory survives.
        var guard = Bridge.Mcp.Runtime.ChildProcessGuard.Create();
        guard.Attach(process);

        var url = "http://127.0.0.1:" + port;
        if (Healthy(url, token, process, healthSeconds))
        {
            logger.LogInformation("The Rust core is answering on {Url} (pid {Pid})", url, process.Id);
            created = new CoreProcess(process, new CoreOptions
            {
                Enabled = true, Url = url, Token = token, Port = port
            }, true, "", logger, guard);
            return created;
        }

        var exitCode = process.HasExited ? process.ExitCode : (int?)null;
        var exit = exitCode is null ? "" : " (it exited with code " + exitCode + ")";
        var reason = "the Rust core did not answer on " + url + " within " + healthSeconds + " seconds" + exit;
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { /* it is already gone */ }
        guard.Dispose();
        // Exit code 1 from this core means it could not listen: the port was taken between the probe and the bind. That
        // is worth another port. Anything else - a missing data directory, a journal it cannot open - is not.
        if (exitCode == 1 && attempt < 3)
        {
            logger.LogWarning("The Rust core could not listen on {Url}; trying another port", url);
            continue;
        }
        logger.LogWarning("{Reason}: the host is serving the conversation itself", reason);
        return new CoreProcess(process, disabled, false, reason, logger);
        }
        // Unreachable: the loop either returns a running core or the sentence above.
        return new CoreProcess(null, disabled, false, "the Rust core could not be started", logger);
    }

    private static bool Healthy(string url, string token, Process process, int seconds)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (process.HasExited) return false;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url + "/core/health");
                request.Headers.Add("X-Bridge-Core-Token", token);
                using var response = http.Send(request);
                if (response.IsSuccessStatusCode) return true;
            }
            catch (Exception) { /* not listening yet */ }
            Thread.Sleep(100);
        }
        return false;
    }

    /// <summary>Stops the core with the host. Idempotent: the host's shutdown and a test's dispose both call it.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 1) return;
        if (_process is null) return;
        try
        {
            if (!_process.HasExited)
            {
                _logger.LogInformation("Stopping the Rust core (pid {Pid})", _process.Id);
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(3000);
            }
        }
        catch (Exception) { /* the host is going away; a core that is already gone is the outcome wanted */ }
        finally
        {
            // Closing the job is the second half: anything the core started goes with it.
            _guard?.Dispose();
            _process.Dispose();
        }
    }
}
