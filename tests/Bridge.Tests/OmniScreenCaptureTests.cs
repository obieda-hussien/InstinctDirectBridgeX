using Bridge.Mcp.Omni;
using Xunit;

namespace Bridge.Tests;

/// <summary>
/// A screenshot is the one capability that shows the owner's screen to someone else, so the parts worth
/// pinning are the ones that decide whether it happens at all: which frames count as a capture request, and
/// that a machine with no desktop answers instead of failing.
/// </summary>
public class OmniScreenCaptureTests
{
    [Fact]
    public void Only_a_capture_frame_is_a_capture_frame()
    {
        Assert.True(OmniScreenCapture.LooksLikeCaptureFrame("{\"kind\":\"transfer\",\"id\":\"x1\",\"tool\":\"screen.capture\"}"));
        Assert.False(OmniScreenCapture.LooksLikeCaptureFrame("{\"kind\":\"transfer\",\"id\":\"x1\",\"op\":\"open\"}"));
        Assert.False(OmniScreenCapture.LooksLikeCaptureFrame("{\"tool\":\"screen.capture\"}"));
        Assert.False(OmniScreenCapture.LooksLikeCaptureFrame(null));
        // A transfer frame that merely mentions the word is not a capture.
        Assert.False(OmniScreenCapture.LooksLikeCaptureFrame("{\"kind\":\"transfer\",\"id\":\"x1\",\"tool\":\"files\",\"fileName\":\"screen.capture.txt\"}"));
    }

    [Fact]
    public void A_capture_answer_keeps_the_request_id()
    {
        var reply = OmniScreenCapture.Handle("{\"kind\":\"transfer\",\"id\":\"x7\",\"tool\":\"screen.capture\"}");
        Assert.Contains("\"id\":\"x7\"", reply);
        // On a machine with no Windows desktop the answer is a clean refusal, never an exception and never a
        // file: the peer is told why, and the host keeps running.
        if (!OperatingSystem.IsWindows())
        {
            Assert.Contains("\"ok\":false", reply);
            Assert.Contains("no_screen", reply);
        }
    }

    [Fact]
    public void A_screenshot_is_saved_where_the_owner_keeps_his_things()
    {
        // Next to the inbox, under the same product folder, so it is a place he can open rather than a temp
        // directory a cleaner will empty.
        var directory = OmniScreenCapture.ScreenshotsDirectory();
        Assert.Contains("InstinctDirectBridgeX", directory);
        Assert.EndsWith("screenshots", directory);
        Assert.DoesNotContain("inbox", directory);
    }

    [Fact]
    public void A_windows_capture_is_a_real_bitmap_or_a_clean_refusal()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(), "shot-" + Guid.NewGuid().ToString("N") + ".bmp");
        var reply = OmniScreenCapture.Handle("{\"kind\":\"transfer\",\"id\":\"x9\",\"tool\":\"screen.capture\"}");
        // A CI machine may have no interactive desktop. Either way the answer has to be one of the two, and a
        // file that is claimed has to exist and start with the bitmap signature.
        if (reply.Contains("\"ok\":true"))
        {
            var answer = System.Text.Json.JsonDocument.Parse(reply).RootElement;
            var claimed = answer.GetProperty("path").GetString()!;
            Assert.True(File.Exists(claimed), claimed);
            // The file is closed before it is looked at again: a Windows handle is exclusive, and the first
            // version of this test held it open and then tried to delete it.
            byte first, second;
            long size;
            using (var stream = File.OpenRead(claimed))
            {
                first = (byte)stream.ReadByte();
                second = (byte)stream.ReadByte();
                size = stream.Length;
            }
            Assert.Equal((byte)'B', first);
            Assert.Equal((byte)'M', second);
            Assert.True(size > 54, "a bitmap with no pixels is not a screenshot");
            Assert.True(answer.GetProperty("width").GetInt32() > 0);
            Assert.True(answer.GetProperty("height").GetInt32() > 0);
            File.Delete(claimed);
        }
        else
        {
            Assert.Contains("no_screen", reply);
        }
        Assert.False(File.Exists(path));
    }
}
