using System.Text.Json;
using Bridge.Engines;

namespace Bridge.Mcp.Runtime;

/// <summary>Every tool answers with the same JSON envelope so a client never has to guess the shape.</summary>
internal static class ToolResult
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = false };

    public static string Ok(object? payload) => JsonSerializer.Serialize(new { ok = true, data = payload }, Options);

    public static string Error(string code, string message, object? detail = null)
        => JsonSerializer.Serialize(new { ok = false, error = new { code, message, detail } }, Options);

    public static string Guard(Func<object?> body)
    {
        try { return Ok(body()); }
        catch (BridgeToolException ex) { return Error(ex.Code, ex.Message); }
        catch (Exception ex) { return Error("internal_error", ex.GetType().Name + ": " + ex.Message); }
    }

    public static async Task<string> GuardAsync(Func<Task<object?>> body)
    {
        try { return Ok(await body().ConfigureAwait(false)); }
        catch (BridgeToolException ex) { return Error(ex.Code, ex.Message); }
        catch (OperationCanceledException) { return Error("canceled", "the call was canceled or timed out"); }
        catch (Exception ex) { return Error("internal_error", ex.GetType().Name + ": " + ex.Message); }
    }
}
