using System;
using System.Threading.Tasks;
using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

/// <summary>
/// One group of tools, with the switch that turns all of them off at once.
///
/// The switch can only subtract: the bridge checks it before every profile, and the per-tool setting is still
/// checked after it. So the label says what it does - off means these tools are refused by name - rather than
/// "allow", which would suggest it can grant something.
/// </summary>
public sealed class ToolGroupRow
{
    public ToolGroupRow(GroupDto row, Func<ToolGroupRow, bool, Task> set)
    {
        Name = row.Name;
        Allowed = row.Allowed;
        Count = row.Tools?.Count ?? 0;
        Detail = Count == 1 ? "1 tool" : Count + " tools";
        SetCommand = new RelayCommand(() => _ = set(this, !Allowed));
    }

    public string Name { get; }
    public bool Allowed { get; }
    public int Count { get; }
    public string Detail { get; }
    public string State => Allowed ? "on" : "off - refused by name";
    public RelayCommand SetCommand { get; }
    public string ToggleLabel => Allowed ? "Turn off" : "Turn on";

    /// <summary>
    /// The whole switch on one button, for the row of them on the Permissions tab: the group's name and
    /// what state it is in. "Turn off" on its own said nothing about which group it would turn off.
    /// </summary>
    public string CompactLabel => Name + (Allowed ? " - on" : " - off");

    /// <summary>What pressing it does, and what it cannot do. A tooltip, because the sentence is long and
    /// the tab already says it once above the row.</summary>
    public string Tip => Detail + (Allowed
        ? ". Press to refuse these tools by name."
        : ". Off: these tools are refused by name. Press to allow them again.");
}
