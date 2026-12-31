namespace Bridge.Core.Runtime;

/// <summary>One thing the bridge is running, as the window says it: a name, a state, and what can be done about it.</summary>
public sealed record ControlRow(string Label, string Value, string Detail, string Action);

/// <summary>What is true right now, gathered in one place so the rows can be built without asking five services.</summary>
public sealed record ControlSnapshot(
    bool Online,
    bool HostBesideWindow,
    bool TunnelUp,
    string TunnelUrl,
    bool PhoneEnabled,
    int PhoneSessions,
    int PairedDevices);

/// <summary>
/// The control surface: what the bridge is running, in one glance.
///
/// The window already knew all of this and said it in five places - the launcher card when the host was down, the
/// Internet Access tab for the tunnel, the phone card for the page, Pairing for the devices, Connections for what has
/// spoken to it. A person opening the window to find out "is it running, and what is it running" had to visit four tabs
/// and remember what he saw. These rows are that answer in one card.
///
/// Every row is a sentence and an action that is possible in that state: the surface never offers "Start" for a bridge
/// that is already up, because a button that cannot do anything teaches a person to stop reading buttons.
/// </summary>
public static class ControlSurface
{
    public static ControlRow Bridge(ControlSnapshot snapshot)
    {
        if (!snapshot.Online)
        {
            return snapshot.HostBesideWindow
                ? new ControlRow("The bridge", "not running",
                    "This window cannot reach it, and the host that ships beside it is there to start.", "Start it")
                : new ControlRow("The bridge", "not running",
                    "This window cannot reach it and this build carries no host beside it. Start it from the Start menu.",
                    "Open the Start menu");
        }
        return new ControlRow("The bridge", "running",
            "Answering on this machine. The window reads it every few seconds.", "Refresh");
    }

    public static ControlRow InternetAccess(ControlSnapshot snapshot)
    {
        if (!snapshot.Online)
            return new ControlRow("Internet access", "not known",
                "The bridge is not answering, so there is nothing to ask about the tunnel.", "");
        return snapshot.TunnelUp
            ? new ControlRow("Internet access", "on",
                "Reachable from outside this network at " + Host(snapshot.TunnelUrl) + ". It closes itself after four hours.",
                "Stop it")
            : new ControlRow("Internet access", "off",
                "This machine is reachable on the local network only. Turning it on publishes an address.", "Turn it on");
    }

    public static ControlRow PhonePage(ControlSnapshot snapshot)
    {
        if (!snapshot.Online)
            return new ControlRow("The phone page", "not known", "The bridge is not answering.", "");
        if (!snapshot.PhoneEnabled)
            return new ControlRow("The phone page", "off",
                "A phone cannot open the page until it is turned on in the settings file.", "");
        return snapshot.PhoneSessions switch
        {
            0 => new ControlRow("The phone page", "on, no phone",
                "Ready. Pair a phone with a code from Pairing & Access.", "Pair a phone"),
            1 => new ControlRow("The phone page", "one phone", "One phone is signed in and reading the bridge.", "Manage"),
            _ => new ControlRow("The phone page", snapshot.PhoneSessions + " phones",
                "Several phones are signed in.", "Manage")
        };
    }

    public static ControlRow Devices(ControlSnapshot snapshot)
    {
        if (!snapshot.Online)
            return new ControlRow("Paired devices", "not known", "The bridge is not answering.", "");
        return snapshot.PairedDevices switch
        {
            0 => new ControlRow("Paired devices", "none", "Nothing has been paired with this machine yet.", "Pair one"),
            1 => new ControlRow("Paired devices", "one", "One device is paired and may connect again by itself.", "Manage"),
            _ => new ControlRow("Paired devices", snapshot.PairedDevices + " devices",
                "These devices may connect again by themselves.", "Manage")
        };
    }

    /// <summary>Every row, in the order a person asks the questions.</summary>
    public static IReadOnlyList<ControlRow> Rows(ControlSnapshot snapshot) => new[]
    {
        Bridge(snapshot), InternetAccess(snapshot), PhonePage(snapshot), Devices(snapshot)
    };

    /// <summary>The host of a public address, or the address itself when it is not one.</summary>
    private static string Host(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "an address that is not set yet";
        return Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : url;
    }
}
