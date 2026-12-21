using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Domain;
using Xunit;

namespace Bridge.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void MigrationsApplyCleanlyAndAreIdempotent()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bridge-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        using var db = new BridgeDatabase(BridgePaths.DatabasePath(dir));

        var first = db.Migrate();
        var second = db.Migrate();

        Assert.Equal(Migrations.LatestVersion, first);
        Assert.Equal(first, second);
    }

    [Fact]
    public void DeviceIdentityIsStableAcrossCalls()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bridge-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var options = BridgeConfigLoader.Load(dir);
        using var db = new BridgeDatabase(BridgePaths.DatabasePath(dir));
        db.Migrate();

        var a = DeviceIdentity.ResolveAndPersist(db, options);
        var b = DeviceIdentity.ResolveAndPersist(db, options);

        Assert.Equal(a.Id, b.Id);
        Assert.Equal(a.MachineGuid, b.MachineGuid);
        Assert.False(string.IsNullOrWhiteSpace(a.Name));
    }

    [Fact]
    public void ConfigDefaultsPointAtLoopbackAndHttps()
    {
        var dir = Path.Combine(Path.GetTempPath(), "bridge-test-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        var options = BridgeConfigLoader.Load(dir);

        Assert.Equal("127.0.0.1", options.Server.BindAddress);
        Assert.True(options.Server.RequireHttps);
        Assert.Equal("Standard", options.Security.DefaultProfile);
    }
}
