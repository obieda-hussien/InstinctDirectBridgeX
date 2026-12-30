using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Bridge.Mcp.Browser;

/// <summary>
/// Chrome's native messaging framing: a 32-bit length in native byte order, then that many bytes of UTF-8 JSON.
///
/// It is a tiny protocol with one rule that matters - the length is the contract, and nothing else is. A frame
/// that claims more than the cap is not read at all, because the alternative is a process that can be told to
/// allocate whatever a caller likes.
/// </summary>
public static class NativeMessaging
{
    /// <summary>What a page's text, or a list of tabs, can reasonably be. Chrome's own limit is 1 MB per
    /// message from the extension; this is the bridge's own ceiling on what it will read.</summary>
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    /// <summary>Reads one message. Null means the stream ended, which is how Chrome says goodbye.</summary>
    public static JsonDocument? Read(Stream input)
    {
        var header = new byte[4];
        if (!ReadExactly(input, header, header.Length)) return null;
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxMessageBytes) return null;
        var body = new byte[length];
        if (!ReadExactly(input, body, length)) return null;
        return JsonDocument.Parse(body);
    }

    /// <summary>Writes one message and flushes it: a reply that sits in a buffer is a request that hangs.</summary>
    public static void Write(Stream output, object message)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(message);
        if (body.Length > MaxMessageBytes)
            throw new InvalidOperationException("the reply is larger than a native message may be (" + body.Length + " bytes)");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, body.Length);
        output.Write(header, 0, header.Length);
        output.Write(body, 0, body.Length);
        output.Flush();
    }

    /// <summary>Reads until the buffer is full or the stream ends. A short read on a pipe is normal.</summary>
    private static bool ReadExactly(Stream input, byte[] buffer, int count)
    {
        var read = 0;
        while (read < count)
        {
            var got = input.Read(buffer, read, count - read);
            if (got <= 0) return false;
            read += got;
        }
        return true;
    }

    /// <summary>The reply shape the extension expects, in one place so it cannot drift.</summary>
    public static object Ok(object? data) => new { ok = true, data };

    public static object Error(string message) => new { ok = false, error = message };
}
