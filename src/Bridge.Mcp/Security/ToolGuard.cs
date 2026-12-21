using Microsoft.AspNetCore.Http;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Logging;
using Bridge.Mcp.Runtime;

namespace Bridge.Mcp.Security;

/// <summary>
/// The gate in front of the MCP endpoint. One pass over the JSON-RPC body does three things:
/// authorize every tools/call against the active permission profile, refuse the request outright
/// when it is not allowed, and write the audit row for whatever actually ran.
/// </summary>
public static class ToolGuard
{
    public const string Actor = "mcp-client";

    public static async Task InvokeAsync(HttpContext context, RequestDelegate next, ToolAuthorizer authorizer,
        AuditJournal journal, BridgeRuntime runtime)
    {
        var options = context.RequestServices.GetService(typeof(BridgeOptions)) as BridgeOptions;
        var mcpPath = options?.Server.McpPath ?? "/mcp";

        if (!HttpMethods.IsPost(context.Request.Method) || !context.Request.Path.StartsWithSegments(mcpPath))
        {
            await next(context);
            return;
        }

        var calls = new List<JsonRpcCall>();
        try
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;
            if (!string.IsNullOrWhiteSpace(body) && body.Length <= 2 * 1024 * 1024)
                calls = Parse(body);
        }
        catch
        {
            // Unreadable bodies are the protocol layer's problem.
        }

        if (calls.Count == 0)
        {
            await next(context);
            return;
        }

        // Who is acting. BearerAuth put the client id and the token fingerprint on the context; the
        // journal answers "which client, which token" instead of "a client did it".
        var client = context.Items[BearerAuth.ClientItem] as string;
        var tokenFingerprint = context.Items[BearerAuth.TokenItem] as string;
        var actor = string.IsNullOrWhiteSpace(client) ? Actor : "client:" + client;
        var who = "token " + (tokenFingerprint ?? "unknown");

        foreach (var call in calls)
        {
            var result = authorizer.Authorize(call.Tool, runtime.ActiveProfile);
            if (result.IsAllowed) continue;

            journal.Record(actor, "authorization", "denied", call.Tool, target: null,
                detail: result.Reason + " (profile " + runtime.ActiveProfile + ", " + who + ")", correlationId: call.Id, argsHash: call.ArgsHash);

            context.Response.StatusCode = StatusCodes.Status200OK;
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(BuildDenial(call, result.Reason));
            return;
        }

        var stopwatch = Stopwatch.StartNew();
        var outcome = "ok";
        try
        {
            await next(context);
            if (context.Response.StatusCode >= 400) outcome = "http_" + context.Response.StatusCode;
        }
        catch (Exception ex)
        {
            outcome = "exception:" + ex.GetType().Name;
            throw;
        }
        finally
        {
            stopwatch.Stop();
            foreach (var call in calls)
            {
                journal.Record(actor, "tool_call", outcome, call.Tool, target: null,
                    detail: stopwatch.ElapsedMilliseconds + "ms, " + who, correlationId: call.Id, argsHash: call.ArgsHash);
            }
        }
    }

    /// <summary>
    /// A refusal is returned as a tool result with isError=true, not as a JSON-RPC protocol error:
    /// the call was well formed, the tool just was not permitted, and the client should be able to
    /// read the reason rather than treat the transport as broken.
    /// </summary>
    private static string BuildDenial(JsonRpcCall call, string reason)
    {
        var envelope = JsonSerializer.Serialize(new
        {
            ok = false,
            error = new { code = "authorization.denied", message = "tool not authorized: " + call.Tool, detail = reason }
        });

        var payload = new
        {
            jsonrpc = "2.0",
            id = call.IdElement,
            result = new
            {
                content = new[] { new { type = "text", text = envelope } },
                isError = true
            }
        };
        return JsonSerializer.Serialize(payload);
    }

    private sealed record JsonRpcCall(string Tool, string? Id, string? ArgsHash, JsonElement IdElement);

    private static List<JsonRpcCall> Parse(string body)
    {
        var calls = new List<JsonRpcCall>();
        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in document.RootElement.EnumerateArray())
                {
                    var call = ParseElement(entry);
                    if (call is not null) calls.Add(call);
                }
            }
            else
            {
                var call = ParseElement(document.RootElement);
                if (call is not null) calls.Add(call);
            }
        }
        catch
        {
            calls.Clear();
        }
        return calls;
    }

    private static JsonRpcCall? ParseElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        if (!element.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String) return null;
        if (!string.Equals(method.GetString(), "tools/call", StringComparison.Ordinal)) return null;
        if (!element.TryGetProperty("params", out var parameters) || !parameters.TryGetProperty("name", out var name)) return null;

        var tool = name.GetString();
        if (string.IsNullOrWhiteSpace(tool)) return null;

        string? hash = null;
        if (parameters.TryGetProperty("arguments", out var arguments))
        {
            var json = arguments.GetRawText();
            hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..32].ToLowerInvariant();
        }

        string? id = null;
        JsonElement idElement = default;
        if (element.TryGetProperty("id", out var idProperty))
        {
            idElement = idProperty.Clone();
            id = idProperty.ValueKind == JsonValueKind.String ? idProperty.GetString() : idProperty.GetRawText();
        }

        return new JsonRpcCall(tool!, id, hash, idElement);
    }
}
