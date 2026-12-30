using Bridge.Mcp.Browser;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// How the native host knows it is the native host.
///
/// A native messaging manifest's `path` is one executable and no switches, so Chrome starts the bridge with the
/// extension's origin as the only argument. A host that waits for a flag is a host a browser can never start -
/// it comes up as a server, finds the port taken and exits, and the extension talks into a closed pipe while
/// every screen says nothing is wrong.
/// </summary>
public class NativeHostLaunchTests
{
    [Fact]
    public void ABrowserOriginAsTheFirstArgumentMeansThisRunIsTheHost()
    {
        Assert.True(NativeHostLaunch.IsBrowserLaunch(new[] { "chrome-extension://ablgppelbcfiifpojojggmkcpcdohjcn/" }));
        // Edge hands over the same scheme; a store build would change only the id.
        Assert.True(NativeHostLaunch.IsBrowserLaunch(new[] { "chrome-extension://bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/" }));
    }

    [Fact]
    public void APersonsCommandLineIsNotAWebPage()
    {
        Assert.False(NativeHostLaunch.IsBrowserLaunch(Array.Empty<string>()));
        Assert.False(NativeHostLaunch.IsBrowserLaunch(new[] { "--data=C:\\data" }));
        Assert.False(NativeHostLaunch.IsBrowserLaunch(new[] { "--port=8799", "--native-host" }));   // the flag is read by the caller
        Assert.False(NativeHostLaunch.IsBrowserLaunch(new[] { "https://127.0.0.1:8799/mcp" }));
    }
}
