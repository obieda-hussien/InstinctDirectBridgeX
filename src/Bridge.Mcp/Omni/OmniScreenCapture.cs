using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bridge.Mcp.Omni;

/// <summary>
/// One screenshot of this machine's screen, taken only after the owner said yes to this one request.
///
/// The owner's decision is: a trusted partner may see the screen, once, when he approves that specific
/// capture. So this type does exactly one thing - capture - and the approval is checked before it is reached,
/// by the same gate a folder listing uses. Nothing here can type, click, or read a file: a picture of the
/// screen is the whole capability.
///
/// The picture is saved where the owner keeps his things, not streamed to the peer: the peer is told where it
/// is, and the file stays his.
/// </summary>
internal static class OmniScreenCapture
{
    /// <summary>The frame the sidecar sends when the approved capture has to happen. Matched by its tool name
    /// so a stray line on the pipe is not mistaken for a request to photograph the screen.</summary>
    public static bool LooksLikeCaptureFrame(string? line) =>
        line is not null
        && line.Contains("\"tool\":\"screen.capture\"", StringComparison.Ordinal)
        && line.Contains("\"id\":\"", StringComparison.Ordinal);

    /// <summary>Answers one capture frame. Never throws: a host that dies because a screen could not be
    /// photographed would take the bridge with it.</summary>
    public static string Handle(string line)
    {
        var id = ReadString(line, "id");
        try
        {
            // The platform is checked before anything is written: a refused capture should not leave a folder
            // behind that suggests a picture was taken.
            if (!OperatingSystem.IsWindows())
                return Reply(id, ok: false, error: "no_screen",
                    detail: "this machine has no Windows desktop to capture");
            var directory = ScreenshotsDirectory();
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "screen-" + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss") + ".bmp");
            var shot = CaptureWindows(path);
            if (shot is null)
                return Reply(id, ok: false, error: "no_screen",
                    detail: "the screen could not be read; there may be no interactive desktop");
            return Reply(id, ok: true, path: shot.Value.Path, bytes: shot.Value.Bytes,
                width: shot.Value.Width, height: shot.Value.Height);
        }
        catch (Exception failure)
        {
            return Reply(id, ok: false, error: "capture_failed", detail: failure.Message);
        }
    }

    /// <summary>Next to the inbox, in the folder the owner already knows: a picture he cannot find is a picture
    /// he cannot check.</summary>
    public static string ScreenshotsDirectory()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(local, "InstinctDirectBridgeX", "screenshots");
    }

    private static string Reply(string id, bool ok, string error = "", string detail = "",
        string path = "", long bytes = 0, int width = 0, int height = 0)
    {
        var reply = new JsonObject
        {
            ["id"] = id,
            ["kind"] = "reply",
            ["ok"] = ok
        };
        if (ok)
        {
            reply["path"] = path;
            reply["bytes"] = bytes;
            reply["width"] = width;
            reply["height"] = height;
        }
        else
        {
            reply["error"] = error;
            reply["detail"] = detail;
        }
        return reply.ToJsonString();
    }

    private static string ReadString(string json, string name)
    {
        try
        {
            return (JsonNode.Parse(json) as JsonObject)?[name]?.GetValue<string>() ?? "";
        }
        catch (Exception)
        {
            return "";
        }
    }

    [SupportedOSPlatform("windows")]
    private static (string Path, long Bytes, int Width, int Height)? CaptureWindows(string path)
    {
        const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77, SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;
        var x = Native.GetSystemMetrics(SM_XVIRTUALSCREEN);
        var y = Native.GetSystemMetrics(SM_YVIRTUALSCREEN);
        var width = Native.GetSystemMetrics(SM_CXVIRTUALSCREEN);
        var height = Native.GetSystemMetrics(SM_CYVIRTUALSCREEN);
        if (width <= 0 || height <= 0) return null;

        var screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        var memory = Native.CreateCompatibleDC(screen);
        IntPtr bitmap = IntPtr.Zero, previous = IntPtr.Zero;
        try
        {
            var info = new Native.BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<Native.BitmapInfoHeader>(),
                Width = width,
                // Negative height writes the rows top-down, so the file needs no flipping and the bytes can be
                // copied straight out of the DIB.
                Height = -height,
                Planes = 1,
                BitCount = 32,
                Compression = 0
            };
            var infoSize = Marshal.SizeOf<Native.BitmapInfoHeader>();
            var buffer = Marshal.AllocHGlobal(infoSize);
            try
            {
                Marshal.StructureToPtr(info, buffer, false);
                bitmap = Native.CreateDIBSection(memory, buffer, 0, out var bits, IntPtr.Zero, 0);
                if (bitmap == IntPtr.Zero || bits == IntPtr.Zero) return null;
                previous = Native.SelectObject(memory, bitmap);
                if (!Native.BitBlt(memory, 0, 0, width, height, screen, x, y, Native.SRCCOPY | Native.CAPTUREBLT))
                    return null;

                var stride = width * 4;
                var pixels = new byte[stride * height];
                Marshal.Copy(bits, pixels, 0, pixels.Length);

                using var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
                using var writer = new BinaryWriter(file);
                var headerSize = 14 + infoSize;
                writer.Write((byte)'B');
                writer.Write((byte)'M');
                writer.Write(headerSize + pixels.Length);
                writer.Write(0);
                writer.Write(headerSize);
                writer.Write(infoSize);
                writer.Write(width);
                writer.Write(-height);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(0);
                writer.Write(pixels.Length);
                writer.Write(0);
                writer.Write(0);
                writer.Write(0);
                writer.Write(0);
                writer.Write(pixels);
                writer.Flush();
                return (path, headerSize + pixels.Length, width, height);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        finally
        {
            if (previous != IntPtr.Zero) Native.SelectObject(memory, previous);
            if (bitmap != IntPtr.Zero) Native.DeleteObject(bitmap);
            Native.DeleteDC(memory);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    [SupportedOSPlatform("windows")]
    private static class Native
    {
        public const uint SRCCOPY = 0x00CC0020;
        public const uint CAPTUREBLT = 0x40000000;

        [StructLayout(LayoutKind.Sequential)]
        public struct BitmapInfoHeader
        {
            public uint Size;
            public int Width;
            public int Height;
            public ushort Planes;
            public ushort BitCount;
            public uint Compression;
            public uint SizeImage;
            public int XPelsPerMeter;
            public int YPelsPerMeter;
            public uint ClrUsed;
            public uint ClrImportant;
        }

        [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr window);
        [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr window, IntPtr dc);
        [DllImport("user32.dll")] public static extern int GetSystemMetrics(int index);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateCompatibleDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern bool DeleteDC(IntPtr dc);
        [DllImport("gdi32.dll")] public static extern IntPtr CreateDIBSection(IntPtr dc, IntPtr header, uint usage,
            out IntPtr bits, IntPtr section, uint offset);
        [DllImport("gdi32.dll")] public static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] public static extern bool BitBlt(IntPtr destination, int x, int y, int width,
            int height, IntPtr source, int sourceX, int sourceY, uint rop);
    }
}
