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
        var result = BrowserHostRegistration.Register(_install, Path.Combine(_install, "InstinctBridgeX.exe"));

        var manifest = BrowserHostRegistration.ManifestPath(_install);
        Assert.Equal(manifest, result.Manifest);
        Assert.True(File.Exists(manifest));
        Assert.Contains("InstinctBridgeX.exe", File.ReadAllText(manifest));
        // Every key it reports writing is one it read back: a write that did nothing used to be reported as a
        // write, which is how an install could leave a browser with no key and nobody the wiser.
        Assert.Empty(result.Failed);
    }

    [Fact]
    public void Register_leaves_a_receipt_that_says_what_it_registered()
    {
        var result = BrowserHostRegistration.Register(_install, Path.Combine(_install, "InstinctBridgeX.exe"));

        Assert.True(File.Exists(result.Receipt));
        var receipt = File.ReadAllText(result.Receipt);
        Assert.Contains("manifest " + result.Manifest, receipt);
        Assert.Contains("InstinctBridgeX.exe", receipt);
        Assert.Contains("extension " + BrowserHostRegistration.FallbackExtensionId, receipt);
    }

    [Fact]
    public void Inspect_says_which_piece_a_browser_would_find_missing()
    {
        // Nothing installed yet: no manifest, so no browser can start a host, and the report says so rather than
        // leaving the person with a grey card and an installed extension.
        var missing = BrowserHostRegistration.Inspect(_install);
        Assert.False(missing.Healthy);
        Assert.Contains(missing.Lines, line => line.Contains("(missing)"));

        BrowserHostRegistration.Register(_install, Path.Combine(_install, "InstinctBridgeX.exe"));
        var registered = BrowserHostRegistration.Inspect(_install);
        Assert.Contains(registered.Lines, line => line.Contains("  path     " + Path.Combine(_install, "InstinctBridgeX.exe") + " (missing)"));
        Assert.Contains(registered.Lines, line => line.Contains("chrome-extension://" + BrowserHostRegistration.FallbackExtensionId + "/"));
        // The executable is not there in this test, so the report is unhealthy for the honest reason - and that is
        // the difference between a check that reads a file and one that reads the thing the browser will start.
        Assert.False(registered.Healthy);

        File.WriteAllText(Path.Combine(_install, "InstinctBridgeX.exe"), "");
        var complete = BrowserHostRegistration.Inspect(_install);
        Assert.DoesNotContain(complete.Lines, line => line.Contains("  path     ") && line.Contains("(missing)"));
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
    public void Every_browser_that_can_run_the_extension_gets_a_key_including_the_release_channels()
    {
        // A browser reads the key under its own name only. Chrome Beta finds nothing under "Google\Chrome", and
        // the symptom on the machine is exactly the symptom of no install at all: the extension cannot start the
        // host and says nothing about why.
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Google\Chrome\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Google\Chrome Beta\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Google\Chrome Dev\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Google\Chrome SxS\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Microsoft\Edge\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Microsoft\Edge Beta\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"Chromium\"));
        Assert.Contains(BrowserHostRegistration.BrowserKeys, k => k.Contains(@"BraveSoftware\Brave-Browser\"));
        Assert.All(BrowserHostRegistration.BrowserKeys, k => Assert.EndsWith(BrowserHostRegistration.HostName, k));
        Assert.All(BrowserHostRegistration.BrowserKeys, k => Assert.Contains(@"\NativeMessagingHosts\", k));
        Assert.Equal(BrowserHostRegistration.BrowserKeys.Count, BrowserHostRegistration.BrowserKeys.Distinct().Count());
    }

    [Fact]
    public void Unregister_removes_the_manifest_and_does_not_mind_doing_it_twice()
    {
        BrowserHostRegistration.Register(_install, Path.Combine(_install, "InstinctBridgeX.exe"));
        var manifest = BrowserHostRegistration.ManifestPath(_install);

        var receipt = BrowserHostRegistration.ReceiptPath(_install);
        Assert.True(File.Exists(receipt));

        BrowserHostRegistration.Unregister(_install);
        Assert.False(File.Exists(manifest));
        Assert.False(File.Exists(receipt));

        var again = BrowserHostRegistration.Unregister(_install);   // an uninstall after a failed install
        Assert.DoesNotContain(manifest, again);
    }
}
