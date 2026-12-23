using System;
using Bridge.Dashboard.Services;

namespace Bridge.Dashboard.ViewModels;

/// <summary>
/// One peer key that asked to connect and is waiting for the owner. The buttons are on the row because the
/// decision is about that key and no other: "approve the peer" without naming which one is the kind of
/// prompt people answer without reading.
/// </summary>
public sealed class OmniPendingPeerRow
{
    public OmniPendingPeerRow(OmniPeerDto row, Func<OmniPendingPeerRow, bool, string?, Task> answer)
    {
        Fingerprint = row.Fingerprint;
        PeerId = string.IsNullOrWhiteSpace(row.PeerId) ? "a device with no name" : row.PeerId!;
        Short = row.Fingerprint.Length <= 16 ? row.Fingerprint : row.Fingerprint.Substring(0, 16) + "...";
        When = Describe(row.LastSeen, row.Attempts);
        // The six digits are what makes pairing two steps: the owner compares this with what the phone shows
        // before he approves anything. Empty when the peer did not present one.
        Code = string.IsNullOrWhiteSpace(row.PairingCode) ? "" : "code " + row.PairingCode + " - it must match the phone";
        ApproveCommand = new RelayCommand(() => _ = answer(this, true, null));
        // The second tier is a second decision, not a checkbox on the first: a partner is approved on its own
        // press, so nobody promotes a device by clicking the ordinary button twice.
        ApproveAsPartnerCommand = new RelayCommand(() => _ = answer(this, true, "trusted_partner"));
        RejectCommand = new RelayCommand(() => _ = answer(this, false, null));
    }

    public string Fingerprint { get; }
    public string PeerId { get; }
    public string Short { get; }
    public string When { get; }
    public string Code { get; }
    public RelayCommand ApproveCommand { get; }
    public RelayCommand ApproveAsPartnerCommand { get; }
    public RelayCommand RejectCommand { get; }

    private static string Describe(string? lastSeen, int attempts)
    {
        var when = DateTimeOffset.TryParse(lastSeen, out var seen)
            ? "last tried " + seen.ToLocalTime().ToString("HH:mm:ss")
            : "tried to connect";
        var times = attempts <= 1 ? "once" : attempts + " times";
        return when + " - " + times + " - refused until you answer";
    }
}
