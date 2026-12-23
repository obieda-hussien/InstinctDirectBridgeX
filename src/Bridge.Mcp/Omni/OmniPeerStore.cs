using System.Text.RegularExpressions;
using Bridge.Core.Configuration;

namespace Bridge.Mcp.Omni;

/// <summary>A peer that tried to connect and is waiting for the owner to decide about it.</summary>
public sealed record OmniPendingPeer(string Fingerprint, string PeerId, string FirstSeen, string LastSeen, int Attempts);

/// <summary>
/// The peer keys this machine will talk to, and the ones it has been asked about.
///
/// Three files, all of them public information: the pins (SHA-256 fingerprints), the candidates waiting
/// for the owner, and the ones he refused. The sidecar reads them; this class writes only two of them, and
/// only because the owner pressed a button. Nothing here pins a key on its own: the sidecar refuses an
/// unknown peer and records it, and a pin appears when - and only when - the owner approves that
/// fingerprint in the dashboard.
/// </summary>
public static class OmniPeerStore
{
    private static readonly Regex FingerprintShape = new("^[0-9a-fA-F]{64}$", RegexOptions.Compiled);

    public static string DirectoryFor(BridgeOptions options) => Path.Combine(options.DataDirectory, "omni");

    public static string PinsPath(string directory) => Path.Combine(directory, "pinned-fingerprints.txt");
    public static string PendingPath(string directory) => Path.Combine(directory, "pending-peers.txt");
    public static string RejectedPath(string directory) => Path.Combine(directory, "rejected-fingerprints.txt");

    public static bool IsFingerprint(string? value) => value is not null && FingerprintShape.IsMatch(value.Trim());

    public static IReadOnlyList<string> Pinned(string directory) =>
        ReadLines(PinsPath(directory)).Select(line => line.ToLowerInvariant()).Distinct().ToList();

    public static IReadOnlyList<string> Rejected(string directory) =>
        ReadLines(RejectedPath(directory)).Select(line => line.ToLowerInvariant()).Distinct().ToList();

    public static IReadOnlyList<OmniPendingPeer> Pending(string directory)
    {
        var pending = new List<OmniPendingPeer>();
        foreach (var line in ReadLines(PendingPath(directory)))
        {
            var parts = line.Split('\t');
            if (parts.Length < 5 || !IsFingerprint(parts[0])) continue;
            pending.Add(new OmniPendingPeer(
                Fingerprint: parts[0].ToLowerInvariant(),
                PeerId: parts[1],
                FirstSeen: parts[2],
                LastSeen: parts[3],
                Attempts: int.TryParse(parts[4], out var attempts) ? attempts : 1));
        }
        return pending;
    }

    /// <summary>
    /// The owner's yes: this fingerprint may connect from now on. The pin is written here, which is the
    /// only place in the product that writes one.
    /// </summary>
    public static bool Approve(string directory, string fingerprint, out string error)
    {
        error = "";
        var clean = (fingerprint ?? "").Trim().ToLowerInvariant();
        if (!IsFingerprint(clean))
        {
            error = "that is not a SHA-256 fingerprint";
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);
            var pins = Pinned(directory).ToList();
            if (!pins.Contains(clean))
            {
                pins.Add(clean);
                File.WriteAllLines(PinsPath(directory), pins);
            }
            Forget(directory, clean);
            return true;
        }
        catch (Exception failure)
        {
            error = failure.Message;
            return false;
        }
    }

    /// <summary>The owner's no: it is refused by name, and it stops being listed as a question.</summary>
    public static bool Reject(string directory, string fingerprint, out string error)
    {
        error = "";
        var clean = (fingerprint ?? "").Trim().ToLowerInvariant();
        if (!IsFingerprint(clean))
        {
            error = "that is not a SHA-256 fingerprint";
            return false;
        }

        try
        {
            Directory.CreateDirectory(directory);
            var rejected = Rejected(directory).ToList();
            if (!rejected.Contains(clean))
            {
                rejected.Add(clean);
                File.WriteAllLines(RejectedPath(directory), rejected);
            }
            Forget(directory, clean);
            return true;
        }
        catch (Exception failure)
        {
            error = failure.Message;
            return false;
        }
    }

    /// <summary>Drops a fingerprint from the pending list, keeping the rest of the line format intact.</summary>
    private static void Forget(string directory, string fingerprint)
    {
        var path = PendingPath(directory);
        if (!File.Exists(path)) return;
        var kept = File.ReadAllLines(path)
            .Where(line => !line.StartsWith(fingerprint, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        File.WriteAllLines(path, kept);
    }

    private static IEnumerable<string> ReadLines(string path)
    {
        if (!File.Exists(path)) yield break;
        string[] lines;
        try
        {
            lines = File.ReadAllLines(path);
        }
        catch (IOException)
        {
            yield break;
        }
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) yield return trimmed;
        }
    }
}
