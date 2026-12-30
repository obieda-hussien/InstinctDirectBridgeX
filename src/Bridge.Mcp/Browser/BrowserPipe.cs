using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace Bridge.Mcp.Browser;

/// <summary>
/// The road from the browser to the bridge: a named pipe that only this Windows account can open.
///
/// Not a socket. A pipe is not reachable from the network, it cannot be reached by a web page, and on Windows it
/// is created with an ACL for the current user only - so "the bridge is reachable from the browser" is not a
/// new door on the machine, it is the same door the dashboard already uses for its own admin calls.
/// </summary>
public static class BrowserPipe
{
    /// <summary>Fixed name: the host and the bridge have to find each other without a config file.</summary>
    public const string Name = "instinct-bridge-browser";

    /// <summary>The second pipe, the one the bridge speaks first on. Two names, two directions: a single duplex
    /// pipe would make the host's reads and writes race on one stream, and a browser command that overtakes a
    /// hello is a browser that looks absent while it is there.</summary>
    public const string CommandName = "instinct-bridge-browser-commands";

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Sends one request and returns the bridge's answer. A bridge that is not running is a sentence, not an
    /// exception: the extension shows it, and the person learns why nothing happens.
    /// </summary>
    public static async Task<BrowserReply> CallAsync(string action, JsonElement? arguments,
        CancellationToken cancellationToken = default, string? pipeName = null)
    {
        NamedPipeClientStream pipe;
        try
        {
            pipe = new NamedPipeClientStream(".", pipeName ?? Name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            // A pipe nobody is listening on is the normal case when the bridge is closed, and it must read as
            // that sentence rather than as a timeout: "not running" is actionable, "did not answer" is not.
            await pipe.ConnectAsync((int)ConnectTimeout.TotalMilliseconds, cancellationToken);
        }
        catch (TimeoutException)
        {
            return BrowserReply.Fail("the bridge is not running");
        }
        catch (IOException)
        {
            return BrowserReply.Fail("the bridge is not running");
        }
        catch (UnauthorizedAccessException)
        {
            return BrowserReply.Fail("this account is not allowed to talk to the bridge");
        }

        try
        {
            using var _pipe = pipe;
            var request = JsonSerializer.Serialize(new
            {
                action,
                arguments = arguments is { } value ? value : (JsonElement?)null
            });
            var payload = Encoding.UTF8.GetBytes(request + "\n");
            await _pipe.WriteAsync(payload, cancellationToken);
            await _pipe.FlushAsync(cancellationToken);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(ReplyTimeout);
            using var reader = new StreamReader(_pipe, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var line = await reader.ReadLineAsync(timeout.Token);
            if (string.IsNullOrWhiteSpace(line)) return BrowserReply.Fail("the bridge closed the connection without answering");

            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String)
                return BrowserReply.Fail(error.GetString()!);
            if (root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False)
                return BrowserReply.Fail(root.TryGetProperty("reason", out var reason) && reason.ValueKind == JsonValueKind.String
                    ? reason.GetString()!
                    : "the bridge refused the request");
            return BrowserReply.Ok(root.TryGetProperty("data", out var data) ? data.Clone() : null);
        }
        catch (TimeoutException)
        {
            return BrowserReply.Fail("the bridge did not answer in time");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return BrowserReply.Fail("the bridge did not answer in time");
        }
        catch (IOException)
        {
            return BrowserReply.Fail("the bridge is not running");
        }
        catch (UnauthorizedAccessException)
        {
            return BrowserReply.Fail("this account is not allowed to talk to the bridge");
        }
    }
}
