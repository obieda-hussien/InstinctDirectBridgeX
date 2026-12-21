using System.Diagnostics;
using Bridge.Core.Configuration;

namespace Bridge.Engines;

public interface IProcessEngine
{
    Task<IReadOnlyList<ProcessInfoDto>> ListAsync(string? nameFilter, int max, CancellationToken ct);
    Task<ProcessInfoDto?> DetailsAsync(int pid, CancellationToken ct);
    Task<ProcessInfoDto> StartAsync(string fileName, string? arguments, string? workingDirectory, bool elevated, CancellationToken ct);
    Task<bool> KillAsync(int pid, bool entireTree, CancellationToken ct);
    Task<bool> WaitAsync(int pid, int timeoutSeconds, CancellationToken ct);
}

public sealed class ProcessEngine : IProcessEngine
{
    private readonly ExecutionOptions _options;

    public ProcessEngine(ExecutionOptions options) => _options = options;

    public Task<IReadOnlyList<ProcessInfoDto>> ListAsync(string? nameFilter, int max, CancellationToken ct)
    {
        max = Math.Clamp(max <= 0 ? 200 : max, 1, 5000);
        var results = new List<ProcessInfoDto>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                ct.ThrowIfCancellationRequested();
                var info = Describe(process);
                if (info is null) continue;
                if (!string.IsNullOrWhiteSpace(nameFilter) &&
                    info.Name.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                results.Add(info);
                if (results.Count >= max) break;
            }
        }
        return Task.FromResult<IReadOnlyList<ProcessInfoDto>>(results.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static ProcessInfoDto? Describe(Process process)
    {
        try
        {
            var name = process.ProcessName;
            long workingSet = 0;
            try { workingSet = process.WorkingSet64; } catch { }
            string? start = null;
            try { start = process.StartTime.ToUniversalTime().ToString("O"); } catch { }
            int? session = null;
            try { session = process.SessionId; } catch { }
            string? title = null;
            try { title = string.IsNullOrWhiteSpace(process.MainWindowTitle) ? null : process.MainWindowTitle; } catch { }
            string? path = null;
            try { path = process.MainModule?.FileName; } catch { }
            return new ProcessInfoDto(process.Id, name, workingSet, start, session, title, path);
        }
        catch
        {
            return null;
        }
    }

    public Task<ProcessInfoDto?> DetailsAsync(int pid, CancellationToken ct)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return Task.FromResult(Describe(process));
        }
        catch (ArgumentException) { return Task.FromResult<ProcessInfoDto?>(null); }
        catch (InvalidOperationException) { return Task.FromResult<ProcessInfoDto?>(null); }
    }

    public Task<ProcessInfoDto> StartAsync(string fileName, string? arguments, string? workingDirectory, bool elevated, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            throw new BridgeToolException("process.empty_file", "file_name must not be empty");

        if (elevated)
            throw new BridgeToolException("process.elevation_unavailable",
                "starting an elevated process requires the UAC helper, which is not wired up in this build");

        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            CreateNoWindow = false,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : Path.GetFullPath(workingDirectory)
        };
        if (!string.IsNullOrWhiteSpace(arguments))
        {
            foreach (var part in SplitArguments(arguments!)) psi.ArgumentList.Add(part);
        }

        try
        {
            using var process = Process.Start(psi);
            if (process is null) throw new BridgeToolException("process.start_failed", "the process did not start");
            var info = Describe(process) ?? new ProcessInfoDto(process.Id, Path.GetFileName(fileName), 0, null, null, null, fileName);
            return Task.FromResult(info);
        }
        catch (Exception ex) when (ex is not BridgeToolException)
        {
            throw new BridgeToolException("process.start_failed", ex.Message);
        }
    }

    /// <summary>Splits a command line on whitespace while honouring double quotes.</summary>
    internal static IEnumerable<string> SplitArguments(string arguments)
    {
        var current = new System.Text.StringBuilder();
        var inQuotes = false;
        foreach (var ch in arguments)
        {
            if (ch == '"') { inQuotes = !inQuotes; continue; }
            if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0) { yield return current.ToString(); current.Clear(); }
                continue;
            }
            current.Append(ch);
        }
        if (current.Length > 0) yield return current.ToString();
    }

    public Task<bool> KillAsync(int pid, bool entireTree, CancellationToken ct)
    {
        if (pid <= 0) throw new BridgeToolException("process.invalid_pid", "pid must be positive");
        if (pid == Environment.ProcessId)
            throw new BridgeToolException("process.self_kill", "refusing to terminate the bridge host itself");
        try
        {
            using var process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: entireTree);
            return Task.FromResult(true);
        }
        catch (ArgumentException) { return Task.FromResult(false); }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            throw new BridgeToolException("process.kill_failed", ex.Message);
        }
    }

    public async Task<bool> WaitAsync(int pid, int timeoutSeconds, CancellationToken ct)
    {
        timeoutSeconds = Math.Clamp(timeoutSeconds <= 0 ? _options.DefaultTimeoutSeconds : timeoutSeconds, 1, 86_400);
        try
        {
            using var process = Process.GetProcessById(pid);
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            return true;
        }
        catch (ArgumentException) { return true; }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw;
            return false;
        }
    }
}
