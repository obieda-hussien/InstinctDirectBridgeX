using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The log page says how much it is a tail of.
///
/// A list that stops at fifty rows is only honest if a reader can tell whether fifty is the whole journal or the newest
/// fifty of something longer. The total is a route of its own rather than a field on /log because the array shape is
/// what the WPF dashboard and the tests already read: a number folded into that response would break both readers for a
/// fact that is not about the rows themselves.
/// </summary>
public sealed class AdminLogTotalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "logtotal-" + Guid.NewGuid().ToString("N"));

    public AdminLogTotalTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private BridgeOptions Options()
    {
        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        options.Server.Port = StubCore.FreePort();
        options.Tunnel.OriginPort = StubCore.FreePort();
        options.Mobile.LanPort = StubCore.FreePort();
        options.Core.Port = StubCore.FreePort();
        options.Server.RequireHttps = false;
        options.Server.EnableDashboardApi = true;
        options.Mobile.Enabled = false;
        return options;
    }

    [Fact]
    public async Task The_total_counts_the_journal_and_the_log_still_answers_with_an_array()
    {
        var options = Options();
        var built = BridgeHost.Build(Array.Empty<string>(), options: options);
        try
        {
            await built.App.StartAsync();
            var baseUrl = "http://127.0.0.1:" + options.Server.Port;
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);

            async Task<long> Total()
            {
                var body = await http.GetStringAsync(baseUrl + "/admin/log/total");
                return JsonDocument.Parse(body).RootElement.GetProperty("total").GetInt64();
            }

            var before = await Total();

            // A press the host records itself: turning the phone page off is a decision the journal keeps, and the
            // total has to move because of it.
            var press = await http.PostAsJsonAsync(baseUrl + "/admin/mobile/enable", new { enabled = false });
            Assert.True(press.IsSuccessStatusCode, await press.Content.ReadAsStringAsync());

            var after = await Total();
            Assert.True(after > before, "the total did not move after a recorded press: before " + before + ", after " + after);

            // The array is unchanged: still a list of rows, and exactly as long as the journal when asked for everything.
            var log = await http.GetStringAsync(baseUrl + "/admin/log?limit=1000");
            var rows = JsonDocument.Parse(log).RootElement;
            Assert.Equal(JsonValueKind.Array, rows.ValueKind);
            Assert.Equal(after, (long)rows.GetArrayLength());
            var first = rows[0];
            Assert.False(string.IsNullOrEmpty(first.GetProperty("ts").GetString()));
            Assert.False(string.IsNullOrEmpty(first.GetProperty("decision").GetString()));
        }
        finally
        {
            await built.App.StopAsync();
        }
    }
}
