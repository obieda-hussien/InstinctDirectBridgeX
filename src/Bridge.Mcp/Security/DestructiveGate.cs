using System.Text.Json;

namespace Bridge.Mcp.Security;

/// <summary>
/// A destructive call has to say what it is destroying, in the call itself.
///
/// The journal has always recorded which tool ran; it did not record what the tool was pointed at, so a row
/// saying `filesystem.delete` could not answer "deleted what?". This gate closes that: a call whose tool
/// name implies destruction must carry a non-empty target among its arguments, and one that does not is
/// refused before it runs and journalled with the reason.
///
/// The rule is deliberately narrow. It does not judge whether a target is a good idea, only that one is
/// named: a refusal to act on nothing is the failure this prevents, not a policy on what may be deleted.
/// </summary>
public static class DestructiveGate
{
    /// <summary>Argument names that count as naming a target, in the order they are checked.</summary>
    private static readonly string[] TargetKeys =
    {
        "path", "paths", "target", "targets", "destination", "source", "file", "directory",
        "name", "id", "pid", "process", "url", "pattern", "query", "key", "tool"
    };

    private static readonly string[] DestructiveVerbs =
    {
        "delete", "remove", "rm", "uninstall", "format", "truncate", "wipe", "purge",
        "kill", "terminate", "revoke", "reset"
    };

    /// <summary>
    /// Compounds that contain a destructive verb but name a safety feature rather than a destruction.
    /// The tunnel's kill switch is the off button; treating it as a delete would refuse the one call a
    /// frightened owner is most likely to make.
    /// </summary>
    private static readonly string[] CompoundsThatAreNotDestruction = { "kill_switch", "killswitch" };

    /// <summary>True when the tool's name says it destroys something.</summary>
    public static bool IsDestructive(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return false;
        var lower = toolName.ToLowerInvariant();
        var lastSegment = lower.Contains('.') ? lower[(lower.LastIndexOf('.') + 1)..] : lower;
        if (CompoundsThatAreNotDestruction.Any(word => lastSegment.Contains(word, StringComparison.Ordinal)))
            return false;
        return DestructiveVerbs.Any(verb =>
            lastSegment == verb
            || lastSegment.StartsWith(verb + "_", StringComparison.Ordinal)
            || lastSegment.EndsWith("_" + verb, StringComparison.Ordinal));
    }

    /// <summary>
    /// The target named by the arguments, or null when none of them names one. A value that is only
    /// whitespace, or only a wildcard, does not count: "*" is not a target.
    /// </summary>
    public static string? NamedTarget(JsonElement? arguments)
    {
        if (arguments is null || arguments.Value.ValueKind != JsonValueKind.Object) return null;

        foreach (var key in TargetKeys)
        {
            foreach (var property in arguments.Value.EnumerateObject())
            {
                if (!string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)) continue;
                var value = property.Value;
                var text = value.ValueKind switch
                {
                    JsonValueKind.String => value.GetString(),
                    JsonValueKind.Number => value.GetRawText(),
                    JsonValueKind.Array when value.GetArrayLength() > 0 => value[0].ValueKind == JsonValueKind.String
                        ? value[0].GetString()
                        : value[0].GetRawText(),
                    _ => null
                };
                if (string.IsNullOrWhiteSpace(text)) continue;
                var trimmed = text.Trim();
                if (trimmed is "*" or "**" or ".") continue;
                return trimmed;
            }
        }

        return null;
    }
}
