using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace Bridge.Dashboard.Services;

/// <summary>
/// Draws the pairing link as a picture the owner can point a phone camera at, so pairing does not depend
/// on typing eight characters off a laptop screen.
///
/// It is generated here, on this machine, with a library compiled into the dashboard: no image service, no
/// network call, and nothing about the code leaves the machine to become a picture. The code itself is in
/// the link's fragment, which a browser never sends to a server, so a scan cannot put it in a log either.
/// </summary>
public static class PairingQr
{
    /// <summary>Six pixels per module: big enough to scan off a screen, small enough to sit in the card.</summary>
    public const int PixelsPerModule = 6;

    /// <summary>The link the QR carries. Empty when there is no code or no public origin yet.</summary>
    public static string LinkFor(string? origin, string? code)
    {
        var trimmedOrigin = (origin ?? "").Trim().TrimEnd('/');
        var trimmedCode = (code ?? "").Trim();
        if (trimmedOrigin.Length == 0 || trimmedCode.Length == 0 || trimmedCode == "-") return "";
        return trimmedOrigin + "/m/pair#p=" + Uri.EscapeDataString(trimmedCode);
    }

    /// <summary>
    /// The picture, or null when there is nothing to draw. A QR that cannot be drawn is a missing
    /// convenience, not a reason for the dashboard to fall over: the code above it still works.
    /// </summary>
    public static BitmapImage? ForLink(string? link)
    {
        if (string.IsNullOrWhiteSpace(link)) return null;
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(PixelsPerModule);

            var image = new BitmapImage();
            using var stream = new MemoryStream(png);
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
