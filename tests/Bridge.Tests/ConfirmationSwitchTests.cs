using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Mcp;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The confirmation switch has one writer, and it is not reachable by a client.
///
/// Two things are easy to get wrong here, and both are checked with the real core binary. The setting is a row the host
/// used to write and now only reads, so a dashboard press has to travel to the core and come back as the value the
/// host's gate then reads - not as a local write beside the core's own. And the switch must stay the owner's: a client
/// token, even one this bridge issued with full scope, opens no admin route, so it cannot turn the gate off.
/// </summary>
public sealed class ConfirmationSwitchTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "confsplit-" + Guid.NewGuid().ToString("N"));

    public ConfirmationSwitchTests() => Directory.CreateDirectory(_directory);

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

    /// The row as it stands in the one bridge.db both processes read.
    private static string? SwitchRow(BridgeDatabase db)
    {
        using var conn = db.Open();
        var rows = Sql.Query(conn, "SELECT value FROM settings WHERE key = $key LIMIT 1",
            r => r.GetString(0), ("$key", "confirmation.enabled"));
        return rows.Count == 0 ? null : rows[0];
    }

    /// The administrator switch is the second row of the same shape: the core writes it, the dashboard still gets its read
    /// from the host (which composes the catalog and the journal with the value), and a client token cannot move it either.
    [Fact]
    public async Task The_administrator_switch_is_written_by_the_core_and_a_client_token_cannot_touch_it()
    {
        if (!File.Exists(Bridge.Mcp.Core.CoreProcess.DefaultBinaryPath()))
        {
            Console.WriteLine("no core binary at " + Bridge.Mcp.Core.CoreProcess.DefaultBinaryPath() + "; the switch check did not run");
            return;
        }

        var options = Options();
        var built = BridgeHost.Build(Array.Empty<string>(), options: options);
        try
        {
            await built.App.StartAsync();
            Assert.NotNull(built.Core);
            Assert.True(built.Core!.IsRunning, built.Core.NotStarted);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);

            var off = await http.PostAsJsonAsync("http://127.0.0.1:" + options.Server.Port + "/admin/elevation",
                new { enabled = false });
            var offBody = await off.Content.ReadAsStringAsync();
            Assert.True(off.IsSuccessStatusCode, offBody);
            Assert.False(JsonDocument.Parse(offBody).RootElement.GetProperty("enabled").GetBoolean(), offBody);
            Assert.Equal("false", ElevationRow(built.Database));

            // The read is still the host's: it answers with the value and the two facts that make it meaningful.
            var read = await http.GetAsync("http://127.0.0.1:" + options.Server.Port + "/admin/elevation");
            var readBody = await read.Content.ReadAsStringAsync();
            Assert.True(read.IsSuccessStatusCode, readBody);
            var readJson = JsonDocument.Parse(readBody).RootElement;
            Assert.False(readJson.GetProperty("enabled").GetBoolean(), readBody);
            Assert.True(readJson.GetProperty("governedTools").GetArrayLength() > 0, readBody);

            // A client with full scope, from the product's own door, at the core's own door: refused, and nothing moves.
            using var issue = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + options.Server.Port + "/admin/clients/local");
            issue.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            var issued = await http.SendAsync(issue);
            var issuedBody = await issued.Content.ReadAsStringAsync();
            Assert.True(issued.IsSuccessStatusCode, issuedBody);
            var file = JsonDocument.Parse(issuedBody).RootElement.GetProperty("file").GetString()!;
            var clientToken = JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("access_token").GetString()!;

            using var attempt = new HttpRequestMessage(HttpMethod.Post,
                "http://127.0.0.1:" + options.Core.Port + "/admin/elevation")
            {
                Content = JsonContent.Create(new { enabled = true })
            };
            attempt.Headers.Add("X-Bridge-Admin-Token", clientToken);
            var refused = await http.SendAsync(attempt);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
            Assert.Equal("false", ElevationRow(built.Database));
        }
        finally
        {
            await built.App.StopAsync();
        }
    }

    /// The administrator switch's row, in the same file both processes read.
    private static string? ElevationRow(BridgeDatabase db)
    {
        using var conn = db.Open();
        var rows = Sql.Query(conn, "SELECT value FROM settings WHERE key = $key LIMIT 1",
            r => r.GetString(0), ("$key", "elevation.enabled"));
        return rows.Count == 0 ? null : rows[0];
    }

    [Fact]
    public async Task The_dashboard_writes_the_switch_through_the_core_and_a_client_token_cannot_touch_it()
    {
        // The whole chain, with the real binary: the host starts the core, the core owns the row, and the door that writes
        // it takes the dashboard's token only. The CI job copies the release core beside the tests; without it there is
        // nothing to assert and the test says so rather than passing quietly.
        if (!File.Exists(Bridge.Mcp.Core.CoreProcess.DefaultBinaryPath()))
        {
            Console.WriteLine("no core binary at " + Bridge.Mcp.Core.CoreProcess.DefaultBinaryPath() + "; the switch check did not run");
            return;
        }

        var options = Options();
        var built = BridgeHost.Build(Array.Empty<string>(), options: options);
        try
        {
            await built.App.StartAsync();
            Assert.NotNull(built.Core);
            Assert.True(built.Core!.IsRunning, built.Core.NotStarted);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);

            // Off, from the dashboard. The answer carries what it replaced, and the row says the same thing afterwards.
            var off = await http.PostAsJsonAsync("http://127.0.0.1:" + options.Server.Port + "/admin/confirmation-switch",
                new { decision = "off" });
            var offBody = await off.Content.ReadAsStringAsync();
            Assert.True(off.IsSuccessStatusCode, offBody);
            Assert.False(JsonDocument.Parse(offBody).RootElement.GetProperty("enabled").GetBoolean(), offBody);
            Assert.Equal("false", SwitchRow(built.Database));

            // And the core reads the same row back on its own door, which is the proof that one store answers both.
            using var coreRead = new HttpRequestMessage(HttpMethod.Get,
                "http://127.0.0.1:" + options.Core.Port + "/admin/confirmation-switch");
            coreRead.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            var read = await http.SendAsync(coreRead);
            var readBody = await read.Content.ReadAsStringAsync();
            Assert.True(read.IsSuccessStatusCode, readBody);
            Assert.False(JsonDocument.Parse(readBody).RootElement.GetProperty("enabled").GetBoolean(), readBody);

            // Back on, so the client's attempt below has something to fail to change.
            var on = await http.PostAsJsonAsync("http://127.0.0.1:" + options.Server.Port + "/admin/confirmation-switch",
                new { decision = "on" });
            Assert.True(on.IsSuccessStatusCode, await on.Content.ReadAsStringAsync());
            Assert.Equal("true", SwitchRow(built.Database));

            // A client token this bridge issued with full scope. It is a real one, from the product's own door.
            using var issue = new HttpRequestMessage(HttpMethod.Post, "http://127.0.0.1:" + options.Server.Port + "/admin/clients/local");
            issue.Headers.Add("X-Bridge-Admin-Token", built.AdminToken);
            var issued = await http.SendAsync(issue);
            var issuedBody = await issued.Content.ReadAsStringAsync();
            Assert.True(issued.IsSuccessStatusCode, issuedBody);
            var file = JsonDocument.Parse(issuedBody).RootElement.GetProperty("file").GetString()!;
            var clientToken = JsonDocument.Parse(File.ReadAllText(file)).RootElement.GetProperty("access_token").GetString()!;

            // The client tries to turn the gate off at the core's own door. Refused, by the door, before any route runs.
            using var attempt = new HttpRequestMessage(HttpMethod.Post,
                "http://127.0.0.1:" + options.Core.Port + "/admin/confirmation-switch")
            {
                Content = JsonContent.Create(new { decision = "off" })
            };
            attempt.Headers.Add("X-Bridge-Admin-Token", clientToken);
            var refused = await http.SendAsync(attempt);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);

            // And nothing changed: the gate is still on, in the row both processes read.
            Assert.Equal("true", SwitchRow(built.Database));
        }
        finally
        {
            await built.App.StopAsync();
        }
    }
}
