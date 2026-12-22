using System.Runtime.Versioning;

namespace Bridge.Core.Domain;

/// <summary>
/// "Start the bridge when I sign in", as a per-user Run value. Off until the owner ticks the box.
///
/// Three rules this file exists to hold:
///
/// 1. **Starting the bridge is not exposing it.** This value only launches the host at sign-in. The
///    tunnel still needs its own flag (<see cref="Bridge.Mcp.Runtime.TunnelAutoConnect"/>), so a machine
///    that has never been connected does not become reachable because of this.
/// 2. **Sign-in, not boot.** A Run entry runs when the owner signs in, in their own interactive session.
///    That is the only place this product works: screenshots, clicks and UI automation need a desktop.
///    A service or a scheduled task would run in session 0, where there is no desktop, and would give
///    the owner a bridge that answers shell but cannot see the screen - worse than one that is honestly
///    not running. Do not "improve" this into a service.
/// 3. **It has to be reversible without the window.** The value is a single named entry under
///    HKCU\...\Run, and the uninstaller deletes it, so a machine whose dashboard will not open can still
///    be fixed by hand.
/// </summary>
public static class StartupRegistration
{
    public const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>The value name the uninstaller deletes. Changing it strands an old entry.</summary>
    public const string ValueName = "InstinctDirectBridgeX";

    /// <summary>
    /// The command a Run value holds: the host binary, quoted so a path with spaces stays one argument,
    /// and nothing else. No flags, because a flag added here would silently change what starts at login.
    /// </summary>
    public static string Command(string hostExecutablePath) => "\"" + hostExecutablePath + "\"";

    public static bool IsSupported => OperatingSystem.IsWindows();

    [SupportedOSPlatform("windows")]
    public static bool IsEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath);
        return key?.GetValue(ValueName) is string value && !string.IsNullOrWhiteSpace(value);
    }

    /// <summary>
    /// Writes the value and reads it back. A caller that gets false has not started anything at login and
    /// must not tell the owner it did.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static bool Enable(string hostExecutablePath)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
        if (key is null) return false;
        key.SetValue(ValueName, Command(hostExecutablePath), Microsoft.Win32.RegistryValueKind.String);
        return IsEnabled();
    }

    [SupportedOSPlatform("windows")]
    public static bool Disable()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true);
        key?.DeleteValue(ValueName, throwOnMissingValue: false);
        return !IsEnabled();
    }
}
