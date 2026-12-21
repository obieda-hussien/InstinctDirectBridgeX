using Microsoft.AspNetCore.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bridge.Core.Data;
using Bridge.Core.Logging;

namespace Bridge.Mcp.Runtime;

/// <summary>
/// Reads the JSON-RPC body of each MCP request and writes an audit row for every tools/call.
/// This is the bridge's execution journal: tool name, argument hash, actor and outcome.
/// Phase 4 layers the authorization decision into the same rows.
/// </summary>
public static class ToolAudit
{
    public const string Actor = "mcp-client";

    public static async Task InvokeAsync(HttpContext context, RequestDelegate next, AuditJournal journal)
    {
        if (!HttpMethods.IsPost(context.Request.Method) || !context.Request.Path.StartsWithSegments(context.Request.PathBase.Add(GetMcpPath(context))))
        {
            await next(context);
            return;
        }

        string? toolName = null;
        string? argsHash = null;
        string? correlationId = null;

        try
        {
            context.Request.EnableBuffering();
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            context.Request.Body.Position = 0;

            if (!string.IsNullOrWhiteSpace(body) && body.Length <= 2 * 1024 * 1024)
                (toolName, argsHash, correlationId) = Inspect(body);
        }
        catch
        {
            // An unreadable body is the protocol layer's problem, not the journal's.
        }

        if (toolName is null)
        {
            await next(context);
            return;
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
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
            journal.Record(Actor, "tool_call", outcome, toolName, target: null,
                detail: stopwatch.ElapsedMilliseconds + "ms", correlationId: correlationId, argsHash: argsHash);
        }
    }

    private static string GetMcpPath(HttpContext context)
        => context.RequestServices.GetService(typeof(Bridge.Core.Configuration.BridgeOptions)) is Bridge.Core.Configuration.BridgeOptions options
            ? options.Server.McpPath
            : "/mcp";

    private static (string? Tool, string? ArgsHash, string? CorrelationId) Inspect(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in root.EnumerateArray())
                {
                    var found = InspectElement(entry);
                    if (found.Tool is not null) return found;
                }
                return (null, null, null);
            }
            return InspectElement(root);
        }
        catch
        {
            return (null, null, null);
        }
    }

    private static (string? Tool, string? ArgsHash, string? CorrelationId) InspectElement(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return (null, null, null);
        if (!element.TryGetProperty("method", out var method) || method.ValueKind != JsonValueKind.String) return (null, null, null);
        if (!string.Equals(method.GetString(), "tools/call", StringComparison.Ordinal)) return (null, null, null);
        if (!element.TryGetProperty("params", out var parameters) || !parameters.TryGetProperty("name", out var name)) return (null, null, null);

        var tool = name.GetString();
        string? hash = null;
        if (parameters.TryGetProperty("arguments", out var arguments))
        {
            var json = arguments.GetRawText();
            hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..32].ToLowerInvariant();
        }

        string? id = null;
        if (element.TryGetProperty("id", out var idElement))
            id = idElement.ValueKind == JsonValueKind.String ? idElement.GetString() : idElement.GetRawText();

        return (tool, hash, id);
    }
}
