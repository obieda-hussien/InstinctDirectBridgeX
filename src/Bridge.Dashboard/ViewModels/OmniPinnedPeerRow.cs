using System;
using System.Threading.Tasks;
using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

/// <summary>
/// One key this machine already trusts, with the one action that is about the connection rather than the
/// trust: end the session that is open now. The pin stays, because a partner you asked to stop talking for a
/// minute is still a partner.
/// </summary>
public sealed class OmniPinnedPeerRow
{
    public OmniPinnedPeerRow(OmniPinnedDto row, Func<OmniPinnedPeerRow, Task> close)
    {
        Fingerprint = row.Fingerprint;
        Short = row.Fingerprint.Length <= 16 ? row.Fingerprint : row.Fingerprint.Substring(0, 16) + "...";
        Tier = string.IsNullOrWhiteSpace(row.Tier) ? "paired" : row.Tier!;
        CloseCommand = new RelayCommand(() => _ = close(this));
    }

    public string Fingerprint { get; }
    public string Short { get; }
    public string Tier { get; }
    public RelayCommand CloseCommand { get; }
}
