using System.Text.Json;

namespace Bridge.Mcp.Browser;

/// <summary>One request from the extension: an action name and its arguments, as Chrome delivered them.</summary>
public sealed record BrowserRequest(string Action, JsonElement? Arguments);

/// <summary>What the loop answers with. A refusal is data, not an exception: the extension reports it to the
/// person in a sentence instead of the worker dying and the bridge waiting for a browser that never answers.</summary>
public sealed record BrowserReply(object? Data, string? Error)
{
    public static BrowserReply Ok(object? data) => new(data, null);
    public static BrowserReply Fail(string error) => new(null, error);
}

/// <summary>
/// The native host's loop: read a message from the browser, hand it to whoever answers for the bridge, write the
/// reply back. It owns nothing else - no windows, no tabs, no state between messages - so it is the same code in
/// a test with two memory streams as it is under Chrome.
/// </summary>
public static class NativeHostLoop
{
    /// <summary>
    /// Runs until the browser closes the pipe. Never throws for anything a browser can send: a malformed frame,
    /// an unknown action or a handler that fails all end in a reply or a clean stop, because a host that dies
    /// leaves the extension reconnecting in a loop with nothing to show the owner.
    /// </summary>
    public static async Task RunAsync(Stream input, Stream output,
        Func<BrowserRequest, CancellationToken, Task<BrowserReply>> dispatch, CancellationToken cancellationToken = default)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            JsonDocument? document;
            try
            {
                document = NativeMessaging.Read(input);
            }
            catch (JsonException)
            {
                // A frame that is not JSON cannot be answered - there is no request to answer - so the loop
                // says so once and stops, rather than reading garbage until the browser gives up.
                TryWrite(output, NativeMessaging.Error("the message was not JSON"));
                return;
            }

            if (document is null) return;

            using (document)
            {
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    TryWrite(output, NativeMessaging.Error("a message has to be an object with an action"));
                    continue;
                }

                var action = root.TryGetProperty("action", out var actionElement) && actionElement.ValueKind == JsonValueKind.String
                    ? actionElement.GetString() ?? ""
                    : "";
                if (action.Length == 0)
                {
                    TryWrite(output, NativeMessaging.Error("a message has to name an action"));
                    continue;
                }

                JsonElement? arguments = root.TryGetProperty("arguments", out var argumentsElement)
                    && argumentsElement.ValueKind == JsonValueKind.Object
                    ? argumentsElement.Clone()
                    : null;

                BrowserReply reply;
                try
                {
                    reply = await dispatch(new BrowserRequest(action, arguments), cancellationToken);
                }
                catch (Exception exception)
                {
                    reply = BrowserReply.Fail(exception.GetType().Name + ": " + exception.Message);
                }

                TryWrite(output, reply.Error is null
                    ? NativeMessaging.Ok(reply.Data)
                    : NativeMessaging.Error(reply.Error));
            }
        }
    }

    /// <summary>A reply that cannot be written means the browser is gone; there is nothing left to tell.</summary>
    private static void TryWrite(Stream output, object message)
    {
        try
        {
            NativeMessaging.Write(output, message);
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }
}
