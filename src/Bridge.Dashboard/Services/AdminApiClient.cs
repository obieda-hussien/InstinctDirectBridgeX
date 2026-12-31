using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using Bridge.Core.Configuration;
using Bridge.Core.Contracts;

namespace Bridge.Dashboard.Services;

/// <summary>Why the dashboard can or cannot talk to the bridge, kept separate so the window stops
/// describing every failure as a refused connection.</summary>
public enum BridgeReachability
{
    Unknown,
    Online,
    HostNotRunning,
    Unauthorized,
    CertificateRejected,
    Timeout
}

/// <summary>
/// Reads the bridge's local admin API. Loopback only, pinned to the bridge certificate,
/// and authorized with the per-install admin token the server writes into the data directory.
/// </summary>
public sealed class AdminApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly HttpClient _longHttp;
    private readonly string _baseUrl;
    private readonly string _tokenPath;
    private string? _token;
    private DateTime _tokenStamp = DateTime.MinValue;
    public string? LastError { get; private set; }

    /// <summary>Why the last call failed, so the window can say something true instead of guessing.</summary>
    public BridgeReachability LastState { get; private set; } = BridgeReachability.Unknown;
    public string DataDirectory { get; }
    public string BaseUrl => _baseUrl;

    /// <summary>The loopback origin, for the readiness probe that runs before any admin call.</summary>
    public string RootUrl { get; }

    public AdminApiClient()
    {
        var options = BridgeConfigLoader.Load();
        DataDirectory = options.DataDirectory;
        var scheme = options.Server.RequireHttps ? "https" : "http";
        var host = string.IsNullOrWhiteSpace(options.Server.BindAddress) ? "127.0.0.1" : options.Server.BindAddress;
        if (host is "0.0.0.0" or "::" or "*") host = "127.0.0.1";
        RootUrl = scheme + "://" + host + ":" + options.Server.Port;
        _baseUrl = RootUrl + options.Server.AdminPath.TrimEnd('/');

        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = ValidatePinnedCertificate
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        // The agent download is ~12 MB through ngrok's release host; a five second budget would abort it
        // mid-file. Same pinned certificate validation, longer patience.
        _longHttp = new HttpClient(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = ValidatePinnedCertificate
        }) { Timeout = TimeSpan.FromMinutes(5) };
        _tokenPath = Path.Combine(DataDirectory, "dashboard.token");
    }

    /// <summary>
    /// The admin token is read per request, not once at construction. The dashboard is often opened
    /// before the host has ever run, and in that order the token file does not exist yet; caching the
    /// absence would leave every later request unauthorized until the app was restarted.
    /// </summary>
    private string? ReadToken(bool force = false)
    {
        try
        {
            if (!File.Exists(_tokenPath)) { _token = null; return null; }
            var stamp = File.GetLastWriteTimeUtc(_tokenPath);
            if (!force && _token is not null && stamp == _tokenStamp) return _token;
            // The host keeps this token protected (DPAPI on Windows). A build from before that wrote it as
            // plain hex, so the plain read stays as the fallback for one version - the window must still be
            // able to talk to a host that has not been upgraded yet.
            _token = Bridge.Core.Security.SecretStore.Read(_tokenPath)?.Trim()
                ?? File.ReadAllText(_tokenPath).Trim();
            _tokenStamp = stamp;
            return string.IsNullOrWhiteSpace(_token) ? null : _token;
        }
        catch { return null; }
    }

    /// <summary>
    /// Trusts the loopback certificate only when its thumbprint matches the one the bridge wrote locally.
    ///
    /// The pin is re-read when it does not match. An upgrade can replace the certificate, and the dashboard
    /// often starts before the host has finished writing the new thumbprint: comparing against the copy read
    /// at the wrong moment turned "the certificate changed" into "the bridge is offline", which is a lie about
    /// a host that is running. One re-read, then the answer stands.
    /// </summary>
    private bool ValidatePinnedCertificate(HttpRequestMessage request, X509Certificate2? cert, X509Chain? chain, System.Net.Security.SslPolicyErrors errors)
    {
        if (cert is null) return false;
        var pinPath = Path.Combine(DataDirectory, "certs", "bridge-thumbprint.txt");
        if (!File.Exists(pinPath)) return errors == System.Net.Security.SslPolicyErrors.None;
        try
        {
            if (Matches(cert, File.ReadAllText(pinPath))) return true;

            // The host may have rotated the certificate between our read and this handshake.
            Thread.Sleep(50);
            if (Matches(cert, File.ReadAllText(pinPath))) return true;

            LastCertificateProblem = "the certificate this bridge presents (" + Short(cert.Thumbprint) +
                ") is not the one it wrote down (" + Short(File.ReadAllText(pinPath).Trim()) + ")";
            return false;
        }
        catch { return false; }
    }

    private static bool Matches(X509Certificate2 cert, string expectedText)
    {
        var expected = expectedText.Trim().Replace(":", "").ToUpperInvariant();
        return expected.Length > 0 && string.Equals(cert.Thumbprint?.ToUpperInvariant(), expected, StringComparison.Ordinal);
    }

    private static string Short(string? value) =>
        string.IsNullOrWhiteSpace(value) ? "none" : (value.Length <= 16 ? value : value[..16] + "...");

    /// <summary>Why the last admin call failed at the TLS layer, if it did. Empty when it did not.</summary>
    public string LastCertificateProblem { get; private set; } = "";

    public Task<BridgeStatusDto?> GetStatusAsync(CancellationToken ct = default)
        => GetAsync<BridgeStatusDto>("/status", ct);

    /// <summary>The read-only page a phone can open. Null on a host that predates it.</summary>
    public Task<MobileStatusDto?> GetMobileAsync(CancellationToken ct = default)
        => GetAsync<MobileStatusDto>("/mobile", ct);

    /// <summary>Turns the phone page on or off. The host writes the setting and applies it at once.</summary>
    public Task<MobileEnableResultDto?> SetMobileEnabledAsync(bool enabled, CancellationToken ct = default)
        => SendAsync<MobileEnableResultDto>(HttpMethod.Post, "/mobile/enable", JsonContent.Create(new { enabled }), ct);

    /// <summary>Issues a new link and kills the previous one at the same moment.</summary>
    public Task<MobileStatusDto?> RevokeMobileSessionAsync(string id, CancellationToken ct = default)
        => SendAsync<MobileStatusDto>(HttpMethod.Post, "/mobile/session/" + Uri.EscapeDataString(id) + "/revoke", JsonContent.Create(new { }), ct);

    public Task<MobileStatusDto?> RegenerateMobileAsync(CancellationToken ct = default)
        => SendAsync<MobileStatusDto>(HttpMethod.Post, "/mobile/pairing", JsonContent.Create(new { }), ct);

    /// <summary>Signs out every phone at once. The one button for "I do not recognise these".</summary>
    public Task<MobileStatusDto?> SignOutEveryPhoneAsync(CancellationToken ct = default)
        => SendAsync<MobileStatusDto>(HttpMethod.Post, "/mobile/token", JsonContent.Create(new { }), ct);

    /// <summary>What the owner has said his phone may start. Null on a host that predates the list.</summary>
    public Task<SavedTasksDto?> GetSavedTasksAsync(CancellationToken ct = default)
        => GetAsync<SavedTasksDto>("/saved-tasks", ct);

    public Task<SavedTaskResultDto?> AddSavedTaskAsync(string name, string tool, string arguments, CancellationToken ct = default)
        => SendAsync<SavedTaskResultDto>(HttpMethod.Post, "/saved-tasks",
            JsonContent.Create(new { name, tool, arguments }), ct);

    public Task<SavedTaskResultDto?> RemoveSavedTaskAsync(string id, CancellationToken ct = default)
        => SendAsync<SavedTaskResultDto>(HttpMethod.Post, "/saved-tasks/" + Uri.EscapeDataString(id) + "/remove",
            JsonContent.Create(new { }), ct);

    /// <summary>Tool groups: what is on, and which tools each one covers. Null on an older host.</summary>
    public Task<ToolGroupsDto?> GetGroupsAsync(CancellationToken ct = default)
        => GetAsync<ToolGroupsDto>("/groups", ct);

    /// <summary>One group switch. Turning a group off refuses its tools by name; it can never turn one on.</summary>
    public Task<GroupSwitchDto?> SetGroupAsync(string name, bool allowed, CancellationToken ct = default)
        => SendAsync<GroupSwitchDto>(HttpMethod.Post, "/groups/" + Uri.EscapeDataString(name),
            JsonContent.Create(new { allowed }), ct);

    /// <summary>The journal, checked rather than trusted. Null on a host that predates the route.</summary>
    public Task<AuditVerifyDto?> VerifyAuditAsync(CancellationToken ct = default)
        => GetAsync<AuditVerifyDto>("/audit/verify", ct);

    /// <summary>
    /// Writes a new admin token. The old one keeps working for five minutes, so this window is not logged out
    /// by the click that asked for it - it re-reads the file on its next request.
    /// </summary>
    public Task<RotateTokenDto?> RotateAdminTokenAsync(CancellationToken ct = default)
        => SendAsync<RotateTokenDto>(HttpMethod.Post, "/token/rotate", JsonContent.Create(new { }), ct);

    /// <summary>The OmniLink peer. Null on an older host that has no /omni/status route.</summary>
    public Task<OmniStatusDto?> GetOmniAsync(CancellationToken ct = default)
        => GetAsync<OmniStatusDto>("/omni/status", ct);

    /// <summary>The conversation on this machine. Null on a host that predates the route.</summary>
    public Task<ChatDto?> GetChatAsync(string? thread = null, int limit = 50, CancellationToken ct = default)
        => GetAsync<ChatDto>("/chat?thread=" + Uri.EscapeDataString(thread ?? "") + "&limit=" + limit, ct);

    /// <summary>The owner writing into the conversation.</summary>
    public Task<ChatPostResultDto?> PostChatAsync(string text, string? thread = null, string? file = null, CancellationToken ct = default)
        => SendAsync<ChatPostResultDto>(HttpMethod.Post, "/chat", JsonContent.Create(new { text, thread, author = "owner", file }), ct);

    /// <summary>Tell the bridge the owner has read a thread.</summary>
    public Task<ChatReadResultDto?> MarkChatReadAsync(string? thread, CancellationToken ct = default)
        => SendAsync<ChatReadResultDto>(HttpMethod.Post, "/chat/read", JsonContent.Create(new { thread }), ct);

    /// <summary>The bytes of one attachment, written to a file the desktop can open.</summary>
    public async Task<string?> SaveChatAttachmentAsync(string id, CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("/chat/file/" + Uri.EscapeDataString(id), ct);
        if (!response.IsSuccessStatusCode) return null;
        var disposition = response.Content.Headers.ContentDisposition?.FileNameStar
                          ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                          ?? "attachment";
        var name = Path.GetFileName(disposition);
        var folder = Path.Combine(Path.GetTempPath(), "bridge-chat");
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        await using var target = File.Create(path);
        await response.Content.CopyToAsync(target, ct);
        return path;
    }

    /// <summary>The browser half. Null on a host that has no /browser/status route.</summary>
    public Task<BrowserStatusDto?> GetBrowserAsync(CancellationToken ct = default)
        => GetAsync<BrowserStatusDto>("/browser/status", ct);

    /// <summary>
    /// Peer keys: the ones this machine trusts, the ones waiting for the owner's answer, and the refused.
    /// Null on a host that predates the route.
    /// </summary>
    public Task<OmniPeersDto?> GetOmniPeersAsync(CancellationToken ct = default)
        => GetAsync<OmniPeersDto>("/omni/peers", ct);

    /// <summary>The owner's answer about one fingerprint. Approving is what writes the pin.</summary>
    public Task<OmniPeerAnswerDto?> AnswerOmniPeerAsync(string fingerprint, bool approve, string? tier = null, CancellationToken ct = default)
        => SendAsync<OmniPeerAnswerDto>(HttpMethod.Post,
            approve ? "/omni/peers/approve" : "/omni/peers/reject",
            JsonContent.Create(new { fingerprint, tier }), ct);

    /// <summary>
    /// Ends one live peer session. Not the same as refusing a key: the pin stays, and the peer may connect
    /// again on its next attempt. This is the answer to "stop talking to it now".
    /// </summary>
    public Task<OmniDisconnectDto?> DisconnectOmniAsync(string peer, CancellationToken ct = default)
        => SendAsync<OmniDisconnectDto>(HttpMethod.Post, "/omni/disconnect",
            JsonContent.Create(new { peer }), ct);

    public Task<List<ConnectionRowDto>?> GetConnectionsAsync(int limit = 100, CancellationToken ct = default)
        => GetAsync<List<ConnectionRowDto>>("/connections?limit=" + limit, ct);

    public Task<List<PermissionRowDto>?> GetPermissionsAsync(CancellationToken ct = default)
        => GetAsync<List<PermissionRowDto>>("/permissions", ct);

    public Task<List<TaskRowDto>?> GetTasksAsync(int limit = 100, CancellationToken ct = default)
        => GetAsync<List<TaskRowDto>>("/tasks?limit=" + limit, ct);

    public Task<List<LogRowDto>?> GetLogAsync(int limit = 200, CancellationToken ct = default)
        => GetAsync<List<LogRowDto>>("/log?limit=" + limit, ct);

    public Task<PairingCodeDto?> CreatePairingAsync(CancellationToken ct = default)
        => SendAsync<PairingCodeDto>(HttpMethod.Post, "/pairing", null, ct);

    public Task<TunnelStatusDto?> GetTunnelAsync(CancellationToken ct = default)
        => GetAsync<TunnelStatusDto>("/tunnel", ct);

    public Task<TunnelTokenResultDto?> SetTunnelTokenAsync(string token, CancellationToken ct = default)
        => SendAsync<TunnelTokenResultDto>(HttpMethod.Post, "/tunnel/token", JsonContent.Create(new { token }), ct);

    public Task<TunnelTokenResultDto?> ClearTunnelTokenAsync(CancellationToken ct = default)
        => SendAsync<TunnelTokenResultDto>(HttpMethod.Post, "/tunnel/token/clear", null, ct);

    public Task<TunnelHostnameResultDto?> SetTunnelHostnameAsync(string hostname, CancellationToken ct = default)
        => SendAsync<TunnelHostnameResultDto>(HttpMethod.Post, "/tunnel/hostname", JsonContent.Create(new { hostname }), ct);

    public Task<TunnelHostnameResultDto?> ClearTunnelHostnameAsync(CancellationToken ct = default)
        => SendAsync<TunnelHostnameResultDto>(HttpMethod.Post, "/tunnel/hostname/clear", null, ct);

    public async Task<AgentDownloadResultDto?> DownloadTunnelAgentAsync(CancellationToken ct = default)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _baseUrl + "/tunnel/agent/download");
            var token = ReadToken(force: true);
            if (token is not null) request.Headers.Add("X-Bridge-Admin-Token", token);
            using var response = await _longHttp.SendAsync(request, ct);
            var payload = await response.Content.ReadFromJsonAsync<AgentDownloadResultDto>(cancellationToken: ct);
            if (payload is null)
            {
                LastError = Describe(response.StatusCode);
                return new AgentDownloadResultDto(false, null, LastError);
            }
            LastError = payload.Ok ? null : payload.Error;
            return payload;
        }
        catch (Exception error)
        {
            LastState = Classify(error);
            LastError = Describe(LastState, error);
            return new AgentDownloadResultDto(false, null, LastError);
        }
    }

    public Task<AutoConnectDto?> SetAutoConnectAsync(bool enabled, CancellationToken ct = default)
        => SendAsync<AutoConnectDto>(HttpMethod.Post, "/tunnel/auto-connect", JsonContent.Create(new { enabled }), ct);

    public Task<StartupDto?> GetStartupAsync(CancellationToken ct = default)
        => SendAsync<StartupDto>(HttpMethod.Get, "/startup", null, ct);

    public Task<StartupDto?> SetStartupAsync(bool enabled, CancellationToken ct = default)
        => SendAsync<StartupDto>(HttpMethod.Post, "/startup", JsonContent.Create(new { enabled }), ct);

    public Task<TunnelStartResultDto?> StartTunnelAsync(CancellationToken ct = default)
        => SendAsync<TunnelStartResultDto>(HttpMethod.Post, "/tunnel/start", null, ct);

    public Task<TunnelStopResultDto?> StopTunnelAsync(CancellationToken ct = default)
        => SendAsync<TunnelStopResultDto>(HttpMethod.Post, "/tunnel/stop", null, ct);

    /// <summary>The administrator switch and the two facts that make it mean something: how many tools it
    /// governs, and when one of them last ran.</summary>
    public Task<ElevationStateDto?> GetElevationAsync(CancellationToken ct = default)
        => GetAsync<ElevationStateDto>("/elevation", ct);

    public Task<ElevationStateDto?> SetElevationAsync(bool enabled, CancellationToken ct = default)
        => SendAsync<ElevationStateDto>(HttpMethod.Post, "/elevation", JsonContent.Create(new { enabled }), ct);

    /// <summary>What is waiting for the owner, and the two answers. A change to the machine arrives here
    /// as a tool and a target, not as a sentence this window has to interpret.</summary>
    public Task<ConfirmationStateDto?> GetConfirmationsAsync(CancellationToken ct = default)
        => GetAsync<ConfirmationStateDto>("/confirmations", ct);

    public async Task<IReadOnlyList<GrantDto>> GetGrantsAsync(CancellationToken ct = default)
    {
        var response = await GetAsync<GrantListDto>("/grants", ct);
        return response?.Grants ?? new List<GrantDto>();
    }

    public Task<GrantCreatedDto?> CreateGrantAsync(string tool, string? target, int minutes, CancellationToken ct = default)
        => SendAsync<GrantCreatedDto>(HttpMethod.Post, "/grants",
            JsonContent.Create(new { tool, target, minutes }), ct);

    public async Task<IReadOnlyList<ClientRowDto>> GetClientsAsync(CancellationToken ct = default)
    {
        var response = await GetAsync<ClientListDto>("/clients", ct);
        return response?.Clients ?? new List<ClientRowDto>();
    }

    public Task<ClientChangedDto?> RevokeClientAsync(string id, CancellationToken ct = default)
        => SendAsync<ClientChangedDto>(HttpMethod.Post, "/clients/" + Uri.EscapeDataString(id) + "/revoke", null, ct);

    public Task<GrantRevokedDto?> RevokeGrantAsync(string id, CancellationToken ct = default)
        => SendAsync<GrantRevokedDto>(HttpMethod.Post, "/grants/" + Uri.EscapeDataString(id) + "/revoke", null, ct);

    public async Task<IReadOnlyList<FileTransferDto>> GetTransfersAsync(CancellationToken ct = default)
        => await GetAsync<List<FileTransferDto>>("/transfers", ct) ?? new List<FileTransferDto>();

    public Task<ConfirmationAnswerDto?> AnswerConfirmationAsync(string id, bool approve, CancellationToken ct = default)
        => SendAsync<ConfirmationAnswerDto>(HttpMethod.Post, "/confirmations/" + Uri.EscapeDataString(id),
            JsonContent.Create(new { decision = approve ? "approve" : "decline" }), ct);

    public Task<ConfirmationSwitchDto?> SetConfirmationSwitchAsync(bool enabled, CancellationToken ct = default)
        => SendAsync<ConfirmationSwitchDto>(HttpMethod.Post, "/confirmation-switch",
            JsonContent.Create(new { decision = enabled ? "on" : "off" }), ct);

    public Task<ProfileStateDto?> GetProfileAsync(CancellationToken ct = default)
        => GetAsync<ProfileStateDto>("/profile", ct);

    public async Task<ProfileStateDto?> SetProfileAsync(string name, CancellationToken ct = default)
    {
        var changed = await SendAsync<ProfileStateDto>(HttpMethod.Post, "/profile", JsonContent.Create(new ProfileChangeDto(name)), ct);
        return changed ?? await GetProfileAsync(ct);
    }

    private Task<T?> GetAsync<T>(string relative, CancellationToken ct)
        => SendAsync<T>(HttpMethod.Get, relative, null, ct);

    private async Task<T?> SendAsync<T>(HttpMethod method, string relative, HttpContent? content, CancellationToken ct)
    {
        var retried = false;
        while (true)
        {
            try
            {
                using var request = new HttpRequestMessage(method, _baseUrl + relative) { Content = content };
                var token = ReadToken(force: retried);
                if (token is not null) request.Headers.Add("X-Bridge-Admin-Token", token);

                using var response = await _http.SendAsync(request, ct);
                if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized && !retried)
                {
                    // The host may have written the token after this window opened, or rotated it.
                    retried = true;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                {
                    LastState = response.StatusCode == System.Net.HttpStatusCode.Unauthorized
                        ? BridgeReachability.Unauthorized
                        : BridgeReachability.Unknown;
                    LastError = Describe(response.StatusCode);
                    return default;
                }
                var payload = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
                LastError = null;
                LastState = BridgeReachability.Online;
                return payload;
            }
            catch (Exception ex)
            {
                LastState = Classify(ex);
                // A certificate that does not match the pin is a specific, fixable thing; saying "the bridge
                // did not answer" about a host that is running sends the owner looking in the wrong place.
                LastError = LastCertificateProblem is { Length: > 0 } problem
                    ? problem
                    : Describe(LastState, ex);
                return default;
            }
        }
    }

    private static BridgeReachability Classify(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is System.Net.Sockets.SocketException socket)
            {
                return socket.SocketErrorCode switch
                {
                    System.Net.Sockets.SocketError.ConnectionRefused => BridgeReachability.HostNotRunning,
                    System.Net.Sockets.SocketError.TimedOut => BridgeReachability.Timeout,
                    _ => BridgeReachability.Unknown
                };
            }
            if (current is System.Security.Authentication.AuthenticationException) return BridgeReachability.CertificateRejected;
            if (current is TaskCanceledException) return BridgeReachability.Timeout;
        }
        return BridgeReachability.Unknown;
    }

    private static string Describe(System.Net.HttpStatusCode code) => code switch
    {
        System.Net.HttpStatusCode.Unauthorized =>
            "the bridge refused the dashboard token (HTTP 401). If the host was started after this window, press Refresh.",
        System.Net.HttpStatusCode.Forbidden => "the bridge refused this request (HTTP 403).",
        _ => "the bridge answered HTTP " + (int)code + "."
    };

    private static string Describe(BridgeReachability state, Exception error) => state switch
    {
        BridgeReachability.HostNotRunning => "the bridge host is not running (connection refused on the loopback port).",
        BridgeReachability.CertificateRejected => "the bridge certificate does not match the one pinned on disk; the host may have regenerated it.",
        BridgeReachability.Timeout => "the bridge did not answer in time.",
        _ => error.GetBaseException().Message
    };

    public void Dispose()
    {
        _http.Dispose();
        _longHttp.Dispose();
    }
}

/// <summary>The administrator switch as the host reports it.</summary>
public sealed record ElevationStateDto(
    bool Enabled,
    IReadOnlyList<string>? GovernedTools,
    string? LastElevatedAt,
    string? LastElevatedTool);

/// <summary>One change waiting for the owner: what it would do, to what, and for how long it waits.</summary>
public sealed record ConfirmationWaitingDto(
    string Id,
    string Tool,
    string? Target,
    string? Client,
    string? RequestedAt,
    string? ExpiresAt);

public sealed record ConfirmationStateDto(
    bool Enabled,
    IReadOnlyList<ConfirmationWaitingDto>? Waiting,
    IReadOnlyList<string>? Covered);

public sealed record ConfirmationAnswerDto(string Id, string State);

/// <summary>A standing grant as the dashboard shows it: one tool, one target, and when it stops.</summary>
public sealed record GrantDto(string Id, string Tool, string? Target, string CreatedAt, string ExpiresAt, int Uses);

/// <summary>A file that arrived from a peer: what it is, how big, and which device sent it.</summary>
public sealed record FileTransferDto(string Ts, string Peer, string File, long Bytes, string Path);

public sealed record ConfirmationSwitchDto(bool Enabled, bool Previous);

/// <summary>
/// The OmniLink peer as the host reports it. "unavailable" carries a reason, so the dashboard can say why
/// instead of showing an empty panel; the fingerprint is the value the owner types into the phone.
/// </summary>
public sealed record SavedTaskDto(string Id, string Name, string Tool, string ArgumentsJson, string? CreatedAt);

public sealed record SavedTasksDto(IReadOnlyList<SavedTaskDto>? Tasks, int Limit);

public sealed record SavedTaskResultDto(SavedTaskDto? Task, string? Removed, string? Error);

public sealed record MobileEnableResultDto(bool Enabled, bool Previous, string? Config, string? Error);

public sealed record OmniPeerDto(string Fingerprint, string PeerId, string FirstSeen, string LastSeen, int Attempts, string? PairingCode);

public sealed record OmniPinnedDto(string Fingerprint, string Tier);

public sealed record OmniPeersDto(
    IReadOnlyList<OmniPinnedDto>? Pinned,
    IReadOnlyList<OmniPeerDto>? Pending,
    IReadOnlyList<string>? Rejected);

public sealed record GroupDto(string Name, bool Allowed, IReadOnlyList<string>? Tools);

public sealed record ToolGroupsDto(IReadOnlyList<GroupDto>? Groups);

public sealed record GroupSwitchDto(string? Group, bool? Allowed, string? Error);

public sealed record AuditVerifyDto(bool? Ok, int? CheckedRows, long? BrokenAt, string? Reason);

public sealed record RotateTokenDto(bool? Rotated, int? OverlapMinutes);

public sealed record OmniDisconnectDto(string? Disconnected, string? Error);

public sealed record OmniPeerAnswerDto(string? Approved, string? Rejected, string? Error);

public sealed record OmniStatusDto(
    string Status,
    string? PeerId,
    string? Fingerprint,
    int? Port,
    int? ProtocolVersion,
    IReadOnlyList<string>? Capabilities,
    string? Reason);

public sealed record GrantListDto(IReadOnlyList<GrantDto>? Grants, int MaxMinutes, int MaxGrants);

public sealed record GrantCreatedDto(GrantDto? Grant, string? Error);

public sealed record GrantRevokedDto(string? Revoked, string? Error);

/// <summary>Whether a browser with the extension is attached, and where the two halves live.</summary>
public sealed record BrowserStatusDto(
    bool Connected,
    string[] Extensions,
    long Requests,
    string? ExtensionPath,
    bool ExtensionInstalled,
    string? ManifestPath);

/// <summary>One message in the conversation, as the dashboard shows it.</summary>
public sealed record ChatMessageDto(string Id, string Author, string At, string Text, string? Thread = null, ChatAttachmentDto[]? Attachments = null);

public sealed record ChatAttachmentDto(string Id, string Name, long Size, string? Mime = null);

public sealed record ChatThreadDto(string Thread, int Messages, string At, int Unread = 0);

public sealed record ChatDto(string Thread, ChatThreadDto[] Threads, ChatMessageDto[] Messages, int Unread = 0);

public sealed record ChatPostResultDto(string Id, string Thread, string At);

public sealed record ChatReadResultDto(string Thread, int Unread);
