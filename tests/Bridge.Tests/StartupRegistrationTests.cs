using Bridge.Core.Domain;
using Xunit;

namespace Bridge.Tests;

public sealed class StartupRegistrationTests
{
    /// <summary>
    /// The command a Run value holds has to survive a path with spaces: an unquoted path is the classic
    /// way a start-up entry silently launches the wrong thing.
    /// </summary>
    [Fact]
    public void TheCommandQuotesThePathAndAddsNothingElse()
    {
        var command = StartupRegistration.Command(@"C:\Users\Some One\AppData\Local\InstinctDirectBridgeX\InstinctBridgeX.exe");

        Assert.Equal("\"C:\\Users\\Some One\\AppData\\Local\\InstinctDirectBridgeX\\InstinctBridgeX.exe\"", command);
        Assert.DoesNotContain("--", command);
    }

    /// <summary>The uninstaller deletes this exact name; changing it strands an old entry at login.</summary>
    [Fact]
    public void TheValueNameIsStable()
    {
        Assert.Equal("InstinctDirectBridgeX", StartupRegistration.ValueName);
        Assert.Equal(@"Software\Microsoft\Windows\CurrentVersion\Run", StartupRegistration.RunKeyPath);
    }

    /// <summary>On anything but Windows this must report unsupported rather than throw, because the host
    /// and the dashboard both call it on platforms where there is no Run key.</summary>
    [Fact]
    public void UnsupportedPlatformsSaySoInsteadOfThrowing()
    {
        if (OperatingSystem.IsWindows()) return;

        Assert.False(StartupRegistration.IsSupported);
    }
}
