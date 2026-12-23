using System.Text.RegularExpressions;

namespace Bridge.Core.Logging;

/// <summary>
/// Takes a log line or a journal detail and returns something that can be shown on a phone.
///
/// The mobile page is reached through a tunnel provider that terminates TLS, and since 1.3.0 its contents
/// are sealed to the phone's key - but "the page cannot be read in transit" is not the same as "the page
/// shows nothing it should not". A journal line carries whatever the tool was pointed at: a full path with
/// a user name in it, a command line, sometimes a token. This is the one place that decides what a line is
/// allowed to say, so the page, the JSON and any future reader cannot each invent their own answer.
///
/// Rules, in order:
///   1. A line that mentions a credential is not shown at all. Not masked - dropped. A password or a token
///      on a phone screen has no use that is worth the risk of it being in a screenshot.
///   2. Anything shaped like a secret (a bearer header, a JWT, a long hex or base64 run) becomes [redacted].
///   3. A path becomes its last segment: the question a phone answers is "which file", not "where does this
///      person keep their files".
///   4. URLs keep their host and lose their path and query, for the same reason.
/// </summary>
public static class LogSanitizer
{
    /// <summary>
    /// Words that make a whole line unspeakable on a phone.
    ///
    /// Deliberately not the bare word "secret": a directory called secret is a directory, and dropping
    /// every line that mentions one would empty the page for the person who needs it most. What is here is
    /// either a credential by name or a form that only appears when one is being handled.
    /// </summary>
    private static readonly string[] CredentialWords =
    {
        "password", "passwd", "passphrase", "token", "api_key", "apikey", "access_token", "refresh_token",
        "client_secret", "private_key", "authorization:"
    };

    /// <summary>Long enough and shaped like a key: a random token is not a word, a path or a number.</summary>
    private static readonly Regex SecretShaped = new(
        @"\b(?=[A-Za-z0-9_\-\.]{24,})(?=[^\s]*[0-9])[^\s]+\b", RegexOptions.Compiled);

    /// <summary>Bearer and Basic headers wherever they appear.</summary>
    private static readonly Regex AuthHeader = new(
        @"(?i)\b(bearer|basic)\s+[A-Za-z0-9_\-\.=+/]+", RegexOptions.Compiled);

    /// <summary>JSON Web Tokens, which are unmistakable.</summary>
    private static readonly Regex Jwt = new(
        @"\beyJ[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+\.[A-Za-z0-9_\-]+", RegexOptions.Compiled);

    /// <summary>A URL: keep the scheme and host, drop what was asked for.</summary>
    private static readonly Regex Url = new(
        @"\b(https?://[^/\s:]+)(:\d+)?(/[^\s]*)?", RegexOptions.Compiled);

    /// <summary>Windows and Unix absolute paths, with or without quotes around them.</summary>
    private static readonly Regex WindowsPath = new(
        @"[A-Za-z]:\\[^\s""'<>|]+", RegexOptions.Compiled);

    private static readonly Regex UnixPath = new(
        @"(?<![\w:/.])/(?:[^\s/""'<>|]+/)+[^\s/""'<>|]*", RegexOptions.Compiled);

    /// <summary>
    /// The line as a phone may show it. Empty means "do not show this line at all", and the caller is
    /// expected to respect that rather than print an empty row.
    /// </summary>
    public static string Line(string? text, int maxLength = 160)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";

        var line = text.Replace('\r', ' ').Replace('\n', ' ').Trim();
        var lowered = line.ToLowerInvariant();
        foreach (var word in CredentialWords)
            if (lowered.Contains(word, StringComparison.Ordinal))
                return "";

        // URLs first: a path inside a URL is not a file on this machine, and redacting it as one would
        // turn a useful address into a filename.
        var urls = new List<string>();
        line = Url.Replace(line, match =>
        {
            urls.Add(match.Groups[1].Value + (match.Groups[2].Success ? match.Groups[2].Value : "") + "/...");
            return "\u0001" + (urls.Count - 1) + "\u0001";
        });

        line = AuthHeader.Replace(line, "$1 [redacted]");
        line = Jwt.Replace(line, "[redacted]");
        line = SecretShaped.Replace(line, "[redacted]");
        line = WindowsPath.Replace(line, match => LastSegment(match.Value));
        line = UnixPath.Replace(line, match => LastSegment(match.Value));

        for (var i = 0; i < urls.Count; i++)
            line = line.Replace("\u0001" + i + "\u0001", urls[i], StringComparison.Ordinal);

        line = Regex.Replace(line, @"\s{2,}", " ").Trim();
        return line.Length <= maxLength ? line : line[..maxLength].TrimEnd() + "...";
    }

    /// <summary>True when the line says nothing a phone should carry.</summary>
    public static bool IsSpeakable(string? text) => Line(text).Length > 0;

    private static string LastSegment(string path)
    {
        var trimmed = path.TrimEnd('\\', '/');
        var cut = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        var name = cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..] : trimmed;
        return name.Length == 0 ? "..." : name;
    }
}
