using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bridge.Core.Configuration;
using Bridge.Mcp.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Bridge.Mcp.Public;

/// <summary>
/// A plain HTTP way to call one tool, for agents that cannot speak MCP.
///
/// This is a proxy, not a second dispatcher, and that is the whole design: the request becomes the same
/// JSON-RPC a client would send to /mcp and is forwarded there in-process with the caller's own bearer
/// token. Authorization, the elevation switch, the permission profile, the journal and the tool code are
/// therefore one path - a denial here is the same denial, for the same reason, from the same place.
///
/// The caller must already hold a token from POST /pair, which is unchanged: a client that cannot do MCP
/// pairs exactly as any other client does.
/// </summary>
public static class ToolCallEndpoint
{
    public const string Path = "/tools/call";

    /// <summary>
    /// A tool call is a name and its arguments. A megabyte is far more than any real call needs and far
    /// less than the server would otherwise read: without this the endpoint buffered whatever arrived, so
    /// one request could be as large as the server's own limit, and an unauthenticated caller could make
    /// the bridge do it.
    /// </summary>
    public const long MaxBodyBytes = 1024 * 1024;

    private sealed record CallRequest(string? Tool, JsonObject? Arguments);

    /// <summary>What the caller says the door is, defaulting to this one. Only the known labels are passed on.</summary>
    private static string Door(HttpContext context)
    {
        var claimed = context.Request.Headers["X-Bridge-Door"].ToString().Trim().ToLowerInvariant();
        return claimed is "openai" or "cli" or "http" ? claimed : "http";
    }

    /// <summary>One MCP session per paired client, so the handshake happens once rather than per call.</summary>
    private static readonly ConcurrentDictionary<string, string> Sessions = new(StringComparer.Ordinal);

    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        // Loopback only. The bridge may serve HTTPS with its own certificate and this process generated it;
        // nothing here ever leaves the machine.
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true
    })
    {
        Timeout = TimeSpan.FromSeconds(120)
    };

    public static void MapToolCall(this WebApplication app, BridgeOptions options)
    {
        app.MapPost(Path, async (HttpContext context) =>
        {
            if (context.Request.ContentLength is > MaxBodyBytes)
                return Results.Json(new { ok = false, error = "invalid_request", reason = "that body is too large" }, statusCode: 413);

            CallRequest? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<CallRequest>(
                    context.Request.Body,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (JsonException error)
            {
                return Results.Json(new { ok = false, error = "invalid_request", reason = error.Message }, statusCode: 400);
            }

            return await CallToolAsync(context, options, request?.Tool, request?.Arguments);
        });
    }

    /// <summary>
    /// The one implementation both shapes of this door call: {tool, arguments} and the OpenAI {name, arguments}
    /// differ in spelling, not in meaning, so they must not differ in authorization, gating or journalling.
    /// </summary>
    internal static async Task<IResult> CallToolAsync(HttpContext context, BridgeOptions options, string? tool, JsonObject? arguments)
    {
        tool = tool?.Trim();
        if (string.IsNullOrWhiteSpace(tool))
            return Results.Json(new { ok = false, error = "invalid_request", reason = "tool is required" }, statusCode: 400);

        var client = context.Items[BearerAuth.ClientItem] as string;
        if (string.IsNullOrWhiteSpace(client))
            return Results.Json(new { ok = false, error = "unauthorized", reason = "a paired token is required" }, statusCode: 401);

        var authorization = context.Request.Headers.Authorization.ToString();
        var baseUrl = (context.Request.IsHttps ? "https://" : "http://") + "127.0.0.1:" + context.Connection.LocalPort;

        try
        {
            var sessionId = Sessions.TryGetValue(client, out var existing) ? existing : null;
            if (sessionId is null)
            {
                var opened = await OpenSessionAsync(baseUrl, options.Server.McpPath, authorization);
                if (opened.Error is not null)
                    return Results.Json(new { ok = false, error = "session", reason = opened.Error }, statusCode: 502);
                sessionId = opened.SessionId;
                if (!string.IsNullOrEmpty(sessionId)) Sessions[client] = sessionId;
            }

            var call = await PostJsonRpcAsync(baseUrl, options.Server.McpPath, authorization, sessionId, new
            {
                jsonrpc = "2.0",
                id = Guid.NewGuid().ToString("N"),
                method = "tools/call",
                @params = new { name = tool, arguments = arguments ?? new JsonObject() }
            }, Door(context));

            if (call.Error is not null)
            {
                // A stale session is the one failure worth a single retry, and it is the caller's call,
                // not a reflex here: the tool may or may not have run.
                Sessions.TryRemove(client, out _);
                return Results.Json(new { ok = false, error = "session_expired", reason = call.Error }, statusCode: 409);
            }

            // A denial arrives from the MCP layer as an ordinary result whose text is the denial JSON.
            // Passing that through would make every refusal look like a success to a client that checks
            // one boolean, so the same answer is lifted to the top: ok false, the code, the reason.
            // Nothing is decided here - the words are the MCP layer's own.
            var denial = DenialIn(call.Payload);
            if (denial is not null)
                return Results.Json(new { ok = false, tool, error = denial.Value.Code,
                    reason = denial.Value.Message, result = call.Payload });

            return Results.Json(new { ok = true, tool, result = call.Payload });
        }
        catch (Exception error)
        {
            return Results.Json(new { ok = false, error = "bridge_unavailable", reason = error.Message }, statusCode: 502);
        }
    }

    /// <summary>
    /// The registry's own definitions, read from the running server. The OpenAI door shapes these; nothing here
    /// interprets them, which is what keeps one spec instead of two.
    /// </summary>
    internal static async Task<(JsonArray Tools, string? Error)> ListToolsAsync(string baseUrl, string mcpPath, string authorization)
    {
        var opened = await OpenSessionAsync(baseUrl, mcpPath, authorization);
        if (opened.Error is not null) return (new JsonArray(), opened.Error);

        var listed = await PostJsonRpcAsync(baseUrl, mcpPath, authorization, opened.SessionId, new
        {
            jsonrpc = "2.0",
            id = Guid.NewGuid().ToString("N"),
            method = "tools/list"
        });
        if (listed.Error is not null) return (new JsonArray(), listed.Error);
        if (listed.Payload is JsonObject root && root["tools"] is JsonArray tools) return (tools, null);
        return (new JsonArray(), "tools/list answered without a tools array");
    }

    private sealed record JsonRpcReply(string? SessionId, JsonNode? Payload, string? Error);

    private static async Task<JsonRpcReply> OpenSessionAsync(string baseUrl, string mcpPath, string authorization)
    {
        using var initialize = BuildRequest(baseUrl, mcpPath, authorization, null, new
        {
            jsonrpc = "2.0",
            id = "init",
            method = "initialize",
            @params = new
            {
                protocolVersion = "2024-11-05",
                capabilities = new { },
                clientInfo = new { name = "bridge-http-tools", version = "1.0" }
            }
        });

        using var response = await Client.SendAsync(initialize);
        if (!response.IsSuccessStatusCode)
            return new JsonRpcReply(null, null, "initialize returned " + (int)response.StatusCode);

        var sessionId = response.Headers.TryGetValues("Mcp-Session-Id", out var values) ? values.FirstOrDefault() : null;
        await ReadBodyAsync(response);

        using var notification = BuildRequest(baseUrl, mcpPath, authorization, sessionId, new
        {
            jsonrpc = "2.0",
            method = "notifications/initialized"
        });
        using var notified = await Client.SendAsync(notification);
        await ReadBodyAsync(notified);

        return new JsonRpcReply(sessionId, null, null);
    }

    private static async Task<JsonRpcReply> PostJsonRpcAsync(string baseUrl, string mcpPath, string authorization,
        string? sessionId, object body, string? door = null)
    {
        using var request = BuildRequest(baseUrl, mcpPath, authorization, sessionId, body, door);
        using var response = await Client.SendAsync(request);
        var text = await ReadBodyAsync(response);
        if (!response.IsSuccessStatusCode)
            return new JsonRpcReply(null, null, "mcp returned " + (int)response.StatusCode + ": " + Trim(text));

        var payload = ExtractPayload(text);
        if (payload is null) return new JsonRpcReply(null, null, "unreadable response: " + Trim(text));

        // A refusal arrives as a normal result carrying isError, and the journal already holds the reason.
        // It is passed through untouched: this endpoint decides nothing.
        return new JsonRpcReply(null, payload, null);
    }

    private static HttpRequestMessage BuildRequest(string baseUrl, string mcpPath, string authorization,
        string? sessionId, object body, string? door = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, baseUrl + mcpPath);
        request.Headers.TryAddWithoutValidation("Authorization", authorization);
        // The door label rides with the call so the journal can say which one it came through. Without it every
        // call arrives at /mcp and the four doors are indistinguishable after the fact.
        if (!string.IsNullOrEmpty(door)) request.Headers.TryAddWithoutValidation("X-Bridge-Door", door);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        if (!string.IsNullOrEmpty(sessionId)) request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        return request;
    }

    private static async Task<string> ReadBodyAsync(HttpResponseMessage response)
    {
        try { return await response.Content.ReadAsStringAsync(); }
        catch { return ""; }
    }

    /// <summary>Accepts either a plain JSON body or an SSE frame with one data line.</summary>
    private static JsonNode? ExtractPayload(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var trimmed = text.TrimStart();
        var json = trimmed.StartsWith("{")
            ? trimmed
            : string.Join('\n', trimmed.Split('\n')
                .Where(line => line.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                .Select(line => line[5..].Trim()));
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var node = JsonNode.Parse(json);
            return node?["result"] ?? node;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Finds a denial inside a tool result. The MCP layer answers a refused call with a normal result whose
    /// first text part is the denial JSON, so this looks exactly one level in and no further.
    /// </summary>
    private static (string Code, string Message)? DenialIn(JsonNode? payload)
    {
        try
        {
            if (payload is not JsonObject root) return null;
            if (root["content"] is not JsonArray content || content.Count == 0) return null;
            if (content[0] is not JsonObject part) return null;
            var text = part["text"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(text)) return null;
            var node = JsonNode.Parse(text);
            if (node?["ok"]?.GetValue<bool>() != false) return null;
            var error = node["error"];
            var code = error?["code"]?.GetValue<string>() ?? "denied";
            var message = error?["message"]?.GetValue<string>() ?? "the bridge refused this call";
            return (code, message);
        }
        catch
        {
            return null;
        }
    }

    private static string Trim(string text) => text.Length <= 300 ? text : text[..300] + "...";
}
