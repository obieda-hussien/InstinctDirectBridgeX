using Bridge.Core.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The launcher is the answer to "the bridge is not running", said in the window that is looking for it. What
/// is worth testing here is not that a process starts - that needs Windows and a real exe - but the three
/// sentences a person actually reads: where it looked, what it started, and why it could not.
/// </summary>
public sealed class BridgeLauncherTests
{
    [Fact]
    public void It_finds_the_host_that_ships_beside_the_window()
    {
        var path = BridgeLauncher.Resolve(@"C:\Program Files\Instinct", exists: _ => true);
        Assert.Equal(Path.Combine(@"C:\Program Files\Instinct", BridgeLauncher.ServerExeName), path);
    }

    [Fact]
    public void It_finds_nothing_when_the_host_is_not_there()
    {
        // A build that carries only the dashboard is a real shape (a debug build, a partial copy). The window
        // has to say so rather than offer a button that cannot work.
        Assert.Null(BridgeLauncher.Resolve(@"C:\nowhere", exists: _ => false));
        Assert.Null(BridgeLauncher.Resolve(null, exists: _ => true));
        Assert.Null(BridgeLauncher.Resolve("   ", exists: _ => true));
    }

    [Fact]
    public void Starting_with_no_host_names_the_start_menu_instead_of_failing_silently()
    {
        var result = BridgeLauncher.Start(null);
        Assert.False(result.Started);
        Assert.Contains(BridgeLauncher.ServerExeName, result.Message);
        Assert.Contains("Start menu", result.Message);
    }

    [Fact]
    public void The_data_directory_goes_with_the_start_so_the_bridge_reads_what_the_window_shows()
    {
        // The whole point: a bridge started from here must be the same bridge - same database, same token,
        // same paired devices. A fresh data directory would look like a different machine.
        string? sawPath = null;
        string? sawData = null;
        var result = BridgeLauncher.Start(@"C:\app\InstinctBridgeX.exe", @"C:\Users\a\AppData\Local\Instinct",
            (path, data) => { sawPath = path; sawData = data; return true; });

        Assert.True(result.Started);
        Assert.Equal(@"C:\app\InstinctBridgeX.exe", sawPath);
        Assert.Equal(@"C:\Users\a\AppData\Local\Instinct", sawData);
        Assert.Contains("reconnects by itself", result.Message);
    }

    [Fact]
    public void A_refused_start_and_a_thrown_one_both_end_in_a_sentence()
    {
        var refused = BridgeLauncher.Start(@"C:\app\InstinctBridgeX.exe", null, (_, _) => false);
        Assert.False(refused.Started);
        Assert.Contains("InstinctBridgeX.exe", refused.Message);
        Assert.Contains("Start menu", refused.Message);

        var threw = BridgeLauncher.Start(@"C:\app\InstinctBridgeX.exe", null,
            (_, _) => throw new InvalidOperationException("access denied"));
        Assert.False(threw.Started);
        Assert.Contains("access denied", threw.Message);
    }
}
