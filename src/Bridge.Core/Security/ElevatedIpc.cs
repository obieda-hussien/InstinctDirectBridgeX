using System.Buffers.Binary;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>One request to the elevated helper.</summary>
public sealed record ElevatedRequest
{
    public string Op { get; init; } = "ping";
    public string? Command { get; init; }
    public string? Shell { get; init; }
    public string? WorkingDirectory { get; init; }
    public int? TimeoutSeconds { get; init; }
    public string? FileName { get; init; }
    public string? Arguments { get; init; }
    public string? Name { get; init; }
    public string? Value { get; init; }
}

public sealed record ElevatedResponse(
    bool Ok,
    string? Error = null,
    string? Code = null,
    int? ExitCode = null,
    string? Stdout = null,
    string? Stderr = null,
    int? Pid = null,
    bool TimedOut = false,
    string? Value = null);

/// <summary>
/// Framing and authentication for the parent-to-helper channel. Length-prefixed JSON frames over a
/// named pipe that only the current user, Administrators and SYSTEM may open. The helper proves it
/// holds the shared secret with an HMAC over a fresh nonce before it will accept any request, so a
/// process that merely guesses the pipe name still cannot drive it.
/// </summary>
public static class ElevatedProtocol
{
    public const int MaxFrameBytes = 8 * 1024 * 1024;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string NewSecret() => Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public static string NewNonce() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public static string ComputeHmac(string secret, string nonce)
        => Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(nonce)));

    public static bool VerifyHmac(string secret, string nonce, string provided)
    {
        if (string.IsNullOrWhiteSpace(provided)) return false;
        var expected = ComputeHmac(secret, nonce);
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected.ToLowerInvariant()),
            Encoding.UTF8.GetBytes(provided.ToLowerInvariant()));
    }

    public static async Task WriteAsync(Stream stream, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(payload, Options);
        if (json.Length > MaxFrameBytes)
            throw new InvalidOperationException("frame too large: " + json.Length + " bytes");

        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, json.Length);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(json, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public static async Task<JsonDocument?> ReadAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, ct).ConfigureAwait(false)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrameBytes) return null;

        var buffer = new byte[length];
        if (!await ReadExactAsync(stream, buffer, ct).ConfigureAwait(false)) return null;
        return JsonDocument.Parse(buffer);
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read, buffer.Length - read), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>Creates the server end of the pipe. On Windows the pipe is locked to the owner, Administrators and SYSTEM.</summary>
    public static NamedPipeServerStream CreateServerPipe(string pipeName)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new PipeSecurity();
            var owner = WindowsIdentity.GetCurrent().User;
            if (owner is not null)
                security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));
            security.AddAccessRule(new PipeAccessRule(
                new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                PipeAccessRights.FullControl, AccessControlType.Allow));

            return NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 64 * 1024, 64 * 1024, security);
        }

        return new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
    }
}

/// <summary>Runs inside the elevated helper: accepts one authenticated client, then serves requests until it closes.</summary>
public static class ElevatedServer
{
    public static async Task RunAsync(string pipeName, string secret, Func<ElevatedRequest, Task<ElevatedResponse>> handler,
        CancellationToken ct)
    {
        await using var pipe = ElevatedProtocol.CreateServerPipe(pipeName);
        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);

        using var auth = await ElevatedProtocol.ReadAsync(pipe, ct).ConfigureAwait(false);
        if (auth is null)
        {
            await ElevatedProtocol.WriteAsync(pipe, new ElevatedResponse(false, "no handshake", "elevated.no_handshake"), ct).ConfigureAwait(false);
            return;
        }

        var root = auth.RootElement;
        var op = root.TryGetProperty("op", out var opElement) ? opElement.GetString() : null;
        var nonce = root.TryGetProperty("nonce", out var nonceElement) ? nonceElement.GetString() : null;
        var hmac = root.TryGetProperty("hmac", out var hmacElement) ? hmacElement.GetString() : null;

        if (!string.Equals(op, "auth", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(nonce) ||
            !ElevatedProtocol.VerifyHmac(secret, nonce!, hmac ?? ""))
        {
            await ElevatedProtocol.WriteAsync(pipe, new ElevatedResponse(false, "authentication failed", "elevated.auth_failed"), ct).ConfigureAwait(false);
            return;
        }

        await ElevatedProtocol.WriteAsync(pipe, new ElevatedResponse(true, Value: "authenticated"), ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested)
        {
            using var frame = await ElevatedProtocol.ReadAsync(pipe, ct).ConfigureAwait(false);
            if (frame is null) return;

            ElevatedRequest request;
            try
            {
                request = frame.RootElement.Deserialize<ElevatedRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? new ElevatedRequest();
            }
            catch
            {
                await ElevatedProtocol.WriteAsync(pipe, new ElevatedResponse(false, "malformed request", "elevated.bad_request"), ct).ConfigureAwait(false);
                continue;
            }

            if (string.Equals(request.Op, "shutdown", StringComparison.OrdinalIgnoreCase))
            {
                await ElevatedProtocol.WriteAsync(pipe, new ElevatedResponse(true, Value: "bye"), ct).ConfigureAwait(false);
                return;
            }

            ElevatedResponse response;
            try
            {
                response = await handler(request).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                response = new ElevatedResponse(false, ex.Message, "elevated.handler_failed");
            }

            await ElevatedProtocol.WriteAsync(pipe, response, ct).ConfigureAwait(false);
        }
    }
}

/// <summary>Parent side: connects to the helper, proves the shared secret, then sends requests.</summary>
public sealed class ElevatedClient : IAsyncDisposable
{
    private readonly NamedPipeClientStream _pipe;
    private readonly string _secret;

    private ElevatedClient(NamedPipeClientStream pipe, string secret)
    {
        _pipe = pipe;
        _secret = secret;
    }

    public static async Task<ElevatedClient> ConnectAsync(string pipeName, string secret, TimeSpan timeout, CancellationToken ct)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await pipe.ConnectAsync((int)Math.Max(500, timeout.TotalMilliseconds), timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new TimeoutException("could not reach the elevated helper within " + timeout.TotalSeconds + "s: " + ex.Message);
        }

        var client = new ElevatedClient(pipe, secret);
        var nonce = ElevatedProtocol.NewNonce();
        await ElevatedProtocol.WriteAsync(pipe, new { op = "auth", nonce, hmac = ElevatedProtocol.ComputeHmac(secret, nonce) }, timeoutCts.Token).ConfigureAwait(false);

        using var reply = await ElevatedProtocol.ReadAsync(pipe, timeoutCts.Token).ConfigureAwait(false);
        if (reply is null || !reply.RootElement.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw new UnauthorizedAccessException("the elevated helper rejected the handshake");
        }

        return client;
    }

    public async Task<ElevatedResponse> SendAsync(ElevatedRequest request, TimeSpan timeout, CancellationToken ct)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        await ElevatedProtocol.WriteAsync(_pipe, request, timeoutCts.Token).ConfigureAwait(false);

        using var reply = await ElevatedProtocol.ReadAsync(_pipe, timeoutCts.Token).ConfigureAwait(false);
        if (reply is null) throw new IOException("the elevated helper closed the pipe");

        return reply.RootElement.Deserialize<ElevatedResponse>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
               ?? new ElevatedResponse(false, "empty reply", "elevated.empty_reply");
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await ElevatedProtocol.WriteAsync(_pipe, new { op = "shutdown" }, CancellationToken.None).ConfigureAwait(false);
        }
        catch { }
        await _pipe.DisposeAsync().ConfigureAwait(false);
    }
}
