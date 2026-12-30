using Bridge.Core.Configuration;
using Microsoft.AspNetCore.Http;
using Bridge.Mcp.Public;

namespace Bridge.Mcp.Security;

/// <summary>
/// The routes the tunnel origin answers. Anything arriving on that port is reachable from the internet,
/// so this list is the product's public surface and it is kept in one place where a test can see it: a
/// route added here without a test update is a route nobody decided to publish.
/// </summary>
public static class TunnelOriginAllowList
{
    /// <summary>The always-on routes. Every one of them is either token-gated or carries no secret.</summary>
    public static IReadOnlyList<string> Base(BridgeOptions options) => new[]
    {
        options.Server.McpPath,
        ToolCallEndpoint.Path,
        "/pair",
        "/health",
        "/oauth/token",
        "/.well-known/oauth-protected-resource",
        "/.well-known/oauth-authorization-server",
        InstallDocument.Path
    };

    /// <summary>Everything the tunnel origin answers right now, in the order it is checked.</summary>
    public static IReadOnlyList<string> Routes(BridgeOptions options)
    {
        var routes = new List<string>(Base(options));
        // The mobile page is the one route here that is off by default: it exists only when the owner
        // turned it on, and when it is off the path is not mounted and answers 404 like any other.
        // The OpenAI pair, only when the owner has published it. Off by default: the door exists for agents on
        // this machine, and reaching it from the internet is his decision.
        if (options.Security.PublishOpenAiDoor)
        {
            routes.Add(Public.OpenAiToolsEndpoint.ToolsPath);
            routes.Add(Public.OpenAiToolsEndpoint.CallPath);
        }

        if (options.Mobile.Enabled)
        {
            // The bare host, so the address a person is given (the tunnel's own host, not ".../m") answers
            // with a redirect to the page instead of a 404 that reads as "this is broken". It redirects
            // only; there is nothing at the root to serve and nothing to leak.
            routes.Add("/");
            routes.Add(MobilePage.Path);
        }
        return routes;
    }

    public static bool Allows(BridgeOptions options, PathString path)
    {
        foreach (var route in Routes(options))
            if (path.StartsWithSegments(route)) return true;
        return false;
    }
}
