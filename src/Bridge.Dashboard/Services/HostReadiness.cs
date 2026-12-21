using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography.X509Certificates;

namespace Bridge.Dashboard.Services;

/// <summary>
/// Makes sure the bridge host is running before the dashboard starts asking it questions.
///
/// The user's report was the dashboard opening first and never recovering. The token fix makes it
/// recover eventually, but the honest fix is the ordering itself: wait until the host answers, start
/// it if it is not running, and if it still does not come up, say so plainly instead of showing an
/// empty window that looks broken.
/// </summary>
public sealed class HostReadiness
{
    public const string HostFileName = "InstinctBridgeX.exe";

    private readonly string _rootUrl;
    private readonly HttpClient _http;

    public HostReadiness(string rootUrl)
    {
        _rootUrl = rootUrl.TrimEnd('/');
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true // loopback, pinned elsewhere
        };
        _http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(3) };
    }

    public async Task<bool> IsAnsweringAsync(CancellationToken ct = default)
    {
        try
        {
            using var response = await _http.GetAsync(_rootUrl + "/health", ct);
            return response.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    /// <summary>Starts the host from the same folder as the dashboard, if it is there.</summary>
    public bool TryStartHost()
    {
        try
        {
            var directory = AppContext.BaseDirectory;
            var host = Path.Combine(directory, HostFileName);
            if (!File.Exists(host)) return false;
            Process.Start(new ProcessStartInfo(host)
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = false
            });
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Waits for the host to answer. Returns null when it is ready, or a sentence explaining what
    /// happened so the window can show that instead of an empty dashboard.
    /// </summary>
    public async Task<string?> WaitUntilReadyAsync(TimeSpan timeout, Action<string>? progress = null,
        CancellationToken ct = default)
    {
        if (await IsAnsweringAsync(ct)) return null;

        progress?.Invoke("Starting the bridge host...");
        var started = TryStartHost();

        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, ct);
            if (await IsAnsweringAsync(ct)) return null;
        }

        return started
            ? "The bridge host was started but did not answer within " + (int)timeout.TotalSeconds
              + " seconds. Check its console window for the reason."
            : "The bridge host is not running and " + HostFileName
              + " was not found next to the dashboard. Start it yourself, then press Refresh.";
    }

    public void Dispose() => _http.Dispose();
}
