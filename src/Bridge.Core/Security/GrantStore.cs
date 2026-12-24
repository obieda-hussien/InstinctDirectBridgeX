using System.Security.Cryptography;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>
/// A permission the owner gave once, on purpose, with an end: this tool, this target, until then, and every
/// use written down.
///
/// Decision 3 of the O2 set kept per-call approval as the record of truth and allowed a standing grant only
/// as a named, narrow, expiring permission that still journals every use. This is that grant. It is not a
/// mode and it is not "trust this phone": it names one tool and one target, it stops at a time the owner
/// chose, and a use is a row in the journal like any other.
///
/// What a grant may never cover, enforced here rather than by whoever writes the UI:
/// <list type="bullet">
/// <item>a delete - a grant is for repeated work, not for removing things quietly;</item>
/// <item>a write with no named target - "any file" is not a target;</item>
/// <item>more than four hours - a grant that outlives the afternoon is per-call approval wearing a hat.</item>
/// </list>
/// </summary>
public sealed record StandingGrant(
    string Id,
    string Tool,
    string? Target,
    DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt,
    int Uses)
{
    public bool IsLive(DateTimeOffset now) => now < ExpiresAt;
}

public static class GrantStore
{
    /// <summary>The longest a grant may live. Short on purpose: this is the exception, not the rule.</summary>
    public const int MaxMinutes = 240;

    public const int MaxGrants = 20;

    private static readonly object Gate = new();

    /// <summary>Tools whose whole purpose is removal. A grant never covers one of these.</summary>
    private static readonly string[] RemovalTools =
    {
        "delete", "remove", "trash", "erase", "purge", "rm", "rmdir", "unlink", "kill"
    };

    /// <summary>
    /// Tools that run something of the caller's choosing. A grant for one of these is a standing permission to
    /// do anything the account can do, which is not a narrow exception to anything - it is the thing the gate
    /// exists to prevent.
    /// </summary>
    private static readonly string[] CommandTools =
    {
        "shell", "exec", "command", "script", "process", "powershell", "run"
    };

    public static string PathFor(string dataDirectory) => Path.Combine(dataDirectory, "grants.json");

    public static IReadOnlyList<StandingGrant> ReadAll(string dataDirectory)
    {
        lock (Gate)
        {
            var path = PathFor(dataDirectory);
            if (!File.Exists(path)) return Array.Empty<StandingGrant>();
            try
            {
                return JsonSerializer.Deserialize<List<StandingGrant>>(File.ReadAllText(path)) ?? new List<StandingGrant>();
            }
            catch (Exception)
            {
                // An unreadable file is no grants: the safe way to fail when the thing being read is a permission.
                return Array.Empty<StandingGrant>();
            }
        }
    }

    /// <summary>Why this grant may not be made, or null when it may. Pure, so every refusal has a test.</summary>
    public static string? RefusalFor(string? tool, string? target, int minutes)
    {
        var name = (tool ?? "").Trim();
        if (name.Length == 0) return "a grant names a tool";
        var lower = name.ToLowerInvariant();
        foreach (var removal in RemovalTools)
        {
            if (lower.Contains(removal, StringComparison.Ordinal)) return "a grant never covers a delete";
        }
        foreach (var command in CommandTools)
        {
            if (lower.Contains(command, StringComparison.Ordinal))
                return "a grant never covers running a command";
        }
        if (minutes is < 1 or > MaxMinutes) return "a grant lasts between one minute and four hours";

        // A file write is the case this feature exists for, and it needs a named place. "Any file" is not a
        // target, and a grant with no target on a write tool is exactly that.
        if (WritesFiles(name) && string.IsNullOrWhiteSpace(target))
            return "a write grant names the directory or the file it may write";
        return null;
    }

    private static bool WritesFiles(string tool)
    {
        var lower = tool.ToLowerInvariant();
        return lower.Contains("write", StringComparison.Ordinal)
            || lower.Contains("create", StringComparison.Ordinal)
            || lower.Contains("save", StringComparison.Ordinal)
            || lower.Contains("file", StringComparison.Ordinal);
    }

    public static StandingGrant? Add(string dataDirectory, string? tool, string? target, int minutes,
        DateTimeOffset now, out string error)
    {
        error = RefusalFor(tool, target, minutes) ?? "";
        if (error.Length > 0) return null;

        lock (Gate)
        {
            var all = ReadAll(dataDirectory).Where(grant => grant.IsLive(now)).ToList();
            var name = tool!.Trim();
            var place = string.IsNullOrWhiteSpace(target) ? null : target.Trim();

            // One grant per tool and target: asking again replaces the end time rather than stacking two
            // permissions that say the same thing and expire at different moments.
            all.RemoveAll(g => string.Equals(g.Tool, name, StringComparison.OrdinalIgnoreCase)
                && string.Equals(g.Target ?? "", place ?? "", StringComparison.Ordinal));
            if (all.Count >= MaxGrants)
            {
                error = "there are already " + MaxGrants + " grants; revoke one first";
                return null;
            }

            var grant = new StandingGrant(
                Id: "grant-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(5)).ToLowerInvariant(),
                Tool: name,
                Target: place,
                CreatedAt: now,
                ExpiresAt: now.AddMinutes(minutes),
                Uses: 0);

            all.Add(grant);
            Write(dataDirectory, all);
            return grant;
        }
    }

    /// <summary>
    /// Spends one use of a live grant for this tool and target. The caller writes the journal row: a use that
    /// is not written down is the thing this feature was designed not to be.
    /// </summary>
    public static bool TryUse(string dataDirectory, string? tool, string? target, DateTimeOffset now, out StandingGrant? used)
    {
        used = null;
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var match = all.FirstOrDefault(g =>
                g.IsLive(now)
                && string.Equals(g.Tool, (tool ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(g.Target ?? "", (target ?? "").Trim(), StringComparison.Ordinal));

            // Expired grants are dropped on the way past rather than left to be filtered out for ever.
            var live = all.Where(g => g.IsLive(now)).ToList();
            if (match is null)
            {
                if (live.Count != all.Count) Write(dataDirectory, live);
                return false;
            }

            var spent = match with { Uses = match.Uses + 1 };
            live[live.IndexOf(match)] = spent;
            Write(dataDirectory, live);
            used = spent;
            return true;
        }
    }

    public static bool Revoke(string dataDirectory, string? id)
    {
        lock (Gate)
        {
            var all = ReadAll(dataDirectory).ToList();
            var removed = all.RemoveAll(g => string.Equals(g.Id, (id ?? "").Trim(), StringComparison.Ordinal)) > 0;
            if (removed) Write(dataDirectory, all);
            return removed;
        }
    }

    private static void Write(string dataDirectory, List<StandingGrant> grants)
    {
        Directory.CreateDirectory(dataDirectory);
        var path = PathFor(dataDirectory);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(grants));
        File.Move(temporary, path, overwrite: true);
    }
}
