namespace Bridge.Dashboard.ViewModels;

/// <summary>One line in the dashboard: which phone, when it was last used, and the button that cuts it off.</summary>
public sealed class MobileSessionRow
{
    public MobileSessionRow(string id, string label, string detail, RelayCommand revoke)
    {
        Id = id;
        Label = label;
        Detail = detail;
        Revoke = revoke;
    }

    public string Id { get; }
    public string Label { get; }
    public string Detail { get; }
    public RelayCommand Revoke { get; }
    public bool CanRevoke => Id.Length > 0;
}
