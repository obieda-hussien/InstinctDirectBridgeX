namespace Bridge.Engines;

[Flags]
public enum KeyModifiers
{
    None = 0,
    Control = 1,
    Shift = 2,
    Alt = 4,
    Windows = 8
}

public sealed record KeyChord(KeyModifiers Modifiers, string Key, int VirtualKey);

public sealed record ScreenInfo(
    int Index,
    string DeviceName,
    bool Primary,
    int X,
    int Y,
    int Width,
    int Height,
    double ScaleFactor,
    int BitsPerPixel);

public sealed record DesktopWindow(
    long Handle,
    string Title,
    string ClassName,
    int ProcessId,
    string? ProcessName,
    int X,
    int Y,
    int Width,
    int Height,
    bool Visible,
    bool Minimized,
    bool Maximized,
    bool Foreground,
    string State);

public sealed record ScreenshotResult(
    string Path,
    long ByteSize,
    string Sha256,
    int Width,
    int Height,
    string? Base64,
    string CapturedAt);

public sealed record UiElementInfo(
    int Index,
    string Name,
    string AutomationId,
    string ControlType,
    string ClassName,
    string? Value,
    int X,
    int Y,
    int Width,
    int Height,
    bool Enabled,
    bool Offscreen,
    string Path);

public sealed record AppInfo(
    string Name,
    string? Version,
    string? Publisher,
    string? InstallLocation,
    string? UninstallString,
    string? Executable,
    string Source);

/// <summary>
/// Desktop control surface. Implemented only on Windows (Bridge.Desktop); the interface lives here so
/// the MCP tools compile and run everywhere and can report a clean "not available on this OS" answer.
/// </summary>
public interface IDesktopEngine
{
    Task<DesktopSessionState> GetSessionStateAsync(CancellationToken ct);
    Task<IReadOnlyList<ScreenInfo>> ListScreensAsync(CancellationToken ct);
    Task<ScreenshotResult> CaptureScreenAsync(int? screenIndex, bool includeBase64, CancellationToken ct);
    Task<ScreenshotResult> CaptureWindowAsync(long handle, bool includeBase64, CancellationToken ct);

    Task<IReadOnlyList<DesktopWindow>> ListWindowsAsync(bool visibleOnly, string? titleFilter, int max, CancellationToken ct);
    Task<DesktopWindow?> GetWindowAsync(long handle, CancellationToken ct);
    Task<DesktopWindow?> GetForegroundWindowAsync(CancellationToken ct);
    Task<bool> ActivateWindowAsync(long handle, CancellationToken ct);
    Task<DesktopWindow?> SetWindowStateAsync(long handle, string state, CancellationToken ct);
    Task<DesktopWindow?> MoveWindowAsync(long handle, int x, int y, int width, int height, CancellationToken ct);

    Task MoveMouseAsync(int x, int y, CancellationToken ct);
    Task ClickAsync(int x, int y, string button, int clicks, CancellationToken ct);
    Task ScrollAsync(int x, int y, int delta, CancellationToken ct);
    Task TypeTextAsync(string text, CancellationToken ct);
    Task SendKeysAsync(string chord, CancellationToken ct);

    Task<string?> GetClipboardTextAsync(CancellationToken ct);
    Task SetClipboardTextAsync(string text, CancellationToken ct);

    Task<IReadOnlyList<UiElementInfo>> FindElementsAsync(long windowHandle, string? name, string? automationId, string? controlType, int max, CancellationToken ct);
    Task<UiElementInfo> ActOnElementAsync(long windowHandle, int index, string action, string? value, CancellationToken ct);
}

public interface IApplicationsEngine
{
    Task<IReadOnlyList<AppInfo>> ListInstalledAsync(string? filter, int max, CancellationToken ct);
    Task<IReadOnlyList<AppInfo>> ListStartMenuAsync(string? filter, int max, CancellationToken ct);
    Task<long> LaunchAsync(string nameOrPath, string? arguments, CancellationToken ct);
}

/// <summary>Parses "ctrl+shift+t" style chords. Kept platform-neutral so it is unit-testable off Windows.</summary>
public static class KeyChordParser
{
    public static KeyChord Parse(string chord)
    {
        if (string.IsNullOrWhiteSpace(chord))
            throw new BridgeToolException("desktop.empty_chord", "key chord must not be empty");

        var modifiers = KeyModifiers.None;
        var key = "";
        foreach (var raw in chord.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            var token = raw.Trim();
            switch (token.ToLowerInvariant())
            {
                case "ctrl":
                case "control": modifiers |= KeyModifiers.Control; break;
                case "shift": modifiers |= KeyModifiers.Shift; break;
                case "alt": modifiers |= KeyModifiers.Alt; break;
                case "win":
                case "windows":
                case "meta": modifiers |= KeyModifiers.Windows; break;
                default:
                    if (key.Length > 0)
                        throw new BridgeToolException("desktop.multiple_keys", "a chord may contain only one non-modifier key: " + chord);
                    key = token;
                    break;
            }
        }

        if (key.Length == 0)
            throw new BridgeToolException("desktop.missing_key", "a chord needs a key such as ctrl+t: " + chord);

        return new KeyChord(modifiers, key, ResolveVirtualKey(key));
    }

    /// <summary>Maps a key name to a Windows virtual-key code.</summary>
    public static int ResolveVirtualKey(string key)
    {
        var k = key.Trim().ToLowerInvariant();
        if (k.Length == 1)
        {
            var ch = char.ToUpperInvariant(k[0]);
            if (ch is >= 'A' and <= 'Z') return ch;
            if (ch is >= '0' and <= '9') return ch;
            return ch switch
            {
                ' ' => 0x20, '\t' => 0x09, '\n' => 0x0D,
                '-' => 0xBD, '=' => 0xBB, '[' => 0xDB, ']' => 0xDD,
                ';' => 0xBA, '\'' => 0xDE, ',' => 0xBC, '.' => 0xBE, '/' => 0xBF, '\\' => 0xDC, '`' => 0xC0,
                _ => throw new BridgeToolException("desktop.unknown_key", "unknown key: " + key)
            };
        }

        return k switch
        {
            "enter" or "return" => 0x0D,
            "tab" => 0x09,
            "esc" or "escape" => 0x1B,
            "space" => 0x20,
            "backspace" => 0x08,
            "delete" or "del" => 0x2E,
            "insert" or "ins" => 0x2D,
            "home" => 0x24,
            "end" => 0x23,
            "pageup" or "pgup" => 0x21,
            "pagedown" or "pgdn" => 0x22,
            "left" => 0x25,
            "up" => 0x26,
            "right" => 0x27,
            "down" => 0x28,
            "f1" => 0x70, "f2" => 0x71, "f3" => 0x72, "f4" => 0x73, "f5" => 0x74, "f6" => 0x75,
            "f7" => 0x76, "f8" => 0x77, "f9" => 0x78, "f10" => 0x79, "f11" => 0x7A, "f12" => 0x7B,
            "printscreen" or "prtsc" => 0x2C,
            "capslock" => 0x14,
            "numlock" => 0x90,
            "scrolllock" => 0x91,
            _ => throw new BridgeToolException("desktop.unknown_key", "unknown key: " + key)
        };
    }
}
