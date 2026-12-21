using System.Diagnostics;
using System.Text;
using Bridge.Core.Security;

namespace Bridge.Elevated;

/// <summary>
/// The UAC helper. Started by the bridge with a UAC consent prompt, it opens an ACL-restricted named
/// pipe, proves the shared secret, and then executes exactly the operations the parent asks for.
/// It never accepts a second client and exits when the parent disconnects.
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var pipeName = GetArg(args, "--pipe");
        var secretFile = GetArg(args, "--secret-file");
        if (string.IsNullOrWhiteSpace(pipeName) || string.IsNullOrWhiteSpace(secretFile))
        {
            Console.Error.WriteLine("Bridge.Elevated: usage --pipe <name> --secret-file <path>. Started by the bridge, not by hand.");
            return 2;
        }

        string secret;
        try
        {
            secret = File.ReadAllText(secretFile).Trim();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Bridge.Elevated: cannot read the secret file: " + ex.Message);
            return 3;
        }
        finally
        {
            try { File.Delete(secretFile); } catch { /* the helper consumes it once */ }
        }

        if (secret.Length < 32)
        {
            Console.Error.WriteLine("Bridge.Elevated: secret is too short, refusing to start.");
            return 3;
        }

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        try
        {
            await ElevatedServer.RunAsync(pipeName, secret, HandleAsync, cts.Token).ConfigureAwait(false);
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Bridge.Elevated: " + ex.Message);
            return 4;
        }
    }

    private static async Task<ElevatedResponse> HandleAsync(ElevatedRequest request)
    {
        switch ((request.Op ?? "").ToLowerInvariant())
        {
            case "ping":
                return new ElevatedResponse(true, Value: DescribeIdentity());

            case "whoami":
                return new ElevatedResponse(true, Value: DescribeIdentity());

            case "shell":
                return await RunShellAsync(request).ConfigureAwait(false);

            case "start_process":
                return StartProcess(request);

            case "set_env_machine":
                if (string.IsNullOrWhiteSpace(request.Name))
                    return new ElevatedResponse(false, "name is required", "elevated.bad_request");
                Environment.SetEnvironmentVariable(request.Name, request.Value, EnvironmentVariableTarget.Machine);
                return new ElevatedResponse(true, Value: request.Name);

            default:
                return new ElevatedResponse(false, "unknown op: " + request.Op, "elevated.unknown_op");
        }
    }

    private static string DescribeIdentity()
    {
        var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
        var principal = new System.Security.Principal.WindowsPrincipal(identity);
        var elevated = principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        return identity.Name + " elevated=" + elevated;
    }

    private static async Task<ElevatedResponse> RunShellAsync(ElevatedRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Command))
            return new ElevatedResponse(false, "command is required", "elevated.bad_request");

        var (shellPath, shellArguments) = (request.Shell ?? "cmd").ToLowerInvariant() switch
        {
            "powershell" or "powershell.exe" => ("powershell.exe", new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command" }),
            "pwsh" => ("pwsh", new[] { "-NoProfile", "-NonInteractive", "-Command" }),
            _ => ("cmd.exe", new[] { "/d", "/s", "/c" })
        };

        var psi = new ProcessStartInfo(shellPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
                ? Environment.SystemDirectory
                : request.WorkingDirectory!
        };
        foreach (var argument in shellArguments) psi.ArgumentList.Add(argument);
        psi.ArgumentList.Add(request.Command!);

        var timeout = TimeSpan.FromSeconds(Math.Clamp(request.TimeoutSeconds ?? 60, 1, 86_400));
        var stopwatch = Stopwatch.StartNew();
        using var process = new Process { StartInfo = psi };
        if (!process.Start())
            return new ElevatedResponse(false, "the shell did not start", "elevated.start_failed");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        var timedOut = false;

        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = true;
            try { process.Kill(entireProcessTree: true); } catch { }
        }

        stopwatch.Stop();
        var stdout = Truncate(await SafeAsync(stdoutTask).ConfigureAwait(false));
        var stderr = Truncate(await SafeAsync(stderrTask).ConfigureAwait(false));

        return new ElevatedResponse(!timedOut, null, null,
            ExitCode: timedOut ? -1 : SafeExitCode(process),
            Stdout: stdout, Stderr: stderr, TimedOut: timedOut,
            Value: stopwatch.ElapsedMilliseconds + "ms");
    }

    private static async Task<string> SafeAsync(Task<string> task)
    {
        try { return await task.ConfigureAwait(false); } catch { return ""; }
    }

    private static string Truncate(string value, int max = 262_144) =>
        value.Length <= max ? value : value[..max] + "\n[truncated by the elevated helper]";

    private static int SafeExitCode(Process process)
    {
        try { return process.HasExited ? process.ExitCode : -1; } catch { return -1; }
    }

    private static ElevatedResponse StartProcess(ElevatedRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.FileName))
            return new ElevatedResponse(false, "file_name is required", "elevated.bad_request");

        var psi = new ProcessStartInfo(request.FileName)
        {
            UseShellExecute = true,
            Arguments = request.Arguments ?? "",
            WorkingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory) ? Environment.SystemDirectory : request.WorkingDirectory!
        };

        try
        {
            using var process = Process.Start(psi);
            return new ElevatedResponse(true, Pid: process?.Id ?? 0);
        }
        catch (Exception ex)
        {
            return new ElevatedResponse(false, ex.Message, "elevated.start_failed");
        }
    }

    private static string? GetArg(string[] args, string name)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        return null;
    }
}
