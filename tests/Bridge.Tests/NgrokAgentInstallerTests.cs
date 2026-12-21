using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Bridge.Mcp.Runtime.Tunnels;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The agent download is the one place this product fetches a third-party executable, so its refusal
/// path is tested: a file that does not match the published hash must be deleted and reported, never
/// installed, and a matching one must land exactly where the provider looks for it.
/// </summary>
public sealed class NgrokAgentInstallerTests : IDisposable
{
    private readonly string _directory;

    public NgrokAgentInstallerTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-agent-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly byte[] _payload;
        public StubHandler(byte[] payload) => _payload = payload;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) });
    }

    private static byte[] ZipWithAgent(string content)
    {
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry("ngrok.exe");
            using var stream = entry.Open();
            var bytes = System.Text.Encoding.UTF8.GetBytes(content);
            stream.Write(bytes, 0, bytes.Length);
        }
        return memory.ToArray();
    }

    [Fact]
    public async Task A_file_that_does_not_match_the_published_hash_is_refused_and_deleted()
    {
        var payload = ZipWithAgent("not the real agent");
        using var client = new HttpClient(new StubHandler(payload));

        var result = await NgrokAgentInstaller.InstallAsync(_directory, client, "https://example.invalid/ngrok.zip",
            new string('a', 64), CancellationToken.None);

        Assert.False(result.Ok);
        Assert.Contains("did not match", result.Error);
        Assert.False(File.Exists(NgrokAgentInstaller.TargetPath(_directory)), "a refused download must not be installed");
        Assert.False(File.Exists(NgrokAgentInstaller.TargetPath(_directory) + ".download"), "the refused file must be deleted");
    }

    [Fact]
    public async Task A_matching_file_is_installed_where_the_provider_looks()
    {
        var payload = ZipWithAgent("a stand-in agent");
        var expected = Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant();
        using var client = new HttpClient(new StubHandler(payload));

        var result = await NgrokAgentInstaller.InstallAsync(_directory, client, "https://example.invalid/ngrok.zip",
            expected, CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        Assert.True(File.Exists(NgrokAgentInstaller.TargetPath(_directory)));
        Assert.Equal("a stand-in agent", File.ReadAllText(NgrokAgentInstaller.TargetPath(_directory)));
    }

    [Fact]
    public void The_pin_is_a_full_sha256_and_a_versioned_url()
    {
        Assert.Equal(64, NgrokAgentInstaller.PinnedSha256.Length);
        Assert.Contains(NgrokAgentInstaller.PinnedVersion, NgrokAgentInstaller.PinnedUrl);
        Assert.StartsWith("https://bin.ngrok.com/", NgrokAgentInstaller.PinnedUrl);
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }
}
