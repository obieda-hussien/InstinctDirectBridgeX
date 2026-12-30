using System.Collections.Concurrent;
using System.Text.Json;

namespace Bridge.Mcp.Browser;

/// <summary>
/// What the bridge knows about the browser, and what it will let the browser ask.
///
/// The extension is a pair of hands, not a source of authority: it reports what it can do and what it sees, and
/// every decision about whether a tool may run stays on this side, in the same gate every other tool goes
/// through. So this class holds state and answers questions - it never decides permissions.
/// </summary>
public sealed class BrowserController
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _extensions = new(StringComparer.OrdinalIgnoreCase);
    private long _requests;

    /// <summary>How long a hello counts as "the browser is there". The host exits with the browser, so a stale
    /// entry is a browser that closed without saying goodbye.</summary>
    public static readonly TimeSpan Presence = TimeSpan.FromMinutes(2);

    public bool IsConnected => _extensions.Values.Any(seen => DateTimeOffset.UtcNow - seen < Presence);

    public IReadOnlyList<string> Connected => _extensions
        .Where(pair => DateTimeOffset.UtcNow - pair.Value < Presence)
        .Select(pair => pair.Key)
        .OrderBy(name => name, StringComparer.Ordinal)
        .ToList();

    public long Requests => Interlocked.Read(ref _requests);

    /// <summary>
    /// The one place a browser request is answered. Anything that is not a hello today is refused with a
    /// sentence, because a half-implemented action that silently returns nothing is worse than a clear no.
    /// </summary>
    public async Task<BrowserReply> HandleAsync(BrowserRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _requests);
        switch (request.Action.Trim().ToLowerInvariant())
        {
            case "hello":
                var version = request.Arguments is { } arguments
                    && arguments.TryGetProperty("version", out var versionElement)
                    && versionElement.ValueKind == JsonValueKind.String
                    ? versionElement.GetString() ?? "unknown"
                    : "unknown";
                _extensions[version] = DateTimeOffset.UtcNow;
                return BrowserReply.Ok(new { connected = true, bridge = "ready", version });

            case "status":
                return BrowserReply.Ok(new
                {
                    connected = IsConnected,
                    extensions = Connected,
                    requests = Requests
                });

            default:
                // Named, so the extension can show the person what was asked for and that it was not done.
                await Task.CompletedTask;
                return BrowserReply.Fail("the bridge does not know the action '" + request.Action + "' yet");
        }
    }

    /// <summary>Forgets a browser that has gone, so the card does not keep saying connected.</summary>
    public void Forget(string version) => _extensions.TryRemove(version, out _);
}
