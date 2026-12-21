using System.Diagnostics;
using Bridge.Core.Configuration;
using Bridge.Core.Data;
using Bridge.Core.Logging;
using Bridge.Mcp.Runtime;
using Bridge.Mcp.Runtime.Tunnels;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// The kill switch has to actually kill. These tests start a real child process through the real
/// TunnelService, then ask it to stop and check the process is gone and the state says so.
///
/// The child is a stand-in script, not cloudflared, so this proves the lifetime logic - spawn, parse,
/// kill, confirm - and not the tunnel protocol itself. The Windows-only half (the kill-on-close job
/// that covers a hard crash) cannot run here and is marked as needing Windows in the tool matrix.
/// </summary>
public sealed class TunnelKillSwitchTests : IDisposable
{
    private readonly string _directory;
    private readonly BridgeOptions _options;
    private readonly TunnelState _state = new();
    private readonly AuditJournal _audit;
    private readonly string _pidFile;

    public TunnelKillSwitchTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "bridge-tunnel-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_directory);

        var db = new BridgeDatabase(BridgePaths.DatabasePath(_directory));
        db.Migrate();
        _audit = new AuditJournal(db, NullLogger<AuditJournal>.Instance);

        _pidFile = Path.Combine(_directory, "child.pid");
        var client = Path.Combine(_directory, "cloudflared");
        File.WriteAllText(client, """
            #!/bin/sh
            echo $$ > "PIDFILE"
            echo "INF Requesting new quick Tunnel on trycloudflare.com..."
            echo "INF |  https://fake-test-abc123.trycloudflare.com  |"
            # Stay alive until killed, like the real client.
            while true; do sleep 1; done
            """.Replace("PIDFILE", _pidFile));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(client, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        _options = new BridgeOptions
        {
            DataDirectory = _directory,
            Tunnel = new TunnelOptions { ClientPath = client, StartTimeoutSeconds = 15 },
            Server = new ServerOptions { Port = 8899, RequireHttps = false }
        };
    }

    private TunnelService Service() => new(_options, _state, _audit, NullLogger<TunnelService>.Instance,
        new StubProvider(_options.Tunnel.ClientPath));

    private int ChildPid()
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (File.Exists(_pidFile))
            {
                var text = File.ReadAllText(_pidFile).Trim();
                if (int.TryParse(text, out var pid) && pid > 0) return pid;
            }
            Thread.Sleep(100);
        }
        throw new InvalidOperationException("the stand-in tunnel client never reported its pid");
    }

    private static bool IsAlive(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
    }

    [Fact]
    public async Task Stop_kills_the_client_and_says_so()
    {
        await using var service = Service();

        var started = await service.StartAsync(CancellationToken.None);
        Assert.True(started.Ok, started.Error);
        Assert.Equal("https://fake-test-abc123.trycloudflare.com", started.Url);
        Assert.True(_state.IsRunning);
        Assert.NotNull(_state.PublicUrl);

        var pid = ChildPid();
        Assert.True(IsAlive(pid), "the child should be running before the kill switch is used");

        var stopped = await service.StopAsync(CancellationToken.None);
        Assert.True(stopped.Ok, stopped.Error);

        Assert.False(_state.IsRunning);
        Assert.Null(_state.PublicUrl);
        Assert.False(IsAlive(pid), "the tunnel process must be gone, not merely forgotten");
    }

    [Fact]
    public async Task Starting_twice_keeps_one_client()
    {
        await using var service = Service();
        var first = await service.StartAsync(CancellationToken.None);
        Assert.True(first.Ok, first.Error);
        var pid = ChildPid();

        var second = await service.StartAsync(CancellationToken.None);
        Assert.True(second.Ok, second.Error);
        Assert.Equal(first.Url, second.Url);
        Assert.Equal(pid, ChildPid());

        var stopped = await service.StopAsync(CancellationToken.None);
        Assert.True(stopped.Ok, stopped.Error);
        Assert.False(IsAlive(pid));
    }

    [Fact]
    public async Task A_client_that_died_on_its_own_is_still_probed_where_it_last_was()
    {
        // The address a dead client leaves behind is the one that matters: with a fixed domain another
        // session on the same account could be serving it. StopAsync must probe the last published address
        // even though the running state no longer holds one.
        Directory.CreateDirectory(Path.Combine(_directory, "tunnel"));
        File.WriteAllText(Path.Combine(_directory, "tunnel", "last-url.txt"),
            "https://fake-test-abc123.trycloudflare.com");
        Assert.False(_state.IsRunning);

        await using var service = Service();
        var stopped = await service.StopAsync(CancellationToken.None);

        Assert.True(stopped.Ok, stopped.Error);
        var target = _audit.Tail(10).Select(e => e.Target).FirstOrDefault(t => t is not null && t.Contains("trycloudflare"));
        Assert.NotNull(target);
    }

    [Fact]
    public async Task Stopping_when_it_was_never_started_is_not_an_error()
    {
        await using var service = Service();
        var stopped = await service.StopAsync(CancellationToken.None);
        Assert.True(stopped.Ok, stopped.Error);
        Assert.False(_state.IsRunning);
    }

    [Fact]
    public async Task A_missing_client_is_reported_not_faked()
    {
        _options.Tunnel.ClientPath = Path.Combine(_directory, "does-not-exist");
        await using var service = Service();

        var started = await service.StartAsync(CancellationToken.None);
        Assert.False(started.Ok);
        Assert.Contains("was not found", started.Error);
        Assert.False(_state.IsRunning);
        Assert.False(service.ClientAvailable);
    }

    /// <summary>A provider whose client is the stand-in script: same lifetime logic, no network.</summary>
    private sealed class StubProvider : ITunnelProvider
    {
        private readonly string _client;
        public StubProvider(string client) => _client = client;

        public string Name => "stand-in";
        public bool IsConfigured => true;
        public string ConfigurationHint => "";
        public string? ResolveClient() => File.Exists(_client) ? _client : null;
        public string? WriteConfig(string configDirectory) => null;

        public System.Diagnostics.ProcessStartInfo BuildStartInfo(string client, string originUrl, string? configPath)
            => new(client, "tunnel --url " + originUrl)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

        public string? ParsePublicUrl(string line)
        {
            var index = line.IndexOf("https://", StringComparison.Ordinal);
            if (index < 0 || !line.Contains("trycloudflare.com", StringComparison.Ordinal)) return null;
            var end = index;
            while (end < line.Length && !char.IsWhiteSpace(line[end]) && line[end] != '|') end++;
            return line[index..end].Trim();
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); } catch { }
    }
}
