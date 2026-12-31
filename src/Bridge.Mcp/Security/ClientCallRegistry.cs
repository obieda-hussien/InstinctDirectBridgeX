using System.Collections.Concurrent;

namespace Bridge.Mcp.Security;

/// <summary>
/// The calls running right now, by the client that made them.
///
/// Revoking a client is meant to stop that client, and a client whose call is already inside a tool is not stopped by
/// deleting a token: the token was checked at the door, and the work is past the door. So every call that reaches the
/// tool surface registers here under its client, and a revocation cancels exactly those. Another client's call keeps
/// running - a revocation that reached across clients would be a bug wearing a safety story.
///
/// The registry holds nothing durable: it is a map of live cancellation sources, emptied when each call ends.
/// </summary>
public sealed class ClientCallRegistry
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<Guid, CancellationTokenSource>> _live = new(StringComparer.Ordinal);

    /// <summary>How many calls are inside a tool for this client.</summary>
    public int Running(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return 0;
        return _live.TryGetValue(clientId, out var calls) ? calls.Count : 0;
    }

    /// <summary>Every client with a call in flight, and how many.</summary>
    public IReadOnlyDictionary<string, int> Snapshot()
        => _live.ToDictionary(entry => entry.Key, entry => entry.Value.Count, StringComparer.Ordinal);

    /// <summary>
    /// Registers one call and hands back the token the work must run under, plus the registration to dispose when the
    /// call is over. A call with no client (an admin path, a local tool call from the dashboard) is not registered:
    /// there is nothing to revoke it through, and pretending otherwise would make the count a lie.
    /// </summary>
    public IDisposable Register(string? clientId, CancellationToken requestAborted, out CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(clientId))
        {
            token = requestAborted;
            return NoRegistration.Instance;
        }

        var id = Guid.NewGuid();
        var source = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        var calls = _live.GetOrAdd(clientId, _ => new ConcurrentDictionary<Guid, CancellationTokenSource>());
        calls[id] = source;
        token = source.Token;
        return new Registration(this, clientId, id, source);
    }

    /// <summary>Cancels every call in flight for one client, and says how many it stopped.</summary>
    public int Cancel(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return 0;
        if (!_live.TryGetValue(clientId, out var calls)) return 0;
        var stopped = 0;
        foreach (var entry in calls)
        {
            try
            {
                entry.Value.Cancel();
                stopped++;
            }
            catch (ObjectDisposedException)
            {
                // The call finished between the snapshot and the cancel: nothing to stop.
            }
        }
        return stopped;
    }

    private void Release(string clientId, Guid id, CancellationTokenSource source)
    {
        if (_live.TryGetValue(clientId, out var calls))
        {
            calls.TryRemove(id, out _);
            if (calls.IsEmpty) _live.TryRemove(clientId, out _);
        }
        source.Dispose();
    }

    private sealed class Registration : IDisposable
    {
        private readonly ClientCallRegistry _registry;
        private readonly string _clientId;
        private readonly Guid _id;
        private readonly CancellationTokenSource _source;
        private int _disposed;

        public Registration(ClientCallRegistry registry, string clientId, Guid id, CancellationTokenSource source)
        {
            _registry = registry;
            _clientId = clientId;
            _id = id;
            _source = source;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
            _registry.Release(_clientId, _id, _source);
        }
    }

    private sealed class NoRegistration : IDisposable
    {
        public static readonly NoRegistration Instance = new();
        public void Dispose() { }
    }
}
