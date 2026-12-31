namespace Bridge.Core.Configuration;

/// <summary>
/// The Rust core's door, as the host knows it.
///
/// The core is a second process that serves the same tools, and the host is the thing that starts it: one installer,
/// one window, two processes. This is how the host finds it - an address on loopback and the token the host generated
/// for it - so "the core is down" is a state the host created and can say out loud, rather than a mystery the owner
/// meets as a failed post.
/// </summary>
public sealed class CoreOptions
{
    /// <summary>Whether the host serves chat through the core. Off means the host writes the conversation itself.</summary>
    public bool Enabled { get; set; } = false;

    /// <summary>The core's door, on loopback. Empty means the host has not started one.</summary>
    public string Url { get; set; } = "";

    /// <summary>The token the host generated for this core. Never written to the config file.</summary>
    public string Token { get; set; } = "";

    /// <summary>The port the host asks the core to listen on.</summary>
    public int Port { get; set; } = 8799;

    /// <summary>How long a chat write waits for the core before saying it could not be written.</summary>
    public int TimeoutSeconds { get; set; } = 15;

    public bool IsConfigured =>
        Enabled && !string.IsNullOrWhiteSpace(Url) && !string.IsNullOrWhiteSpace(Token);
}
