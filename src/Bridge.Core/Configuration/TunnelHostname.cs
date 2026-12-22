namespace Bridge.Core.Configuration;

/// <summary>
/// The reserved domain a tunnel account owns, in the one form the rest of the product can use: a bare
/// host name, lower case, no scheme, no port, no path. Everything that reaches this type comes from a
/// text box a person typed into, so the rule is enforced once here instead of at each call site.
/// </summary>
public static class TunnelHostname
{
    /// <summary>
    /// Returns the normalised host name, or a message explaining what is wrong with the input. The
    /// message is written for the person who typed it, so it names the expected shape, not a regex.
    /// </summary>
    public static (string? Hostname, string? Error) Normalize(string? raw)
    {
        var value = (raw ?? "").Trim();
        if (value.Length == 0)
            return (null, "Enter the domain first, for example your-name.ngrok-free.dev.");

        // A pasted address usually carries the scheme and often a path. Both are removed rather than
        // refused: the person pasted the address the browser showed them, and that is the right value.
        foreach (var scheme in new[] { "https://", "http://" })
        {
            if (value.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                value = value[scheme.Length..];
                break;
            }
        }

        var slash = value.IndexOfAny(new[] { '/', '?', '#' });
        if (slash >= 0) value = value[..slash];
        value = value.Trim().TrimEnd('.');

        if (value.Length == 0)
            return (null, "That address has no host name in it. Enter the domain only, for example your-name.ngrok-free.dev.");

        value = value.ToLowerInvariant();

        if (value.Contains(':'))
            return (null, "Leave the port out: enter the host name only, for example your-name.ngrok-free.dev.");
        if (value.Contains('@') || value.Contains(' ') || value.Contains('\\'))
            return (null, "That is not a host name. Enter the domain only, for example your-name.ngrok-free.dev.");
        if (value.Length > 253)
            return (null, "That host name is longer than any host name can be (253 characters).");

        var labels = value.Split('.');
        if (labels.Length < 2)
            return (null, "A domain needs at least one dot, for example your-name.ngrok-free.dev.");
        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63)
                return (null, "Each part of the domain must be 1 to 63 characters, separated by dots.");
            if (!IsLabel(label))
                return (null, "A domain can only use letters, digits and dashes, and a part cannot start or end with a dash.");
        }

        // An address that is only digits and dots is an IP address, and a tunnel account does not
        // reserve one: accepting it would produce a tunnel that never comes up.
        if (labels.All(l => l.All(char.IsAsciiDigit)))
            return (null, "That is an IP address, not a domain. Enter the domain your tunnel account reserved.");

        return (value, null);
    }

    private static bool IsLabel(string label)
    {
        if (label[0] == '-' || label[^1] == '-') return false;
        foreach (var c in label)
            if (!char.IsAsciiLetterOrDigit(c) && c != '-') return false;
        return true;
    }
}
