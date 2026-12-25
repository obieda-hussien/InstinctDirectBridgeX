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
}
