using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Security;
using Bridge.Mcp;
using Bridge.Mcp.Public;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The phone's signed approval, end to end.
///
/// There was no test that walked the whole path - a session with a real key, a real signature, the same-site header and
/// the route - and a path that decides an approval without one is a path nobody can change safely. This is that test,
/// and it exists before the change it was written for: a request the core asked must be answerable from the phone the
/// same way a request this host asked is.
/// </summary>
public sealed class MobileSignedApprovalTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "mobile-signed-" + Guid.NewGuid().ToString("N"));

    public MobileSignedApprovalTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private async Task<(BridgeHostResult Host, int Port, HttpClient Phone)> StartAsync(StubCore? core)
    {
        BridgeHostResult built;
        var port = FreePort();
        for (var attempt = 1; ; attempt++)
        {
            var options = BridgeOptions.CreateDefault();
            options.DataDirectory = _directory;
            options.Server.Port = port;
            options.Tunnel.OriginPort = FreePort();
            options.Mobile.LanPort = FreePort();
            options.Server.RequireHttps = false;
            options.Server.EnableDashboardApi = true;
            options.Mobile.Enabled = true;
            if (core is not null) options.Core = new CoreOptions { Enabled = true, Url = core.Url, Token = "the-core-token" };
            built = BridgeHost.Build(Array.Empty<string>(), options: options);
            try
            {
                await built.App.StartAsync();
                break;
            }
            catch (IOException) when (attempt < 6)
            {
                await built.App.DisposeAsync();
                port = FreePort();
            }
        }

        var phone = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        phone.BaseAddress = new Uri("http://127.0.0.1:" + port);
        return (built, port, phone);
    }

    /// <summary>A phone: a session this host knows, and the private half of the key it registered.</summary>
    private (string Token, string Device, ECDsa Key) Pair()
    {
        var now = DateTimeOffset.UtcNow;
        var session = MobileSessionStore.Create(_directory, "a phone", 24, now);
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var parameters = key.ExportParameters(false);
        var publicKey = JsonSerializer.Serialize(new
        {
            kty = "EC",
            crv = "P-256",
            x = Base64Url(parameters.Q.X!),
            y = Base64Url(parameters.Q.Y!)
        });
        Assert.True(MobileSessionStore.SetPublicKey(_directory, session.Token, publicKey));
        return (session.Token, session.DeviceId, ECDsa.Create(key.ExportParameters(true)));
    }

    private static string Sign(ECDsa key, string id, string nonce, string decision) =>
        Base64Url(key.SignData(Encoding.UTF8.GetBytes(MobileApproval.Message(id, nonce, decision)),
            HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));

    private static void AddRequest(BridgeDatabase database, string id, string nonce, string tool, string target)
    {
        using var conn = database.Open();
        Sql.Exec(conn, """
            INSERT INTO confirmation_request (id, tool, target, args_hash, client, state, created_at, expires_at, nonce)
            VALUES ($id, $tool, $target, 'hash', 'the core', 'pending', $created, $expires, $nonce)
            """,
            ("$id", id), ("$tool", tool), ("$target", target),
            ("$created", DateTimeOffset.UtcNow.ToString("O")),
            ("$expires", DateTimeOffset.UtcNow.AddMinutes(5).ToString("O")),
            ("$nonce", nonce));
    }

    private static HttpRequestMessage Answer(string id, string decision, string signature, string token, string device, int port)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/m/approve/" + id)
        {
            Content = JsonContent.Create(new { decision, signature })
        };
        // Both halves: the session, and the device it was paired to. A cookie alone is a browser that once opened the
        // page; the pair is the phone the owner paired.
        request.Headers.Add("Cookie", Bridge.Mcp.Public.MobilePage.CookieName + "=" + token + "; " +
                                     Bridge.Mcp.Public.MobilePage.DeviceCookieName + "=" + device);
        request.Headers.Add("Origin", "http://127.0.0.1:" + port);
        return request;
    }

    [Fact]
    public async Task A_request_the_core_asked_is_answered_from_the_phone_and_the_answer_reaches_the_core()
    {
        using var core = new StubCore("{\"ok\":true,\"data\":{\"answer\":\"approved\"}}");
        var (built, port, phone) = await StartAsync(core);
        try
        {
            var (token, device, key) = Pair();
            using (key)
            {
                AddRequest(built.App.Services.GetRequiredService<BridgeDatabase>(), "ask-0011223344", "the-nonce",
                    "filesystem.write_text", "notes.txt");

                var response = await phone.SendAsync(Answer("ask-0011223344", "approve",
                    Sign(key, "ask-0011223344", "the-nonce", "approve"), token, device, port));
                var body = await response.Content.ReadAsStringAsync();
                Assert.True(response.StatusCode == HttpStatusCode.OK, "the answer: " + response.StatusCode + " " + body);

                // The process holding the question is the core, so that is where the answer went.
                Assert.Equal("core/pending/answer", core.Path);
                Assert.Contains("ask-0011223344", core.Body!);
                Assert.Contains("\"allow\":true", core.Body!);
            }
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_signature_over_another_request_does_not_answer_this_one()
    {
        using var core = new StubCore("{\"ok\":true,\"data\":{\"answer\":\"approved\"}}");
        var (built, port, phone) = await StartAsync(core);
        try
        {
            var (token, device, key) = Pair();
            using (key)
            {
                AddRequest(built.App.Services.GetRequiredService<BridgeDatabase>(), "ask-0011223344", "the-nonce",
                    "filesystem.write_text", "notes.txt");

                // The same phone, a signature over a different request's name: the answer must not land here.
                var response = await phone.SendAsync(Answer("ask-0011223344", "approve",
                    Sign(key, "ask-9999999999", "the-nonce", "approve"), token, device, port));
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                // Nothing was forwarded: the stub's last call is a startup one, never the answer.
                Assert.NotEqual("core/pending/answer", core.Path);
            }
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public async Task A_request_this_host_asked_is_still_answered_here()
    {
        // The path that already worked, held by the same test so the new branch cannot quietly take it over.
        using var core = new StubCore("{\"ok\":true,\"data\":{}}");
        var (built, port, phone) = await StartAsync(core);
        try
        {
            var (token, device, key) = Pair();
            using (key)
            {
                var gate = built.App.Services.GetRequiredService<Bridge.Mcp.Security.ConfirmationGate>();
                var asked = gate.Create("filesystem.write_text", "notes.txt", "hash", "a client");

                var response = await phone.SendAsync(Answer(asked.Id, "approve",
                    Sign(key, asked.Id, asked.Nonce, "approve"), token, device, port));
                var body = await response.Content.ReadAsStringAsync();
                Assert.True(response.StatusCode == HttpStatusCode.OK, "the answer: " + response.StatusCode + " " + body);
                Assert.Equal("approved", gate.Find(asked.Id)?.State);
                Assert.NotEqual("core/pending/answer", core.Path);
            }
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }
}
