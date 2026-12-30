using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Bridge.Mcp.Browser;

/// <summary>
/// The bridge's half of the second pipe: the one the bridge speaks first on.
///
/// The first pipe carries what the extension wants to say. This one carries what the bridge wants done - open a
/// tab, read a page - and it exists because a browser cannot be asked to poll: it has no timer that survives a
/// sleeping laptop, and a command that waits for a poll is a command that arrives late. The host opens this pipe
/// when Chrome starts it and keeps it open, so the bridge has a live line to the browser exactly while the
/// browser is there.
///
/// One command at a time, on purpose. Two clicks racing on one page is never what was meant, and a browser that
/// answers out of order is a browser whose answers cannot be trusted to belong to the question.
/// </summary>
public sealed class BrowserCommandChannel : IAsyncDisposable
{
    private readonly string _name;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private NamedPipeServerStream? _connection;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private Task? _loop;
    private long _nextId;

    public BrowserCommandChannel(string? name = null) => _name = name ?? BrowserPipe.CommandName;

    public string Name => _name;

    public bool IsAttached => _connection is { IsConnected: true };

    public void Start() => _loop ??= Task.Run(() => AcceptAsync(_stopping.Token));

    private async Task AcceptAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(_name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException) { return; }

            try
            {
                await server.WaitForConnectionAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                await server.DisposeAsync();
                return;
            }

            // A new host connection replaces the old one: Chrome may have been restarted, and the old socket is
            // then a browser that is gone.
            Detach();
            _connection = server;
            _reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            _writer = new StreamWriter(server, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
        }
    }

    /// <summary>
    /// Sends one command and waits for its answer. Every failure is a sentence: the tool that called this has to
    /// tell the agent something it can act on, and "no answer" is not that.
    /// </summary>
    public async Task<BrowserReply> SendAsync(string action, JsonElement? arguments, CancellationToken cancellationToken = default)
    {
        if (_connection is not { IsConnected: true } || _reader is null || _writer is null)
            return BrowserReply.Fail("no browser is connected: open Chrome or Edge with the extension installed");

        var id = Interlocked.Increment(ref _nextId).ToString();
        await _one.WaitAsync(cancellationToken);
        try
        {
            var request = JsonSerializer.Serialize(new
            {
                id,
                action,
                arguments = arguments is { } value ? value : (JsonElement?)null
            });
            await _writer.WriteLineAsync(request);
            await _writer.FlushAsync(cancellationToken);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var line = await _reader.ReadLineAsync(timeout.Token);
            if (string.IsNullOrWhiteSpace(line)) return BrowserReply.Fail("the browser closed the connection without answering");

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
            {
                var reason = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                    ? error.GetString()!
                    : "the browser refused the command";
                return BrowserReply.Fail(reason);
            }
            return BrowserReply.Ok(root.TryGetProperty("data", out var data) ? data.Clone() : null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return BrowserReply.Fail("the browser did not answer in time");
        }
        catch (IOException)
        {
            Detach();
            return BrowserReply.Fail("the browser went away while the command was running");
        }
        catch (JsonException)
        {
            return BrowserReply.Fail("the browser answered with something that is not JSON");
        }
        finally
        {
            _one.Release();
        }
    }

    private void Detach()
    {
        try { _reader?.Dispose(); } catch (Exception) { }
        try { _writer?.Dispose(); } catch (Exception) { }
        try { _connection?.Dispose(); } catch (Exception) { }
        _reader = null;
        _writer = null;
        _connection = null;
    }

    private int _disposed;

    /// <summary>
    /// Idempotent on purpose: the bridge stops it when the host stops, and the container disposes the singleton
    /// right after. A second stop is not an error, and a channel that throws on it turns a clean shutdown into a
    /// failed one - which is how this showed up in the boot tests.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _stopping.Cancel();
        Detach();
        if (_loop is not null)
        {
            try { await _loop.WaitAsync(TimeSpan.FromSeconds(2)); } catch (Exception) { }
        }
        _stopping.Dispose();
        _one.Dispose();
    }
}
