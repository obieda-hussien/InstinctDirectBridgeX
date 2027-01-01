using System.Net;
using System.Text;
using System.Text.Json;

namespace Bridge.Tests;

/// <summary>
/// A stand-in for the Rust core's door, for the tests that care what the host asks it and what it answers.
///
/// It is not a mock of the core: it is one HTTP endpoint on loopback that records the last call and answers with whatever
/// the test set. That is enough to assert the two things that matter - that a write goes to the core rather than beside
/// it, and that a core which refuses or says nothing comes back as a sentence.
/// </summary>
internal sealed class StubCore : IDisposable
{
    private readonly HttpListener _listener = new();
    private readonly Task _loop;

    public string Url { get; }
    public string? Tool { get; private set; }
    public string? Body { get; private set; }
    public string? Token { get; private set; }

    /// <summary>The path the core was asked for, so a test can say which door a call went through.</summary>
    public string? Path { get; private set; }
    public int Calls { get; private set; }
    public string Answer { get; set; }

    public static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public StubCore(string answer)
    {
        Answer = answer;
        var port = FreePort();
        Url = "http://127.0.0.1:" + port;
        _listener.Prefixes.Add(Url + "/");
        _listener.Start();
        _loop = Task.Run(async () =>
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                Body = await reader.ReadToEndAsync();
                Tool = JsonDocument.Parse(Body).RootElement.TryGetProperty("tool", out var tool) ? tool.GetString() : null;
                Token = context.Request.Headers["X-Bridge-Core-Token"];
                Path = context.Request.Url?.AbsolutePath.TrimStart('/');
                Calls++;
                var bytes = Encoding.UTF8.GetBytes(Answer);
                context.Response.ContentType = "application/json";
                context.Response.ContentLength64 = bytes.Length;
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        });
    }

    public void Dispose()
    {
        try { _listener.Stop(); _listener.Close(); } catch { /* the test is done with it */ }
        try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* the loop ends when the listener does */ }
    }
}
