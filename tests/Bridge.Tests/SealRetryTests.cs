using System.Net;
using System.Text;
using Bridge.Mcp.Core;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The seal call, and the sentence a phone reads when it fails.
///
/// The windows end-to-end run has failed on the same check four times and passed it on the same code eight times, always
/// on the seal request made just after a phone registered its key, while every other request in those runs went through.
/// The page that failure shows says "the Rust core is not answering", and that sentence has to mean what it says - so a
/// single missed answer is retried before the owner is told his bridge is down.
/// </summary>
public sealed class SealRetryTests
{
    /// <summary>A core that fails the first call and answers the second, which is the shape of that failure.</summary>
    private sealed class FailsOnce : HttpMessageHandler
    {
        private int _calls;
        public int Calls => _calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var attempt = Interlocked.Increment(ref _calls);
            await Task.Yield();
            if (attempt == 1)
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("not yet") };
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"envelope\":\"the-sealed-page\"}", Encoding.UTF8, "application/json")
            };
        }
    }

    /// <summary>A core that never answers, which is the state the sentence is for.</summary>
    private sealed class Never : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        }
    }

    [Fact]
    public async Task One_missed_answer_is_tried_again_before_the_phone_is_told_the_bridge_is_down()
    {
        using var handler = new FailsOnce();
        var door = new CoreDoor("http://127.0.0.1:9", "the-token", handler: handler);

        var envelope = await door.SealAsync("<html></html>", "a-phone-key");

        Assert.Equal("the-sealed-page", envelope);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task A_core_that_never_answers_still_ends_in_the_sentence_and_does_not_retry_forever()
    {
        using var handler = new Never();
        var door = new CoreDoor("http://127.0.0.1:9", "the-token", handler: handler);

        Assert.Null(await door.SealAsync("<html></html>", "a-phone-key"));
        Assert.Equal(2, handler.Calls);
    }
}
