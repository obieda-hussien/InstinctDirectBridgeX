using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Bridge.Core.Configuration;
using Bridge.Mcp.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace Bridge.Mcp.Public;

/// <summary>
/// The third shape of the same door: what an OpenAI-style client expects to see.
///
/// An agent that speaks OpenAI function-calling has two needs: a list of tools in the shape its own client
/// validates, and a way to run one. Both come from the same place as everything else - the registry's own
/// schemas, the same bearer token, the same /mcp dispatch underneath - so a tool that is refused here is refused
/// for the reason the journal already holds, not for a reason invented at this layer.
///
/// The schemas are read from the running server's tools/list rather than written down a second time: a copy of
/// the definitions is a second spec, and the first time they disagree an agent sends arguments nothing accepts.
/// </summary>
public static class OpenAiToolsEndpoint
{
    public const string ToolsPath = "/v1/tools";
    public const string CallPath = "/v1/tools/call";

    /// <summary>The definitions change when the build does, so they are cached briefly and per process.</summary>
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, JsonArray Tools)> Cache = new();

    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(10);

    private sealed record FunctionCall(string? Name, JsonObject? Arguments);

    public static void MapOpenAiTools(this WebApplication app, BridgeOptions options)
    {
        // GET /v1/tools - {"tools":[{"type":"function","function":{...}}]}, which is what every OpenAI-compatible
        // client reads before it decides what it can do.
        app.MapGet(ToolsPath, async (HttpContext context) =>
        {
            var client = context.Items[BearerAuth.ClientItem] as string;
            if (string.IsNullOrWhiteSpace(client))
                return Results.Json(new { error = "unauthorized", reason = "a paired token is required" }, statusCode: 401);

            var baseUrl = BaseUrl(context);
            var key = baseUrl + options.Server.McpPath;
            if (Cache.TryGetValue(key, out var cached) && DateTimeOffset.UtcNow - cached.At < Fresh)
                return Results.Json(new { tools = cached.Tools });

            var authorization = context.Request.Headers.Authorization.ToString();
            try
            {
                var listed = await ToolCallEndpoint.ListToolsAsync(baseUrl, options.Server.McpPath, authorization);
                if (listed.Error is not null)
                    return Results.Json(new { ok = false, error = "tools_unavailable", reason = listed.Error }, statusCode: 502);
                var shaped = Shape(listed.Tools);
                Cache[key] = (DateTimeOffset.UtcNow, shaped);
                return Results.Json(new { tools = shaped });
            }
            catch (Exception error)
            {
                return Results.Json(new { ok = false, error = "bridge_unavailable", reason = error.Message }, statusCode: 502);
            }
        });

        // POST /v1/tools/call - the body an OpenAI client sends for one function call.
        app.MapPost(CallPath, async (HttpContext context) =>
        {
            if (context.Request.ContentLength is > ToolCallEndpoint.MaxBodyBytes)
                return Results.Json(new { ok = false, error = "invalid_request", reason = "that body is too large" }, statusCode: 413);

            FunctionCall? request;
            try
            {
                request = await JsonSerializer.DeserializeAsync<FunctionCall>(context.Request.Body,
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (JsonException error)
            {
                return Results.Json(new { ok = false, error = "invalid_request", reason = error.Message }, statusCode: 400);
            }

            // This door names itself: the proxy forwards the label so the journal can say "openai" rather than
            // "another HTTP call".
            context.Request.Headers["X-Bridge-Door"] = "openai";
            return await ToolCallEndpoint.CallToolAsync(context, options, request?.Name, request?.Arguments);
        });
    }

    /// <summary>MCP's inputSchema is already JSON Schema, which is exactly what a function definition carries.
    /// Only the wrapper differs.</summary>
    private static JsonArray Shape(JsonArray tools)
    {
        var shaped = new JsonArray();
        foreach (var node in tools)
        {
            if (node is not JsonObject tool) continue;
            var name = tool["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            shaped.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = name,
                    ["description"] = tool["description"]?.GetValue<string>() ?? "",
                    ["parameters"] = tool["inputSchema"]?.DeepClone() ?? new JsonObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JsonObject()
                    }
                }
            });
        }
        return shaped;
    }

    private static string BaseUrl(HttpContext context) =>
        (context.Request.IsHttps ? "https://" : "http://") + "127.0.0.1:" + context.Connection.LocalPort;
}
