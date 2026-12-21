using System.Net;
using System.Text;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Core.Security;
using Bridge.Mcp.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;

namespace Bridge.Mcp.Security;

/// <summary>
/// OAuth 2.1 authorization server for the bridge: discovery metadata, dynamic client registration,
/// the authorization-code flow with PKCE S256, token exchange, refresh rotation, revocation, and the
/// one-time pairing code that issues the same bearer tokens.
/// </summary>
public static class OAuthEndpoints
{
    public static void MapOAuth(this WebApplication app, BridgeOptions options, BridgeDatabase db, AuditJournal audit)
    {
        var oauth = new OAuthService(db, options.Security);

        static string Issuer(HttpRequest request) => request.Scheme + "://" + request.Host;

        app.MapGet("/.well-known/oauth-authorization-server", (HttpRequest request) =>
        {
            var issuer = Issuer(request);
            return Results.Json(new
            {
                issuer,
                authorization_endpoint = issuer + "/oauth/authorize",
                token_endpoint = issuer + "/oauth/token",
                registration_endpoint = issuer + "/oauth/register",
                revocation_endpoint = issuer + "/oauth/revoke",
                response_types_supported = new[] { "code" },
                grant_types_supported = new[] { "authorization_code", "refresh_token" },
                code_challenge_methods_supported = new[] { "S256" },
                token_endpoint_auth_methods_supported = new[] { "none" },
                scopes_supported = new[] { OAuthService.DefaultScope }
            });
        });

        app.MapGet("/.well-known/oauth-protected-resource", (HttpRequest request) =>
        {
            var issuer = Issuer(request);
            return Results.Json(new
            {
                resource = issuer + options.Server.McpPath,
                authorization_servers = new[] { issuer },
                scopes_supported = new[] { OAuthService.DefaultScope },
                bearer_methods_supported = new[] { "header" },
                resource_name = "Instinct Direct Bridge X"
            });
        });

        app.MapPost("/oauth/register", async (HttpRequest request) =>
        {
            var body = await ReadJsonAsync(request);
            if (body is null) return Results.BadRequest(new { error = "invalid_client_metadata" });

            var name = body.Value.TryGetProperty("client_name", out var n) ? n.GetString() : "unnamed client";
            var uris = new List<string>();
            if (body.Value.TryGetProperty("redirect_uris", out var list) && list.ValueKind == System.Text.Json.JsonValueKind.Array)
                foreach (var item in list.EnumerateArray())
                    if (item.GetString() is { } uri) uris.Add(uri);

            try
            {
                var client = oauth.RegisterClient(name ?? "unnamed client", uris);
                audit.Record("oauth", "client_registered", "accepted", target: client.ClientId,
                    detail: client.ClientName + " -> " + string.Join(",", client.RedirectUris));
                return Results.Json(new
                {
                    client_id = client.ClientId,
                    client_name = client.ClientName,
                    redirect_uris = client.RedirectUris,
                    token_endpoint_auth_method = "none",
                    grant_types = new[] { "authorization_code", "refresh_token" },
                    response_types = new[] { "code" }
                });
            }
            catch (InvalidOperationException ex)
            {
                return Results.BadRequest(new { error = "invalid_redirect_uri", error_description = ex.Message });
            }
        });

        app.MapGet("/oauth/authorize", (HttpRequest request) =>
        {
            var query = request.Query;
            var clientId = query["client_id"].ToString();
            var redirectUri = query["redirect_uri"].ToString();
            var codeChallenge = query["code_challenge"].ToString();
            var method = query["code_challenge_method"].ToString();
            var state = query["state"].ToString();
            var scope = query["scope"].ToString();

            var client = oauth.GetClient(clientId);
            if (client is null) return Results.Content(ErrorPage("Unknown client", "This client is not registered with the bridge."), "text/html");
            if (!oauth.IsRedirectUriAllowed(client, redirectUri))
                return Results.Content(ErrorPage("Bad redirect", "That redirect URI is not registered for this client."), "text/html");
            if (string.IsNullOrWhiteSpace(codeChallenge))
                return Results.Content(ErrorPage("PKCE required", "The bridge only accepts authorization requests with a code_challenge (S256)."), "text/html");

            // The page carries a nonce for this exact request. Without one, the POST below cannot tell a
            // person clicking Allow from a script posting the form.
            var consentNonce = oauth.CreateConsentRequest(clientId, redirectUri, codeChallenge, method,
                string.IsNullOrWhiteSpace(scope) ? OAuthService.DefaultScope : scope, state);
            return Results.Content(ConsentPage(client.ClientName, string.IsNullOrWhiteSpace(scope) ? OAuthService.DefaultScope : scope,
                clientId, redirectUri, codeChallenge, method, state, consentNonce), "text/html");
        });

        app.MapPost("/oauth/authorize", async (HttpRequest request) =>
        {
            var form = await request.ReadFormAsync();
            var clientId = form["client_id"].ToString();
            var redirectUri = form["redirect_uri"].ToString();
            var codeChallenge = form["code_challenge"].ToString();
            var method = form["code_challenge_method"].ToString();
            var state = form["state"].ToString();
            var scope = form["scope"].ToString();
            var approved = string.Equals(form["decision"].ToString(), "approve", StringComparison.OrdinalIgnoreCase);
            var consentNonce = form["consent"].ToString();

            var client = oauth.GetClient(clientId);
            if (client is null || !oauth.IsRedirectUriAllowed(client, redirectUri))
                return Results.Content(ErrorPage("Bad request", "Unknown client or redirect URI."), "text/html");

            // Only the browser session that was shown this exact request can approve it: the nonce is
            // single use, bound to every parameter, and expires. A POST with no nonce, a forged one, a
            // replayed one, or different parameters is refused before any code exists.
            if (approved && !oauth.TryRedeemConsent(consentNonce, clientId, redirectUri, codeChallenge, method, scope, state))
            {
                audit.Record("oauth", "authorization", "denied", target: clientId,
                    detail: "approval refused: no valid consent for this request");
                return Results.Content(ErrorPage("Approval refused",
                    "This approval did not come from a consent page that was shown for this request. Open the client again."), "text/html",
                    statusCode: 400);
            }

            var separator = redirectUri.Contains('?') ? '&' : '?';
            if (!approved)
            {
                audit.Record("oauth", "authorization", "denied", target: clientId, detail: "owner declined the consent prompt");
                return Results.Redirect(redirectUri + separator + "error=access_denied" + StateSuffix(state));
            }

            var (code, error) = oauth.CreateAuthorizationCode(clientId, redirectUri, codeChallenge, method, scope);
            if (code is null)
                return Results.Redirect(redirectUri + separator + "error=" + WebUtility.UrlEncode(error) + StateSuffix(state));

            audit.Record("oauth", "authorization", "granted", target: clientId, detail: "authorization code issued to " + client.ClientName);
            return Results.Redirect(redirectUri + separator + "code=" + WebUtility.UrlEncode(code) + StateSuffix(state));
        });

        app.MapPost("/oauth/token", async (HttpRequest request) =>
        {
            // The token endpoint is reachable from the internet once the tunnel is on, so a request with
            // the wrong content type must be a 400, not an unhandled exception per request.
            IFormCollection form;
            try { form = await request.ReadFormAsync(); }
            catch { return TokenError("invalid_request"); }
            var grantType = form["grant_type"].ToString();

            if (string.Equals(grantType, "authorization_code", StringComparison.Ordinal))
            {
                var tokens = oauth.ExchangeCode(form["code"].ToString(), form["client_id"].ToString(),
                    form["redirect_uri"].ToString(), form["code_verifier"].ToString(), out var error);
                if (tokens is null) return TokenError(error ?? "invalid_grant");
                audit.Record("oauth", "token_issued", "accepted", target: form["client_id"].ToString(), detail: "authorization_code");
                return Results.Json(TokenPayload(tokens));
            }

            if (string.Equals(grantType, "refresh_token", StringComparison.Ordinal))
            {
                var tokens = oauth.Refresh(form["refresh_token"].ToString(), form["client_id"].ToString(), out var error);
                if (tokens is null) return TokenError(error ?? "invalid_grant");
                audit.Record("oauth", "token_issued", "accepted", target: form["client_id"].ToString(), detail: "refresh_token rotated");
                return Results.Json(TokenPayload(tokens));
            }

            return TokenError("unsupported_grant_type");
        });

        app.MapPost("/oauth/revoke", async (HttpRequest request) =>
        {
            IFormCollection form;
            try { form = await request.ReadFormAsync(); }
            catch { return TokenError("invalid_request"); }
            var token = form["token"].ToString();
            if (!string.IsNullOrWhiteSpace(token))
            {
                oauth.Revoke(token);
                audit.Record("oauth", "token_revoked", "accepted", detail: "client requested revocation");
            }
            return Results.Ok(new { revoked = true });
        });

        // Pairing: the owner reads a short code in the dashboard and pastes it into the client once.
        if (options.Security.AllowPairingFallback)
        {
            app.MapPost("/pair", async (HttpRequest request) =>
            {
                var body = await ReadJsonAsync(request);
                if (body is null) return Results.BadRequest(new { error = "invalid_request" });
                var code = body.Value.TryGetProperty("code", out var c) ? c.GetString() : null;
                var name = body.Value.TryGetProperty("client_name", out var n) ? n.GetString() : null;
                if (string.IsNullOrWhiteSpace(code)) return Results.BadRequest(new { error = "code_required" });

                var tokens = oauth.RedeemPairing(code!, name, out var error);
                if (tokens is null)
                {
                    audit.Record("oauth", "pairing", "denied", detail: error ?? "invalid_pairing_code");
                    return Results.Json(new { error }, statusCode: StatusCodes.Status400BadRequest);
                }

                audit.Record("oauth", "pairing", "accepted", target: name, detail: "pairing code redeemed");
                return Results.Json(TokenPayload(tokens));
            });
        }
    }

    private static string StateSuffix(string? state)
        => string.IsNullOrEmpty(state) ? "" : "&state=" + WebUtility.UrlEncode(state);

    private static object TokenPayload(TokenResult tokens) => new
    {
        access_token = tokens.AccessToken,
        token_type = tokens.TokenType,
        expires_in = tokens.ExpiresIn,
        refresh_token = tokens.RefreshToken,
        scope = tokens.Scope
    };

    private static IResult TokenError(string error) => Results.Json(new
    {
        error,
        error_description = "the token request was refused"
    }, statusCode: StatusCodes.Status400BadRequest);

    private static async Task<System.Text.Json.JsonElement?> ReadJsonAsync(HttpRequest request)
    {
        try
        {
            using var document = await System.Text.Json.JsonDocument.ParseAsync(request.Body);
            return document.RootElement.Clone();
        }
        catch { return null; }
    }

    private static string ConsentPage(string clientName, string scope, string clientId, string redirectUri,
        string codeChallenge, string method, string state, string consentNonce)
    {
        static string H(string value) => WebUtility.HtmlEncode(value ?? "");
        var builder = new StringBuilder();
        builder.Append("""
            <!doctype html><html><head><meta charset="utf-8"><title>Authorize a client</title>
            <style>
              body{background:#0b1220;color:#e7eef9;font-family:Segoe UI,system-ui,sans-serif;margin:0;padding:48px}
              .card{max-width:560px;margin:0 auto;background:#111c2e;border:1px solid #1e3050;border-radius:10px;padding:28px}
              h1{font-size:18px;margin:0 0 4px} .muted{color:#8fa3bf;font-size:13px}
              .client{font-size:20px;font-weight:600;margin:18px 0 6px;color:#22d3ee}
              ul{color:#8fa3bf;font-size:13px;line-height:1.6}
              button{border:0;border-radius:6px;padding:10px 18px;font-size:14px;cursor:pointer;margin-right:10px}
              .approve{background:#22d3ee;color:#06121c;font-weight:600} .deny{background:#1e3050;color:#e7eef9}
            </style></head><body><div class="card">
            <h1>Instinct Direct Bridge X</h1>
            <div class="muted">A client is asking for permission to control this machine.</div>
            """);
        builder.Append("<div class=\"client\">").Append(H(clientName)).Append("</div>");
        builder.Append("<div class=\"muted\">Scope: ").Append(H(scope)).Append("</div>");
        builder.Append("<ul><li>Read and run commands as your Windows user</li><li>See your screens and windows</li>");
        builder.Append("<li>Act through the tools your permission profile allows</li><li>Every call is written to the audit journal</li></ul>");
        builder.Append("<form method=\"post\" action=\"/oauth/authorize\">");
        builder.Append("<input type=\"hidden\" name=\"client_id\" value=\"").Append(H(clientId)).Append("\">");
        builder.Append("<input type=\"hidden\" name=\"redirect_uri\" value=\"").Append(H(redirectUri)).Append("\">");
        builder.Append("<input type=\"hidden\" name=\"code_challenge\" value=\"").Append(H(codeChallenge)).Append("\">");
        builder.Append("<input type=\"hidden\" name=\"code_challenge_method\" value=\"").Append(H(method)).Append("\">");
        builder.Append("<input type=\"hidden\" name=\"scope\" value=\"").Append(H(scope)).Append("\">");
        builder.Append("<input type=\"hidden\" name=\"state\" value=\"").Append(H(state)).Append("\">");
        builder.Append("<input type=\"hidden\" name=\"consent\" value=\"").Append(H(consentNonce)).Append("\">");
        builder.Append("<button class=\"approve\" name=\"decision\" value=\"approve\">Allow</button>");
        builder.Append("<button class=\"deny\" name=\"decision\" value=\"deny\">Deny</button>");
        builder.Append("</form></div></body></html>");
        return builder.ToString();
    }

    private static string ErrorPage(string title, string detail)
    {
        static string H(string value) => WebUtility.HtmlEncode(value ?? "");
        return "<!doctype html><html><head><meta charset=\"utf-8\"><title>" + H(title) + "</title></head>" +
               "<body style=\"background:#0b1220;color:#e7eef9;font-family:Segoe UI,sans-serif;padding:48px\">" +
               "<h1 style=\"font-size:18px\">" + H(title) + "</h1><p style=\"color:#8fa3bf\">" + H(detail) + "</p></body></html>";
    }
}

/// <summary>Requires a valid bearer token on the MCP endpoint when OAuth is enabled.</summary>
public static class BearerAuth
{
    public static async Task InvokeAsync(HttpContext context, RequestDelegate next, BridgeOptions options,
        OAuthService oauth, AuditJournal audit, BridgeRuntime runtime)
    {
        if (!options.Security.RequireOAuth || !context.Request.Path.StartsWithSegments(options.Server.McpPath))
        {
            await next(context);
            return;
        }

        var header = context.Request.Headers.Authorization.ToString();
        var token = header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
        var validation = oauth.ValidateAccessToken(token);

        if (!validation.Valid)
        {
            audit.Record("oauth", "bearer_auth", "denied", detail: validation.Reason ?? "invalid token");
            var issuer = context.Request.Scheme + "://" + context.Request.Host;
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.WWWAuthenticate =
                "Bearer resource_metadata=\"" + issuer + "/.well-known/oauth-protected-resource\"";
            await context.Response.WriteAsJsonAsync(new
            {
                error = "invalid_token",
                error_description = validation.Reason ?? "a valid bearer token is required"
            });
            return;
        }

        await next(context);
    }
}
