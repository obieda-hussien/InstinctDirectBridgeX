using System.Collections.ObjectModel;
using Bridge.Core.Contracts;
using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

public sealed class MainViewModel : ObservableObject, IDisposable
{
    private readonly AdminApiClient _api = new();
    private bool _refreshing;

    public ObservableCollection<ConnectionRowDto> Connections { get; } = new();

    /// <summary>The version the dashboard was built as, so the footer cannot drift from the release.</summary>
    public string VersionLabel
    {
        get
        {
            var version = typeof(MainViewModel).Assembly.GetName().Version;
            var text = version is null ? "unknown" : version.ToString(3);
            return "v" + text + "  -  local admin API only";
        }
    }
    public ObservableCollection<PermissionRowDto> Permissions { get; } = new();
    public ObservableCollection<TaskRowDto> Tasks { get; } = new();
    public ObservableCollection<LogRowDto> Log { get; } = new();

    public RelayCommand RefreshCommand { get; }
    public RelayCommand ToggleTunnelCommand { get; }
    public RelayCommand CreatePairingCommand { get; }
    public ObservableCollection<string> Profiles { get; } = new();

    private bool _loadingProfile;

    public MainViewModel()
    {
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
        ToggleTunnelCommand = new RelayCommand(() => _ = ToggleTunnelAsync());
        CreatePairingCommand = new RelayCommand(() => _ = CreatePairingAsync());
        DataDirectory = _api.DataDirectory;
        EndpointHint = _api.BaseUrl;
    }

    private bool _online;
    public bool IsOnline { get => _online; private set { if (Set(ref _online, value)) { Raise(nameof(StatusText)); Raise(nameof(StatusBrush)); } } }

    public string StatusText => IsOnline ? "BRIDGE ONLINE" : "BRIDGE OFFLINE";
    public string StatusBrush => IsOnline ? "#34D399" : "#F87171";

    private string _endpoint = "-";
    public string Endpoint { get => _endpoint; private set => Set(ref _endpoint, value); }

    private string _deviceName = "-";
    public string DeviceName { get => _deviceName; private set => Set(ref _deviceName, value); }

    private string _deviceOs = "-";
    public string DeviceOs { get => _deviceOs; private set => Set(ref _deviceOs, value); }

    private string _deviceUser = "-";
    public string DeviceUser { get => _deviceUser; private set => Set(ref _deviceUser, value); }

    private string _profile = "-";
    public string Profile { get => _profile; private set => Set(ref _profile, value); }

    private string _uptime = "-";
    public string Uptime { get => _uptime; private set => Set(ref _uptime, value); }

    private string _toolsTotal = "0";
    public string ToolsTotal { get => _toolsTotal; private set => Set(ref _toolsTotal, value); }

    private string _tasksRunning = "0";
    public string TasksRunning { get => _tasksRunning; private set => Set(ref _tasksRunning, value); }

    private string _tasksPending = "0";
    public string TasksPending { get => _tasksPending; private set => Set(ref _tasksPending, value); }

    private string _connectionsActive = "0";
    public string ConnectionsActive { get => _connectionsActive; private set => Set(ref _connectionsActive, value); }

    private string _lastAudit = "-";
    public string LastAudit { get => _lastAudit; private set => Set(ref _lastAudit, value); }

    private string _classification = "-";
    public string Classification { get => _classification; private set => Set(ref _classification, value); }

    private string _publicIp = "-";
    public string PublicIp { get => _publicIp; private set => Set(ref _publicIp, value); }

    private string _gateway = "-";
    public string Gateway { get => _gateway; private set => Set(ref _gateway, value); }

    private string _httpsText = "-";
    public string HttpsText { get => _httpsText; private set => Set(ref _httpsText, value); }

    private string _oauthText = "-";
    public string OauthText { get => _oauthText; private set => Set(ref _oauthText, value); }

    private string _reachability = "-";
    public string Reachability { get => _reachability; private set => Set(ref _reachability, value); }

    private string _errorText = "";
    public string ErrorText { get => _errorText; private set => Set(ref _errorText, value); }

    private string _pairingCode = "-";
    public string PairingCode { get => _pairingCode; private set => Set(ref _pairingCode, value); }

    private string _pairingExpiry = "Press the button to issue a one-time code.";
    public string PairingExpiry { get => _pairingExpiry; private set => Set(ref _pairingExpiry, value); }

    // ---- internet exposure ----
    // The dashboard owns the tunnel: it is the only place it can be switched on, and while it is on the
    // window says so in words, in colour, and with the address that is actually reachable.

    private bool _tunnelRunning;
    public bool TunnelRunning
    {
        get => _tunnelRunning;
        private set
        {
            if (!Set(ref _tunnelRunning, value)) return;
            Raise(nameof(TunnelStateText));
            Raise(nameof(TunnelStateBrush));
            Raise(nameof(TunnelToggleText));
            Raise(nameof(TunnelBannerText));
        }
    }

    public string TunnelStateText => TunnelRunning ? "REACHABLE FROM THE INTERNET" : "LOCAL ONLY";
    public string TunnelStateBrush => TunnelRunning ? "#F87171" : "#34D399";
    public string TunnelToggleText => TunnelRunning ? "Disconnect from the internet" : "Connect to the internet";
    public string TunnelBannerText => TunnelRunning
        ? "This machine is reachable from the internet right now at " + TunnelUrl + " - anyone with a valid token can reach it. Press Disconnect to close it."
        : "";

    private string _tunnelUrl = "-";
    public string TunnelUrl
    {
        get => _tunnelUrl;
        private set { if (Set(ref _tunnelUrl, value)) Raise(nameof(TunnelBannerText)); }
    }

    private string _tunnelThumbprint = "-";
    public string TunnelThumbprint { get => _tunnelThumbprint; private set => Set(ref _tunnelThumbprint, value); }

    private string _tunnelDetail = "Checking the tunnel state...";
    public string TunnelDetail { get => _tunnelDetail; private set => Set(ref _tunnelDetail, value); }

    private bool _tunnelBusy;

    private async Task ToggleTunnelAsync()
    {
        if (_tunnelBusy) return;
        _tunnelBusy = true;
        TunnelDetail = TunnelRunning ? "Closing the tunnel and confirming the address is gone..." : "Starting the tunnel client...";
        try
        {
            if (TunnelRunning)
            {
                var stopped = await _api.StopTunnelAsync();
                if (stopped is null)
                {
                    TunnelDetail = "The stop request failed: " + (_api.LastError ?? "no answer from the bridge");
                }
                else if (!stopped.Ok)
                {
                    // Never dress a failed kill switch as success.
                    TunnelDetail = "STOP NOT CONFIRMED: " + (stopped.Error ?? "the address may still answer") +
                                   ". Treat this machine as exposed and close the bridge from the tray or Task Manager.";
                }
                else
                {
                    TunnelDetail = "Tunnel closed. The public address no longer answers; the bridge is local again.";
                }
            }
            else
            {
                var started = await _api.StartTunnelAsync();
                TunnelDetail = started is { Ok: true }
                    ? "Tunnel is up at " + started.PublicUrl + ". Turn it off when you are done."
                    : "The tunnel did not start: " + (started?.Error ?? _api.LastError ?? "no answer from the bridge");
            }
        }
        finally
        {
            _tunnelBusy = false;
            await RefreshTunnelAsync();
        }
    }

    private async Task RefreshTunnelAsync()
    {
        var tunnel = await _api.GetTunnelAsync();
        if (tunnel is null)
        {
            TunnelDetail = "Tunnel state unknown: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        TunnelRunning = tunnel.Running;
        TunnelUrl = string.IsNullOrWhiteSpace(tunnel.PublicUrl) ? "-" : tunnel.PublicUrl!;
        TunnelThumbprint = string.IsNullOrWhiteSpace(tunnel.CertificateThumbprint)
            ? "not available (HTTPS is off)"
            : tunnel.CertificateThumbprint!;
        if (!string.IsNullOrWhiteSpace(tunnel.LastError)) TunnelDetail = tunnel.LastError!;
        else if (tunnel.Running) TunnelDetail = "Up since " + ShortTime(tunnel.StartedAt) + ".";
        else if (!tunnel.ClientFound) TunnelDetail = "The tunnel client (cloudflared.exe) was not found next to the bridge.";
        else TunnelDetail = "Off. The bridge answers on this machine only.";
    }

    private string _selectedProfile = "";
    public string SelectedProfile
    {
        get => _selectedProfile;
        set
        {
            if (!Set(ref _selectedProfile, value)) return;
            if (!_loadingProfile && !string.IsNullOrWhiteSpace(value)) _ = ChangeProfileAsync(value);
        }
    }

    public string DataDirectory { get; }
    public string RootUrl => _api.RootUrl;

    /// <summary>Shown while the dashboard is waiting for the host, and if the host never arrives.</summary>
    public void ReportStartupProgress(string text) => ErrorText = text;

    public void ReportStartupFailure(string text)
    {
        IsOnline = false;
        ErrorText = text;
    }
    public string EndpointHint { get; }

    public async Task RefreshAsync()
    {
        if (_refreshing) return;
        _refreshing = true;
        try
        {
            var status = await _api.GetStatusAsync();
            if (status is null)
            {
                IsOnline = false;
                ErrorText = "Cannot reach the bridge admin API at " + EndpointHint
                    + (string.IsNullOrWhiteSpace(_api.LastError) ? "" : " - " + _api.LastError)
                    + (_api.LastState == Bridge.Dashboard.Services.BridgeReachability.Unauthorized
                        ? " Press Refresh once the host is running; the dashboard re-reads its token every time."
                        : "");
                return;
            }

            IsOnline = true;
            ErrorText = _api.LastError ?? "";
            Endpoint = status.McpEndpoint;
            HttpsText = status.HttpsEnabled ? "HTTPS" : "HTTP";
            OauthText = status.OAuthEnabled ? "OAuth 2.1 PKCE" : "Pairing only";
            Profile = status.ActiveProfile;
            ToolsTotal = status.ToolsTotal.ToString();
            TasksRunning = status.TasksRunning.ToString();
            TasksPending = status.TasksPending.ToString();
            ConnectionsActive = status.ConnectionsActive.ToString();
            LastAudit = ShortTime(status.LastAuditAt);
            Uptime = FormatUptime(status.UptimeSeconds);
            if (status.Device is { } d)
            {
                DeviceName = d.Name;
                DeviceOs = d.Os + " " + d.OsVersion + " (" + d.Architecture + ")";
                DeviceUser = d.UserName + (d.IsElevated ? "  [elevated]" : "");
            }
            if (status.Network is { } n)
            {
                Classification = n.Classification;
                PublicIp = n.PublicIPv4 ?? n.PublicIPv6 ?? "-";
                Gateway = n.Gateway ?? "-";
                Reachability = n.ReachabilityNote ?? "-";
            }

            var profileState = await _api.GetProfileAsync();
            if (profileState is not null)
            {
                _loadingProfile = true;
                try
                {
                    if (Profiles.Count == 0)
                        foreach (var name in profileState.Available) Profiles.Add(name);
                    if (!string.IsNullOrWhiteSpace(profileState.Active) && _selectedProfile != profileState.Active)
                    {
                        _selectedProfile = profileState.Active;
                        Raise(nameof(SelectedProfile));
                    }
                }
                finally { _loadingProfile = false; }
            }

            await RefreshTunnelAsync();
            Replace(Connections, await _api.GetConnectionsAsync());
            Replace(Permissions, await _api.GetPermissionsAsync());
            Replace(Tasks, await _api.GetTasksAsync());
            Replace(Log, await _api.GetLogAsync());
        }
        finally
        {
            _refreshing = false;
        }
    }

    private async Task CreatePairingAsync()
    {
        var pairing = await _api.CreatePairingAsync();
        if (pairing is null)
        {
            PairingCode = "-";
            PairingExpiry = "Could not issue a code: " + (_api.LastError ?? "the bridge did not answer");
            return;
        }
        PairingCode = pairing.Code;
        PairingExpiry = "Valid until " + (DateTimeOffset.TryParse(pairing.ExpiresAt, out var expiry)
            ? expiry.ToLocalTime().ToString("HH:mm:ss")
            : pairing.ExpiresAt) + " - paste it into the client once.";
    }

    private async Task ChangeProfileAsync(string name)
    {
        var result = await _api.SetProfileAsync(name);
        if (result is null)
        {
            ErrorText = "Could not change the permission profile: " + (_api.LastError ?? "no answer");
            return;
        }
        ErrorText = "";
        Profile = result.Active;
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T>? items)
    {
        if (items is null) return;
        target.Clear();
        foreach (var item in items) target.Add(item);
    }

    private static string ShortTime(string? iso)
        => DateTimeOffset.TryParse(iso, out var ts) ? ts.ToLocalTime().ToString("HH:mm:ss") : "-";

    private static string FormatUptime(long seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        if (span.TotalDays >= 1) return $"{(int)span.TotalDays}d {span.Hours}h";
        if (span.TotalHours >= 1) return $"{(int)span.TotalHours}h {span.Minutes}m";
        return $"{span.Minutes}m {span.Seconds}s";
    }

    public void Dispose() => _api.Dispose();
}
