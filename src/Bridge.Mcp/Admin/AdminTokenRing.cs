using Bridge.Core.Security;

namespace Bridge.Mcp.Admin;

/// <summary>
/// The admin token, and the one it just replaced.
///
/// Rotating a credential is easy; rotating it without logging out the window that is using it is the part that
/// makes people never rotate. So a rotation writes the new token and keeps the old one answerable for a short
/// overlap: long enough for an open dashboard to read the new file (it re-reads on every request), short enough
/// that a stolen token does not outlive the minute it was replaced.
/// </summary>
public sealed class AdminTokenRing
{
    private readonly string _dataDirectory;
    private readonly Func<DateTimeOffset> _now;
    private readonly object _gate = new();
    private string _current;
    private string? _previous;
    private DateTimeOffset _previousUntil;

    public TimeSpan Overlap { get; } = TimeSpan.FromMinutes(5);

    public AdminTokenRing(string dataDirectory, Func<DateTimeOffset>? now = null)
    {
        _dataDirectory = dataDirectory;
        _now = now ?? (() => DateTimeOffset.UtcNow);
        _current = BridgeHost.EnsureAdminToken(dataDirectory);
    }

    public string Current
    {
        get { lock (_gate) return _current; }
    }

    /// <summary>True when the value is the current token, or the one it replaced and the overlap has not run out.</summary>
    public bool Accepts(string? provided)
    {
        if (string.IsNullOrEmpty(provided)) return false;
        lock (_gate)
        {
            if (string.Equals(provided, _current, StringComparison.Ordinal)) return true;
            return _previous is not null
                && _now() < _previousUntil
                && string.Equals(provided, _previous, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Writes a new token to the same protected file and keeps the old one answerable for <see cref="Overlap"/>.
    /// Returns the new token so the caller can journal that a rotation happened - never the value itself.
    /// </summary>
    public string Rotate()
    {
        lock (_gate)
        {
            var fresh = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
            var path = Path.Combine(_dataDirectory, "dashboard.token");
            if (OperatingSystem.IsWindows())
            {
                SecretStore.Write(path, fresh);
            }
            else
            {
                File.WriteAllText(path, fresh);
                try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); } catch { }
            }
            _previous = _current;
            _previousUntil = _now() + Overlap;
            _current = fresh;
            return fresh;
        }
    }
}
