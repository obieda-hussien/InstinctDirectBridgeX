using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Bridge.Mcp.Browser;

/// <summary>
/// The native host's two directions, in one place: what Chrome says, and what the bridge asks for.
///
/// Chrome's port is duplex and single-stream, so both directions write to the same place and every write has to
/// be serialized - two threads writing a frame at once is a corrupted length prefix and a browser that hangs up.
/// Replies are matched by id, because a browser that answers out of order must not have its answers attributed to
/// the wrong question.
/// </summary>
public sealed class ChromeChannel
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly SemaphoreSlim _write = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<BrowserReply>> _pending = new();
    private readonly Func<string, JsonElement?, CancellationToken, Task<BrowserReply>> _toBridge;
    private readonly Action<string>? _log;
    private long _nextId;

    public ChromeChannel(Stream input, Stream output,
        Func<string, JsonElement?, CancellationToken, Task<BrowserReply>> toBridge, Action<string>? log = null)
    {
        _input = input;
        _output = output;
        _toBridge = toBridge;
        _log = log;
    }

    /// <summary>Reads what Chrome sends until the browser closes the port.</summary>
    public async Task ReadFromChromeAsync(CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            JsonDocument? document;
            try
            {
                document = NativeMessaging.Read(_input);
            }
            catch (JsonException)
            {
                return;
            }
            if (document is null) return;

            using (document)
            {
                var root = document.RootElement;
                var id = root.TryGetProperty("id", out var idElement) && idElement.ValueKind == JsonValueKind.String
                    ? idElement.GetString()
                    : null;

                // An answer to something the bridge asked: hand it to whoever is waiting and say nothing else.
                if (id is not null && _pending.TryRemove(id, out var waiter))
                {
                    if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                    {
                        var reason = root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String
                            ? error.GetString()!
                            : "the browser refused the request";
                        waiter.TrySetResult(BrowserReply.Fail(reason));
                    }
                    else
                    {
                        waiter.TrySetResult(BrowserReply.Ok(root.TryGetProperty("data", out var data) ? data.Clone() : null));
                    }
                    continue;
                }

                // Something the extension started by itself: the bridge's business, and the extension gets the
                // bridge's answer on the same id it used.
                var action = root.TryGetProperty("action", out var actionElement) && actionElement.ValueKind == JsonValueKind.String
                    ? actionElement.GetString() ?? ""
                    : "";
                JsonElement? arguments = root.TryGetProperty("arguments", out var argumentsElement)
                    && argumentsElement.ValueKind == JsonValueKind.Object
                    ? argumentsElement.Clone()
                    : null;

                _log?.Invoke("browser sent '" + action + "'" + (id is null ? "" : " id=" + id));
                BrowserReply reply;
                try
                {
                    reply = action.Length == 0
                        ? BrowserReply.Fail("a message has to name an action")
                        : await _toBridge(action, arguments, cancellationToken);
                }
                catch (Exception exception)
                {
                    reply = BrowserReply.Fail(exception.GetType().Name + ": " + exception.Message);
                }

                await WriteAsync(id, reply, cancellationToken);
                _log?.Invoke("answered '" + action + "' with "
                    + (reply.Error is null ? "ok" : "an error: " + reply.Error));
            }
        }
    }

    /// <summary>Asks the browser something and waits for the answer with that id.</summary>
    public async Task<BrowserReply> AskAsync(string action, JsonElement? arguments, CancellationToken cancellationToken = default)
    {
        var id = "b" + Interlocked.Increment(ref _nextId);
        var waiter = new TaskCompletionSource<BrowserReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = waiter;
        try
        {
            await WriteAsync(id, new BrowserReply(null, null), cancellationToken, action, arguments);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            return await waiter.Task.WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return BrowserReply.Fail("the browser did not answer in time");
        }
        catch (IOException)
        {
            return BrowserReply.Fail("the browser went away");
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    /// <summary>The bridge's commands, arriving on the second pipe, each answered on the same line.</summary>
    public async Task ServeBridgeCommandsAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var quiet = false;
        while (!cancellationToken.IsCancellationRequested)
        {
            NamedPipeClientStream pipe;
            try
            {
                pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await pipe.ConnectAsync(2000, cancellationToken);
            }
            catch (TimeoutException)
            {
                // Said once per outage, not once per retry: a log that repeats itself every two seconds is a log
                // nobody reads, and this line is the one that answers "is the bridge even running?".
                if (!quiet) { _log?.Invoke("commands pipe: nothing listening on " + pipeName); quiet = true; }
                await Task.Delay(2000, cancellationToken); continue;
            }
            catch (IOException)
            {
                if (!quiet) { _log?.Invoke("commands pipe: " + pipeName + " refused the connection"); quiet = true; }
                await Task.Delay(2000, cancellationToken); continue;
            }
            catch (OperationCanceledException) { return; }

            _log?.Invoke("commands pipe: connected to " + pipeName);
            quiet = false;
            await using (pipe)
            {
                using var reader = new StreamReader(pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
                using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true) { AutoFlush = true };
                while (!cancellationToken.IsCancellationRequested)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(cancellationToken);
                    }
                    catch (IOException) { break; }
                    catch (OperationCanceledException) { return; }
                    if (line is null) break;
                    if (line.Length == 0) continue;

                    string answer;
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
                        var reply = action.Length == 0
                            ? BrowserReply.Fail("a command has to name an action")
                            : await AskAsync(action, arguments, cancellationToken);
                        answer = reply.Error is null
                            ? JsonSerializer.Serialize(new { ok = true, data = reply.Data })
                            : JsonSerializer.Serialize(new { ok = false, error = reply.Error });
                    }
                    catch (JsonException)
                    {
                        answer = JsonSerializer.Serialize(new { ok = false, error = "the command was not JSON" });
                    }

                    try
                    {
                        await writer.WriteLineAsync(answer);
                    }
                    catch (IOException) { break; }
                }
            }
        }
    }

    private async Task WriteAsync(string? id, BrowserReply reply, CancellationToken cancellationToken,
        string? action = null, JsonElement? arguments = null)
    {
        var message = action is null
            ? (object)(reply.Error is null
                ? new { id, ok = true, data = reply.Data }
                : new { id, ok = false, error = reply.Error })
            : new { id, action, arguments = arguments is { } value ? value : (JsonElement?)null };

        await _write.WaitAsync(cancellationToken);
        try
        {
            NativeMessaging.Write(_output, message);
        }
        finally
        {
            _write.Release();
        }
    }
}
