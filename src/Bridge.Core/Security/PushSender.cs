using System.Net.Http.Headers;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>What one push looks like on the wire, so the shape can be tested without a network.</summary>
public sealed record PushRequest(string Endpoint, string Authorization, string? Topic, int TtlSeconds);

/// <summary>
/// Sends a push, and does nothing else.
///
/// The push carries **no payload**. The page's contents are sealed to the phone's own key, so putting text in
/// a notification would mean either encrypting it to the push service's key (a second crypto path to get
/// wrong) or sending it in the clear (a leak to a third party). A push with no body is a doorbell: the
/// service worker wakes, fetches the sealed state from this bridge, decrypts it in the browser, and shows the
/// owner a sentence it derived itself. The push service learns that a phone was told something happened, and
/// nothing about what.
/// </summary>
public static class PushSender
{
    /// <summary>How long the push service may hold a message for a phone that is offline.</summary>
    public const int TtlSeconds = 600;

    public static PushRequest Build(PushSubscription subscription, VapidKeys keys, DateTimeOffset now)
    {
        var audience = new Uri(subscription.Endpoint).GetLeftPart(UriPartial.Authority);
        var token = keys.CreateToken(audience, now);
        return new PushRequest(
            Endpoint: subscription.Endpoint,
            Authorization: "vapid t=" + token + ", k=" + keys.PublicKeyBase64Url,
            // A topic collapses duplicates: five confirmations in a minute should not be five notifications.
            Topic: "bridge",
            TtlSeconds: TtlSeconds);
    }

    /// <summary>
    /// Sends it. Returns true when the service accepted it, false when it is gone (404/410, which means the
    /// subscription must be dropped) or when the call failed. Never throws: a push that cannot be sent is a
    /// notification the owner did not get, not a reason for anything else to stop.
    /// </summary>
    public static async Task<PushOutcome> SendAsync(HttpClient http, PushSubscription subscription, VapidKeys keys,
        DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        var request = Build(subscription, keys, now);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, request.Endpoint);
            message.Headers.TryAddWithoutValidation("Authorization", request.Authorization);
            message.Headers.TryAddWithoutValidation("TTL", request.TtlSeconds.ToString());
            if (request.Topic is { Length: > 0 }) message.Headers.TryAddWithoutValidation("Topic", request.Topic);
            // A push message with no body is a valid push: the service wakes the worker with an empty event.
            message.Content = new ByteArrayContent(Array.Empty<byte>());
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");

            using var response = await http.SendAsync(message, cancellationToken).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (status is 200 or 201 or 202) return PushOutcome.Sent;
            if (status is 404 or 410) return PushOutcome.Gone;
            return PushOutcome.Failed;
        }
        catch (Exception)
        {
            return PushOutcome.Failed;
        }
    }

    public static string Describe(PushOutcome outcome) => outcome switch
    {
        PushOutcome.Sent => "sent",
        PushOutcome.Gone => "the subscription is gone",
        _ => "not sent"
    };
}

public enum PushOutcome
{
    Sent,
    Gone,
    Failed
}
