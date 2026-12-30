using System.Net.Http;
using System.Text;
using System.Text.Json;
using Bridge.Core.Configuration;
using Bridge.Mcp.Runtime;

namespace Bridge.Server;

/// <summary>
/// The fourth shape of the registry: a command line, for a person or a script on this machine.
///
/// It is a client, not a back door. Every call it makes goes through the same HTTP door an agent uses - pair,
/// then /tools/call - so the profile, the confirmation gate, the audit journal and the refusal codes are the
/// ones everybody else gets. A CLI that could reach the tools without them would be the one place where the
/// rules do not apply, and the first thing anyone would use to get around them.
///
/// `--tools` and `--skill` read the catalog and need nothing running: they are how a person or an agent discovers
/// what this build can do before deciding to call anything.
/// </summary>
internal static class CliMode
{
    public static bool Wants(string[] args) =>
        args.Contains("--tools", StringComparer.OrdinalIgnoreCase)
        || args.Contains("--tool", StringComparer.OrdinalIgnoreCase)
        || args.Contains("--skill", StringComparer.OrdinalIgnoreCase);

    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Contains("--skill", StringComparer.OrdinalIgnoreCase)) return Skill(args);
        if (args.Contains("--tool", StringComparer.OrdinalIgnoreCase)) return await CallAsync(args);
        return List(args);
    }

    private static int List(string[] args)
    {
        var json = args.Contains("--json", StringComparer.OrdinalIgnoreCase);
        if (json)
        {
            Console.WriteLine(JsonSerializer.Serialize(ToolCatalog.All.Select(t => new
            {
                name = t.Name,
                title = t.Title,
                category = t.Category.ToString().ToLowerInvariant(),
                mutating = t.Mutating,
                elevation = t.RequiresElevation,
                description = t.Description
            }), new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }

        foreach (var group in ToolCatalog.All.GroupBy(t => t.Category))
        {
            Console.WriteLine();
            Console.WriteLine(group.Key.ToString().ToUpperInvariant());
            foreach (var tool in group.OrderBy(t => t.Name, StringComparer.Ordinal))
            {
                var marks = (tool.Mutating ? " *" : "  ") + (tool.RequiresElevation ? " ^" : " ");
                Console.WriteLine("  " + tool.Name.PadRight(32) + marks + " " + tool.Description);
            }
        }
        Console.WriteLine();
        Console.WriteLine("* changes something out there   ^ needs administrator rights");
        Console.WriteLine("Call one: InstinctBridgeX --tool bridge.status");
        return 0;
    }

    private static int Skill(string[] args)
    {
        Console.WriteLine(SkillText.Render());
        return 0;
    }

    private static async Task<int> CallAsync(string[] args)
    {
        var name = Value(args, "--tool");
        if (string.IsNullOrWhiteSpace(name))
        {
            Console.Error.WriteLine("--tool needs a tool name, for example --tool bridge.status");
            return 2;
        }

        var raw = Value(args, "--args") ?? "{}";
        JsonDocument arguments;
        try { arguments = JsonDocument.Parse(raw); }
        catch (JsonException error)
        {
            Console.Error.WriteLine("--args is not JSON: " + error.Message);
            return 2;
        }

        var data = Value(args, "--data") ?? BridgePaths.DefaultDataDirectory();
        var port = int.TryParse(Value(args, "--port"), out var parsed) ? parsed : 8787;
        var baseUrl = "http" + (args.Contains("--https", StringComparer.OrdinalIgnoreCase) ? "s" : "") + "://127.0.0.1:" + port;

        try
        {
            var token = await PairAsync(data, baseUrl);
            using var client = Client();
            var call = Request(baseUrl + "/tools/call", token,
                JsonSerializer.Serialize(new { tool = name, arguments = arguments.RootElement }));
            call.Headers.TryAddWithoutValidation("X-Bridge-Door", "cli");
            using var response = await client.SendAsync(call);
            var body = await response.Content.ReadAsStringAsync();
            Console.WriteLine(Pretty(body));
            // A refusal is not a crash: the bridge answered, and the answer is "no" with a reason. It still has
            // to reach the shell as a failure, or a script will treat it as done.
            using var document = JsonDocument.Parse(body);
            var ok = document.RootElement.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
            return ok ? 0 : 1;
        }
        catch (HttpRequestException error)
        {
            Console.Error.WriteLine("the bridge is not answering at " + baseUrl + ": " + error.Message);
            return 3;
        }
        catch (TaskCanceledException)
        {
            Console.Error.WriteLine("the bridge did not answer in time");
            return 3;
        }
    }

    /// <summary>
    /// Pairs this CLI the way any client pairs: with the admin token, which can mint a one-time code, and that
    /// code redeemed at /pair. The mint and the redemption are both journalled, so a call made from a shell is as
    /// traceable as one made by an agent.
    /// </summary>
    private static async Task<string> PairAsync(string dataDirectory, string baseUrl)
    {
        var adminToken = Bridge.Mcp.BridgeHost.EnsureAdminToken(dataDirectory);
        using var client = Client();

        var mint = Request(baseUrl + "/admin/pairing", adminToken, "{}", admin: true);
        using var minted = await client.SendAsync(mint);
        minted.EnsureSuccessStatusCode();
        using var mintedDocument = JsonDocument.Parse(await minted.Content.ReadAsStringAsync());
        var code = mintedDocument.RootElement.GetProperty("code").GetString();

        using var paired = await client.SendAsync(Request(baseUrl + "/pair", null,
            JsonSerializer.Serialize(new { code, client_name = "cli" })));
        paired.EnsureSuccessStatusCode();
        using var pairedDocument = JsonDocument.Parse(await paired.Content.ReadAsStringAsync());
        return pairedDocument.RootElement.GetProperty("access_token").GetString()!;
    }

    private static HttpClient Client() => new(new HttpClientHandler
    {
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true
    })
    { Timeout = TimeSpan.FromSeconds(120) };

    private static HttpRequestMessage Request(string url, string? token, string body, bool admin = false)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        if (!string.IsNullOrEmpty(token))
        {
            if (admin) request.Headers.TryAddWithoutValidation("X-Bridge-Admin-Token", token);
            else request.Headers.TryAddWithoutValidation("Authorization", "Bearer " + token);
        }
        return request;
    }

    private static string? Value(string[] args, string flag)
    {
        for (var i = 0; i < args.Length - 1; i++)
            if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase)) return args[i + 1];
        var inline = args.FirstOrDefault(a => a.StartsWith(flag + "=", StringComparison.OrdinalIgnoreCase));
        return inline?[(flag.Length + 1)..];
    }

    private static string Pretty(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return JsonSerializer.Serialize(document.RootElement, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (JsonException)
        {
            return json;
        }
    }
}
