using System.Net;
using System.Text;
using Bridge.Mcp.Core;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The core's page door, and the sentence a phone reads when it fails.
///
/// The windows end-to-end run has failed on the check "the page contents arrive sealed" nine times across several days,
/// always on the state request made immediately after a phone registered its key, while every other request in the same
/// run went through. The phone reads "the Rust core is not answering" for it, and that sentence has to mean what it says,
/// so one refused read is tried again before the owner is told his bridge is down.
/// </summary>
public sealed class CorePageRetryTests
{
    /// <summary>A core that refuses the first read and answers the second, which is the shape of that failure.</summary>
    private sealed class RefusesOnce : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
                throw new HttpRequestException("An established connection was aborted by the software in your host machine.");
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"sealed\":true}", Encoding.UTF8, "application/json")
            });
        }
    }

    /// <summary>A core that refuses every read, which is the state the sentence is for.</summary>
    private sealed class RefusesAlways : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            throw new HttpRequestException("the core is not there");
        }
    }

    /// <summary>A core that takes the whole timeout, so the read has to end without a second wait.</summary>
    private sealed class NeverAnswers : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            await Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task One_refused_read_is_tried_again_before_the_phone_is_told_the_bridge_is_down()
    {
        using var handler = new RefusesOnce();
        var door = new CoreDoor("http://127.0.0.1:9", "the-token", handler: handler);

        var page = await door.PageAsync("/m/state.json");

        Assert.NotNull(page);
        Assert.Equal(200, page!.Status);
        Assert.Equal("{\"sealed\":true}", Encoding.UTF8.GetString(page.Body));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task A_core_that_never_answers_still_ends_in_the_sentence_and_does_not_retry_forever()
    {
        using var handler = new RefusesAlways();
        var door = new CoreDoor("http://127.0.0.1:9", "the-token", handler: handler);

        Assert.Null(await door.PageAsync("/m/state.json"));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task A_read_that_times_out_is_not_read_twice()
    {
        using var handler = new NeverAnswers();
        var door = new CoreDoor("http://127.0.0.1:9", "the-token", 1, handler);

        Assert.Null(await door.PageAsync("/m/state.json"));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task A_code_carrying_post_is_never_sent_twice()
    {
        using var handler = new RefusesOnce();
        var door = new CoreDoor("http://127.0.0.1:9", "the-token", handler: handler);

        Assert.Null(await door.PostAsync("/m/pair", Encoding.UTF8.GetBytes("a-code")));
        Assert.Equal(1, handler.Calls);
    }
}
