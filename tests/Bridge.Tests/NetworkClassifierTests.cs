using System.Net;
using Bridge.Engines;
using Xunit;

namespace Bridge.Tests;

public sealed class NetworkClassifierTests
{
    private static readonly List<string> NoNotes = new();

    [Fact]
    public void NoGatewayAndNoPublicAddressIsOffline()
    {
        var result = NetworkClassifier.Classify(false, null, null, false, NoNotes);
        Assert.Equal(NetworkClassification.Offline, result.Classification);
        Assert.Equal("high", result.Confidence);
    }

    [Fact]
    public void GatewayWithoutAPublicProbeIsPrivateOnly()
    {
        var result = NetworkClassifier.Classify(true, null, null, false, new List<string> { "IPv4 probe failed" });
        Assert.Equal(NetworkClassification.PrivateOnly, result.Classification);
        Assert.Contains("IPv4 probe failed", result.Explanation);
    }

    [Theory]
    [InlineData("100.64.0.1")]
    [InlineData("100.100.100.100")]
    [InlineData("100.127.255.254")]
    public void SharedAddressSpaceIsClassifiedAsCgnat(string address)
    {
        var result = NetworkClassifier.Classify(true, address, null, false, NoNotes);
        Assert.Equal(NetworkClassification.Cgnat, result.Classification);
        Assert.Contains("100.64.0.0/10", result.Explanation);
    }

    [Fact]
    public void PrivateAddressReportedAsPublicMeansNoRealEgress()
    {
        var result = NetworkClassifier.Classify(true, "192.168.1.10", null, false, NoNotes);
        Assert.Equal(NetworkClassification.PrivateOnly, result.Classification);
    }

    [Fact]
    public void RouterHoldingAPublicAddressIsDirect()
    {
        var result = NetworkClassifier.Classify(true, "203.0.113.7", "203.0.113.7", false, NoNotes);
        Assert.Equal(NetworkClassification.PublicDirect, result.Classification);
    }

    [Fact]
    public void RouterWithAPrivateWanAddressIsDoubleNat()
    {
        var result = NetworkClassifier.Classify(true, "203.0.113.7", "192.168.100.1", false, NoNotes);
        Assert.Equal(NetworkClassification.DoubleNat, result.Classification);
        Assert.Contains("192.168.100.1", result.Explanation);
    }

    [Fact]
    public void RouterWithASharedWanAddressIsAlsoDoubleNat()
    {
        var result = NetworkClassifier.Classify(true, "203.0.113.7", "100.72.1.1", false, NoNotes);
        Assert.Equal(NetworkClassification.DoubleNat, result.Classification);
    }

    [Fact]
    public void DifferentPublicAddressesMeanLayeredNat()
    {
        var result = NetworkClassifier.Classify(true, "203.0.113.7", "198.51.100.9", false, NoNotes);
        Assert.Equal(NetworkClassification.DoubleNat, result.Classification);
        Assert.Equal("medium", result.Confidence);
    }

    [Fact]
    public void WithoutUpnpInformationTheAnswerStaysHonest()
    {
        var result = NetworkClassifier.Classify(true, "203.0.113.7", null, false, NoNotes);
        Assert.Equal(NetworkClassification.Unknown, result.Classification);
        Assert.Equal("low", result.Confidence);
        Assert.Contains("could not be read", result.Explanation);
    }

    [Fact]
    public void GlobalIPv6IsMentionedWhenUpnpIsSilent()
    {
        var result = NetworkClassifier.Classify(true, "203.0.113.7", null, true, NoNotes);
        Assert.Contains("IPv6", result.Explanation);
    }

    [Theory]
    [InlineData("10.0.0.1", true)]
    [InlineData("172.16.5.4", true)]
    [InlineData("172.32.5.4", false)]
    [InlineData("192.168.0.1", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("8.8.8.8", false)]
    public void PrivateRangeDetectionIsCorrect(string address, bool expected)
        => Assert.Equal(expected, NetworkClassifier.IsPrivate(IPAddress.Parse(address)));

    [Theory]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.64.0.0", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("100.128.0.0", false)]
    public void CgnatRangeBoundariesAreExact(string address, bool expected)
        => Assert.Equal(expected, NetworkClassifier.IsCgnat(IPAddress.Parse(address)));

    [Theory]
    [InlineData("2a00:1450:4009:81f::200e", true)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::1", false)]
    public void GlobalIPv6DetectionIsCorrect(string address, bool expected)
        => Assert.Equal(expected, NetworkClassifier.IsGlobalIPv6(IPAddress.Parse(address)));
}
