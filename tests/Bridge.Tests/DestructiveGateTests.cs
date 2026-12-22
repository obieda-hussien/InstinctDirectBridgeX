using System.Text.Json;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The rule these tests hold: a call whose name says it destroys something must carry a target, and a
/// wildcard is not a target. Nothing here judges whether a target is a good idea; that is not this gate.
/// </summary>
public sealed class DestructiveGateTests
{
    private static JsonElement Args(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Theory]
    [InlineData("filesystem.delete")]
    [InlineData("filesystem.delete_path")]
    [InlineData("filesystem.remove")]
    [InlineData("process.kill")]
    [InlineData("process.terminate")]
    [InlineData("apps.uninstall")]
    [InlineData("disk.format")]
    [InlineData("db.truncate")]
    [InlineData("filesystem.wipe")]
    [InlineData("cache.purge")]
    [InlineData("tokens.revoke")]
    [InlineData("settings.reset")]
    [InlineData("delete")]
    public void ANameThatSaysItDestroysIsDestructive(string toolName)
    {
        Assert.True(DestructiveGate.IsDestructive(toolName));
    }

    [Theory]
    [InlineData("filesystem.read_text")]
    [InlineData("filesystem.list")]
    [InlineData("filesystem.write_text")]
    [InlineData("process.list")]
    [InlineData("system.kill_switch_get")]
    [InlineData("tunnel.kill_switch_off")]
    [InlineData("filesystem.deleted_items_list")]
    [InlineData("")]
    [InlineData("   ")]
    public void ANameThatDoesNotSayItDestroysIsNot(string toolName)
    {
        Assert.False(DestructiveGate.IsDestructive(toolName));
    }

    [Fact]
    public void TheKillSwitchIsNotADeletion()
    {
        // The tunnel's off button is the one call a worried owner reaches for; refusing it for naming no
        // target would be the gate getting in the way of the safety feature it belongs to.
        Assert.False(DestructiveGate.IsDestructive("tunnel.kill_switch"));
        Assert.False(DestructiveGate.IsDestructive("bridge.killswitch_engage"));
        Assert.True(DestructiveGate.IsDestructive("process.kill"));
    }

    [Fact]
    public void NoNameIsNotDestructive()
    {
        Assert.False(DestructiveGate.IsDestructive(null!));
    }

    [Fact]
    public void TheNamedTargetIsThePath()
    {
        Assert.Equal(@"C:\Temp\a.txt", DestructiveGate.NamedTarget(Args("""{"path":"C:\\Temp\\a.txt"}""" )));
    }

    [Fact]
    public void TargetKeysAreMatchedWhateverTheirCase()
    {
        Assert.Equal("/home/x/notes.md", DestructiveGate.NamedTarget(Args("""{"Path":"/home/x/notes.md"}""" )));
    }

    [Fact]
    public void AProcessIdNamesTheTarget()
    {
        Assert.Equal("4242", DestructiveGate.NamedTarget(Args("""{"pid":4242}""" )));
    }

    [Fact]
    public void TheFirstElementOfAPathListNamesTheTarget()
    {
        Assert.Equal("/tmp/a", DestructiveGate.NamedTarget(Args("""{"paths":["/tmp/a","/tmp/b"]}""" )));
    }

    [Theory]
    [InlineData("""{"path":""}""")]
    [InlineData("""{"path":"   "}""")]
    [InlineData("""{"path":"*"}""")]
    [InlineData("""{"path":"**"}""")]
    [InlineData("""{"path":"."}""")]
    [InlineData("""{"path":" * "}""")]
    [InlineData("""{"paths":[]}""")]
    [InlineData("""{"content":"hello"}""")]
    [InlineData("""{}""")]
    public void AWildcardOrAnEmptyValueIsNotATarget(string arguments)
    {
        Assert.Null(DestructiveGate.NamedTarget(Args(arguments)));
    }

    [Fact]
    public void MissingArgumentsNameNothing()
    {
        Assert.Null(DestructiveGate.NamedTarget(null));
        Assert.Null(DestructiveGate.NamedTarget(Args("""["path"]""" )));
        Assert.Null(DestructiveGate.NamedTarget(Args("\"path\"")));
    }

    [Fact]
    public void ADeleteWithATargetIsLetThroughAndOneWithoutIsNot()
    {
        Assert.True(DestructiveGate.IsDestructive("filesystem.delete"));
        Assert.NotNull(DestructiveGate.NamedTarget(Args("""{"path":"/tmp/report.pdf"}""" )));
        Assert.Null(DestructiveGate.NamedTarget(Args("""{"force":true}""" )));
    }
}
