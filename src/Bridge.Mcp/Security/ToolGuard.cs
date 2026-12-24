using Microsoft.AspNetCore.Http;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Runtime;

namespace Bridge.Mcp.Security;

/// <summary>
/// The gate in front of the MCP endpoint. One pass over the JSON-RPC body does three things:
/// authorize every tools/call against the active permission profile, refuse the request outright
/// when it is not allowed, and write the audit row for whatever actually ran.
///
/// It also journals the two other reads a client can make: resources/read and prompts/get. Those
/// are not authorized against a profile - a resource here carries nothing the tool surface does not
/// already answer, and a prompt is text that names tools rather than calling them - but they are
/// still reads of this machine, and the journal is what answers "who looked at this machine". A
/// resource read that left no row would be a hole in the one record the owner has.
/// </summary>
public static class ToolGuard
{
    public const string Actor = "mcp-client";

    public static async Task InvokeAsync(HttpContext context, RequestDelegate next, ToolAuthorizer authorizer,
        AuditJournal journal, BridgeRuntime runtime, ElevationGate? elevation = null,
        ConfirmationGate? confirmation = null)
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
            if (call.Action != "tool_call") continue;

            // A destructive call must name what it is about to destroy, in the call itself. The journal has
            // always known which tool ran; this is what makes it know what the tool was pointed at.
            if (call.Action == "tool_call" && DestructiveGate.IsDestructive(call.Name))
            {
                var named = DestructiveGate.NamedTarget(call.Arguments);
                if (named is null)
                {
                    const string noTarget = "a destructive call must name its target";
                    journal.Record(actor, "authorization", "denied", call.Name, target: call.Target,
                        detail: noTarget + " (" + who + ")", correlationId: call.Id, argsHash: call.ArgsHash);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(BuildDenial(call, noTarget));
                    return;
                }

            }

            var result = authorizer.Authorize(call.Name, runtime.ActiveProfile);

            // The explicit switch. An elevated tool is refused when the owner has switched administrator
            // operations off, and the refusal is journalled with its reason: a silent no is the thing this
            // switch exists to prevent.
            if (result.IsAllowed && result.RequiresElevation && elevation is { } gate && !gate.IsEnabled())
            {
                var offReason = "elevated actions are switched off on this machine";
                journal.Record(actor, "authorization", "denied", call.Name, target: call.Target,
                    detail: offReason + " (" + who + ")", correlationId: call.Id, argsHash: call.ArgsHash);
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(BuildDenial(call, offReason));
                return;
            }

            // A call that changes something waits for the owner, once. The refusal carries the id so the
            // client knows what to retry and the owner knows what he is being asked about; the approval is
            // bound to this tool, this target and this arguments hash, so it cannot be spent on another call.
            if (result.IsAllowed && confirmation is { } confirm && confirm.IsEnabled()
                && ConfirmationGate.NeedsConfirmation(call.Name, call.Arguments))
            {
                var confirmTarget = ConfirmationGate.ConfirmationTarget(call.Name, call.Target, call.Arguments);
                if (confirm.Consume(call.Name, confirmTarget, call.ArgsHash, out var approved))
                {
                    journal.Record(actor, "authorization", "confirmed", call.Name, target: confirmTarget,
                        detail: "owner approved " + approved!.Id + " (" + who + ")",
                        correlationId: call.Id, argsHash: call.ArgsHash);
                }
                else if (GrantStore.TryUse(runtime.Options.DataDirectory, call.Name, confirmTarget,
                    DateTimeOffset.UtcNow, out var granted))
                {
                    // The one way past a tap: a grant the owner made by name, with an end. It is still a row,
                    // and the row says which grant was spent - a use nobody can see is the thing this feature
                    // was designed not to be.
                    journal.Record(actor, "authorization", "granted", call.Name, target: confirmTarget,
                        detail: "standing grant " + granted!.Id + " used (" + who + ")",
                        correlationId: call.Id, argsHash: call.ArgsHash);
                }
                else
                {
                    // A refusal or an expiry is an answer the caller has to see. Asking again and again
                    // without ever saying "he said no" leaves a session waiting on something that is not
                    // coming, which is the same defect as a silent failure.
                    var decided = confirm.TakeDecision(call.Name, confirmTarget, call.ArgsHash);
                    if (decided is not null)
                    {
                        var why = decided.State == "denied"
                            ? "the owner declined this call: " + decided.Id
                            : "the owner did not answer this call in time: " + decided.Id;
                        journal.Record(actor, "authorization", decided.State, call.Name, target: confirmTarget,
                            detail: why + " (" + who + ")", correlationId: call.Id, argsHash: call.ArgsHash);
                        context.Response.StatusCode = StatusCodes.Status200OK;
                        context.Response.ContentType = "application/json";
                        await context.Response.WriteAsync(BuildDenial(call, why));
                        return;
                    }

                    var waiting = confirm.Create(call.Name, confirmTarget, call.ArgsHash, client);
                    var askReason = "owner confirmation required: " + waiting.Id;
                    journal.Record(actor, "authorization", "pending", call.Name, target: confirmTarget,
                        detail: askReason + " (" + who + ")", correlationId: call.Id, argsHash: call.ArgsHash);
                    context.Response.StatusCode = StatusCodes.Status200OK;
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(BuildDenial(call, askReason));
                    return;
                }

            }

            if (result.IsAllowed) continue;

            journal.Record(actor, "authorization", "denied", call.Name, target: call.Target,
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
                journal.Record(actor, call.Action, outcome, call.ToolName, target: call.Target,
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
            error = new { code = "authorization.denied", message = "tool not authorized: " + call.Name, detail = reason }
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

    /// <summary>
    /// One journal-able read. Name is the tool name, the resource URI or the prompt name; Action is the
    /// journal action it maps to; ToolName and Target are the two columns the journal already had.
    /// </summary>
    private sealed record JsonRpcCall(string Action, string Name, string? ToolName, string? Target,
        string? Id, string? ArgsHash, JsonElement IdElement, System.Text.Json.JsonElement? Arguments = null);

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

        var name = method.GetString();
        var (action, parameterName) = name switch
        {
            "tools/call" => ("tool_call", "name"),
            "resources/read" => ("resource_read", "uri"),
            "prompts/get" => ("prompt_get", "name"),
            _ => (null, null)
        };
        if (action is null) return null;

        if (!element.TryGetProperty("params", out var parameters)) return null;
        if (!parameters.TryGetProperty(parameterName!, out var subject) || subject.ValueKind != JsonValueKind.String) return null;

        var target = subject.GetString();
        if (string.IsNullOrWhiteSpace(target)) return null;

        string? hash = null;
        System.Text.Json.JsonElement? argumentsElement = null;
        if (parameters.TryGetProperty("arguments", out var arguments))
        {
            argumentsElement = arguments.Clone();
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

        // tools keep their name in tool_name so every existing query and the dashboard's own tables read
        // the same rows they always did; a resource URI or a prompt name is a target, not a tool.
        var toolName = action == "tool_call" ? target : null;

        // A destructive tool call also puts what it is pointed at in the target column, so a row that says
        // filesystem.delete also says which path. Without this the journal answered "a delete ran" and not
        // "this file went". Only destructive calls: the target column stays empty for reads, where the name
        // is the whole story, and no argument that was not a target is copied in.
        var targetColumn = action == "tool_call"
            ? (DestructiveGate.IsDestructive(target!) ? DestructiveGate.NamedTarget(argumentsElement) : null)
            : target;
        return new JsonRpcCall(action, target!, toolName, targetColumn, id, hash, idElement, argumentsElement);
    }
}
