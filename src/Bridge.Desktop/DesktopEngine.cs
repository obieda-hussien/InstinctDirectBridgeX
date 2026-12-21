using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Automation;
using Bridge.Core.Configuration;
using Bridge.Engines;

namespace Bridge.Desktop;

/// <summary>
/// Real desktop control for the interactive Windows session: screenshots, window management,
/// UI Automation, synthetic input and the clipboard. Runs inside whatever session the host runs in.
/// </summary>
public sealed class DesktopEngine : IDesktopEngine
{
    private readonly string _artifactDirectory;
    private readonly SessionMonitor? _session;
    private readonly ConcurrentDictionary<long, List<AutomationElement>> _elementCache = new();

    public DesktopEngine(BridgeOptions options, SessionMonitor? session = null)
    {
        _artifactDirectory = BridgePaths.ArtifactDirectory(options.DataDirectory);
        _session = session;
        Directory.CreateDirectory(_artifactDirectory);
    }

    /// <summary>Refuses GUI work when there is no interactive desktop, so a locked host never looks usable.</summary>
    private void EnsureDesktop()
    {
        RequireWindows();
        _session?.EnsureDesktopAvailable();
    }

    public Task<DesktopSessionState> GetSessionStateAsync(CancellationToken ct)
    {
        if (_session is not null) return Task.FromResult(_session.Refresh());

        var windows = OperatingSystem.IsWindows();
        var sessionId = windows ? Process.GetCurrentProcess().SessionId : 0;
        var console = windows ? (int)SessionMonitor.ActiveConsoleSessionId() : 0;
        return Task.FromResult(SessionPolicy.Evaluate(sessionId, console, windows ? Environment.UserName : null,
            locked: false, connected: windows, isServiceHost: !windows));
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new BridgeToolException("desktop.windows_only", "desktop control is only available on Windows");
    }

    // ---------------- screens and screenshots ----------------

    public Task<IReadOnlyList<ScreenInfo>> ListScreensAsync(CancellationToken ct)
    {
        EnsureDesktop();
        var scale = SystemScale();
        var screens = Screen.AllScreens.Select((screen, index) => new ScreenInfo(
            index,
            screen.DeviceName,
            screen.Primary,
            screen.Bounds.X,
            screen.Bounds.Y,
            screen.Bounds.Width,
            screen.Bounds.Height,
            scale,
            screen.BitsPerPixel)).ToList();
        return Task.FromResult<IReadOnlyList<ScreenInfo>>(screens);
    }

    private static double SystemScale()
    {
        try
        {
            using var graphics = Graphics.FromHwnd(IntPtr.Zero);
            return Math.Round(graphics.DpiX / 96.0, 2);
        }
        catch { return 1.0; }
    }

    public Task<ScreenshotResult> CaptureScreenAsync(int? screenIndex, bool includeBase64, CancellationToken ct)
    {
        EnsureDesktop();
        var screens = Screen.AllScreens;
        var index = screenIndex ?? 0;
        if (index < 0 || index >= screens.Length)
            throw new BridgeToolException("desktop.unknown_screen", "no screen at index " + index + "; there are " + screens.Length);
        var bounds = screens[index].Bounds;
        using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
        using (var graphics = Graphics.FromImage(bitmap))
        {
            graphics.CopyFromScreen(bounds.X, bounds.Y, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
        }
        return Task.FromResult(Save(bitmap, includeBase64, "screen-" + index));
    }

    public Task<ScreenshotResult> CaptureWindowAsync(long handle, bool includeBase64, CancellationToken ct)
    {
        EnsureDesktop();
        var hwnd = new IntPtr(handle);
        if (!NativeMethods.IsWindow(hwnd))
            throw new BridgeToolException("desktop.window_not_found", "no window with handle " + handle);

        var rect = WindowRect(hwnd);
        if (rect.Width <= 0 || rect.Height <= 0)
            throw new BridgeToolException("desktop.window_not_capturable", "window has no drawable area (minimised?)");

        using var bitmap = new Bitmap(rect.Width, rect.Height, PixelFormat.Format32bppArgb);
        var captured = false;
        using (var graphics = Graphics.FromImage(bitmap))
        {
            var hdc = graphics.GetHdc();
            try
            {
                captured = NativeMethods.PrintWindow(hwnd, hdc, NativeMethods.PW_RENDERFULLCONTENT);
            }
            finally
            {
                graphics.ReleaseHdc(hdc);
            }
        }

        if (!captured)
        {
            // PrintWindow is refused by some hardware-accelerated windows; fall back to a screen grab of its rect.
            using var graphics = Graphics.FromImage(bitmap);
            graphics.CopyFromScreen(rect.Left, rect.Top, 0, 0, new Size(rect.Width, rect.Height), CopyPixelOperation.SourceCopy);
        }

        return Task.FromResult(Save(bitmap, includeBase64, "window-" + handle));
    }

    private ScreenshotResult Save(Bitmap bitmap, bool includeBase64, string prefix)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss-fff");
        var path = Path.Combine(_artifactDirectory, prefix + "-" + stamp + ".png");
        bitmap.Save(path, ImageFormat.Png);
        var bytes = File.ReadAllBytes(path);
        var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var base64 = includeBase64 && bytes.Length <= 8 * 1024 * 1024 ? Convert.ToBase64String(bytes) : null;
        return new ScreenshotResult(path, bytes.LongLength, hash, bitmap.Width, bitmap.Height, base64,
            DateTimeOffset.UtcNow.ToString("O"));
    }

    // ---------------- windows ----------------

    public Task<IReadOnlyList<DesktopWindow>> ListWindowsAsync(bool visibleOnly, string? titleFilter, int max, CancellationToken ct)
    {
        EnsureDesktop();
        max = Math.Clamp(max <= 0 ? 200 : max, 1, 2000);
        var foreground = NativeMethods.GetForegroundWindow();
        var results = new List<DesktopWindow>();

        NativeMethods.EnumWindows((hwnd, _) =>
        {
            ct.ThrowIfCancellationRequested();
            if (results.Count >= max) return false;
            if (visibleOnly && !NativeMethods.IsWindowVisible(hwnd)) return true;

            var title = GetTitle(hwnd);
            if (visibleOnly && title.Length == 0) return true;
            if (!string.IsNullOrWhiteSpace(titleFilter) &&
                title.IndexOf(titleFilter!, StringComparison.OrdinalIgnoreCase) < 0)
                return true;

            results.Add(Describe(hwnd, title, foreground));
            return true;
        }, IntPtr.Zero);

        return Task.FromResult<IReadOnlyList<DesktopWindow>>(results);
    }

    public Task<DesktopWindow?> GetWindowAsync(long handle, CancellationToken ct)
    {
        EnsureDesktop();
        var hwnd = new IntPtr(handle);
        if (!NativeMethods.IsWindow(hwnd)) return Task.FromResult<DesktopWindow?>(null);
        return Task.FromResult<DesktopWindow?>(Describe(hwnd, GetTitle(hwnd), NativeMethods.GetForegroundWindow()));
    }

    public Task<DesktopWindow?> GetForegroundWindowAsync(CancellationToken ct)
    {
        EnsureDesktop();
        var hwnd = NativeMethods.GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return Task.FromResult<DesktopWindow?>(null);
        return Task.FromResult<DesktopWindow?>(Describe(hwnd, GetTitle(hwnd), hwnd));
    }

    private static string GetTitle(IntPtr hwnd)
    {
        var length = NativeMethods.GetWindowTextLength(hwnd);
        if (length <= 0) return "";
        var builder = new StringBuilder(length + 1);
        NativeMethods.GetWindowText(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    private static string GetClass(IntPtr hwnd)
    {
        var builder = new StringBuilder(256);
        NativeMethods.GetClassName(hwnd, builder, builder.Capacity);
        return builder.ToString();
    }

    private static NativeMethods.RECT WindowRect(IntPtr hwnd)
    {
        if (NativeMethods.DwmGetWindowAttribute(hwnd, NativeMethods.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var extended, Marshal.SizeOf<NativeMethods.RECT>()) == 0 && extended.Width > 0 && extended.Height > 0)
            return extended;
        NativeMethods.GetWindowRect(hwnd, out var rect);
        return rect;
    }

    private static DesktopWindow Describe(IntPtr hwnd, string title, IntPtr foreground)
    {
        NativeMethods.GetWindowThreadProcessId(hwnd, out var pid);
        var rect = WindowRect(hwnd);
        var minimized = NativeMethods.IsIconic(hwnd);
        var maximized = NativeMethods.IsZoomed(hwnd);
        var state = minimized ? "minimized" : maximized ? "maximized" : "normal";
        string? processName = null;
        try { processName = Process.GetProcessById((int)pid).ProcessName; } catch { }
        return new DesktopWindow(hwnd.ToInt64(), title, GetClass(hwnd), (int)pid, processName,
            rect.Left, rect.Top, rect.Width, rect.Height,
            NativeMethods.IsWindowVisible(hwnd), minimized, maximized, hwnd == foreground, state);
    }

    public Task<bool> ActivateWindowAsync(long handle, CancellationToken ct)
    {
        EnsureDesktop();
        var hwnd = new IntPtr(handle);
        if (!NativeMethods.IsWindow(hwnd))
            throw new BridgeToolException("desktop.window_not_found", "no window with handle " + handle);
        if (NativeMethods.IsIconic(hwnd)) NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE);
        var ok = NativeMethods.SetForegroundWindow(hwnd);
        return Task.FromResult(ok);
    }

    public Task<DesktopWindow?> SetWindowStateAsync(long handle, string state, CancellationToken ct)
    {
        EnsureDesktop();
        var hwnd = new IntPtr(handle);
        if (!NativeMethods.IsWindow(hwnd))
            throw new BridgeToolException("desktop.window_not_found", "no window with handle " + handle);

        switch ((state ?? "").ToLowerInvariant())
        {
            case "minimize": NativeMethods.ShowWindow(hwnd, NativeMethods.SW_MINIMIZE); break;
            case "maximize": NativeMethods.ShowWindow(hwnd, NativeMethods.SW_SHOWMAXIMIZED); break;
            case "restore": NativeMethods.ShowWindow(hwnd, NativeMethods.SW_RESTORE); break;
            case "close": NativeMethods.SendMessage(hwnd, NativeMethods.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); break;
            default: throw new BridgeToolException("desktop.unknown_state", "state must be minimize, maximize, restore or close");
        }

        Thread.Sleep(120);
        if (!NativeMethods.IsWindow(hwnd)) return Task.FromResult<DesktopWindow?>(null);
        return Task.FromResult<DesktopWindow?>(Describe(hwnd, GetTitle(hwnd), NativeMethods.GetForegroundWindow()));
    }

    public Task<DesktopWindow?> MoveWindowAsync(long handle, int x, int y, int width, int height, CancellationToken ct)
    {
        EnsureDesktop();
        var hwnd = new IntPtr(handle);
        if (!NativeMethods.IsWindow(hwnd))
            throw new BridgeToolException("desktop.window_not_found", "no window with handle " + handle);
        const uint SWP_NOZORDER = 0x0004;
        const uint SWP_NOACTIVATE = 0x0010;
        NativeMethods.SetWindowPos(hwnd, IntPtr.Zero, x, y, Math.Max(1, width), Math.Max(1, height), SWP_NOZORDER | SWP_NOACTIVATE);
        Thread.Sleep(80);
        return Task.FromResult<DesktopWindow?>(Describe(hwnd, GetTitle(hwnd), NativeMethods.GetForegroundWindow()));
    }

    // ---------------- input ----------------

    public Task MoveMouseAsync(int x, int y, CancellationToken ct)
    {
        EnsureDesktop();
        if (!NativeMethods.SetCursorPos(x, y))
            throw new BridgeToolException("desktop.input_failed", "SetCursorPos failed");
        return Task.CompletedTask;
    }

    public Task ClickAsync(int x, int y, string button, int clicks, CancellationToken ct)
    {
        EnsureDesktop();
        clicks = Math.Clamp(clicks <= 0 ? 1 : clicks, 1, 5);
        var flags = (button ?? "left").ToLowerInvariant() switch
        {
            "left" => (down: NativeMethods.MOUSEEVENTF_LEFTDOWN, up: NativeMethods.MOUSEEVENTF_LEFTUP),
            "right" => (down: NativeMethods.MOUSEEVENTF_RIGHTDOWN, up: NativeMethods.MOUSEEVENTF_RIGHTUP),
            "middle" => (down: NativeMethods.MOUSEEVENTF_MIDDLEDOWN, up: NativeMethods.MOUSEEVENTF_MIDDLEUP),
            var other => throw new BridgeToolException("desktop.unknown_button", "button must be left, right or middle; got " + other)
        };

        NativeMethods.SetCursorPos(x, y);
        for (var i = 0; i < clicks; i++)
        {
            SendMouse(flags.down);
            Thread.Sleep(20);
            SendMouse(flags.up);
            Thread.Sleep(40);
        }
        return Task.CompletedTask;
    }

    public Task ScrollAsync(int x, int y, int delta, CancellationToken ct)
    {
        EnsureDesktop();
        NativeMethods.SetCursorPos(x, y);
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            union = new NativeMethods.INPUTUNION
            {
                mi = new NativeMethods.MOUSEINPUT
                {
                    mouseData = unchecked((uint)delta),
                    dwFlags = NativeMethods.MOUSEEVENTF_WHEEL
                }
            }
        };
        NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>());
        return Task.CompletedTask;
    }

    private static void SendMouse(uint flag)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_MOUSE,
            union = new NativeMethods.INPUTUNION { mi = new NativeMethods.MOUSEINPUT { dwFlags = flag } }
        };
        NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public Task TypeTextAsync(string text, CancellationToken ct)
    {
        EnsureDesktop();
        if (string.IsNullOrEmpty(text)) return Task.CompletedTask;
        foreach (var ch in text)
        {
            SendUnicode(ch, keyUp: false);
            SendUnicode(ch, keyUp: true);
            Thread.Sleep(2);
        }
        return Task.CompletedTask;
    }

    private static void SendUnicode(char ch, bool keyUp)
    {
        var input = new NativeMethods.INPUT
        {
            type = NativeMethods.INPUT_KEYBOARD,
            union = new NativeMethods.INPUTUNION
            {
                ki = new NativeMethods.KEYBDINPUT
                {
                    wVk = 0,
                    wScan = ch,
                    dwFlags = NativeMethods.KEYEVENTF_UNICODE | (keyUp ? NativeMethods.KEYEVENTF_KEYUP : 0)
                }
            }
        };
        NativeMethods.SendInput(1, new[] { input }, Marshal.SizeOf<NativeMethods.INPUT>());
    }

    public Task SendKeysAsync(string chord, CancellationToken ct)
    {
        EnsureDesktop();
        var parsed = KeyChordParser.Parse(chord);

        var held = new List<byte>();
        if (parsed.Modifiers.HasFlag(KeyModifiers.Control)) held.Add(0x11);
        if (parsed.Modifiers.HasFlag(KeyModifiers.Shift)) held.Add(0x10);
        if (parsed.Modifiers.HasFlag(KeyModifiers.Alt)) held.Add(0x12);
        if (parsed.Modifiers.HasFlag(KeyModifiers.Windows)) held.Add(0x5B);

        foreach (var key in held) NativeMethods.keybd_event((byte)key, 0, 0, UIntPtr.Zero);
        NativeMethods.keybd_event((byte)parsed.VirtualKey, 0, 0, UIntPtr.Zero);
        Thread.Sleep(30);
        NativeMethods.keybd_event((byte)parsed.VirtualKey, 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);
        for (var i = held.Count - 1; i >= 0; i--)
            NativeMethods.keybd_event(held[i], 0, NativeMethods.KEYEVENTF_KEYUP, UIntPtr.Zero);

        return Task.CompletedTask;
    }

    // ---------------- clipboard ----------------

    public Task<string?> GetClipboardTextAsync(CancellationToken ct)
        => Task.FromResult(OnSta(() => Clipboard.ContainsText() ? Clipboard.GetText() : null));

    public Task SetClipboardTextAsync(string text, CancellationToken ct)
    {
        OnSta<object?>(() => { Clipboard.SetText(text ?? ""); return null; });
        return Task.CompletedTask;
    }

    private static T OnSta<T>(Func<T> action)
    {
        RequireWindows();
        T result = default!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { result = action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        if (!thread.Join(TimeSpan.FromSeconds(5)))
            throw new BridgeToolException("desktop.clipboard_timeout", "the clipboard did not answer within 5 seconds");
        if (failure is not null)
            throw new BridgeToolException("desktop.clipboard_failed", failure.Message);
        return result;
    }

    // ---------------- UI Automation ----------------

    public Task<IReadOnlyList<UiElementInfo>> FindElementsAsync(long windowHandle, string? name, string? automationId, string? controlType, int max, CancellationToken ct)
    {
        EnsureDesktop();
        var hwnd = new IntPtr(windowHandle);
        if (!NativeMethods.IsWindow(hwnd))
            throw new BridgeToolException("desktop.window_not_found", "no window with handle " + windowHandle);

        max = Math.Clamp(max <= 0 ? 200 : max, 1, 2000);
        var root = AutomationElement.FromHandle(hwnd);
        if (root is null) throw new BridgeToolException("desktop.uia_unavailable", "UI Automation could not attach to the window");

        var matched = new List<AutomationElement>();
        var all = new List<AutomationElement>();
        var queue = new Queue<(AutomationElement Element, int Depth, string Path)>();
        queue.Enqueue((root, 0, "0"));

        while (queue.Count > 0 && all.Count < 4000)
        {
            ct.ThrowIfCancellationRequested();
            var (element, depth, path) = queue.Dequeue();
            all.Add(element);

            if (Matches(element, name, automationId, controlType))
            {
                matched.Add(element);
                if (matched.Count >= max) break;
            }

            if (depth >= 12) continue;
            AutomationElement? child = null;
            try { child = TreeWalker.ControlViewWalker.GetFirstChild(element); }
            catch { child = null; }

            var index = 0;
            while (child is not null)
            {
                queue.Enqueue((child, depth + 1, path + "." + index));
                index++;
                try { child = TreeWalker.ControlViewWalker.GetNextSibling(child); }
                catch { child = null; }
            }
        }

        _elementCache[windowHandle] = matched;

        var results = new List<UiElementInfo>();
        for (var i = 0; i < matched.Count; i++)
            results.Add(DescribeElement(matched[i], i));

        return Task.FromResult<IReadOnlyList<UiElementInfo>>(results);
    }

    private static bool Matches(AutomationElement element, string? name, string? automationId, string? controlType)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(name))
            {
                var elementName = element.Current.Name ?? "";
                if (elementName.IndexOf(name!, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }
            if (!string.IsNullOrWhiteSpace(automationId))
            {
                var id = element.Current.AutomationId ?? "";
                if (!string.Equals(id, automationId, StringComparison.OrdinalIgnoreCase)) return false;
            }
            if (!string.IsNullOrWhiteSpace(controlType))
            {
                var type = element.Current.ControlType?.ProgrammaticName ?? "";
                if (type.IndexOf(controlType!, StringComparison.OrdinalIgnoreCase) < 0) return false;
            }
            return true;
        }
        catch { return false; }
    }

    private static UiElementInfo DescribeElement(AutomationElement element, int index)
    {
        try
        {
            var current = element.Current;
            var rect = current.BoundingRectangle;
            string? value = null;
            try
            {
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) && pattern is ValuePattern valuePattern)
                    value = valuePattern.Current.Value;
            }
            catch { }

            return new UiElementInfo(index,
                current.Name ?? "",
                current.AutomationId ?? "",
                current.ControlType?.ProgrammaticName?.Replace("ControlType.", "") ?? "",
                current.ClassName ?? "",
                value,
                (int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height,
                current.IsEnabled, current.IsOffscreen,
                current.ControlType?.ProgrammaticName ?? "");
        }
        catch (ElementNotAvailableException)
        {
            return new UiElementInfo(index, "", "", "Unavailable", "", null, 0, 0, 0, 0, false, true, "");
        }
    }

    public Task<UiElementInfo> ActOnElementAsync(long windowHandle, int index, string action, string? value, CancellationToken ct)
    {
        EnsureDesktop();
        if (!_elementCache.TryGetValue(windowHandle, out var cached))
            throw new BridgeToolException("desktop.no_element_cache", "run desktop.uia_find for this window first");
        if (index < 0 || index >= cached.Count)
            throw new BridgeToolException("desktop.bad_index", "index " + index + " is outside the " + cached.Count + " elements found");

        var element = cached[index];
        switch ((action ?? "").ToLowerInvariant())
        {
            case "invoke":
            case "click":
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out var invokePattern) && invokePattern is InvokePattern invoke)
                    invoke.Invoke();
                else if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selectionPattern) && selectionPattern is SelectionItemPattern selection)
                    selection.Select();
                else
                    throw new BridgeToolException("desktop.pattern_unavailable", "element does not support invoke or select");
                break;
            case "set_value":
                if (!element.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern) || valuePattern is not ValuePattern setter)
                    throw new BridgeToolException("desktop.pattern_unavailable", "element does not support set_value");
                setter.SetValue(value ?? "");
                break;
            case "focus":
                element.SetFocus();
                break;
            case "expand":
                if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expandPattern) && expandPattern is ExpandCollapsePattern expand)
                    expand.Expand();
                else throw new BridgeToolException("desktop.pattern_unavailable", "element does not support expand");
                break;
            case "collapse":
                if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var collapsePattern) && collapsePattern is ExpandCollapsePattern collapse)
                    collapse.Collapse();
                else throw new BridgeToolException("desktop.pattern_unavailable", "element does not support collapse");
                break;
            default:
                throw new BridgeToolException("desktop.unknown_action", "action must be invoke, click, set_value, focus, expand or collapse");
        }

        Thread.Sleep(120);
        return Task.FromResult(DescribeElement(element, index));
    }
}
