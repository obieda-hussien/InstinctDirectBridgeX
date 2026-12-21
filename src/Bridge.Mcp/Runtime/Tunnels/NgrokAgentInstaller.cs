using System.IO.Compression;
using System.Security.Cryptography;

namespace Bridge.Mcp.Runtime.Tunnels;

/// <summary>
/// Fetches the ngrok agent once, on the user's explicit action, and refuses to use it unless it matches
/// the hash ngrok publishes for that exact release.
///
/// The hash is not computed from whatever arrived: it was read from ngrok's own release archive page
/// (https://ngrok.com/download/archive/ngrok/ngrok-v3/stable/ngrok_archive), which publishes a SHA-256
/// for every archive, and then confirmed against the downloaded archive when this pin was written. A
/// mismatch deletes the file and reports it; there is no "continue anyway".
///
/// The agent is not bundled in the installer: ngrok's terms require their written consent to distribute
/// it to people who keep their own ngrok account, and this is the alternative that keeps the legal
/// question out of the product.
/// </summary>
public static class NgrokAgentInstaller
{
    public const string PinnedVersion = "3.39.17";
    public const string PinnedUrl = "https://bin.ngrok.com/a/bUMDy4i8irm/ngrok-v3-3.39.17-windows-amd64.zip";
    public const string PinnedSha256 = "b0d75fede4c1fa52bfe0b258b7d86ed0a950d3579f5f4bc9d920fee7a6cb0ff7";
    public const string ManualInstallHint = "Install it yourself from https://ngrok.com/download, then press Refresh.";

    public static string TargetDirectory(string dataDirectory) => Path.Combine(dataDirectory, "agents");
    public static string TargetPath(string dataDirectory) => Path.Combine(TargetDirectory(dataDirectory), "ngrok.exe");

    public sealed record Result(bool Ok, string? Path, string? Error);

    public static Task<Result> InstallAsync(string dataDirectory, HttpClient client, CancellationToken ct)
        => InstallAsync(dataDirectory, client, PinnedUrl, PinnedSha256, ct);

    /// <summary>The same routine with the source and the expected hash injected, so the refusal path is testable.</summary>
    public static async Task<Result> InstallAsync(string dataDirectory, HttpClient client, string url, string expectedSha256,
        CancellationToken ct)
    {
        var directory = TargetDirectory(dataDirectory);
        var target = TargetPath(dataDirectory);
        var archive = target + ".download";

        try
        {
            Directory.CreateDirectory(directory);
            using (var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                if (!response.IsSuccessStatusCode)
                    return new Result(false, null, "the download failed with HTTP " + (int)response.StatusCode + ". " + ManualInstallHint);

                await using var file = File.Create(archive);
                await response.Content.CopyToAsync(file, ct);
            }

            var actual = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(archive, ct))).ToLowerInvariant();
            if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(archive);
                return new Result(false, null,
                    "the downloaded file did not match the published SHA-256 (expected " + expectedSha256[..16] +
                    "..., got " + actual[..16] + "...). Nothing was installed. " +
                    ManualInstallHint);
            }

            using (var zip = ZipFile.OpenRead(archive))
            {
                var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.Name, "ngrok.exe", StringComparison.OrdinalIgnoreCase));
                if (entry is null)
                {
                    File.Delete(archive);
                    return new Result(false, null, "the archive did not contain ngrok.exe. " + ManualInstallHint);
                }
                if (File.Exists(target)) File.Delete(target);
                entry.ExtractToFile(target);
            }

            File.Delete(archive);
            return new Result(true, target, null);
        }
        catch (Exception error)
        {
            try { if (File.Exists(archive)) File.Delete(archive); } catch { }
            return new Result(false, null, "the download could not be completed: " + error.Message + ". " + ManualInstallHint);
        }
    }
}
