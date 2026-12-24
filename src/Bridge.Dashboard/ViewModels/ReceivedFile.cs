namespace Bridge.Dashboard.ViewModels;

/// <summary>
/// One file that arrived from a paired device, as the dashboard shows it: the name it landed under, how big it
/// was, which device sent it, and when. The size is pre-formatted because "41943040" is not a size anybody
/// reads at a glance.
/// </summary>
public sealed record ReceivedFile(string File, string Size, string Peer, string When);
