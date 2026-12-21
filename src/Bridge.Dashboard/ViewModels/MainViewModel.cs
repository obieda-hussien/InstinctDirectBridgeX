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
    public RelayCommand CreatePairingCommand { get; }
    public ObservableCollection<string> Profiles { get; } = new();

    private bool _loadingProfile;

    public MainViewModel()
    {
        RefreshCommand = new RelayCommand(() => _ = RefreshAsync());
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
