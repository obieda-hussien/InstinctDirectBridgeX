using System.Net;
using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Delivery, proven without a push service: a stub handler stands in for the browser's endpoint, so the whole
/// path - request shape, headers, and what each answer means - is exercised for real.
///
/// What this cannot prove is that a phone shows a notification: that needs a device. What it does prove is
/// that the bridge sends a well-formed, correctly signed, payload-less push, and that it treats a dead
/// subscription as dead instead of retrying it for ever.
/// </summary>
public class PushDeliveryTests : IDisposable
{
    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly Exception? _throws;
        public HttpRequestMessage? Request { get; private set; }
        public string? Body { get; private set; }

        public StubHandler(HttpStatusCode status, Exception? throws = null)
        {
            _status = status;
            _throws = throws;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            if (_throws is not null) throw _throws;
            return new HttpResponseMessage(_status);
        }
    }

    private readonly string _directory = Path.Combine(Path.GetTempPath(), "pushdeliver-" + Guid.NewGuid().ToString("N"));
    private readonly DateTimeOffset _now = new(2026, 12, 23, 19, 0, 0, TimeSpan.Zero);

    public PushDeliveryTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private PushSubscription Subscription() =>
        new("push-1", "device-1", "https://fcm.googleapis.com/wp/abc", "key", "auth", _now);

    [Theory]
    [InlineData(HttpStatusCode.OK, PushOutcome.Sent)]
    [InlineData(HttpStatusCode.Created, PushOutcome.Sent)]
    [InlineData(HttpStatusCode.Accepted, PushOutcome.Sent)]
    [InlineData(HttpStatusCode.NotFound, PushOutcome.Gone)]
    [InlineData(HttpStatusCode.Gone, PushOutcome.Gone)]
    [InlineData(HttpStatusCode.TooManyRequests, PushOutcome.Failed)]
    [InlineData(HttpStatusCode.InternalServerError, PushOutcome.Failed)]
    public async Task Each_answer_from_the_service_means_one_thing(HttpStatusCode status, PushOutcome expected)
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        var handler = new StubHandler(status);
        using var http = new HttpClient(handler);

        Assert.Equal(expected, await PushSender.SendAsync(http, Subscription(), keys, _now));
    }

    [Fact]
    public async Task The_push_that_arrives_is_well_formed_and_carries_no_text()
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        var handler = new StubHandler(HttpStatusCode.Created);
        using var http = new HttpClient(handler);

        Assert.Equal(PushOutcome.Sent, await PushSender.SendAsync(http, Subscription(), keys, _now));

        var request = handler.Request!;
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://fcm.googleapis.com/wp/abc", request.RequestUri!.ToString());
        Assert.StartsWith("vapid t=", request.Headers.GetValues("Authorization").Single());
        Assert.Equal("600", request.Headers.GetValues("TTL").Single());
        Assert.Equal("bridge", request.Headers.GetValues("Topic").Single());
        // The doorbell rings and says nothing: an empty body is the whole point.
        Assert.Equal("", handler.Body);
    }

    [Fact]
    public async Task A_service_that_cannot_be_reached_is_a_failed_push_not_an_exception()
    {
        var keys = VapidKeys.LoadOrCreate(_directory);
        using var http = new HttpClient(new StubHandler(HttpStatusCode.OK, new HttpRequestException("no route")));

        Assert.Equal(PushOutcome.Failed, await PushSender.SendAsync(http, Subscription(), keys, _now));
    }
}
