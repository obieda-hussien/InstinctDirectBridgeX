using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The confirmation gate, tested as the rule it claims to be: a change waits for the owner, the owner's
/// yes is bound to the exact call, and it is spent once. If any of these fail, a client could approve
/// itself or reuse an approval for a different file.
/// </summary>
public sealed class ConfirmationGateTests : IDisposable
{
    private readonly string _directory;
    private readonly BridgeDatabase _db;
    private readonly ConfirmationGate _gate;

    public ConfirmationGateTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-confirm-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        _db.Migrate();
        _gate = new ConfirmationGate(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, true); } catch { }
    }

    [Fact]
    public void ADeleteAndAWriteBothWaitForTheOwner()
    {
        Assert.True(ConfirmationGate.NeedsConfirmation("filesystem.delete"));
        Assert.True(ConfirmationGate.NeedsConfirmation("filesystem.write_text"));
        Assert.True(ConfirmationGate.NeedsConfirmation("process.kill"));
        Assert.True(ConfirmationGate.NeedsConfirmation("filesystem.move"));
        Assert.True(ConfirmationGate.NeedsConfirmation("system.env_set_machine"));
    }

    [Fact]
    public void ReadingAndDrivingTheDesktopDoNot()
    {
        // The bridge exists to drive this machine. Confirming every click would make it unusable and teach
        // the owner to click yes without reading.
        Assert.False(ConfirmationGate.NeedsConfirmation("filesystem.read_text"));
        Assert.False(ConfirmationGate.NeedsConfirmation("desktop.click"));
        Assert.False(ConfirmationGate.NeedsConfirmation("desktop.type_text"));
        Assert.False(ConfirmationGate.NeedsConfirmation("bridge.status"));
        Assert.False(ConfirmationGate.NeedsConfirmation(""));
    }

    [Fact]
    public void TheGateIsOnUntilTheOwnerSwitchesItOff()
    {
        Assert.True(_gate.IsEnabled());
        Assert.True(_gate.Set(false));
        Assert.False(_gate.IsEnabled());
        Assert.False(_gate.Set(true));
        Assert.True(_gate.IsEnabled());
    }

    [Fact]
    public void AWaitingCallIsNotApprovedUntilTheOwnerSaysSo()
    {
        var pending = _gate.Create("filesystem.delete", @"C:\Temp\a.txt", "hash-a", "laptop");
        Assert.Single(_gate.Waiting());

        Assert.False(_gate.Consume("filesystem.delete", @"C:\Temp\a.txt", "hash-a", out _));
        Assert.NotNull(_gate.Approve(pending.Id));
        Assert.True(_gate.Consume("filesystem.delete", @"C:\Temp\a.txt", "hash-a", out var used));
        Assert.Equal(pending.Id, used!.Id);
    }

    [Fact]
    public void AnApprovalIsSpentOnce()
    {
        var pending = _gate.Create("filesystem.delete", "/tmp/a", "hash-a", "laptop");
        _gate.Approve(pending.Id);

        Assert.True(_gate.Consume("filesystem.delete", "/tmp/a", "hash-a", out _));
        Assert.False(_gate.Consume("filesystem.delete", "/tmp/a", "hash-a", out _));
    }

    [Fact]
    public void AnApprovalForOneFileDoesNotApproveAnother()
    {
        var pending = _gate.Create("filesystem.delete", "/tmp/a", "hash-a", "laptop");
        _gate.Approve(pending.Id);

        Assert.False(_gate.Consume("filesystem.delete", "/tmp/b", "hash-a", out _));
        Assert.False(_gate.Consume("filesystem.delete", "/tmp/a", "hash-b", out _));
        Assert.False(_gate.Consume("filesystem.write_text", "/tmp/a", "hash-a", out _));

        // The approval is still there for the call the owner actually answered.
        Assert.True(_gate.Consume("filesystem.delete", "/tmp/a", "hash-a", out _));
    }

    [Fact]
    public void ADeclinedCallIsNeverConsumed()
    {
        var pending = _gate.Create("filesystem.delete", "/tmp/a", "hash-a", "laptop");
        Assert.NotNull(_gate.Decline(pending.Id));
        Assert.False(_gate.Consume("filesystem.delete", "/tmp/a", "hash-a", out _));
        Assert.Empty(_gate.Waiting());
    }

    [Fact]
    public void ApprovingSomethingThatIsNotWaitingChangesNothing()
    {
        Assert.Null(_gate.Approve("not-a-real-id"));
        Assert.Null(_gate.Decline(""));
        Assert.Null(_gate.Find("nope"));
    }

    [Fact]
    public void EachRequestHasItsOwnId()
    {
        var first = _gate.Create("filesystem.delete", "/tmp/a", "hash-a", "laptop");
        var second = _gate.Create("filesystem.delete", "/tmp/a", "hash-a", "laptop");
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(2, _gate.Waiting().Count);
    }

    [Fact]
    public void TheTargetTravelsWithTheRequestSoTheOwnerCanSeeWhatHeIsApproving()
    {
        var pending = _gate.Create("filesystem.delete", "/tmp/quarterly.xlsx", "hash-a", "laptop");
        var waiting = Assert.Single(_gate.Waiting());
        Assert.Equal(pending.Id, waiting.Id);
        Assert.Equal("/tmp/quarterly.xlsx", waiting.Target);
        Assert.Equal("filesystem.delete", waiting.Tool);
        Assert.True(waiting.ExpiresAt > waiting.CreatedAt);
    }
}
