using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using Bridge.Core.Configuration;
using Bridge.Core.Security;
using Bridge.Engines;

namespace Bridge.Desktop;

/// <summary>
/// Parent side of elevated execution: launches the UAC helper with a consent prompt, hands it a
/// one-shot secret through a user-only file, then talks to it over the ACL-restricted pipe.
/// The helper is started lazily and reused until it stops answering.
/// </summary>
public sealed class ElevationService : IElevationService, IAsyncDisposable
{
    private readonly BridgeOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private ElevatedClient? _client;

    public ElevationService(BridgeOptions options) => _options = options;

    public bool IsAvailable => OperatingSystem.IsWindows();

    public async Task<ElevatedResponse> PingAsync(CancellationToken ct)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        return await client.SendAsync(new ElevatedRequest { Op = "ping" }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);
    }

    public async Task<ShellResult> RunShellAsync(ShellRequest request, CancellationToken ct)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds ?? _options.Execution.DefaultTimeoutSeconds, 1, 86_400) + 30);
        var response = await client.SendAsync(new ElevatedRequest
        {
            Op = "shell",
            Command = request.Command,
            Shell = request.Shell,
            WorkingDirectory = request.WorkingDirectory,
            TimeoutSeconds = request.TimeoutSeconds ?? _options.Execution.DefaultTimeoutSeconds
        }, timeout, ct).ConfigureAwait(false);

        if (!response.Ok && response.Code is not null)
            throw new BridgeToolException("elevation." + response.Code, response.Error ?? "the elevated helper refused the request");

        return new ShellResult(
            response.ExitCode ?? -1,
            response.Stdout ?? "",
            response.Stderr ?? "",
            0,
            response.TimedOut,
            false,
            "elevated",
            request.WorkingDirectory ?? "");
    }

    public async Task<int> StartProcessAsync(string fileName, string? arguments, string? workingDirectory, CancellationToken ct)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        var response = await client.SendAsync(new ElevatedRequest
        {
            Op = "start_process",
            FileName = fileName,
            Arguments = arguments,
            WorkingDirectory = workingDirectory
        }, TimeSpan.FromSeconds(60), ct).ConfigureAwait(false);

        if (!response.Ok)
            throw new BridgeToolException("elevation." + (response.Code ?? "start_failed"), response.Error ?? "the elevated helper could not start the process");
        return response.Pid ?? 0;
    }

    public async Task SetMachineEnvironmentAsync(string name, string? value, CancellationToken ct)
    {
        var client = await EnsureClientAsync(ct).ConfigureAwait(false);
        var response = await client.SendAsync(new ElevatedRequest
        {
            Op = "set_env_machine",
            Name = name,
            Value = value
        }, TimeSpan.FromSeconds(30), ct).ConfigureAwait(false);

        if (!response.Ok)
            throw new BridgeToolException("elevation." + (response.Code ?? "set_env_failed"), response.Error ?? "the elevated helper refused the change");
    }

    private async Task<ElevatedClient> EnsureClientAsync(CancellationToken ct)
    {
        if (!IsAvailable)
            throw new BridgeToolException("elevation.windows_only", "elevation is only available on Windows");

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null)
            {
                try
                {
                    var probe = await _client.SendAsync(new ElevatedRequest { Op = "ping" }, TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                    if (probe.Ok) return _client;
                }
                catch
                {
                    // The helper stopped answering; fall through and start a fresh one.
                }
                await _client.DisposeAsync().ConfigureAwait(false);
                _client = null;
            }

            _client = await LaunchAndConnectAsync(ct).ConfigureAwait(false);
            return _client;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<ElevatedClient> LaunchAndConnectAsync(CancellationToken ct)
    {
        var helper = FindHelper();
        if (helper is null)
            throw new BridgeToolException("elevation.helper_missing",
                "Bridge.Elevated.exe was not found next to the bridge host; reinstall the bridge");

        var pipeName = "InstinctBridgeX-" + Guid.NewGuid().ToString("N");
        var secret = ElevatedProtocol.NewSecret();
        var secretFile = Path.Combine(_options.DataDirectory, "elevated-" + Guid.NewGuid().ToString("N") + ".secret");
        Directory.CreateDirectory(_options.DataDirectory);
        File.WriteAllText(secretFile, secret);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(secretFile, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
        }

        var psi = new ProcessStartInfo(helper)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = "--pipe \"" + pipeName + "\" --secret-file \"" + secretFile + "\""
        };

        try
        {
            using var process = Process.Start(psi);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            TryDelete(secretFile);
            throw new BridgeToolException("elevation.declined", "the UAC consent prompt was declined on the machine");
        }
        catch (Exception ex)
        {
            TryDelete(secretFile);
            throw new BridgeToolException("elevation.launch_failed", ex.Message);
        }

        try
        {
            return await ElevatedClient.ConnectAsync(pipeName, secret, TimeSpan.FromSeconds(120), ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            TryDelete(secretFile);
            throw new BridgeToolException("elevation.connect_failed",
                "the elevated helper did not answer within two minutes: " + ex.Message);
        }
    }

    private static string? FindHelper()
    {
        var directory = AppContext.BaseDirectory;
        foreach (var name in new[] { "Bridge.Elevated.exe", "Bridge.Elevated" })
        {
            var candidate = Path.Combine(directory, name);
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client is not null) await _client.DisposeAsync().ConfigureAwait(false);
        _gate.Dispose();
    }
}
