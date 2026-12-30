using System.Text.Json;
using Bridge.Mcp.Browser;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Registering the browser half is what makes "Load unpacked" the only step the owner has to take: the manifest
/// names the executable, the registry names the manifest, and the manifest allows exactly one extension. These
/// tests check the file that Chrome reads, because a manifest that is merely plausible is a browser that says
/// nothing about why the card stays grey.
/// </summary>
public class BrowserHostRegistrationTests : IDisposable
{
    private readonly string _install = Path.Combine(Path.GetTempPath(), "hostreg-" + Guid.NewGuid().ToString("N"));

    public BrowserHostRegistrationTests() => Directory.CreateDirectory(_install);

    public void Dispose()
    {
        try { Directory.Delete(_install, recursive: true); } catch { /* nothing else uses it */ }
    }

    [Fact]
    public void The_manifest_names_the_executable_the_stdio_transport_and_one_origin()
    {
        var json = BrowserHostRegistration.ManifestJson(@"C:\Users\me\AppData\Local\InstinctDirectBridgeX\InstinctBridgeX.exe",
            "ablgppelbcfiifpojojggmkcpcdohjcn");
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal("com.instinct.bridge", root.GetProperty("name").GetString());
        Assert.Equal("stdio", root.GetProperty("type").GetString());
        Assert.EndsWith("InstinctBridgeX.exe", root.GetProperty("path").GetString());
        var origins = root.GetProperty("allowed_origins").EnumerateArray().Select(o => o.GetString()).ToArray();
        Assert.Single(origins);                                    // a second origin is a second extension
        Assert.Equal("chrome-extension://ablgppelbcfiifpojojggmkcpcdohjcn/", origins[0]);
    }

    [Fact]
    public void Register_writes_the_manifest_where_the_registry_will_point()
    {
        var written = BrowserHostRegistration.Register(_install, Path.Combine(_install, "InstinctBridgeX.exe"));

        var manifest = BrowserHostRegistration.ManifestPath(_install);
        Assert.True(File.Exists(manifest));
        Assert.Contains(manifest, written);
        Assert.Contains("InstinctBridgeX.exe", File.ReadAllText(manifest));
    }

    [Fact]
    public void The_extension_id_comes_from_the_installed_copy_and_falls_back_to_the_pinned_one()
    {
        Assert.Equal(BrowserHostRegistration.FallbackExtensionId, BrowserHostRegistration.ExtensionId(_install));

        Directory.CreateDirectory(Path.Combine(_install, "browser-extension"));
        File.WriteAllText(Path.Combine(_install, "browser-extension", "ID.txt"), "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\n");
        Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", BrowserHostRegistration.ExtensionId(_install));

        // A file that is not an id must not become one: a wrong id is a host Chrome refuses to start, and the
        // owner would see a grey card with nothing to act on.
        File.WriteAllText(Path.Combine(_install, "browser-extension", "ID.txt"), "not an id");
        Assert.Equal(BrowserHostRegistration.FallbackExtensionId, BrowserHostRegistration.ExtensionId(_install));
    }

    [Fact]
    public void Chrome_and_Edge_and_Chromium_each_get_a_key()
    {
        Assert.Equal(3, BrowserHostRegistration.BrowserKeys.Count);
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Google\Chrome\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Microsoft\Edge\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Chromium\"));
        Assert.All(BrowserHostRegistration.BrowserKeys, k => Assert.EndsWith(BrowserHostRegistration.HostName, k));
    }

    [Fact]
    public void Unregister_removes_the_manifest_and_does_not_mind_doing_it_twice()
    {
        BrowserHostRegistration.Register(_install, Path.Combine(_install, "InstinctBridgeX.exe"));
        var manifest = BrowserHostRegistration.ManifestPath(_install);

        BrowserHostRegistration.Unregister(_install);
        Assert.False(File.Exists(manifest));

        var again = BrowserHostRegistration.Unregister(_install);   // an uninstall after a failed install
        Assert.DoesNotContain(manifest, again);
    }
}
