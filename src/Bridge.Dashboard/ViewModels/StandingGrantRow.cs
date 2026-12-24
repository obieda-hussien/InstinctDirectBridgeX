using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

/// <summary>
/// One standing grant as the owner sees it: what it covers, until when, and how much it has been used.
///
/// The row carries its own revoke command so the button on the row can only ever revoke that row - a grant is
/// the thing that lets a change through without asking, so the way to end it has to be as unambiguous as the
/// way it was made.
/// </summary>
public sealed class StandingGrantRow
{
    private readonly Func<StandingGrantRow, Task> _revoke;

    public StandingGrantRow(GrantDto grant, Func<StandingGrantRow, Task> revoke)
    {
        Id = grant.Id;
        Tool = grant.Tool;
        Target = string.IsNullOrWhiteSpace(grant.Target) ? "any target" : grant.Target!;
        Expires = Shorten(grant.ExpiresAt);
        Uses = grant.Uses + (grant.Uses == 1 ? " use" : " uses");
        _revoke = revoke;
        RevokeCommand = new RelayCommand(() => _ = _revoke(this));
    }

    public string Id { get; }
    public string Tool { get; }
    public string Target { get; }
    public string Expires { get; }
    public string Uses { get; }
    public RelayCommand RevokeCommand { get; }

    /// <summary>The end time as a person reads it, and the raw value if it will not parse.</summary>
    private static string Shorten(string value) =>
        DateTimeOffset.TryParse(value, out var at) ? at.ToLocalTime().ToString("HH:mm") : value;
}
