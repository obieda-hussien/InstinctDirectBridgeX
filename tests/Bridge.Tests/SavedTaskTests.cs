using Bridge.Core.Security;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The saved list is the owner's permission written down on the machine. These tests pin the two refusals
/// that stop a phone from approving itself, and the shape rules that keep an entry showable to a person.
/// </summary>
public class SavedTaskTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "saved-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 23, 15, 0, 0, TimeSpan.Zero);

    public SavedTaskTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void An_entry_is_written_read_back_and_removed()
    {
        var entry = SavedTaskStore.Add(_directory, "morning report", "filesystem.read_text",
            "{\"path\":\"C:\\\\work\\\\report.txt\"}", _now, out var error);
        Assert.NotNull(entry);
        Assert.Equal("", error);

        var all = SavedTaskStore.ReadAll(_directory);
        Assert.Single(all);
        Assert.Equal("morning report", all[0].Name);
        Assert.Equal("filesystem.read_text", all[0].Tool);
        Assert.NotNull(SavedTaskStore.Find(_directory, entry!.Id));

        Assert.True(SavedTaskStore.Remove(_directory, entry.Id));
        Assert.Empty(SavedTaskStore.ReadAll(_directory));
        Assert.False(SavedTaskStore.Remove(_directory, entry.Id));
    }

    [Theory]
    [InlineData("shell.run")]
    [InlineData("tunnel.start")]
    [InlineData("network.firewall")]
    [InlineData("system.env_set")]
    public void A_tool_the_machine_must_run_is_never_a_saved_task(string tool)
    {
        // Refused before the store is touched: this is the rule, not a UI preference.
        Assert.False(ConfirmationGate.CanStartFromPhone(tool));
        Assert.False(ConfirmationGate.PhoneAnswerable(tool));
    }

    [Theory]
    [InlineData("filesystem.write_text")]
    [InlineData("filesystem.delete")]
    [InlineData("filesystem.move")]
    public void A_tool_that_needs_a_confirmation_is_never_a_saved_task_either(string tool)
    {
        // It may be answered from the phone, but it may not be *started* from there: starting it would
        // create the request the phone would then answer.
        Assert.True(ConfirmationGate.PhoneAnswerable(tool));
        Assert.True(ConfirmationGate.NeedsConfirmation(tool));
        Assert.False(ConfirmationGate.CanStartFromPhone(tool));
    }

    [Theory]
    [InlineData("filesystem.read_text")]
    [InlineData("system.info")]
    public void A_read_only_tool_is_the_shape_a_saved_task_is_for(string tool) =>
        Assert.True(ConfirmationGate.CanStartFromPhone(tool));

    [Theory]
    [InlineData(null, "filesystem.read_text", "{}")]
    [InlineData("   ", "filesystem.read_text", "{}")]
    [InlineData("a name", null, "{}")]
    [InlineData("a name", "filesystem.read_text", "not json")]
    [InlineData("a name", "filesystem.read_text", "[1,2,3]")]
    public void A_malformed_entry_is_refused_with_a_reason(string? name, string? tool, string? arguments)
    {
        var entry = SavedTaskStore.Add(_directory, name, tool, arguments, _now, out var error);
        Assert.Null(entry);
        Assert.NotEqual("", error);
        Assert.Empty(SavedTaskStore.ReadAll(_directory));
    }

    [Fact]
    public void Empty_arguments_mean_an_empty_object()
    {
        var entry = SavedTaskStore.Add(_directory, "ping", "system.info", "", _now, out _);
        Assert.Equal("{}", entry!.ArgumentsJson);
    }

    [Fact]
    public void The_list_has_a_ceiling()
    {
        for (var index = 0; index < SavedTaskStore.MaxEntries; index++)
            Assert.NotNull(SavedTaskStore.Add(_directory, "task " + index, "system.info", "{}", _now, out _));

        Assert.Null(SavedTaskStore.Add(_directory, "one more", "system.info", "{}", _now, out var error));
        Assert.Contains("full", error);
        Assert.Equal(SavedTaskStore.MaxEntries, SavedTaskStore.ReadAll(_directory).Count);
    }

    [Fact]
    public void A_name_is_cut_to_what_a_row_can_show()
    {
        var entry = SavedTaskStore.Add(_directory, new string('n', 200), "system.info", "{}", _now, out _);
        Assert.Equal(SavedTaskStore.MaxName, entry!.Name.Length);
    }
}
