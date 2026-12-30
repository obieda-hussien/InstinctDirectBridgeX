using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using Bridge.Mcp.Browser;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The browser's road into the bridge: Chrome's framing, the loop that answers it, and the pipe that carries a
/// request the rest of the way. These are the parts that decide whether the extension can talk to the bridge at
/// all, so they are tested without a browser.
/// </summary>
public sealed class NativeHostTests
{
    private static byte[] Frame(object message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        var header = BitConverter.GetBytes(body.Length);
        if (!BitConverter.IsLittleEndian) Array.Reverse(header);
        return header.Concat(body).ToArray();
    }

    private static List<JsonElement> Replies(MemoryStream output)
    {
        output.Position = 0;
        var replies = new List<JsonElement>();
        while (true)
        {
            var header = new byte[4];
            if (output.Read(header, 0, 4) < 4) break;
            var length = BitConverter.ToInt32(header, 0);
            if (!BitConverter.IsLittleEndian) { Array.Reverse(header); length = BitConverter.ToInt32(header, 0); }
            var body = new byte[length];
            var read = 0;
            while (read < length)
            {
                var got = output.Read(body, read, length - read);
                if (got <= 0) break;
                read += got;
            }
            replies.Add(JsonDocument.Parse(body).RootElement.Clone());
        }
        return replies;
    }

    [Fact]
    public void AFrameGoesOutAndComesBackTheSame()
    {
        using var buffer = new MemoryStream();
        NativeMessaging.Write(buffer, new { ok = true, data = new { title = "صفحة", url = "https://example.test" } });

        buffer.Position = 0;
        using var read = NativeMessaging.Read(buffer);
        Assert.NotNull(read);
        var root = read!.RootElement;
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("صفحة", root.GetProperty("data").GetProperty("title").GetString());
    }

    [Fact]
    public void AnEmptyStreamIsTheBrowserSayingGoodbye()
    {
        using var empty = new MemoryStream();
        Assert.Null(NativeMessaging.Read(empty));
    }

    [Fact]
    public void AFrameThatClaimsMoreThanTheCapIsNotReadAtAll()
    {
        // The length is the whole contract, so a length larger than the cap must stop the read rather than make
        // the process allocate whatever it was told to.
        var header = BitConverter.GetBytes(NativeMessaging.MaxMessageBytes + 1);
        using var stream = new MemoryStream(header);
        Assert.Null(NativeMessaging.Read(stream));
    }

    [Fact]
    public void AFrameThatIsNotJsonEndsTheLoopWithOneSentence()
    {
        var body = Encoding.UTF8.GetBytes("this is not json");
        var frame = BitConverter.GetBytes(body.Length).Concat(body).ToArray();
        using var input = new MemoryStream(frame);
        using var output = new MemoryStream();

        NativeHostLoop.RunAsync(input, output, (request, _) => Task.FromResult(BrowserReply.Ok(null)))
            .GetAwaiter().GetResult();

        var replies = Replies(output);
        Assert.Single(replies);
        Assert.False(replies[0].GetProperty("ok").GetBoolean());
        Assert.Contains("not JSON", replies[0].GetProperty("error").GetString());
    }

    [Fact]
    public void AMessageWithoutAnActionIsAnsweredAndTheLoopKeepsGoing()
    {
        using var input = new MemoryStream(Frame(new { hello = true }).Concat(Frame(new { action = "status" })).ToArray());
        using var output = new MemoryStream();

        NativeHostLoop.RunAsync(input, output, (request, _) =>
                Task.FromResult(BrowserReply.Ok(new { seen = request.Action })))
            .GetAwaiter().GetResult();

        var replies = Replies(output);
        Assert.Equal(2, replies.Count);
        Assert.Contains("name an action", replies[0].GetProperty("error").GetString());
        Assert.Equal("status", replies[1].GetProperty("data").GetProperty("seen").GetString());
    }

    [Fact]
    public void AHandlerThatThrowsIsAReplyAndNotADeadHost()
    {
        // The extension would otherwise reconnect in a loop with nothing to show the owner.
        using var input = new MemoryStream(Frame(new { action = "read" }));
        using var output = new MemoryStream();

        NativeHostLoop.RunAsync(input, output, (request, _) => throw new InvalidOperationException("the tab went away"))
            .GetAwaiter().GetResult();

        var replies = Replies(output);
        Assert.Single(replies);
        Assert.False(replies[0].GetProperty("ok").GetBoolean());
        Assert.Contains("the tab went away", replies[0].GetProperty("error").GetString());
    }

    [Fact]
    public void ARefusalFromTheBridgeReachesTheExtensionAsASentence()
    {
        using var input = new MemoryStream(Frame(new { action = "click" }));
        using var output = new MemoryStream();

        NativeHostLoop.RunAsync(input, output, (request, _) => Task.FromResult(BrowserReply.Fail("the owner declined this call")))
            .GetAwaiter().GetResult();

        var reply = Assert.Single(Replies(output));
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Equal("the owner declined this call", reply.GetProperty("error").GetString());
    }

    [Fact]
    public async Task ThePipeCarriesOneRequestAndOneAnswer()
    {
        // The bridge's side of the pipe, standing in for the host the web server will run. A name of its own:
        // the shared name allows one server, so a second test binding it fails with access denied on Windows and
        // hangs on Linux - which is what this did on both runners.
        var name = "instinct-bridge-test-" + Guid.NewGuid().ToString("N")[..12];
        var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            var accept = server.WaitForConnectionAsync();
            var call = BrowserPipe.CallAsync("status", null, pipeName: name);

            await accept.WaitAsync(TimeSpan.FromSeconds(10));
            using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);
            var line = await reader.ReadLineAsync();
            using var request = JsonDocument.Parse(line!);
            Assert.Equal("status", request.RootElement.GetProperty("action").GetString());

            var reply = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, data = new { connected = true } });
            await server.WriteAsync(reply);
            await server.WriteAsync(Encoding.UTF8.GetBytes("\n"));
            await server.FlushAsync();

            var answer = await call.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Null(answer.Error);
            Assert.NotNull(answer.Data);
        }
        finally
        {
            server.Dispose();
        }
    }

    [Fact]
    public async Task ABridgeThatIsNotRunningIsASentenceAndNotAnException()
    {
        // A name nothing else in this process uses. The sentence is what is under test; asking on the shared
        // name made the result depend on whether another test's server happened to be up at that moment, which
        // is why this passed here and failed on the Linux runner.
        var answer = await BrowserPipe.CallAsync("status", null,
            pipeName: "instinct-bridge-test-" + Guid.NewGuid().ToString("N")[..12]);
        Assert.NotNull(answer.Error);
        Assert.Contains("not running", answer.Error);
    }
}
