using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bridge.Core.Configuration;
using Bridge.Mcp.Admin;

namespace Bridge.Mcp.Core;

/// <summary>
/// The host's end of the core's admin routes.
///
/// The core owns the tunnel now: it starts the client, holds the kill-on-close guard, asks the public address whether the
/// bridge is still there and confirms a stop only when the answer is no. The host keeps the routes the dashboard calls and
/// asks the core for the tunnel's own state, which is the same split as the chat paths - the host owns the shape, the core
/// owns the thing being reported.
///
/// Two keys, two doors, and neither is optional. The tunnel routes are on the admin door and take the dashboard's token;
/// handing the core a new dashboard token goes over the core door, which the host generates and which never rotates,
/// because a door that needs the old key to be given the new one cannot recover from a rotation.
/// </summary>
public sealed class CoreAdmin
{
    private readonly HttpClient _http;
    private readonly BridgeOptions _options;
    private readonly string _coreToken;
    private readonly AdminTokenRing _tokens;
    private readonly TimeSpan _readTimeout;
    private readonly TimeSpan _commandTimeout;

    public CoreAdmin(BridgeOptions options, AdminTokenRing tokens, HttpMessageHandler? handler = null)
    {
        _tokens = tokens;
        _options = options;
        _coreToken = options.Core.Token;
        _readTimeout = TimeSpan.FromSeconds(Math.Max(3, options.Core.TimeoutSeconds));
        // A start waits for the client to report an address - forty-five seconds by the machine's own setting - and a stop
        // waits for the address to be asked afterwards. A timeout shorter than those would report a failure that is only
        // the host being impatient.
        _commandTimeout = TimeSpan.FromSeconds(Math.Max(90, options.Core.TimeoutSeconds + 60));

        var usable = !string.IsNullOrWhiteSpace(options.Core.Url)
                     && !string.IsNullOrWhiteSpace(_coreToken)
                     && Uri.TryCreate(options.Core.Url, UriKind.Absolute, out var uri)
                     && uri.Scheme == Uri.UriSchemeHttp;
        IsConfigured = usable;
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = new Uri((usable ? options.Core.Url.TrimEnd('/') : "http://127.0.0.1:9") + "/");
    }

    public bool IsConfigured { get; }

    /// <summary>What the core says about the tunnel, or the sentence saying why it could not be read.</summary>
    /// <summary>The phone page's state: what is paired, which code is live, what is queued, and the address a phone
    /// should open. The core owns it because it reads the same stores and mints the code.</summary>
    public Task<CoreAnswer> MobileStatusAsync(CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, "admin/mobile" + Switch, null, _readTimeout, cancellationToken);

    /// <summary>
    /// The phone page's switch, in the one direction it has to travel: the host holds it in memory, because the dashboard
    /// turns the page on without a restart, and the core would otherwise read it out of a config file the host had not
    /// written yet. That read is how a pairing code was minted and then reported as null - the page was on, the file said
    /// off, and the phone's own test caught it.
    /// </summary>
    private string Switch => "?enabled=" + (_options.Mobile.Enabled ? "true" : "false");

    /// <summary>Mint a one-time pairing code. The core mints it because the core is what reads it back.</summary>
    public Task<CoreAnswer> MintPairingCodeAsync(CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, "admin/mobile/pairing" + Switch, null, _readTimeout, cancellationToken);

    public Task<CoreAnswer> StatusAsync(CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, "admin/tunnel", null, _readTimeout, cancellationToken);

    /// <summary>Open the tunnel. The answer carries the public address, or the client's own words for why not.</summary>
    public Task<CoreAnswer> StartAsync(CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, "admin/tunnel/start", null, _commandTimeout, cancellationToken);

    /// <summary>
    /// The owner's answer to a question the core asked. The dashboard's card reads the same table the core writes, so a
    /// request asked by a call through the core appears there - and its answer has to reach the process holding it.
    /// </summary>
    public Task<CoreAnswer> AnswerPendingAsync(string id, bool allow, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, "core/pending/answer", new JsonObject { ["id"] = id, ["allow"] = allow },
            _readTimeout, cancellationToken);

    /// <summary>Stop the tunnel, confirmed by the public address no longer answering.</summary>
    public Task<CoreAnswer> StopAsync(CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, "admin/tunnel/stop", null, _commandTimeout, cancellationToken);

    /// <summary>
    /// Whether a write waits for the owner. The row is the core's to write now, so the host asks rather than writing a
    /// second copy of the same setting. This door takes the dashboard's token and no client token opens it, which is what
    /// keeps the switch owner-only.
    /// </summary>
    public Task<CoreAnswer> ConfirmationSwitchAsync(CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, "admin/confirmation-switch", null, _readTimeout, cancellationToken);

    /// <summary>Set it. The answer carries the new value and the one it replaced, which is what the journal row quotes.</summary>
    public Task<CoreAnswer> SetConfirmationSwitchAsync(bool enabled, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, "admin/confirmation-switch",
            new JsonObject { ["decision"] = enabled ? "on" : "off" }, _readTimeout, cancellationToken);

    /// <summary>
    /// The conversation, read from the core because the core owns the messages. The dashboard's own shape comes back: the
    /// thread, the threads with their unread counts, and the messages with their attachments.
    /// </summary>
    public Task<CoreAnswer> ChatAsync(string? thread, int? limit, CancellationToken cancellationToken = default)
    {
        var query = "admin/chat?limit=" + (limit ?? 50);
        if (!string.IsNullOrWhiteSpace(thread)) query += "&thread=" + Uri.EscapeDataString(thread!.Trim());
        return SendAsync(HttpMethod.Get, query, null, _readTimeout, cancellationToken);
    }

    /// <summary>One attachment's bytes, with the type and the name it was sent under.</summary>
    public sealed record CoreFile(string ContentType, string FileName, byte[] Bytes);

    /// <summary>An attachment, or the sentence saying why there is none: "no such file" and "the core is not answering"
    /// are different answers and the dashboard shows them differently.</summary>
    public sealed record CoreFileResult(CoreFile? File, string? Error);

    public async Task<CoreFileResult> ChatFileAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return new CoreFileResult(null, "the Rust core is not running, so the file is not served here");
        if (string.IsNullOrWhiteSpace(id)) return new CoreFileResult(null, null);
        using var request = new HttpRequestMessage(HttpMethod.Get, "admin/chat/file/" + Uri.EscapeDataString(id));
        request.Headers.Add("X-Bridge-Admin-Token", _tokens.Current);
        using var clock = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        clock.CancelAfter(_readTimeout);
        try
        {
            using var response = await _http.SendAsync(request, clock.Token);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return new CoreFileResult(null, null);
            if (!response.IsSuccessStatusCode)
                return new CoreFileResult(null, "the core answered " + (int)response.StatusCode + " for that file");
            var bytes = await response.Content.ReadAsByteArrayAsync(clock.Token);
            var type = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            var name = response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? id;
            return new CoreFileResult(new CoreFile(type, name, bytes), null);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new CoreFileResult(null, "the Rust core did not answer in time");
        }
        catch (HttpRequestException)
        {
            return new CoreFileResult(null, "the Rust core is not answering");
        }
    }

    /// <summary>Mark a thread read, which moves the watermark the unread count is measured against.</summary>
    public Task<CoreAnswer> MarkChatReadAsync(string? thread, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, "admin/chat/read", new JsonObject { ["thread"] = thread ?? "" }, _readTimeout, cancellationToken);

    /// <summary>
    /// The administrator switch's write. Its read is still the host's, because it composes the tool catalog and the last
    /// elevated call with the value; the value itself is the row this asks the core to write.
    /// </summary>
    public Task<CoreAnswer> SetElevationAsync(bool enabled, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, "admin/elevation", new JsonObject { ["enabled"] = enabled }, _readTimeout, cancellationToken);

    /// <summary>
    /// Tell the core the dashboard token it should accept, over the door that never rotates. Called when the ring rotates;
    /// a core that keeps the value it was born with would refuse every admin call five minutes later, which reads as a
    /// tunnel that cannot be read rather than a token that went stale.
    /// </summary>
    public async Task<bool> PushAdminTokenAsync(string token, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(token)) return false;
        var answer = await SendAsync(HttpMethod.Post, "admin/token", new JsonObject { ["token"] = token },
            _readTimeout, cancellationToken, useAdminToken: false);
        return answer.Ok;
    }

    private async Task<CoreAnswer> SendAsync(HttpMethod method, string path, JsonObject? body, TimeSpan timeout,
        CancellationToken cancellationToken, bool useAdminToken = true)
    {
        if (!IsConfigured) return CoreAnswer.Fail("the Rust core is not running, so the tunnel is not served here");

        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (useAdminToken) request.Headers.Add("X-Bridge-Admin-Token", _tokens.Current);
        else request.Headers.Add("X-Bridge-Core-Token", _coreToken);

        using var clock = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        clock.CancelAfter(timeout);
        try
        {
            using var response = await _http.SendAsync(request, clock.Token);
            var text = await response.Content.ReadAsStringAsync(clock.Token);
            JsonNode? answer;
            try { answer = JsonNode.Parse(text); }
            catch (JsonException) { return CoreAnswer.Fail("the core answered with something that is not JSON"); }

            if (answer is JsonObject obj)
            {
                if (obj["error"] is JsonNode error && error.GetValueKind() == JsonValueKind.String)
                    return CoreAnswer.Fail(error.GetValue<string>());
                return new CoreAnswer(true, obj.DeepClone(), null);
            }
            return CoreAnswer.Fail("the core answered with something that is not an answer");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CoreAnswer.Fail("the Rust core did not answer in time");
        }
        catch (HttpRequestException)
        {
            return CoreAnswer.Fail("the Rust core is not answering");
        }
    }
}
