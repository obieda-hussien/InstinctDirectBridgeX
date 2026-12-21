using System.IO;
using System.Diagnostics;
using Bridge.Engines;
using Microsoft.Win32;

namespace Bridge.Desktop;

/// <summary>Installed applications and Start Menu shortcuts, plus launching by name or path.</summary>
public sealed class ApplicationsEngine : IApplicationsEngine
{
    private static readonly string[] UninstallRoots =
    {
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
    };

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new BridgeToolException("applications.windows_only", "application discovery is only available on Windows");
    }

    public Task<IReadOnlyList<AppInfo>> ListInstalledAsync(string? filter, int max, CancellationToken ct)
    {
        RequireWindows();
        max = Math.Clamp(max <= 0 ? 300 : max, 1, 5000);
        var results = new Dictionary<string, AppInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var root in UninstallRoots)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
                    using var key = baseKey.OpenSubKey(root);
                    if (key is null) continue;

                    foreach (var subKeyName in key.GetSubKeyNames())
                    {
                        using var sub = key.OpenSubKey(subKeyName);
                        if (sub is null) continue;

                        var name = sub.GetValue("DisplayName") as string;
                        if (string.IsNullOrWhiteSpace(name)) continue;
                        if (!string.IsNullOrWhiteSpace(filter) && name!.IndexOf(filter!, StringComparison.OrdinalIgnoreCase) < 0) continue;
                        if (results.ContainsKey(name!)) continue;

                        var icon = sub.GetValue("DisplayIcon") as string;
                        results[name!] = new AppInfo(
                            name!,
                            sub.GetValue("DisplayVersion") as string,
                            sub.GetValue("Publisher") as string,
                            sub.GetValue("InstallLocation") as string,
                            sub.GetValue("UninstallString") as string,
                            ResolveExecutableFromIcon(icon),
                            hive == RegistryHive.LocalMachine ? "registry-machine" : "registry-user");

                        if (results.Count >= max) return Task.FromResult<IReadOnlyList<AppInfo>>(Sorted(results));
                    }
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
                {
                    // A hive we cannot read is not a failure of the whole call.
                }
            }
        }

        return Task.FromResult<IReadOnlyList<AppInfo>>(Sorted(results));
    }

    private static IReadOnlyList<AppInfo> Sorted(Dictionary<string, AppInfo> results)
        => results.Values.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList();

    private static string? ResolveExecutableFromIcon(string? displayIcon)
    {
        if (string.IsNullOrWhiteSpace(displayIcon)) return null;
        var candidate = displayIcon!.Trim().Trim('"');
        var comma = candidate.LastIndexOf(',');
        if (comma > 2) candidate = candidate[..comma].Trim('"');
        return File.Exists(candidate) ? candidate : null;
    }

    public Task<IReadOnlyList<AppInfo>> ListStartMenuAsync(string? filter, int max, CancellationToken ct)
    {
        RequireWindows();
        max = Math.Clamp(max <= 0 ? 300 : max, 1, 5000);
        var results = new List<AppInfo>();

        var roots = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu),
            Environment.GetFolderPath(Environment.SpecialFolder.StartMenu)
        }.Where(r => !string.IsNullOrWhiteSpace(r) && Directory.Exists(r)).Distinct().ToArray();

        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            IEnumerable<string> shortcuts;
            try { shortcuts = Directory.EnumerateFiles(Path.Combine(root, "Programs"), "*.lnk", SearchOption.AllDirectories); }
            catch { continue; }

            foreach (var shortcut in shortcuts)
            {
                if (results.Count >= max) break;
                var name = Path.GetFileNameWithoutExtension(shortcut);
                if (!string.IsNullOrWhiteSpace(filter) && name.IndexOf(filter!, StringComparison.OrdinalIgnoreCase) < 0) continue;
                results.Add(new AppInfo(name, null, null, Path.GetDirectoryName(shortcut), null,
                    ResolveShortcutTarget(shortcut), "start-menu"));
            }
        }

        return Task.FromResult<IReadOnlyList<AppInfo>>(results.OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Resolves a .lnk through the Windows Script Host COM object; returns null when that is unavailable.</summary>
    private static string? ResolveShortcutTarget(string shortcutPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType is null) return null;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            string target = shortcut.TargetPath;
            return string.IsNullOrWhiteSpace(target) ? null : target;
        }
        catch { return null; }
    }

    public Task<long> LaunchAsync(string nameOrPath, string? arguments, CancellationToken ct)
    {
        RequireWindows();
        if (string.IsNullOrWhiteSpace(nameOrPath))
            throw new BridgeToolException("applications.empty_target", "name_or_path must not be empty");

        var target = nameOrPath.Trim();
        var psi = new ProcessStartInfo
        {
            FileName = target,
            Arguments = arguments ?? "",
            UseShellExecute = true
        };

        if (Path.IsPathRooted(target) && !File.Exists(target))
            throw new BridgeToolException("applications.not_found", "no file at " + target);

        try
        {
            using var process = Process.Start(psi);
            return Task.FromResult(process?.Id ?? 0L);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            throw new BridgeToolException("applications.launch_failed", ex.Message);
        }
    }
}
