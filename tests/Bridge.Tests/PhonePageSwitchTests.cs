using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The switch that used to be a hand edit. Two properties matter: it changes one key and leaves the rest of
/// the file alone, and a request can never answer a request the machine has to answer.
/// </summary>
public class PhonePageSwitchTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "phone-switch-" + Guid.NewGuid().ToString("N"));

    public PhonePageSwitchTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else depends on it */ }
    }

    [Fact]
    public void Turning_the_page_on_writes_one_key_and_keeps_the_rest()
    {
        var path = BridgeConfigLoader.WriteDefaultConfigIfMissing(_directory);
        var before = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        Assert.False(before.GetProperty("Mobile").GetProperty("Enabled").GetBoolean());

        var written = BridgeConfigWriter.SetMobileEnabled(_directory, true);

        Assert.Equal(path, written);
        var after = JsonDocument.Parse(File.ReadAllText(path)).RootElement;
        Assert.True(after.GetProperty("Mobile").GetProperty("Enabled").GetBoolean());
        // Everything else survives: the file is the owner's, and a switch is not a rewrite.
        Assert.Equal(before.GetProperty("Server").GetProperty("Port").GetInt32(),
            after.GetProperty("Server").GetProperty("Port").GetInt32());
        Assert.Equal(before.GetProperty("Mobile").GetProperty("TokenLifetimeHours").GetInt32(),
            after.GetProperty("Mobile").GetProperty("TokenLifetimeHours").GetInt32());
        Assert.Equal(before.GetProperty("Security").GetProperty("RequireOAuth").GetBoolean(),
            after.GetProperty("Security").GetProperty("RequireOAuth").GetBoolean());
    }

    [Fact]
    public void Turning_it_off_again_is_the_same_edit_in_reverse()
    {
        BridgeConfigLoader.WriteDefaultConfigIfMissing(_directory);
        BridgeConfigWriter.SetMobileEnabled(_directory, true);
        BridgeConfigWriter.SetMobileEnabled(_directory, false);

        var root = JsonDocument.Parse(File.ReadAllText(BridgePaths.ConfigPath(_directory))).RootElement;
        Assert.False(root.GetProperty("Mobile").GetProperty("Enabled").GetBoolean());
    }

    [Theory]
    [InlineData("shell.run")]
    [InlineData("shell.run_elevated")]
    [InlineData("tunnel.start")]
    [InlineData("tunnel.stop")]
    [InlineData("network.firewall")]
    [InlineData("system.env_set")]
    [InlineData("ngrok.authtoken")]
    public void A_phone_cannot_answer_what_the_machine_has_to_answer(string tool)
    {
        Assert.False(ConfirmationGate.PhoneAnswerable(tool));
        // And it is refused for the same reason the page does not draw a button for it.
        Assert.Contains(tool, ConfirmationGate.MachineOnlyTools());
    }

    [Theory]
    [InlineData("filesystem.write_text")]
    [InlineData("filesystem.delete")]
    [InlineData("filesystem.move")]
    [InlineData("system.env_set_user")]
    public void The_ordinary_changes_a_phone_does_answer(string tool) =>
        Assert.True(ConfirmationGate.PhoneAnswerable(tool));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("  ")]
    public void An_unnameable_tool_is_not_a_phone_decision(string? tool) =>
        Assert.False(ConfirmationGate.PhoneAnswerable(tool));

    [Fact]
    public void The_list_is_not_emptied_by_a_case_or_a_space()
    {
        Assert.False(ConfirmationGate.PhoneAnswerable(" Shell.Run "));
        Assert.False(ConfirmationGate.PhoneAnswerable("TUNNEL.START"));
    }
}
