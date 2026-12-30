using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Bridge.Mcp.Browser;

/// <summary>
/// The bridge's end of the browser pipe: one listener, on a name only this account can open, answering whatever
/// the native host sends.
///
/// It is a pipe and not a port on purpose. A browser extension that could reach an HTTP listener could be
/// reached by anything else on the machine that guessed the port; a pipe is created with an ACL for the current
/// user, is not routable, and cannot be opened by a web page.
/// </summary>
public sealed class BrowserHostServer : IAsyncDisposable
{
    private readonly BrowserController _controller;
    private readonly string _name;
    private readonly CancellationTokenSource _stopping = new();
    private Task? _loop;

    public BrowserHostServer(BrowserController controller, string? name = null)
    {
        _controller = controller;
        _name = name ?? BrowserPipe.Name;
    }

    public string Name => _name;

    /// <summary>Starts accepting. Never throws for a port-in-use style reason: a second bridge on the same
    /// account is already answering, and this one says so on stderr and stays out of the way.</summary>
    public void Start()
    {
        _loop ??= Task.Run(() => AcceptAsync(_stopping.Token));
    }

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(_name, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException)
            {
                // Another bridge owns the name. One of them answers; this one does not fight for it.
                return;
            }

            try
            {
                await server.WaitForConnectionAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync();
                return;
            }

            _ = Task.Run(() => ServeAsync(server, cancellationToken), CancellationToken.None);
        }
    }

    /// <summary>One connection, one or more newline-delimited requests. The host keeps a connection open for the
    /// life of the browser, so this loop is the browser's session.</summary>
    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken cancellationToken)
    {
        await using (server)
        {
            using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            using var writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
            while (!cancellationToken.IsCancellationRequested)
            {
                string? line;
                try
                {
                    line = await reader.ReadLineAsync(cancellationToken);
                }
                catch (IOException) { return; }
                catch (OperationCanceledException) { return; }
                if (line is null) return;
                if (line.Length == 0) continue;

                BrowserReply reply;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    var action = root.TryGetProperty("action", out var actionElement) && actionElement.ValueKind == JsonValueKind.String
                        ? actionElement.GetString() ?? ""
                        : "";
                    JsonElement? arguments = root.TryGetProperty("arguments", out var argumentsElement)
                        && argumentsElement.ValueKind == JsonValueKind.Object
                        ? argumentsElement.Clone()
                        : null;
                    reply = action.Length == 0
                        ? BrowserReply.Fail("a request has to name an action")
                        : await _controller.HandleAsync(new BrowserRequest(action, arguments), cancellationToken);
                }
                catch (JsonException)
                {
                    reply = BrowserReply.Fail("the request was not JSON");
                }

                var answer = reply.Error is null
                    ? JsonSerializer.Serialize(new { ok = true, data = reply.Data })
                    : JsonSerializer.Serialize(new { ok = false, error = reply.Error });
                try
                {
                    await writer.WriteLineAsync(answer);
                }
                catch (IOException) { return; }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { /* shutting down */ }
        }
        _stopping.Dispose();
    }
}
