using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Mcp.Security;
using Xunit;

namespace Bridge.Tests;

public sealed class AuthorizationTests : IDisposable
{
    private readonly string _directory;
    private readonly BridgeDatabase _db;

    public AuthorizationTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-auth-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
        _db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        _db.Migrate();
    }

    private ToolAuthorizer Seeded(string profile)
    {
        PermissionSeeder.Seed(_db, profile, profile);
        return new ToolAuthorizer(_db);
    }

    [Fact]
    public void StandardAllowsOrdinaryTools()
    {
        var authorizer = Seeded(ToolAuthorizer.Standard);
        var result = authorizer.Authorize("filesystem.read_text", ToolAuthorizer.Standard);
        Assert.True(result.IsAllowed);
        Assert.False(result.RequiresElevation);
    }

    [Fact]
    public void StandardRefusesElevatedTools()
    {
        var authorizer = Seeded(ToolAuthorizer.Standard);
        var result = authorizer.Authorize("shell.run_elevated", ToolAuthorizer.Standard);
        Assert.False(result.IsAllowed);
        Assert.True(result.RequiresElevation);
        Assert.Contains("Elevated", result.Reason);
    }

    [Fact]
    public void ElevatedProfileAllowsElevatedTools()
    {
        var authorizer = Seeded(ToolAuthorizer.Elevated);
        var result = authorizer.Authorize("shell.run_elevated", ToolAuthorizer.Elevated);
        Assert.True(result.IsAllowed);
        Assert.True(result.RequiresElevation);
    }

    [Fact]
    public void OwnerFullTrustAllowsEverythingIncludingElevatedTools()
    {
        var authorizer = Seeded(ToolAuthorizer.OwnerFullTrust);
        Assert.True(authorizer.Authorize("shell.run_elevated", ToolAuthorizer.OwnerFullTrust).IsAllowed);
        Assert.True(authorizer.Authorize("desktop.type_text", ToolAuthorizer.OwnerFullTrust).IsAllowed);
    }

    [Fact]
    public void UnknownToolIsDeniedUnderEveryProfile()
    {
        var authorizer = Seeded(ToolAuthorizer.OwnerFullTrust);
        foreach (var profile in ToolAuthorizer.Profiles)
        {
            var result = authorizer.Authorize("shell.not_a_real_tool", profile);
            Assert.False(result.IsAllowed);
            Assert.Contains("unknown tool", result.Reason);
        }
    }

    [Fact]
    public void EveryCatalogToolIsAuthorizable()
    {
        var authorizer = Seeded(ToolAuthorizer.Standard);
        foreach (var tool in Bridge.Mcp.Runtime.ToolCatalog.All)
        {
            var result = authorizer.Authorize(tool.Name, ToolAuthorizer.Standard);
            Assert.Equal(tool.RequiresElevation, !result.IsAllowed || result.RequiresElevation);
        }
    }

    [Fact]
    public void ProfileNamesNormaliseAndFallBackToStandard()
    {
        Assert.Equal(ToolAuthorizer.Standard, ToolAuthorizer.Normalize("standard"));
        Assert.Equal(ToolAuthorizer.Elevated, ToolAuthorizer.Normalize("ELEVATED"));
        Assert.Equal(ToolAuthorizer.OwnerFullTrust, ToolAuthorizer.Normalize("owner"));
        Assert.Equal(ToolAuthorizer.Standard, ToolAuthorizer.Normalize("nonsense"));
        Assert.Equal(ToolAuthorizer.Standard, ToolAuthorizer.Normalize(null));
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_directory, true); } catch { }
    }
}
