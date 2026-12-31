using Bridge.Mcp.Browser;

namespace Bridge.Server;

/// <summary>
/// The bridge's second face: the one Chrome starts, not the one the network reaches.
///
/// Chrome launches this process when the extension calls `connectNative`, talks to it over stdin/stdout, and kills
/// it when the browser closes. It is the same executable as the host - the code is already here, signed, and
/// installed - which means there is no fourth binary to sign, ship or keep in step.
///
/// The one rule that shapes this file: **nothing may be written to stdout except a protocol message.** stdout is
/// the wire. A stray `Console.WriteLine` here is not a log line, it is a corrupted frame and a browser that
/// disconnects. Diagnostics go to stderr, where Chrome ignores them, and to a file, where the person can read
/// them after Chrome has already thrown stderr away.
/// </summary>
internal static class NativeHostMode
{
    public static async Task<int> RunAsync(string[] args)
    {
        var log = NativeHostLog.Open();
        log("start exe=" + Environment.ProcessPath + " argv=[" + string.Join(" ", args) + "]");
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();

            // Two directions at once: what Chrome says, and what the bridge asks for. The first is the extension's
            // own requests (a hello, a status), forwarded to the bridge on the first pipe. The second is the
            // bridge's commands, arriving on the second pipe and answered by the browser.
            var channel = new ChromeChannel(input, output,
                (action, arguments, cancellationToken) => BrowserPipe.CallAsync(action, arguments, cancellationToken),
                log);
            log("stdio open; waiting for the first frame from the browser");
            await Task.WhenAll(
                channel.ReadFromChromeAsync(),
                channel.ServeBridgeCommandsAsync(BrowserPipe.CommandName));
            log("both directions ended; the browser closed the port");
            return 0;
        }
        catch (Exception exception)
        {
            log("stopped: " + exception.GetType().Name + ": " + exception.Message);
            return 1;
        }
    }
}
