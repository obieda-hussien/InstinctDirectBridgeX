using System.Diagnostics;
using System.Text;
using Bridge.Core.Configuration;

namespace Bridge.Engines;

public interface IShellEngine
{
    Task<ShellResult> RunAsync(ShellRequest request, CancellationToken cancellationToken);
}

/// <summary>Runs a command line through a real shell and captures bounded stdout/stderr with a hard timeout.</summary>
public sealed class ShellEngine : IShellEngine
{
    private readonly ExecutionOptions _options;

    public ShellEngine(ExecutionOptions options) => _options = options;

    public async Task<ShellResult> RunAsync(ShellRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Command))
            throw new BridgeToolException("shell.empty_command", "command must not be empty");

        var (shellPath, shellArgs) = ResolveShell(request.Shell);
        var workingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Environment.CurrentDirectory
            : Path.GetFullPath(request.WorkingDirectory);
        if (!Directory.Exists(workingDirectory))
            throw new BridgeToolException("shell.bad_working_directory", "working directory does not exist: " + workingDirectory);

        var timeoutSeconds = Math.Clamp(request.TimeoutSeconds ?? _options.DefaultTimeoutSeconds, 1, 86_400);
        var maxOutput = Math.Max(1024, request.MaxOutputBytes ?? _options.MaxOutputBytes);

        var psi = new ProcessStartInfo(shellPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var argument in shellArgs) psi.ArgumentList.Add(argument);
        psi.ArgumentList.Add(request.Command);
        if (request.Environment is not null)
            foreach (var (key, value) in request.Environment) psi.Environment[key] = value;

        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start())
                throw new BridgeToolException("shell.start_failed", "the shell process did not start");
        }
        catch (Exception ex) when (ex is not BridgeToolException)
        {
            throw new BridgeToolException("shell.start_failed", ex.Message);
        }

        try { process.StandardInput.Close(); } catch { /* stdin is not used */ }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var truncated = false;
        var outTask = PumpAsync(process.StandardOutput, stdout, maxOutput, () => truncated = true, timeoutCts.Token);
        var errTask = PumpAsync(process.StandardError, stderr, maxOutput, () => truncated = true, timeoutCts.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
            await Task.WhenAll(outTask, errTask).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !cancellationToken.IsCancellationRequested;
            TryKill(process);
            try { await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false); } catch { }
            if (cancellationToken.IsCancellationRequested) throw;
        }
        catch (Exception)
        {
            TryKill(process);
            throw;
        }

        stopwatch.Stop();
        var exitCode = SafeExitCode(process);
        return new ShellResult(exitCode, stdout.ToString(), stderr.ToString(), stopwatch.ElapsedMilliseconds, timedOut, truncated, shellPath, workingDirectory);
    }

    private static async Task PumpAsync(StreamReader reader, StringBuilder sink, int maxChars, Action onTruncate, CancellationToken ct)
    {
        var buffer = new char[8192];
        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
                if (read <= 0) break;
                if (sink.Length >= maxChars) { onTruncate(); continue; }
                var take = Math.Min(read, maxChars - sink.Length);
                sink.Append(buffer, 0, take);
                if (take < read) onTruncate();
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
    }

    private static void TryKill(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch { }
    }

    private static int SafeExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; } catch { return -1; }
    }

    public (string FileName, List<string> Arguments) ResolveShell(string? shell)
    {
        var requested = string.IsNullOrWhiteSpace(shell)
            ? (OperatingSystem.IsWindows() ? _options.ShellWindows : _options.ShellPosix)
            : shell!;
        switch (requested.Trim().ToLowerInvariant())
        {
            case "cmd":
            case "cmd.exe":
                return ("cmd.exe", new List<string> { "/d", "/s", "/c" });
            case "powershell":
            case "powershell.exe":
                return ("powershell.exe", new List<string> { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command" });
            case "pwsh":
            case "pwsh.exe":
                return ("pwsh", new List<string> { "-NoProfile", "-NonInteractive", "-Command" });
            case "sh":
            case "/bin/sh":
                return ("/bin/sh", new List<string> { "-c" });
            case "bash":
            case "/bin/bash":
                return ("/bin/bash", new List<string> { "-lc" });
            default:
                return (requested, new List<string> { OperatingSystem.IsWindows() ? "/c" : "-c" });
        }
    }
}
