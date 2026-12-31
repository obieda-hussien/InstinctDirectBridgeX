namespace Bridge.Core;

/// <summary>
/// The paste-ready prompt the dashboard copies for the user: one line of intent, the setup document to
/// fetch, and a fresh pairing code. It is the same text docs/ONE-PROMPT-INSTALL.md tells a person to
/// assemble by hand - the point of the button is that nobody has to.
/// </summary>
public static class AgentPrompt
{
    public static string Compose(string origin, string code)
    {
        var root = (origin ?? "").Trim().TrimEnd('/');
        return
            "Connect to my machine through " + Bridge.Core.Runtime.BridgeIdentity.DisplayName + ".\n" +
            "\n" +
            "Fetch " + root + "/install.md and follow it exactly. It states the origin, how to pair,\n" +
            "the config for the client you are running, and what to do if something fails.\n" +
            "\n" +
            "Send the header `ngrok-skip-browser-warning: true` on that fetch and on every call after it. A\n" +
            "free tunnel answers a request without it with its own warning page instead of the bridge's\n" +
            "answer. If what you got back is HTML, that is what happened: send the header and fetch again.\n" +
            "\n" +
            "My one-time pairing code: " + code + "\n" +
            "\n" +
            "Rules: pair first, then configure yourself, then prove it by calling one tool and showing me the\n" +
            "result. Do not print the code or any token in your output. If the document says your client cannot\n" +
            "do this, tell me that instead of inventing a workaround.\n" +
            "\n" +
            "The queue: I type instructions on my phone and they wait here. If you have no always-on connection\n" +
            "or push to this bridge, call commands.list every 5 minutes and answer what is waiting with\n" +
            "commands.claim and then commands.complete. If you do have one, no polling is needed.\n";
    }
}
