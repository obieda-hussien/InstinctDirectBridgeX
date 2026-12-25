using System.ComponentModel;
using System.Net;
using System.Net.Sockets;
using System.Diagnostics;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Domain;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Security;
using Bridge.Mcp.Runtime;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Bridge.Mcp.Omni;

/// <summary>The one line the sidecar prints on stdout once its listener is up.</summary>
public sealed record OmniHello(
    string PeerId,
    string Fingerprint,
    int Port,
    int ProtocolVersion,
    IReadOnlyList<string> Capabilities);

/// <summary>
/// Parses that line. Kept separate and pure so the contract can be tested without a JVM on the machine.
/// Anything that is not a hello object returns null rather than throwing: a sidecar that prints garbage
/// must leave the bridge running, not take it down.
/// </summary>
public static class OmniHelloParser
{
    public static OmniHello? TryParse(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        try
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("kind", out var kind) || kind.ValueKind != JsonValueKind.String) return null;
            if (!string.Equals(kind.GetString(), "hello", StringComparison.Ordinal)) return null;
            if (!root.TryGetProperty("fingerprint", out var fingerprint) || fingerprint.ValueKind != JsonValueKind.String)
                return null;

            var capabilities = new List<string>();
            if (root.TryGetProperty("capabilities", out var caps) && caps.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in caps.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name)
                        capabilities.Add(name);
                }
            }

            return new OmniHello(
                PeerId: root.TryGetProperty("peerId", out var peer) && peer.ValueKind == JsonValueKind.String
                    ? peer.GetString() ?? "" : "",
                Fingerprint: fingerprint.GetString() ?? "",
                Port: root.TryGetProperty("port", out var port) && port.TryGetInt32(out var portValue) ? portValue : 0,
                ProtocolVersion: root.TryGetProperty("protocolVersion", out var version) && version.TryGetInt32(out var versionValue)
                    ? versionValue : 0,
                Capabilities: capabilities);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>
/// What the dashboard shows about the OmniLink peer. "unavailable" is a normal state: the bridge works
/// without OmniLink and says so, naming the reason, instead of hiding the feature or failing to start.
/// </summary>
public sealed record OmniSidecarState(
    string Status,
    string? PeerId,
    string? Fingerprint,
    int? Port,
    int? ProtocolVersion,
    IReadOnlyList<string> Capabilities,
    string? Reason)
{
    public static OmniSidecarState Unavailable(string reason) =>
        new("unavailable", null, null, null, null, Array.Empty<string>(), reason);

    public static OmniSidecarState Starting() =>
        new("starting", null, null, null, null, Array.Empty<string>(), null);

    public static OmniSidecarState Running(OmniHello hello) =>
        new("running", hello.PeerId, hello.Fingerprint, hello.Port, hello.ProtocolVersion, hello.Capabilities, null);
}

/// <summary>
/// Owns the OmniLink sidecar process: starts it, reads the hello line, keeps the last state, and stops it.
///
/// Two rules this exists to enforce:
///  - the bridge never fails to start because of OmniLink, so every failure here is a state, not an
///    exception that reaches the host;
///  - the sidecar listens on loopback unless the owner explicitly opens it, because a LAN listener is a
///    new inbound port on his machine and that is his decision, not a default.
/// </summary>
public sealed class OmniSidecarHost : BackgroundService
{
    private const int HelloTimeoutSeconds = 30;

    private readonly BridgeOptions _options;
    private readonly ILogger<OmniSidecarHost> _log;
    private readonly ConfirmationGate? _confirmations;
    private readonly AuditJournal? _audit;
    private Process? _process;
    private ChildProcessGuard? _guard;
    private volatile OmniSidecarState _state = OmniSidecarState.Starting();

    public OmniSidecarHost(BridgeOptions options, ILogger<OmniSidecarHost> log,
        ConfirmationGate? confirmations = null, AuditJournal? audit = null)
    {
        _options = options;
        _log = log;
        _confirmations = confirmations;
        _audit = audit;
    }

    public OmniSidecarState State => _state;

    /// <summary>
    /// Ends a live peer session, now, without touching the pin.
    ///
    /// Removing a pin answers "may this key connect again"; this answers "stop talking to it right now". The
    /// two are separate on purpose: a phone that is paired and sitting on the sofa should not have to be
    /// unpaired to be silenced, and un-pairing it to end one session loses the pairing.
    /// </summary>
    public bool Disconnect(string? peer, out string error)
    {
        error = "";
        var process = _process;
        if (process is null || !string.Equals(_state.Status, "running", StringComparison.OrdinalIgnoreCase))
        {
            error = "the OmniLink peer is not running";
            return false;
        }
        var wanted = (peer ?? "").Trim();
        if (wanted.Length == 0)
        {
            error = "a disconnect names the peer to end";
            return false;
        }
        try
        {
            var frame = "{\"kind\":\"control\",\"op\":\"disconnect\",\"peer\":" +
                System.Text.Json.JsonSerializer.Serialize(wanted) + "}";
            process.StandardInput.WriteLine(frame);
            process.StandardInput.Flush();
            return true;
        }
        catch (Exception failure)
        {
            error = "the peer could not be told: " + failure.Message;
            return false;
        }
    }

    /// <summary>Where the sidecar jar is expected. Env override first so a test or a probe can point at it.</summary>
    public static string JarPath() =>
        Environment.GetEnvironmentVariable("BRIDGE_OMNI_JAR") is { Length: > 0 } configured
            ? configured
            : Path.Combine(AppContext.BaseDirectory, "omni", "omni-sidecar.jar");

    /// <summary>
    /// The bundled runtime first, then an explicit override, then JAVA_HOME. The order is deliberate: a
    /// shipped runtime is a version we built and tested with this jar, and a Java the user happens to have
    /// installed is not.
    /// </summary>
    public static string JavaPath()
    {
        var bundled = Path.Combine(AppContext.BaseDirectory, "omni", "omni-runtime", "bin", "java.exe");
        if (File.Exists(bundled)) return bundled;

        if (Environment.GetEnvironmentVariable("BRIDGE_OMNI_JAVA") is { Length: > 0 } configured) return configured;

        return Path.Combine(Environment.GetEnvironmentVariable("JAVA_HOME") ?? "", "bin", "java.exe");
    }

    public static string BindAddress() =>
        Environment.GetEnvironmentVariable("BRIDGE_OMNI_BIND") is { Length: > 0 } configured ? configured : "127.0.0.1";

    public static int Port() =>
        int.TryParse(Environment.GetEnvironmentVariable("BRIDGE_OMNI_PORT"), out var port) && port is > 0 and < 65536
            ? port
            : 49371;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var jar = JarPath();
        if (!File.Exists(jar))
        {
            _state = OmniSidecarState.Unavailable("the OmniLink sidecar is not installed");
            _log.LogInformation("OmniLink: sidecar jar missing at {Jar}", jar);
            return;
        }

        var java = JavaPath();
        if (!File.Exists(java))
        {
            _state = OmniSidecarState.Unavailable(
                "the OmniLink sidecar needs a Java runtime and this install has none");
            _log.LogInformation("OmniLink: {Reason}", _state.Reason);
            return;
        }

        // Opening a LAN listener is the owner's decision, so it is opt-in, and the interface it binds to
        // is checked rather than trusted: never a wildcard, never a public address.
        var bind = BindAddress();
        if (!TryValidateBind(bind, out var bindError))
        {
            _state = OmniSidecarState.Unavailable(bindError);
            _log.LogWarning("OmniLink: {Reason}", _state.Reason);
            return;
        }

        var dataDirectory = Path.Combine(_options.DataDirectory, "omni");
        Directory.CreateDirectory(dataDirectory);

        var startInfo = new ProcessStartInfo
        {
            FileName = java,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-jar");
        startInfo.ArgumentList.Add(jar);
        startInfo.ArgumentList.Add("--data");
        startInfo.ArgumentList.Add(dataDirectory);
        // The identity comes over this pipe, not out of a file next to it.
        startInfo.ArgumentList.Add("--identity-stdin");
        startInfo.ArgumentList.Add("--catalog-stdin");
        startInfo.ArgumentList.Add("--bind");
        startInfo.ArgumentList.Add(bind);
        startInfo.ArgumentList.Add("--port");
        startInfo.ArgumentList.Add(Port().ToString());

        // Off Windows there is no DPAPI, so the sidecar keeps the key in the SDK's encrypted store. The path
        // is an argument and the passphrase stays in the environment: a command line is readable by every
        // process on the machine, and this is the one secret the sidecar needs.
        if (!OmniIdentityVault.Available && OmniIdentityVault.StoreKind == "sdk-encrypted")
        {
            startInfo.ArgumentList.Add("--identity-store");
            startInfo.ArgumentList.Add(OmniIdentityVault.PortablePath(dataDirectory));
            startInfo.Environment[OmniIdentityVault.PortablePassphraseVariable] =
                Environment.GetEnvironmentVariable(OmniIdentityVault.PortablePassphraseVariable) ?? "";
        }

        try
        {
            _process = Process.Start(startInfo);
        }
        catch (Win32Exception error)
        {
            _state = OmniSidecarState.Unavailable("the OmniLink sidecar could not start: " + error.Message);
            _log.LogWarning("OmniLink: {Reason}", _state.Reason);
            return;
        }

        if (_process is null)
        {
            _state = OmniSidecarState.Unavailable("the OmniLink sidecar process did not start");
            return;
        }

        // Held in a local from here on: the field can be cleared by Stop() at any moment, and everything
        // below is about this one process.
        var process = _process;
        _log.LogInformation("OmniLink: sidecar started (pid {Pid})", process.Id);

        // The key crosses the process boundary on a pipe: the host unseals it here, the sidecar holds it in
        // memory, and neither side writes it as text. An empty line means "you make one", and the sidecar
        // answers with the new identity on stdout so this side can seal it and keep it.
        try
        {
            var stored = OmniIdentityVault.Load(dataDirectory);
            process.StandardInput.WriteLine(stored ?? "");
            // Second line: what this machine can actually do, built from the same catalogue the MCP surface
            // serves, so the phone never has to be told out of band and cannot drift from the truth.
            process.StandardInput.WriteLine(OmniCapabilityCatalog.BuildJson());
            process.StandardInput.Flush();
        }
        catch (Exception error)
        {
            _log.LogWarning("OmniLink: handing the identity to the sidecar failed: {Message}", error.Message);
        }

        // Windows: the kernel kills the sidecar if this process dies, the same guarantee the tunnel client
        // already has. Without it a crash, a Task Manager kill or a taskkill leaves a java process running
        // out of omni\omni-runtime, which holds the install directory open: the uninstaller then cannot
        // remove it, and the machine keeps a listener with nothing on screen to turn it off. StopAsync
        // only covers a polite exit.
        _guard?.Dispose();
        _guard = ChildProcessGuard.Create();
        var guarded = _guard.Active && _guard.Attach(process);
        _log.LogInformation("OmniLink: sidecar crash guard {Guard}", guarded ? "active" : "inactive");
        _ = Task.Run(() => DrainStandardError(process), CancellationToken.None);

        var (helloLine, generatedIdentity) = await ReadStartupAsync(process, stoppingToken).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(generatedIdentity))
        {
            // A first run: the sidecar made the key, and this is the only moment it exists in the clear.
            var sealedOk = OmniIdentityVault.Store(dataDirectory, generatedIdentity);
            _log.LogInformation("OmniLink: a new identity was made and {State}",
                sealedOk ? "sealed for this user" : "not persisted on this platform");
        }
        var hello = OmniHelloParser.TryParse(helloLine);
        if (hello is null)
        {
            _state = OmniSidecarState.Unavailable("the OmniLink sidecar started but never reported a usable identity");
            _log.LogWarning("OmniLink: {Reason}", _state.Reason);
            Stop();
            return;
        }

        _state = OmniSidecarState.Running(hello);
        _log.LogInformation("OmniLink: listening on {Bind}:{Port} as {Peer} (fingerprint {Fingerprint})",
            BindAddress(), hello.Port, hello.PeerId, Shorten(hello.Fingerprint));

        // From here on the pipe carries transfer frames: the sidecar owns the transport and the host owns the
        // policy, so a file arriving is four frames. Started only after the hello has been read, so this can
        // never be the thing that swallows the startup line - that mistake is what 1.8.0 shipped.
        if (_confirmations is not null)
            _ = Task.Run(() => PumpTransfers(process, dataDirectory, stoppingToken), CancellationToken.None);

        try
        {
            await process.WaitForExitAsync(stoppingToken).ConfigureAwait(false);
            _state = OmniSidecarState.Unavailable("the OmniLink sidecar stopped");
            _log.LogWarning("OmniLink: sidecar exited with code {Code}", process.ExitCode);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        Stop();
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    private void Stop()
    {
        try
        {
            if (_process is { HasExited: false }) _process.Kill(entireProcessTree: true);
        }
        catch (Exception error)
        {
            _log.LogDebug(error, "OmniLink: stopping the sidecar failed");
        }
        finally
        {
            _process?.Dispose();
            _process = null;
            // Closing the job is the second kill: a sidecar still in it goes now, whatever killed us.
            _guard?.Dispose();
            _guard = null;
        }
    }

    /// <summary>
    /// Reads the sidecar's startup lines until the hello. An identity line can arrive first (a first run,
    /// where the sidecar made the key), and it is taken out here rather than logged: the one line on this
    /// pipe that must not reach a log file is the one carrying the private key.
    /// </summary>
    private static async Task<(string? Hello, string? Identity)> ReadStartupAsync(Process process, CancellationToken stoppingToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(HelloTimeoutSeconds));
        string? identity = null;
        try
        {
            for (var line = 0; line < 5; line++)
            {
                var text = await process.StandardOutput.ReadLineAsync(timeout.Token).ConfigureAwait(false);
                if (text is null) return (null, identity);
                if (OmniHelloParser.TryParse(text) is not null) return (text, identity);
                var candidate = OmniIdentityLine.TryParse(text);
                if (candidate is not null) identity = candidate;
            }
            return (null, identity);
        }
        catch (OperationCanceledException)
        {
            return (null, identity);
        }
    }

    /// <summary>
    /// Answers the sidecar's transfer frames until the process goes away.
    ///
    /// Every failure here is contained: a frame the host cannot read is a refusal written back, and a broken
    /// pipe ends the pump. The bridge must never fail to start, or stop working, because a file transfer went
    /// wrong - and it must never take the sidecar's stdout away from anything else that reads it.
    /// </summary>
    private async Task PumpTransfers(Process process, string dataDirectory, CancellationToken stoppingToken)
    {
        try
        {
            var policy = new FileInboxPolicy
            {
                InboxDirectory = Path.Combine(dataDirectory, "..", "inbox")
            };
            // Abandoned staged transfers are disk that belongs to nobody: the sweep runs once at startup, so a
            // machine that was off for a week does not keep a half-file for ever.
            var pruned = FileInbox.PruneStaging(policy, DateTimeOffset.UtcNow);
            if (pruned > 0) _log.LogInformation("OmniLink: dropped {Count} abandoned transfer(s)", pruned);

            var bridge = new OmniTransferBridge(policy, new OmniTransferApprovals(_confirmations!), (tool, target, detail) =>
                _audit?.Record("omni", "transfer", "allowed", toolName: tool, target: target, detail: detail));

            while (!stoppingToken.IsCancellationRequested)
            {
                var line = await process.StandardOutput.ReadLineAsync(stoppingToken).ConfigureAwait(false);
                if (line is null) return;
                // A screenshot is a second kind of request on the same pipe: the approval already happened
                // in the gate, so what is left is taking the picture and saying where it is.
                var capture = OmniScreenCapture.LooksLikeCaptureFrame(line);
                if (!capture && !OmniTransferBridge.LooksLikeTransferFrame(line)) continue;

                var reply = capture ? OmniScreenCapture.Handle(line) : bridge.Handle(line);
                if (capture && reply.Contains("\"ok\":true", StringComparison.Ordinal))
                    _audit?.Record("omni", "screen", "captured", toolName: "omni.screen.capture",
                        target: OmniScreenCapture.ScreenshotsDirectory(), detail: "the owner approved one screenshot");
                await process.StandardInput.WriteLineAsync(reply).ConfigureAwait(false);
                await process.StandardInput.FlushAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception error)
        {
            _log.LogDebug(error, "OmniLink: the transfer pump stopped; transfers will be refused until a restart");
        }
    }

    private void DrainStandardError(Process process)
    {
        try
        {
            while (process.StandardError.ReadLine() is { } line)
                _log.LogDebug("OmniLink sidecar: {Line}", line);
        }
        catch (Exception)
        {
            // The pipe closes when the process dies; nothing to report.
        }
    }

    /// <summary>
    /// A bind address is acceptable only if it is loopback or a private address on this machine.
    /// Wildcards are refused outright, and so is any address that is public, because either one turns the
    /// bridge into something reachable that the owner did not choose.
    /// </summary>
    public static bool TryValidateBind(string value, out string error)
    {
        error = "";
        if (string.IsNullOrWhiteSpace(value))
        {
            error = "no bind address was configured for OmniLink";
            return false;
        }

        if (value is "0.0.0.0" or "::" or "*" or "+")
        {
            error = "OmniLink refuses to bind every interface; name the private address it should listen on";
            return false;
        }

        if (!IPAddress.TryParse(value, out var address))
        {
            error = "OmniLink bind address '" + value + "' is not an IP address";
            return false;
        }

        if (IPAddress.IsLoopback(address)) return true;

        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var octets = address.GetAddressBytes();
            var isPrivate = octets[0] == 10
                || (octets[0] == 172 && octets[1] >= 16 && octets[1] <= 31)
                || (octets[0] == 192 && octets[1] == 168)
                || (octets[0] == 169 && octets[1] == 254);
            if (isPrivate) return true;
        }
        else if (address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal)
        {
            return true;
        }

        error = "OmniLink will not listen on " + value + ": that is not a private address on this machine";
        return false;
    }

    private static string Shorten(string fingerprint) =>
        fingerprint.Length <= 16 ? fingerprint : fingerprint.Substring(0, 16) + "...";
}
