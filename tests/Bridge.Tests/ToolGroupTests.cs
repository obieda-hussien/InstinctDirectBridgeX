using Bridge.Core.Data;
using Bridge.Core.Domain;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A group switch is a coarse control, so what matters is that it can only ever subtract: a group that is off
/// refuses its tools by name, and a group that is on cannot re-enable a tool that was turned off on its own.
/// </summary>
public class ToolGroupTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "toolgroups-" + Guid.NewGuid().ToString("N"));
    private readonly BridgeDatabase _db;
    private readonly ToolAuthorizer _authorizer;

    public ToolGroupTests()
    {
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(Path.Combine(_directory, "bridge.db"));
        _db.Migrate(_ => { });
        PermissionSeeder.Seed(_db, ToolAuthorizer.Standard, ToolAuthorizer.Standard);
        _authorizer = new ToolAuthorizer(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private string AShellTool() => ToolCatalog.All.First(t => t.Category == ToolCategory.Shell).Name;
    private string AFilesTool() => ToolCatalog.All.First(t => t.Category == ToolCategory.Filesystem).Name;

    [Fact]
    public void Every_group_starts_on()
    {
        foreach (var group in ToolGroups.All)
            Assert.True(ToolGroups.IsAllowed(_db, ToolAuthorizer.Standard, group), group);
    }

    [Fact]
    public void Turning_a_group_off_refuses_its_tools_by_name()
    {
        var shell = AShellTool();
        Assert.True(_authorizer.Authorize(shell, ToolAuthorizer.OwnerFullTrust).IsAllowed);

        ToolGroups.SetAllowed(_db, ToolAuthorizer.OwnerFullTrust, "shell", false);
        var refused = _authorizer.Authorize(shell, ToolAuthorizer.OwnerFullTrust);

        Assert.False(refused.IsAllowed);
        Assert.Contains("shell group is off", refused.Reason);
    }

    [Fact]
    public void Other_groups_are_untouched()
    {
        var files = AFilesTool();
        ToolGroups.SetAllowed(_db, ToolAuthorizer.OwnerFullTrust, "shell", false);
        Assert.True(_authorizer.Authorize(files, ToolAuthorizer.OwnerFullTrust).IsAllowed);
    }

    [Fact]
    public void A_group_that_is_on_does_not_re_enable_a_tool_that_is_off()
    {
        var shell = AShellTool();
        // The per-tool row is the finer control, and the group must not override it.
        using (var conn = _db.Open())
            Sql.Exec(conn, """
                UPDATE tool_authorization SET allowed = 0
                WHERE tool_name = $t
                  AND profile_id = (SELECT id FROM permission_profile WHERE name = $p);
                """, ("$t", shell), ("$p", ToolAuthorizer.Standard));
        ToolGroups.SetAllowed(_db, ToolAuthorizer.Standard, "shell", true);

        var refused = _authorizer.Authorize(shell, ToolAuthorizer.Standard);
        Assert.False(refused.IsAllowed);
        Assert.Contains("disabled", refused.Reason);
    }

    [Fact]
    public void The_group_of_a_tool_is_its_own_category()
    {
        foreach (var tool in ToolCatalog.All)
            Assert.Equal(tool.Category.ToString().ToLowerInvariant(), ToolGroups.GroupOf(tool.Name));
    }
}
