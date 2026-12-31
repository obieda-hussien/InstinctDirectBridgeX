using Bridge.Core.Contracts;

namespace Bridge.Dashboard.ViewModels;

/// <summary>
/// One client, as a row on the Permissions tab.
///
/// The row answers the question the connection list cannot: who exists, what each one may do, and whether it is still
/// allowed. It carries its own revoke command so the button on a row can only ever revoke that row - cutting a client
/// off is a decision with consequences, and it should not depend on which row happens to be selected.
/// </summary>
public sealed class ClientRow
{
    private readonly Func<ClientRow, Task> _revoke;

    public ClientRow(ClientRowDto client, Func<ClientRow, Task> revoke)
    {
        Id = client.Id;
        Name = string.IsNullOrWhiteSpace(client.Name) ? client.Id : client.Name;
        Kind = client.Kind switch
        {
            "local" => "this machine",
            "owner" => "the owner's first token",
            _ => "paired"
        };
        Access = client.Access == "read-only" ? "may read, cannot write" : "reads, and writes ask you";
        Revoked = client.Revoked;
        State = client.Revoked ? "revoked" : "allowed";
        Tokens = client.LiveTokens == 1 ? "1 live token" : client.LiveTokens + " live tokens";
        Seen = client.LastSeenAt is null ? "not since this build started" : "last seen " + Shorten(client.LastSeenAt);
        Created = "added " + Shorten(client.CreatedAt);
        _revoke = revoke;
        RevokeCommand = new RelayCommand(() => _ = _revoke(this), () => !Revoked);
    }

    public string Id { get; }
    public string Name { get; }
    public string Kind { get; }
    public string Access { get; }
    public bool Revoked { get; }
    public string State { get; }
    public string Tokens { get; }
    public string Seen { get; }
    public string Created { get; }
    public RelayCommand RevokeCommand { get; }

    private static string Shorten(string value) =>
        DateTimeOffset.TryParse(value, out var at) ? at.ToLocalTime().ToString("d MMM HH:mm") : value;
}
