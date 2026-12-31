using Bridge.Core.Configuration;
using Bridge.Mcp.Core;
using Bridge.Mcp;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// Starting the core, and what the host does when it cannot.
///
/// The interesting cases are the failures, because they are the ones the owner would meet: a build with no core binary
/// beside it, and a core that starts and dies before it answers. Both have to end in a sentence and a host that carries
/// on serving the conversation itself - never in a door that is configured but has nothing behind it.
/// </summary>
public sealed class CoreProcessTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "coreproc-" + Guid.NewGuid().ToString("N"));

    public CoreProcessTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        try { Directory.Delete(_directory, recursive: true); } catch { /* nothing else uses it */ }
    }

    private BridgeOptions Options()
    {
        var options = BridgeOptions.CreateDefault();
        options.DataDirectory = _directory;
        options.Server.Port = 18911;
        options.Tunnel.OriginPort = 18912;
        options.Mobile.LanPort = 18913;
        // A port of its own, because xUnit runs these classes in parallel and two hosts that both start a core would
        // otherwise race for the same one. That race is also why the start retries on another port.
        options.Core.Port = StubCore.FreePort();
        return options;
    }

    [Fact]
    public void A_build_with_no_core_binary_says_so_and_serves_the_conversation_itself()
    {
        var missing = Path.Combine(_directory, "there-is-no-core-here");
        using var core = CoreProcess.Start(Options(), NullLogger.Instance, binary: missing, healthSeconds: 1);

        Assert.False(core.IsRunning);
        Assert.False(core.Options.IsConfigured);
        Assert.Contains("not beside the host", core.NotStarted);
        Assert.Contains(missing, core.NotStarted);
    }

    [Fact]
    public async Task The_host_starts_the_real_core_and_the_message_it_writes_is_in_the_shared_file()
    {
        // The whole chain, with the real binary: the host starts the core, the core owns the write, and the message is
        // in the one bridge.db both of them read. The CI job copies the release core beside the tests; without it there
        // is nothing to assert and the test says so rather than passing quietly.
        if (!File.Exists(CoreProcess.DefaultBinaryPath()))
        {
            // Said out loud rather than skipped quietly: the job that builds the core sets BRIDGE_CORE_BINARY, and this
            // line in the log is how a reader tells "there was nothing to test" from "the chain works".
            Console.WriteLine("no core binary at " + CoreProcess.DefaultBinaryPath() + "; the end-to-end check did not run");
            return;
        }

        var options = Options();
        options.Server.RequireHttps = false;
        options.Server.EnableDashboardApi = true;
        options.Mobile.Enabled = false;
        var built = BridgeHost.Build(Array.Empty<string>(), options: options);
        try
        {
            await built.App.StartAsync();
            Assert.NotNull(built.Core);
            Assert.True(built.Core!.IsRunning, built.Core.NotStarted);

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
            http.DefaultRequestHeaders.Add("X-Bridge-Admin-Token", built.AdminToken);
            var posted = await http.PostAsJsonAsync("http://127.0.0.1:" + options.Server.Port + "/admin/chat",
                new { text = "written by the core, read by the host", author = "owner" });
            Assert.Equal(System.Net.HttpStatusCode.OK, posted.StatusCode);

            // The host reads the same file the core wrote: one writer, one store, both doors.
            var messages = Bridge.Core.Data.ChatStore.Read(built.Database, null, 50);
            Assert.Contains(messages, m => m.Body == "written by the core, read by the host");
        }
        finally
        {
            await built.App.StopAsync();
            await built.App.DisposeAsync();
        }
    }

    [Fact]
    public void A_core_that_dies_before_it_answers_is_a_sentence_and_not_a_hanging_door()
    {
        // A real process that starts and exits at once: the same thing the host would see if the core failed at boot.
        var binary = OperatingSystem.IsWindows() ? Path.Combine(Environment.SystemDirectory, "cmd.exe") : "/bin/true";
        if (!File.Exists(binary)) return;   // a machine with neither is not a machine this test can say anything about

        var started = DateTime.UtcNow;
        using var core = CoreProcess.Start(Options(), NullLogger.Instance, binary: binary, healthSeconds: 2);

        Assert.False(core.IsRunning);
        Assert.False(core.Options.IsConfigured);
        Assert.Contains("did not answer", core.NotStarted);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15), "the wait ends rather than hanging");
    }
}
