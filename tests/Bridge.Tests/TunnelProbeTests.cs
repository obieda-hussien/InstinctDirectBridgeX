using Bridge.Core;
using Bridge.Mcp.Runtime;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The probe verdict decides two things that must not be confused: whether a stop is confirmed, and
/// whether "the address refuses" means the tunnel dropped or the plan ceiling was hit. These are the
/// cases the free plan produces, checked without spending a request of it.
/// </summary>
public class TunnelProbeTests
{
    [Fact]
    public void TheBridgeAnsweringIsTheOnlyThingThatCountsAsUp()
    {
        var result = TunnelProbe.Classify(200, "{\"status\":\"ok\"}");
        Assert.Equal(ProbeOutcome.BridgeAnswered, result.Outcome);
        Assert.True(result.StillUp);
    }

    [Fact]
    public void AnEdgeErrorPageIsARefusalNotAnAnswer()
    {
        var page = "<html><body><h1>ERR_NGROK_4004</h1><p>Your account is out of credit.</p></body></html>";
        var result = TunnelProbe.Classify(200, page);

        Assert.Equal(ProbeOutcome.EdgeRefused, result.Outcome);
        Assert.Equal("ERR_NGROK_4004", result.EdgeCode);
        Assert.False(result.StillUp);
    }

    [Fact]
    public void AnExhaustedPlanLooksLikeA429FromTheEdge()
    {
        var result = TunnelProbe.Classify(429, "rate limited");
        Assert.Equal(ProbeOutcome.EdgeRefused, result.Outcome);
        Assert.False(result.StillUp);
    }

    [Fact]
    public void A402IsARefusalToo()
    {
        var result = TunnelProbe.Classify(402, "payment required");
        Assert.Equal(ProbeOutcome.EdgeRefused, result.Outcome);
        Assert.False(result.StillUp);
    }

    [Fact]
    public void AServerErrorMeansNothingOfOursAnswered()
    {
        var result = TunnelProbe.Classify(502, "bad gateway");
        Assert.Equal(ProbeOutcome.Unreachable, result.Outcome);
        Assert.False(result.StillUp);
    }

    [Fact]
    public void ABrowserInterstitialIsNotTheBridge()
    {
        var result = TunnelProbe.Classify(200, "<html>You are about to visit a tunnel</html>");
        Assert.Equal(ProbeOutcome.EdgeRefused, result.Outcome);
        Assert.False(result.StillUp);
    }

    [Fact]
    public void TheEdgeCodeIsExtractedAndNormalised()
    {
        Assert.Equal("ERR_NGROK_3200", TunnelProbe.FindEdgeCode("...err_ngrok_3200..."));
        Assert.Null(TunnelProbe.FindEdgeCode("nothing here"));
        Assert.Null(TunnelProbe.FindEdgeCode(null));
        Assert.Null(TunnelProbe.FindEdgeCode("ERR_NGROK_"));
    }
}

/// <summary>
/// The AGENT card's two sentences, asserted without a Windows desktop. The defect this locks down:
/// the card told every user to download the agent whether or not it was already installed, and the
/// only way anyone noticed was a screenshot from a machine that had the agent - which no build machine
/// does.
/// </summary>
public class TunnelAgentCopyTests
{
    [Fact]
    public void WithoutTheAgentTheCardExplainsTheDownload()
    {
        var text = TunnelAgentCopy.For(clientFound: false, path: "/data/agents/ngrok.exe");
        Assert.Equal(TunnelAgentCopy.Missing, text);
        Assert.Contains("not bundled", text);
        Assert.DoesNotContain("is installed", text);
    }

    [Fact]
    public void WithTheAgentTheCardSaysWhereItIs()
    {
        var text = TunnelAgentCopy.For(clientFound: true, path: "C:\\Users\\x\\AppData\\Local\\InstinctBridgeX\\agents\\ngrok.exe");
        Assert.Contains("is installed at", text);
        Assert.Contains("agents\\ngrok.exe", text);
        Assert.DoesNotContain("not bundled", text);
        Assert.DoesNotContain("download it from ngrok's own", text);
    }

    [Fact]
    public void WithTheAgentButNoKnownPathTheCardStillSaysInstalled()
    {
        var text = TunnelAgentCopy.For(clientFound: true, path: "   ");
        Assert.Equal(TunnelAgentCopy.InstalledUnknownPath, text);
        Assert.DoesNotContain("not bundled", text);
    }
}
