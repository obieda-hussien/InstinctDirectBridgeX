namespace Bridge.Core;

/// <summary>
/// The two sentences the Internet Access tab shows about the ngrok agent, kept out of the WPF view
/// model so they can be asserted without a Windows desktop. The bug this prevents: the card used to
/// say "press the button to download it" whatever the state, so a machine that already had the agent
/// was told to fetch it, and the only way to notice was to look at a screenshot of a machine that has
/// the agent installed - which no build machine does.
/// </summary>
public static class TunnelAgentCopy
{
    public const string Missing =
        "The ngrok agent is not bundled with this installer. Press the button to download it from ngrok's own "
        + "release; the file is checked against the SHA-256 ngrok publishes before it is used, and anything "
        + "that does not match is refused and deleted.";

    public const string InstalledUnknownPath =
        "The ngrok agent is installed. Press the button only to fetch it again or repair it.";

    public static string Installed(string? path)
        => string.IsNullOrWhiteSpace(path)
            ? InstalledUnknownPath
            : "The ngrok agent is installed at " + path.Trim() + ". Press the button only to fetch it again or repair it.";

    /// <summary>Which of the two texts belongs on screen. There is no third state: the bridge either
    /// resolved a client or it did not.</summary>
    public static string For(bool clientFound, string? path)
        => clientFound ? Installed(path) : Missing;
}
