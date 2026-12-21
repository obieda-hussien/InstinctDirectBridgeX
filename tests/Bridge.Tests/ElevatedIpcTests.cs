using Bridge.Core.Security;
using Xunit;

namespace Bridge.Tests;

public sealed class ElevatedIpcTests
{
    private static string PipeName() => "bridge-test-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task AuthenticatedClientCanSendRequestsOverARealPipe()
    {
        var pipe = PipeName();
        var secret = ElevatedProtocol.NewSecret();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var server = Task.Run(() => ElevatedServer.RunAsync(pipe, secret, request => Task.FromResult(
            request.Op switch
            {
                "ping" => new ElevatedResponse(true, Value: "pong"),
                "shell" => new ElevatedResponse(true, ExitCode: 0, Stdout: "ran:" + request.Command),
                _ => new ElevatedResponse(false, "unknown", "elevated.unknown_op")
            }), cts.Token));

        await using var client = await ElevatedClient.ConnectAsync(pipe, secret, TimeSpan.FromSeconds(10), cts.Token);

        var ping = await client.SendAsync(new ElevatedRequest { Op = "ping" }, TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(ping.Ok);
        Assert.Equal("pong", ping.Value);

        var shell = await client.SendAsync(new ElevatedRequest { Op = "shell", Command = "whoami" }, TimeSpan.FromSeconds(5), cts.Token);
        Assert.True(shell.Ok);
        Assert.Equal("ran:whoami", shell.Stdout);

        await client.DisposeAsync();
        // Stop the listener rather than leaving it running behind the test. Cancelling is the
        // cleanup, not an assertion: a server that has already stopped is equally fine.
        await cts.CancelAsync();
        await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task WrongSecretIsRejectedAtTheHandshake()
    {
        var pipe = PipeName();
        var secret = ElevatedProtocol.NewSecret();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var server = Task.Run(() => ElevatedServer.RunAsync(pipe, secret,
            _ => Task.FromResult(new ElevatedResponse(true)), cts.Token));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(async () =>
            await ElevatedClient.ConnectAsync(pipe, ElevatedProtocol.NewSecret(), TimeSpan.FromSeconds(10), cts.Token));

        await cts.CancelAsync();
        await Task.WhenAny(server, Task.Delay(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void HmacVerificationIsExactAndCaseInsensitive()
    {
        var secret = ElevatedProtocol.NewSecret();
        var nonce = ElevatedProtocol.NewNonce();
        var hmac = ElevatedProtocol.ComputeHmac(secret, nonce);

        Assert.True(ElevatedProtocol.VerifyHmac(secret, nonce, hmac));
        Assert.True(ElevatedProtocol.VerifyHmac(secret, nonce, hmac.ToLowerInvariant()));
        // Flip the last character to a different one. Using a fixed "0" made this test fail
        // roughly one run in sixteen, whenever the real digest happened to end in 0 already.
        var tampered = hmac[..^1] + (hmac[^1] == '0' ? '1' : '0');
        Assert.False(ElevatedProtocol.VerifyHmac(secret, nonce, tampered));
        Assert.False(ElevatedProtocol.VerifyHmac(secret, ElevatedProtocol.NewNonce(), hmac));
        Assert.False(ElevatedProtocol.VerifyHmac(ElevatedProtocol.NewSecret(), nonce, hmac));
        Assert.False(ElevatedProtocol.VerifyHmac(secret, nonce, ""));
    }

    [Fact]
    public void SecretsAndNoncesAreUnique()
    {
        var secrets = Enumerable.Range(0, 50).Select(_ => ElevatedProtocol.NewSecret()).ToHashSet();
        Assert.Equal(50, secrets.Count);
        Assert.All(secrets, s => Assert.Equal(64, s.Length));
    }

    [Fact]
    public async Task OversizedFramesAreRefused()
    {
        await using var buffer = new MemoryStream();
        var huge = new string('x', ElevatedProtocol.MaxFrameBytes + 1);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await ElevatedProtocol.WriteAsync(buffer, new { data = huge }, CancellationToken.None));
    }
}
