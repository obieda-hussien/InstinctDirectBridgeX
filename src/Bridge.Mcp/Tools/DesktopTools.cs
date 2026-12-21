using System.ComponentModel;
using Bridge.Engines;
using Bridge.Mcp.Runtime;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Tools;

/// <summary>
/// Desktop control tools. The engine is optional in DI: on a host without one (the Linux test harness)
/// every tool answers with a clear desktop.unavailable error instead of failing to start.
/// </summary>
[McpServerToolType]
public sealed class DesktopTools
{
    private readonly IServiceProvider _services;

    public DesktopTools(IServiceProvider services) => _services = services;

    private IDesktopEngine Engine => _services.GetService<IDesktopEngine>()
        ?? throw new BridgeToolException("desktop.unavailable", "this host has no desktop engine (non-Windows build)");

    [McpServerTool(Name = "desktop.session_state"), Description("Whether an interactive desktop is available right now: session id, logged-on user, locked or disconnected state, recent logon/logoff/lock events, and the reason if automation must be refused.")]
    public async Task<string> SessionState(CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var state = await Engine.GetSessionStateAsync(cancellationToken);
            return new
            {
                session_id = state.SessionId,
                active_console_session_id = state.ActiveConsoleSessionId,
                user = state.UserName,
                locked = state.Locked,
                connected = state.Connected,
                availability = state.Availability.ToString(),
                can_automate_desktop = state.CanAutomateDesktop,
                reason = state.Reason,
                last_event = state.LastEvent,
                last_event_at = state.LastEventAt,
                observed_at = state.ObservedAt
            };
        });

    [McpServerTool(Name = "desktop.list_screens"), Description("Monitors with bounds, primary flag and DPI scale.")]
    public async Task<string> ListScreens(CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var screens = await Engine.ListScreensAsync(cancellationToken);
            return new { count = screens.Count, screens };
        });

    [McpServerTool(Name = "desktop.screenshot"), Description("Captures a monitor to a PNG file in the bridge artifact directory and returns its path, size and SHA-256.")]
    public async Task<string> Screenshot(
        [Description("Monitor index from desktop.list_screens. Defaults to the primary.")] int? screen_index = null,
        [Description("Also return the image inline as base64 (only for images up to 8 MB)")] bool include_base64 = false,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () => (object?)await Engine.CaptureScreenAsync(screen_index, include_base64, cancellationToken));

    [McpServerTool(Name = "desktop.screenshot_window"), Description("Captures a single window to a PNG file. Falls back to a screen grab of the window rectangle when the window refuses PrintWindow.")]
    public async Task<string> ScreenshotWindow(
        [Description("Window handle from desktop.list_windows")] long handle,
        [Description("Also return the image inline as base64")] bool include_base64 = false,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () => (object?)await Engine.CaptureWindowAsync(handle, include_base64, cancellationToken));

    [McpServerTool(Name = "desktop.list_windows"), Description("Top-level windows with handle, title, class, process, bounds and state.")]
    public async Task<string> ListWindows(
        [Description("Only visible windows with a title")] bool visible_only = true,
        [Description("Optional title substring filter")] string? title_filter = null,
        [Description("Maximum rows")] int max = 200,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var windows = await Engine.ListWindowsAsync(visible_only, title_filter, max, cancellationToken);
            return new { count = windows.Count, windows };
        });

    [McpServerTool(Name = "desktop.window"), Description("One window by handle.")]
    public async Task<string> Window(
        [Description("Window handle")] long handle,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var window = await Engine.GetWindowAsync(handle, cancellationToken);
            if (window is null) throw new BridgeToolException("desktop.window_not_found", "no window with handle " + handle);
            return window;
        });

    [McpServerTool(Name = "desktop.foreground_window"), Description("The window that currently has focus.")]
    public async Task<string> ForegroundWindow(CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var window = await Engine.GetForegroundWindowAsync(cancellationToken);
            if (window is null) throw new BridgeToolException("desktop.no_foreground_window", "no foreground window");
            return window;
        });

    [McpServerTool(Name = "desktop.activate_window"), Description("Restores and brings a window to the foreground.")]
    public async Task<string> ActivateWindow(
        [Description("Window handle")] long handle,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var ok = await Engine.ActivateWindowAsync(handle, cancellationToken);
            return new { handle, activated = ok };
        });

    [McpServerTool(Name = "desktop.set_window_state"), Description("Minimise, maximise, restore or close a window.")]
    public async Task<string> SetWindowState(
        [Description("Window handle")] long handle,
        [Description("minimize, maximize, restore or close")] string state,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () => (object?)await Engine.SetWindowStateAsync(handle, state, cancellationToken));

    [McpServerTool(Name = "desktop.move_window"), Description("Moves and resizes a window without activating it.")]
    public async Task<string> MoveWindow(
        [Description("Window handle")] long handle,
        [Description("Left edge in screen pixels")] int x,
        [Description("Top edge in screen pixels")] int y,
        [Description("Width in pixels")] int width,
        [Description("Height in pixels")] int height,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () => (object?)await Engine.MoveWindowAsync(handle, x, y, width, height, cancellationToken));

    [McpServerTool(Name = "desktop.move_mouse"), Description("Moves the pointer to absolute screen coordinates.")]
    public async Task<string> MoveMouse(
        [Description("Screen x")] int x,
        [Description("Screen y")] int y,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            await Engine.MoveMouseAsync(x, y, cancellationToken);
            return new { x, y, moved = true };
        });

    [McpServerTool(Name = "desktop.click"), Description("Clicks a mouse button at absolute screen coordinates.")]
    public async Task<string> Click(
        [Description("Screen x")] int x,
        [Description("Screen y")] int y,
        [Description("left, right or middle")] string button = "left",
        [Description("Number of clicks")] int clicks = 1,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            await Engine.ClickAsync(x, y, button, clicks, cancellationToken);
            return new { x, y, button, clicks, clicked = true };
        });

    [McpServerTool(Name = "desktop.scroll"), Description("Scrolls the wheel at absolute screen coordinates. Positive delta scrolls up.")]
    public async Task<string> Scroll(
        [Description("Screen x")] int x,
        [Description("Screen y")] int y,
        [Description("Wheel delta, typically 120 per notch")] int delta = 120,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            await Engine.ScrollAsync(x, y, delta, cancellationToken);
            return new { x, y, delta, scrolled = true };
        });

    [McpServerTool(Name = "desktop.type_text"), Description("Types unicode text into whatever has focus.")]
    public async Task<string> TypeText(
        [Description("Text to type")] string text,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            await Engine.TypeTextAsync(text, cancellationToken);
            return new { characters = text?.Length ?? 0, typed = true };
        });

    [McpServerTool(Name = "desktop.send_keys"), Description("Sends a key chord such as ctrl+shift+t, alt+f4 or enter to the focused window.")]
    public async Task<string> SendKeys(
        [Description("Chord, for example ctrl+c or alt+tab")] string chord,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var parsed = KeyChordParser.Parse(chord);
            await Engine.SendKeysAsync(chord, cancellationToken);
            return new { chord, modifiers = parsed.Modifiers.ToString(), key = parsed.Key, sent = true };
        });

    [McpServerTool(Name = "desktop.clipboard_get"), Description("Reads text from the clipboard.")]
    public async Task<string> ClipboardGet(CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () => new { text = await Engine.GetClipboardTextAsync(cancellationToken) });

    [McpServerTool(Name = "desktop.clipboard_set"), Description("Writes text to the clipboard.")]
    public async Task<string> ClipboardSet(
        [Description("Text to place on the clipboard")] string text,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            await Engine.SetClipboardTextAsync(text, cancellationToken);
            return new { characters = text?.Length ?? 0, set = true };
        });

    [McpServerTool(Name = "desktop.uia_find"), Description("Finds UI Automation elements inside a window by name, automation id or control type. Results are indexed for desktop.uia_action.")]
    public async Task<string> UiaFind(
        [Description("Window handle")] long window_handle,
        [Description("Element name substring")] string? name = null,
        [Description("Exact automation id")] string? automation_id = null,
        [Description("Control type such as Button, Edit, MenuItem")] string? control_type = null,
        [Description("Maximum elements")] int max = 100,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () =>
        {
            var elements = await Engine.FindElementsAsync(window_handle, name, automation_id, control_type, max, cancellationToken);
            return new { window_handle, count = elements.Count, elements };
        });

    [McpServerTool(Name = "desktop.uia_action"), Description("Acts on an element returned by the last desktop.uia_find for that window: invoke, click, set_value, focus, expand or collapse.")]
    public async Task<string> UiaAction(
        [Description("Window handle used in desktop.uia_find")] long window_handle,
        [Description("Element index from that result")] int index,
        [Description("invoke, click, set_value, focus, expand or collapse")] string action,
        [Description("Value for set_value")] string? value = null,
        CancellationToken cancellationToken = default)
        => await ToolResult.GuardAsync(async () => (object?)await Engine.ActOnElementAsync(window_handle, index, action, value, cancellationToken));
}
