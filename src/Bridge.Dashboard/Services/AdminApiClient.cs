using System.IO;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography.X509Certificates;
using Bridge.Core.Configuration;
using Bridge.Core.Contracts;

namespace Bridge.Dashboard.Services;

/// <summary>
/// Reads the bridge's local admin API. Loopback only, pinned to the bridge certificate,
/// and authorized with the per-install admin token the server writes into the data directory.
/// </summary>
public sealed class AdminApiClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    public string? LastError { get; private set; }
    public string DataDirectory { get; }
    public string BaseUrl => _baseUrl;

    public AdminApiClient()
    {
        var options = BridgeConfigLoader.Load();
        DataDirectory = options.DataDirectory;
        var scheme = options.Server.RequireHttps ? "https" : "http";
        var host = string.IsNullOrWhiteSpace(options.Server.BindAddress) ? "127.0.0.1" : options.Server.BindAddress;
        if (host is "0.0.0.0" or "::" or "*") host = "127.0.0.1";
        _baseUrl = scheme + "://" + host + ":" + options.Server.Port + options.Server.AdminPath.TrimEnd('/');

        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = ValidatePinnedCertificate
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };

        var tokenPath = Path.Combine(DataDirectory, "dashboard.token");
        if (File.Exists(tokenPath))
        {
            try { _http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", File.ReadAllText(tokenPath).Trim()); }
            catch { /* the server answers 401 and the dashboard shows it */ }
        }
    }

    /// <summary>Trusts the loopback certificate only when its thumbprint matches the one the bridge wrote locally.</summary>
    private bool ValidatePinnedCertificate(HttpRequestMessage request, X509Certificate2? cert, X509Chain? chain, System.Net.Security.SslPolicyErrors errors)
    {
        if (cert is null) return false;
        var pinPath = Path.Combine(DataDirectory, "certs", "bridge-thumbprint.txt");
        if (!File.Exists(pinPath)) return errors == System.Net.Security.SslPolicyErrors.None;
        try
        {
            var expected = File.ReadAllText(pinPath).Trim().Replace(":", "").ToUpperInvariant();
            return string.Equals(cert.Thumbprint?.ToUpperInvariant(), expected, StringComparison.Ordinal);
        }
        catch { return false; }
    }

    public Task<BridgeStatusDto?> GetStatusAsync(CancellationToken ct = default)
        => GetAsync<BridgeStatusDto>("/status", ct);

    public Task<List<ConnectionRowDto>?> GetConnectionsAsync(int limit = 100, CancellationToken ct = default)
        => GetAsync<List<ConnectionRowDto>>("/connections?limit=" + limit, ct);

    public Task<List<PermissionRowDto>?> GetPermissionsAsync(CancellationToken ct = default)
        => GetAsync<List<PermissionRowDto>>("/permissions", ct);

    public Task<List<TaskRowDto>?> GetTasksAsync(int limit = 100, CancellationToken ct = default)
        => GetAsync<List<TaskRowDto>>("/tasks?limit=" + limit, ct);

    public Task<List<LogRowDto>?> GetLogAsync(int limit = 200, CancellationToken ct = default)
        => GetAsync<List<LogRowDto>>("/log?limit=" + limit, ct);

    public async Task<PairingCodeDto?> CreatePairingAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.PostAsync(_baseUrl + "/pairing", null, ct);
            if (!response.IsSuccessStatusCode) { LastError = ((int)response.StatusCode).ToString(); return default; }
            return await response.Content.ReadFromJsonAsync<PairingCodeDto>(cancellationToken: ct);
        }
        catch (Exception ex) { LastError = ex.GetBaseException().Message; return default; }
    }

    public Task<ProfileStateDto?> GetProfileAsync(CancellationToken ct = default)
        => GetAsync<ProfileStateDto>("/profile", ct);

    public async Task<ProfileStateDto?> SetProfileAsync(string name, CancellationToken ct = default)
    {
        try
        {
            using var content = JsonContent.Create(new ProfileChangeDto(name));
            using var response = await _http.PostAsync(_baseUrl + "/profile", content, ct);
            if (!response.IsSuccessStatusCode) { LastError = ((int)response.StatusCode).ToString(); return default; }
            var changed = await response.Content.ReadFromJsonAsync<ProfileStateDto>(cancellationToken: ct);
            return changed ?? await GetProfileAsync(ct);
        }
        catch (Exception ex) { LastError = ex.GetBaseException().Message; return default; }
    }

    private async Task<T?> GetAsync<T>(string relative, CancellationToken ct)
    {
        try
        {
            using var response = await _http.GetAsync(_baseUrl + relative, ct);
            if (!response.IsSuccessStatusCode)
            {
                LastError = ((int)response.StatusCode).ToString() + " " + response.ReasonPhrase;
                return default;
            }
            var payload = await response.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
            LastError = null;
            return payload;
        }
        catch (Exception ex)
        {
            LastError = ex.GetBaseException().Message;
            return default;
        }
    }

    public void Dispose() => _http.Dispose();
}
