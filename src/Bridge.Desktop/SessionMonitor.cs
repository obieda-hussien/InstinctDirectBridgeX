using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Bridge.Engines;
using Microsoft.Win32;

namespace Bridge.Desktop;

/// <summary>
/// Watches the interactive Windows session: which session the host lives in, who is logged on, whether
/// it is locked or disconnected, and every logon/logoff/lock/unlock/session change it sees. Desktop tools
/// ask this before they touch the screen, so a locked or session-0 host reports a clear state instead of
/// returning a black screenshot or silent input.
/// </summary>
public sealed class SessionMonitor : IDisposable
{
    private readonly object _gate = new();
    private readonly Queue<string> _events = new();
    private DesktopSessionState _state;
    private string? _lastEvent;
    private string? _lastEventAt;
    private bool _subscribed;

    /// <summary>The console session id, or 0 when Windows cannot report one.</summary>
    public static uint ActiveConsoleSessionId()
    {
        if (!OperatingSystem.IsWindows()) return 0;
        try { return WTSGetActiveConsoleSessionId(); } catch { return 0; }
    }

    public SessionMonitor()
    {
        _state = Probe();
        if (OperatingSystem.IsWindows()) Subscribe();
    }

    public DesktopSessionState Current
    {
        get { lock (_gate) return _state; }
    }

    public IReadOnlyList<string> RecentEvents
    {
        get { lock (_gate) return _events.ToArray(); }
    }

    /// <summary>Re-reads the session and updates the cached state.</summary>
    public DesktopSessionState Refresh()
    {
        var state = Probe(_lastEvent, _lastEventAt);
        lock (_gate) _state = state;
        return state;
    }

    public void EnsureDesktopAvailable()
    {
        var state = Refresh();
        if (state.CanAutomateDesktop) return;
        throw new BridgeToolException("desktop.no_interactive_session", state.Reason);
    }

    private void Subscribe()
    {
        if (_subscribed) return;
        try
        {
            SystemEvents.SessionSwitch += OnSessionSwitch;
            SystemEvents.SessionEnding += OnSessionEnding;
            _subscribed = true;
        }
        catch { /* events are a nicety; polling still works */ }
    }

    private void OnSessionEnding(object sender, SessionEndingEventArgs e) => Note("session_ending:" + e.Reason);

    private void OnSessionSwitch(object sender, SessionSwitchEventArgs e) => Note("session_switch:" + e.Reason);

    private void Note(string description)
    {
        lock (_gate)
        {
            _lastEvent = description;
            _lastEventAt = DateTimeOffset.UtcNow.ToString("O");
            _events.Enqueue(_lastEventAt + " " + description);
            while (_events.Count > 64) _events.Dequeue();
        }
        Refresh();
    }

    private static DesktopSessionState Probe(string? lastEvent = null, string? lastEventAt = null)
    {
        if (!OperatingSystem.IsWindows())
        {
            return SessionPolicy.Evaluate(0, 0, null, false, false, isServiceHost: false,
                lastEvent, lastEventAt) with
            {
                Availability = DesktopAvailability.SessionZero,
                Reason = "desktop sessions are a Windows concept; this host is not Windows"
            };
        }

        try
        {
            var processId = (uint)Environment.ProcessId;
            if (!ProcessIdToSessionId(processId, out var sessionId)) sessionId = 0;
            var activeConsole = (int)WTSGetActiveConsoleSessionId();

            var user = QueryString(sessionId, WTS_INFO_CLASS.WTSUserName);
            var connectState = QueryConnectState(sessionId);
            var locked = connectState == WTS_CONNECTSTATE_CLASS.WTSDisconnected ? false : IsLocked(sessionId);
            var connected = connectState is WTS_CONNECTSTATE_CLASS.WTSActive or WTS_CONNECTSTATE_CLASS.WTSConnected;
            var isServiceHost = sessionId == 0 || Environment.UserInteractive == false;

            return SessionPolicy.Evaluate(sessionId, activeConsole, user, locked, connected, isServiceHost, lastEvent, lastEventAt);
        }
        catch (Exception ex)
        {
            return SessionPolicy.Evaluate(0, 0, null, false, false, true, lastEvent, lastEventAt) with
            {
                Reason = "could not read the Windows session state: " + ex.Message
            };
        }
    }

    /// <summary>True when the current desktop is the Winlogon secure desktop rather than the user's desktop.</summary>
    private static bool IsLocked(int sessionId)
    {
        var desktop = OpenInputDesktop(0, false, DESKTOP_READOBJECTS | DESKTOP_SWITCHDESKTOP);
        if (desktop == IntPtr.Zero) return true;
        try
        {
            var name = new StringBuilder(256);
            if (!GetUserObjectInformation(desktop, UOI_NAME, name, name.Capacity, out _)) return true;
            return name.ToString().Contains("Winlogon", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    private static string? QueryString(int sessionId, WTS_INFO_CLASS infoClass)
    {
        var buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, infoClass, out buffer, out var bytes) || buffer == IntPtr.Zero)
                return null;
            return bytes > 1 ? Marshal.PtrToStringUni(buffer) : null;
        }
        catch { return null; }
        finally
        {
            if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
        }
    }

    private static WTS_CONNECTSTATE_CLASS QueryConnectState(int sessionId)
    {
        var buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTS_INFO_CLASS.WTSConnectState, out buffer, out var bytes)
                || buffer == IntPtr.Zero || bytes < 4)
                return WTS_CONNECTSTATE_CLASS.WTSActive;
            return (WTS_CONNECTSTATE_CLASS)Marshal.ReadInt32(buffer);
        }
        catch { return WTS_CONNECTSTATE_CLASS.WTSActive; }
        finally
        {
            if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
        }
    }

    public void Dispose()
    {
        if (!_subscribed) return;
        try
        {
            SystemEvents.SessionSwitch -= OnSessionSwitch;
            SystemEvents.SessionEnding -= OnSessionEnding;
        }
        catch { }
        _subscribed = false;
    }

    private const uint DESKTOP_READOBJECTS = 0x0001;
    private const uint DESKTOP_SWITCHDESKTOP = 0x0100;
    private const int UOI_NAME = 2;

    private enum WTS_INFO_CLASS
    {
        WTSInitialProgram = 0,
        WTSApplicationName = 1,
        WTSWorkingDirectory = 2,
        WTSOEMId = 3,
        WTSSessionId = 4,
        WTSUserName = 5,
        WTSWinStationName = 6,
        WTSDomainName = 7,
        WTSConnectState = 8
    }

    private enum WTS_CONNECTSTATE_CLASS
    {
        WTSActive = 0,
        WTSConnected = 1,
        WTSConnectQuery = 2,
        WTSShadow = 3,
        WTSDisconnected = 4,
        WTSIdle = 5,
        WTSListen = 6,
        WTSReset = 7,
        WTSDown = 8,
        WTSInit = 9
    }

    [DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out int sessionId);

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int sessionId, WTS_INFO_CLASS infoClass,
        out IntPtr buffer, out int bytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint desiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseDesktop(IntPtr desktop);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder info, int length, out int lengthNeeded);
}
