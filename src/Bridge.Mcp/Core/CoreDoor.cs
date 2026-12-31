using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bridge.Core.Configuration;

namespace Bridge.Mcp.Core;

/// <summary>What one call to the core came back as: its answer, or the sentence saying why there is none.</summary>
public sealed record CoreAnswer(bool Ok, JsonNode? Data, string? Error, string? Code = null)
{
    public static CoreAnswer Fail(string error) => new(false, null, error);
}

/// <summary>
/// The host's end of the core's door.
///
/// The core serves the same tools over `POST /core/tools/call`, gated by the token the host generated for it. Chat
/// writes go through here so there is one writer of the conversation: the core owns the messages, the host asks it to
/// write, and a core that cannot answer is a sentence the person reads rather than a message that quietly went
/// somewhere else.
///
/// A failure here is data, not an exception. The caller has to tell somebody something they can act on, and "the
/// message could not be written: the core is not answering" is that sentence.
/// </summary>
public sealed class CoreDoor
{
    private readonly HttpClient _http;
    private readonly string _token;
    private readonly TimeSpan _timeout;

    public CoreDoor(string url, string token, int timeoutSeconds = 15, HttpMessageHandler? handler = null)
    {
        _token = token;
        _timeout = TimeSpan.FromSeconds(timeoutSeconds <= 0 ? 15 : timeoutSeconds);
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        // A door is configured when it names an http address and carries a token. Anything else is a door that is not
        // there, and saying so here is what stops a caller from building one and finding out at the first message.
        var usable = !string.IsNullOrWhiteSpace(url)
                     && !string.IsNullOrWhiteSpace(token)
                     && Uri.TryCreate(url, UriKind.Absolute, out var uri)
                     && uri.Scheme == Uri.UriSchemeHttp;
        IsConfigured = usable;
        _http.BaseAddress = new Uri((usable ? url.TrimEnd('/') : "http://127.0.0.1:9") + "/");
    }

    public bool IsConfigured { get; }

    /// <summary>The door for these options, or one that says it is not configured. Never throws for a bad URL.</summary>
    public static CoreDoor From(BridgeOptions options, HttpMessageHandler? handler = null)
    {
        var core = options.Core;
        if (!core.IsConfigured) return new CoreDoor("", "", 1, handler);
        return new CoreDoor(core.Url, core.Token, core.TimeoutSeconds, handler);
    }

    /// <summary>
    /// Seals the phone's page for one phone: the envelope the browser opens, or null when the core did not answer.
    /// </summary>
    public async Task<string?> SealAsync(string html, string phoneKey, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return null;
        // The document is sealed, not embedded in a page: without this the writer escapes every `<` and `"` in it as
        // `\u003C`, and what the phone decrypts is a document full of escape sequences instead of tags.
        var relaxed = new System.Text.Json.JsonSerializerOptions
        {
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        using var request = new HttpRequestMessage(HttpMethod.Post, "core/mobile/seal")
        {
            Content = JsonContent.Create(new System.Text.Json.Nodes.JsonObject { ["html"] = html }, options: relaxed)
        };
        request.Headers.Add("X-Bridge-Core-Token", _token);
        // The key rides in a header, not beside the page: the page is a document that talks about keys, and the core's
        // field scanner took the first match it found and read the page instead of the key.
        request.Headers.Add("X-Bridge-Phone-Key", phoneKey);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            var answer = JsonNode.Parse(text) as JsonObject;
            return answer?["envelope"]?.GetValue<string>();
        }
        catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Marks a note read, and waits for the answer.
    ///
    /// The one blocking call here, and it is here because its caller is a tool that answers in a string rather than a
    /// handler that can await: a note listed but never marked comes back on every read.
    /// </summary>
    public bool MarkNoteRead(string id, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return false;
        var body = System.Text.Encoding.UTF8.GetBytes("{\"id\":" + System.Text.Json.JsonSerializer.Serialize(id) + "}");
        using var request = new HttpRequestMessage(HttpMethod.Post, "core/notes/read") { Content = new ByteArrayContent(body) };
        request.Headers.Add("X-Bridge-Core-Token", _token);
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            using var response = _http.Send(request, timeout.Token);
            var text = new StreamReader(response.Content.ReadAsStream(timeout.Token)).ReadToEnd();
            return text.Contains("\"read\":true");
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>One of the core's own pages or files: the status, the type, the headers a phone needs, and the bytes.</summary>
    public sealed record CorePage(int Status, string? ContentType, byte[] Body, IReadOnlyDictionary<string, string> Headers);

    /// <summary>
    /// Fetches one of the core's pages. Null means the core did not answer at all - not that it refused - so the caller
    /// can say that in a sentence instead of showing a phone a blank page.
    /// </summary>
    public Task<CorePage?> PageAsync(string pathAndQuery, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Get, pathAndQuery, null, cancellationToken);

    /// <summary>The same, for the one phone route that carries a body: the code a phone scanned.</summary>
    public Task<CorePage?> PostAsync(string pathAndQuery, byte[] body, CancellationToken cancellationToken = default)
        => SendAsync(HttpMethod.Post, pathAndQuery, body, cancellationToken);

    private async Task<CorePage?> SendAsync(HttpMethod method, string pathAndQuery, byte[]? payload,
        CancellationToken cancellationToken)
    {
        if (!IsConfigured) return null;

        using var request = new HttpRequestMessage(method, pathAndQuery.TrimStart('/'));
        request.Headers.Add("X-Bridge-Core-Token", _token);
        if (payload is not null) request.Content = new ByteArrayContent(payload);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token);
            var body = await response.Content.ReadAsByteArrayAsync(timeout.Token);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers) headers[header.Key] = string.Join(", ", header.Value);
            return new CorePage((int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), body, headers);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>
    /// Calls one tool on the core. The arguments go at the top level beside the tool's name, which is the shape the
    /// core's call route reads - the same body the HTTP door has always taken.
    /// </summary>
    public async Task<CoreAnswer> CallAsync(string tool, JsonObject arguments, CancellationToken cancellationToken = default)
    {
        if (!IsConfigured)
            return CoreAnswer.Fail("the Rust core is not running: this build is serving the conversation itself");

        var body = new JsonObject { ["tool"] = tool };
        foreach (var pair in arguments) body[pair.Key] = pair.Value?.DeepClone();

        using var request = new HttpRequestMessage(HttpMethod.Post, "core/tools/call")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-Bridge-Core-Token", _token);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, timeout.Token);
            var text = await response.Content.ReadAsStringAsync(timeout.Token);
            JsonNode? answer;
            try { answer = JsonNode.Parse(text); }
            catch (JsonException) { return CoreAnswer.Fail("the core answered with something that is not JSON"); }

            if (answer is JsonObject obj)
            {
                // A refusal from the gate is not a failure of the core: it is the owner being asked, and the sentence
                // travels up unchanged so the caller can show it.
                if (obj["error"] is JsonNode error && error.GetValueKind() == JsonValueKind.String)
                    return CoreAnswer.Fail(error.GetValue<string>());
                if (obj["ok"] is JsonNode ok && ok.GetValueKind() == JsonValueKind.False)
                    return CoreAnswer.Fail(obj["error"]?.GetValue<string>() ?? "the core refused the call");
                return new CoreAnswer(true, obj["data"]?.DeepClone(), null);
            }
            return CoreAnswer.Fail("the core answered with something that is not an answer");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return CoreAnswer.Fail("the message could not be written: the Rust core did not answer in time");
        }
        catch (HttpRequestException)
        {
            return CoreAnswer.Fail("the message could not be written: the Rust core is not answering");
        }
    }
}
