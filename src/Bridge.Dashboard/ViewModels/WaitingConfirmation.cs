using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

/// <summary>
/// One change waiting for the owner, with the two buttons on it.
///
/// The row carries the tool and the target because those are what he is deciding about: "filesystem.delete"
/// alone is not a question anyone can answer, and "/tmp/quarterly.xlsx" alone does not say what will happen
/// to it. A row without a target says so rather than showing an empty cell that reads like a bug.
/// </summary>
public sealed class WaitingConfirmation
{
    public WaitingConfirmation(ConfirmationWaitingDto row, Func<WaitingConfirmation, bool, Task> answer)
    {
        Id = row.Id;
        Tool = row.Tool;
        Target = string.IsNullOrWhiteSpace(row.Target) ? "no target named" : row.Target!;
        Client = string.IsNullOrWhiteSpace(row.Client) ? "" : "asked by " + row.Client;
        When = Describe(row.RequestedAt, row.ExpiresAt);
        ApproveCommand = new RelayCommand(() => _ = answer(this, true));
        DeclineCommand = new RelayCommand(() => _ = answer(this, false));
    }

    public string Id { get; }
    public string Tool { get; }
    public string Target { get; }
    public string Client { get; }
    public string When { get; }
    public RelayCommand ApproveCommand { get; }
    public RelayCommand DeclineCommand { get; }

    private static string Describe(string? requestedAt, string? expiresAt)
    {
        var parts = new List<string>();
        if (DateTimeOffset.TryParse(requestedAt, out var asked))
            parts.Add("asked " + asked.ToLocalTime().ToString("HH:mm:ss"));
        if (DateTimeOffset.TryParse(expiresAt, out var expires))
            parts.Add("expires " + expires.ToLocalTime().ToString("HH:mm:ss"));
        parts.Add("the request is refused until you answer");
        return string.Join(" - ", parts);
    }
}
