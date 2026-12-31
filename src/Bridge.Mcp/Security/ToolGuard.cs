using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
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

    /// <summary>
    /// The largest request body this endpoint will read, and the reason it exists.
    ///
    /// This gate is the only thing between a paired client and every tool on this machine, and it works by
    /// reading the body. A body it does not read is a body it cannot authorize. The number is the product's
    /// own limit - <see cref="BridgeOptions.Server"/>'s MaxRequestBodyBytes, which Kestrel now enforces - and
    /// the old two-megabyte threshold was only ever this gate's parse limit, so nothing here is refused that
    /// the server would have accepted. Before this, a body over that threshold fell through to the transport
    /// untouched: a three-megabyte tools/call ran with no profile check, no confirmation and no journal row,
    /// and Kestrel's own default would have accepted thirty megabytes of it.
    /// </summary>
    public const int DefaultMaxBodyBytes = 8 * 1024 * 1024;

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

        // Who is acting. BearerAuth put the client id and the token fingerprint on the context; the
        // journal answers "which client, which token" instead of "a client did it". Read before the body,
        // because a refusal has to be journalled too.
        var client = context.Items[BearerAuth.ClientItem] as string;
        var tokenFingerprint = context.Items[BearerAuth.TokenItem] as string;
        var actor = string.IsNullOrWhiteSpace(client) ? Actor : "client:" + client;
        var who = "token " + (tokenFingerprint ?? "unknown");

        // Kestrel refuses anything over Server.MaxRequestBodyBytes before this runs. The number is read again
        // here for the one case Kestrel cannot catch - a client that sends no length - and the read below is
        // bounded by it, so a body is never buffered past the limit either way.
        var maxBody = options?.Server.MaxRequestBodyBytes ?? DefaultMaxBodyBytes;
        if (maxBody <= 0) maxBody = DefaultMaxBodyBytes;

        var calls = new List<JsonRpcCall>();
        if (context.Request.ContentLength is { } declared && declared > maxBody)
        {
            await RefuseBodyAsync(context, journal, actor, who, StatusCodes.Status413PayloadTooLarge,
                "the request body is larger than " + maxBody + " bytes, so it was not read and nothing ran");
            return;
        }

        try
        {
            context.Request.EnableBuffering();
            var bytes = await ReadBoundedAsync(context.Request.Body, maxBody);
            context.Request.Body.Position = 0;
            if (bytes is null)
            {
                await RefuseBodyAsync(context, journal, actor, who, StatusCodes.Status413PayloadTooLarge,
                    "the request body is larger than " + maxBody + " bytes, so it was not read and nothing ran");
                return;
            }

            var body = Encoding.UTF8.GetString(bytes);
            if (!string.IsNullOrWhiteSpace(body) && !TryParse(body, out calls, out var why))
            {
                await RefuseBodyAsync(context, journal, actor, who, StatusCodes.Status400BadRequest, why!);
                return;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException)
        {
            // A body that cannot be read is not a body that can be authorized. The old code let it through.
            await RefuseBodyAsync(context, journal, actor, who, StatusCodes.Status400BadRequest,
                "the request body could not be read (" + exception.GetType().Name + "), so nothing ran");
            return;
        }

        // Nothing to authorize: this is initialize, tools/list, a notification. It goes on to the transport,
        // which answers it - but only because it was read and understood first.
        if (calls.Count == 0)
        {
            await next(context);
            return;
        }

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

            // A read-only client reads. A write from one is refused here, before the gate, with a sentence naming the
            // client - a client whose reach was narrowed and then quietly asked the owner to widen it again is not
            // narrowed at all.
            if (result.IsAllowed && !string.IsNullOrWhiteSpace(client)
                && ConfirmationGate.NeedsConfirmation(call.Name, call.Arguments)
                && context.RequestServices.GetService(typeof(OAuthService)) is OAuthService oauth
                && oauth.GetClient(client) is { IsReadOnly: true } readOnly)
            {
                var narrowed = "this client may read but not write: " + readOnly.ClientName + " is read-only";
                journal.Record(actor, "authorization", "denied", call.Name, target: call.Target,
                    detail: narrowed + " (" + who + ")", correlationId: call.Id, argsHash: call.ArgsHash);
                context.Response.StatusCode = StatusCodes.Status200OK;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync(BuildDenial(call, narrowed));
                return;
            }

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

        // Every call that reaches a tool is registered under its client, so a revocation can stop work that is already
        // past the door. The request's own aborted token stays linked in, so a caller that hangs up still stops its work.
        var registry = context.RequestServices.GetService(typeof(ClientCallRegistry)) as ClientCallRegistry;
        IDisposable? registration = null;
        if (registry is not null)
        {
            registration = registry.Register(client, context.RequestAborted, out var callToken);
            context.RequestAborted = callToken;
        }
        using var registrationScope = registration;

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
                    detail: stopwatch.ElapsedMilliseconds + "ms, " + who + Door(context),
                    correlationId: call.Id, argsHash: call.ArgsHash);
            }
        }
    }

    /// <summary>
    /// Which door the call came in through, when the caller said. Four doors reach one registry, and a journal
    /// that cannot tell them apart cannot answer the one question an incident asks first: was this an agent
    /// speaking MCP, a script on the command line, or something reaching over plain HTTP?
    ///
    /// It is a label, not a boundary: the value is taken from the caller's own header, and a caller that lies
    /// about it changes what the journal says and nothing about what the bridge allows. Only the four known names
    /// are recorded, so a caller cannot use the field to write arbitrary text into the journal.
    /// </summary>
    private static string Door(HttpContext context)
    {
        var claimed = context.Request.Headers["X-Bridge-Door"].ToString().Trim().ToLowerInvariant();
        return claimed switch
        {
            "openai" => ", door openai",
            "cli" => ", door cli",
            "http" => ", door http",
            "mcp" => ", door mcp",
            _ => ""
        };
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

    /// <summary>
    /// Reads the body into calls, and says so when it cannot.
    ///
    /// The difference this returns is the whole fix. "Understood, and it holds no tool call" is a request the
    /// transport may answer - initialize, tools/list, a notification. "Not understood" is a request this gate
    /// cannot authorize, and the caller refuses it. The old version answered both with an empty list, so
    /// anything it could not read - a body over the threshold, a shape it did not expect, invalid JSON - went
    /// to the transport and ran.
    /// </summary>
    private static bool TryParse(string body, out List<JsonRpcCall> calls, out string? why)
    {
        calls = new List<JsonRpcCall>();
        why = null;
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            why = "the request body is not valid JSON, so nothing ran";
            return false;
        }

        using (document)
        {
            var entries = document.RootElement.ValueKind == JsonValueKind.Array
                ? document.RootElement.EnumerateArray().ToList()
                : new List<JsonElement> { document.RootElement };

            foreach (var entry in entries)
            {
                // Every entry has to be a request this gate can recognise. An entry it cannot place is not a
                // request it may pass on: that is the shape a body would take to slip past a check.
                if (entry.ValueKind != JsonValueKind.Object
                    || !entry.TryGetProperty("method", out var method)
                    || method.ValueKind != JsonValueKind.String)
                {
                    why = "the request body is not a JSON-RPC request, so nothing ran";
                    return false;
                }

                var name = method.GetString();
                if (name is not ("tools/call" or "resources/read" or "prompts/get")) continue;

                var call = ParseElement(entry);
                if (call is null)
                {
                    why = name + " arrived without the name it is calling, so nothing ran";
                    return false;
                }
                calls.Add(call);
            }
        }

        return true;
    }

    /// <summary>Reads at most <paramref name="limit"/> bytes; null means the body was larger than that.</summary>
    private static async Task<byte[]?> ReadBoundedAsync(Stream body, int limit)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await body.ReadAsync(chunk)) > 0)
        {
            if (buffer.Length + read > limit) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.ToArray();
    }

    /// <summary>
    /// Refuses a request the gate could not read, journals it, and answers in the same isError envelope every
    /// other refusal here uses - so a client reads one shape of refusal, and the owner can find the row later.
    /// A refusal nobody can find afterwards is half a refusal.
    /// </summary>
    private static async Task RefuseBodyAsync(HttpContext context, AuditJournal journal, string actor, string who,
        int statusCode, string reason)
    {
        journal.Record(actor, "authorization", "denied", null, target: null, detail: reason + " (" + who + ")");
        var envelope = JsonSerializer.Serialize(new
        {
            ok = false,
            error = new { code = "authorization.denied", message = "the request was refused", detail = reason }
        });
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = (object?)null,
            result = new
            {
                content = new[] { new { type = "text", text = envelope } },
                isError = true
            }
        }));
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
