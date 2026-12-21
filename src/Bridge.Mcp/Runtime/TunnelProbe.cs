using System.Net;

namespace Bridge.Mcp.Runtime;

/// <summary>What a request to the public address actually reached.</summary>
public enum ProbeOutcome
{
    /// <summary>The bridge itself answered with its own health payload. This is the only outcome that
    /// means the machine is reachable through that address.</summary>
    BridgeAnswered,

    /// <summary>Something answered, but it was not the bridge: ngrok's edge with an error page, or a
    /// plan/quota refusal. The machine is not reachable; the address is just not silent about it.</summary>
    EdgeRefused,

    /// <summary>Nothing answered at all.</summary>
    Unreachable
}

/// <summary>
/// The verdict of one probe, plus why. The distinction matters twice: the kill switch may only call a
/// stop confirmed when the bridge is not answering (an edge error page means the machine is already
/// unreachable, so the stop is confirmed), and a tunnel that is up while the address refuses at the
/// edge is a different problem from a tunnel that dropped - on the free plan it is usually the monthly
/// request or traffic ceiling, and the user needs to be told that rather than "the tunnel may have
/// dropped".
/// </summary>
public sealed record ProbeResult(ProbeOutcome Outcome, string? EdgeCode, string Detail)
{
    /// <summary>The machine is reachable through the public address. Only BridgeAnswered qualifies.</summary>
    public bool StillUp => Outcome == ProbeOutcome.BridgeAnswered;
}

public static class TunnelProbe
{
    /// <summary>ngrok's own error pages carry a code like ERR_NGROK_4004, which is the one piece of
    /// information that says "quota" rather than "broken".</summary>
    public static ProbeResult Classify(int statusCode, string? body)
    {
        var text = body ?? "";

        if (statusCode is >= 200 and < 300 && text.Contains("\"status\":\"ok\"", StringComparison.Ordinal))
            return new ProbeResult(ProbeOutcome.BridgeAnswered, null, "the bridge answered /health");

        var code = FindEdgeCode(text);
        if (code is not null)
            return new ProbeResult(ProbeOutcome.EdgeRefused, code,
                "the edge answered with " + code + " and the bridge did not answer");

        if (statusCode == (int)HttpStatusCode.TooManyRequests)
            return new ProbeResult(ProbeOutcome.EdgeRefused, null,
                "the edge answered 429 and the bridge did not answer");

        if (statusCode == (int)HttpStatusCode.PaymentRequired)
            return new ProbeResult(ProbeOutcome.EdgeRefused, null,
                "the edge answered 402 and the bridge did not answer");

        if (statusCode >= 500)
            return new ProbeResult(ProbeOutcome.Unreachable, null,
                "the address answered " + statusCode + " and nothing of ours came back");

        if (statusCode >= 300)
            return new ProbeResult(ProbeOutcome.EdgeRefused, null,
                "the address answered " + statusCode + " and the bridge did not answer");

        return new ProbeResult(ProbeOutcome.EdgeRefused, null,
            "something answered " + statusCode + " but it was not the bridge's health payload");
    }

    /// <summary>Pulls ERR_NGROK_xxxx out of an edge error page, or null when there is none.</summary>
    public static string? FindEdgeCode(string? body)
    {
        if (string.IsNullOrEmpty(body)) return null;
        var index = body.IndexOf("ERR_NGROK_", StringComparison.OrdinalIgnoreCase);
        if (index < 0) return null;
        var end = index;
        while (end < body.Length && (char.IsLetterOrDigit(body[end]) || body[end] == '_')) end++;
        var code = body[index..end];
        return code.Length > "ERR_NGROK_".Length ? code.ToUpperInvariant() : null;
    }
}
