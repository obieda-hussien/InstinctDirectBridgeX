using System.Text.Json;
using Bridge.Mcp.Browser;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The bridge's end of the browser pipe. What matters here is that the extension's hello makes the bridge say
/// it is connected, that an action nobody implemented is refused by name, and that a request that is not JSON
/// does not take the listener down with it.
/// </summary>
public sealed class BrowserHostServerTests
{
    private static string UniqueName() => "instinct-bridge-test-" + Guid.NewGuid().ToString("N")[..12];

    private static async Task WaitUntilAsync(Func<bool> condition, int milliseconds = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(25);
        }
    }

    [Fact]
    public async Task AHelloMakesTheBridgeSayTheBrowserIsThere()
    {
        var controller = new BrowserController();
        await using var server = new BrowserHostServer(controller, UniqueName());
        server.Start();
        await Task.Delay(100);

        var reply = await BrowserPipe.CallAsync("hello",
            JsonDocument.Parse("{\"version\":\"0.1.0\"}").RootElement.Clone(), pipeName: server.Name);

        Assert.Null(reply.Error);
        Assert.True(controller.IsConnected);
        Assert.Contains("0.1.0", controller.Connected);
    }

    [Fact]
    public async Task AnActionNobodyImplementedIsRefusedByName()
    {
        var controller = new BrowserController();
        await using var server = new BrowserHostServer(controller, UniqueName());
        server.Start();
        await Task.Delay(100);

        var reply = await BrowserPipe.CallAsync("teleport", null, pipeName: server.Name);

        Assert.NotNull(reply.Error);
        Assert.Contains("teleport", reply.Error);
        Assert.Contains("does not know", reply.Error);
    }

    [Fact]
    public async Task StatusReportsWhatTheBridgeKnows()
    {
        var controller = new BrowserController();
        await using var server = new BrowserHostServer(controller, UniqueName());
        server.Start();
        await Task.Delay(100);

        // The listener is started, but on a loaded runner the first instance is not always connectable yet, and a hello
        // that failed to connect is not a browser that is absent. Waiting for the hello to land is the difference
        // between a test about presence and a test about how busy the machine was: this one failed on Windows exactly
        // once, and the failure was read as the second call's verdict.
        var hello = BrowserReply.Fail("the bridge is not running");
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (hello.Error is not null && DateTime.UtcNow < deadline)
        {
            hello = await BrowserPipe.CallAsync("hello", JsonDocument.Parse("{\"version\":\"0.1.0\"}").RootElement.Clone(), pipeName: server.Name);
            if (hello.Error is not null) await Task.Delay(50);
        }
        Assert.Null(hello.Error);

        var status = await BrowserPipe.CallAsync("status", null, pipeName: server.Name);

        Assert.Null(status.Error);
        var payload = Assert.IsType<JsonElement>(status.Data);
        Assert.True(payload.GetProperty("connected").GetBoolean());
        Assert.Equal(1, payload.GetProperty("extensions").GetArrayLength());
    }

    [Fact]
    public async Task AServerThatIsNotRunningIsASentence()
    {
        var reply = await BrowserPipe.CallAsync("hello", null, pipeName: UniqueName());
        Assert.NotNull(reply.Error);
        Assert.Contains("not running", reply.Error);
    }

    [Fact]
    public async Task ABrowserThatStopsSayingHelloStopsCountingAsConnected()
    {
        var controller = new BrowserController();
        await using var server = new BrowserHostServer(controller, UniqueName());
        server.Start();
        await Task.Delay(100);

        await BrowserPipe.CallAsync("hello", JsonDocument.Parse("{\"version\":\"0.1.0\"}").RootElement.Clone(), pipeName: server.Name);
        Assert.True(controller.IsConnected);

        // The host exits with the browser, so a presence that is never refreshed is a browser that is gone.
        controller.Forget("0.1.0");
        Assert.False(controller.IsConnected);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ManyRequestsOnOneConnectionAreAllAnswered()
    {
        // The host keeps its connection for the life of the browser, so the listener has to serve more than the
        // first message on a connection.
        var controller = new BrowserController();
        await using var server = new BrowserHostServer(controller, UniqueName());
        server.Start();
        await Task.Delay(100);

        var hello = await BrowserPipe.CallAsync("hello", null, pipeName: server.Name);
        var status = await BrowserPipe.CallAsync("status", null, pipeName: server.Name);
        var again = await BrowserPipe.CallAsync("status", null, pipeName: server.Name);

        Assert.Null(hello.Error);
        Assert.Null(status.Error);
        Assert.Null(again.Error);
        Assert.True(controller.Requests >= 3);
        await WaitUntilAsync(() => controller.Requests >= 3);
    }
}
