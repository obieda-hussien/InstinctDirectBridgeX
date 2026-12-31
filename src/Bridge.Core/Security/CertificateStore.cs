using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Bridge.Core.Security;

/// <summary>
/// Creates and loads the loopback TLS certificate. Generated locally on first run, never leaves the machine,
/// and pinned by thumbprint for the dashboard and any paired client.
/// </summary>
public static class CertificateStore
{
    public const string PfxFileName = "bridge.pfx";
    public const string PasswordFileName = "bridge.pfx.pass";
    public const string ThumbprintFileName = "bridge-thumbprint.txt";

    public static string PfxPath(string certificateDirectory) => Path.Combine(certificateDirectory, PfxFileName);
    public static string PasswordPath(string certificateDirectory) => Path.Combine(certificateDirectory, PasswordFileName);
    public static string ThumbprintPath(string certificateDirectory) => Path.Combine(certificateDirectory, ThumbprintFileName);

    /// <summary>
    /// Creates the certificate on first use and returns the loaded instance with its private key.
    ///
    /// <paramref name="addresses"/> are the local-network addresses the phone page answers on. They are in
    /// the certificate's subject alternative names, and a stored certificate that does not cover them is
    /// replaced: a phone opening the page over https is warned about a certificate it cannot trust either
    /// way, but "this certificate is for another name" is a different and worse warning than "this machine
    /// signed this itself", and it arrives every time the address changes with DHCP.
    /// </summary>
    public static X509Certificate2 Ensure(string certificateDirectory, string? subjectName = null,
        IReadOnlyCollection<IPAddress>? addresses = null)
    {
        Directory.CreateDirectory(certificateDirectory);
        var pfx = PfxPath(certificateDirectory);
        var passPath = PasswordPath(certificateDirectory);

        if (File.Exists(pfx) && File.Exists(passPath))
        {
            var existing = Load(certificateDirectory);
            if (Covers(existing, addresses)) return existing;
            // The private key stays in the key store this profile owns; only the certificate is replaced.
            try { File.Delete(pfx); } catch { /* a certificate that cannot be replaced is still usable */ }
            if (File.Exists(pfx)) return existing;
        }

        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var certificate = CreateSelfSigned(subjectName ?? Bridge.Core.Runtime.BridgeIdentity.DisplayName, addresses);
        var bytes = certificate.Export(X509ContentType.Pfx, password);
        File.WriteAllBytes(pfx, bytes);
        WriteSecret(passPath, password);
        File.WriteAllText(ThumbprintPath(certificateDirectory), certificate.Thumbprint ?? "");
        RestrictFile(pfx);
        // Reload from disk rather than returning the in-memory certificate: on Windows the TLS
        // stack cannot serve a handshake from a certificate whose private key was never persisted
        // to a key container, and the in-memory one is exactly that.
        return Load(certificateDirectory);
    }

    public static X509Certificate2 Load(string certificateDirectory)
    {
        var pfx = PfxPath(certificateDirectory);
        var passPath = PasswordPath(certificateDirectory);
        if (!File.Exists(pfx)) throw new FileNotFoundException("bridge certificate not found", pfx);
        if (!File.Exists(passPath)) throw new FileNotFoundException("bridge certificate password not found", passPath);
        var password = File.ReadAllText(passPath).Trim();
        return X509CertificateLoader.LoadPkcs12FromFile(pfx, password, KeyFlags());
    }

    /// <summary>
    /// Windows SChannel refuses a server handshake when the certificate's private key is ephemeral,
    /// so on Windows the key is persisted in the current user's key store. Unix has no such
    /// restriction and keeps the key out of any store.
    /// </summary>
    private static X509KeyStorageFlags KeyFlags()
        => OperatingSystem.IsWindows()
            ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
            : X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet;

    /// <summary>Writes the public certificate as PEM, for anything that needs to verify this host.</summary>
    public static string EnsurePem(string certificateDirectory, X509Certificate2 certificate)
    {
        var path = Path.Combine(certificateDirectory, "bridge.crt");
        var pem = "-----BEGIN CERTIFICATE-----\n"
                  + Convert.ToBase64String(certificate.Export(X509ContentType.Cert), Base64FormattingOptions.InsertLineBreaks)
                  + "\n-----END CERTIFICATE-----\n";
        File.WriteAllText(path, pem);
        return path;
    }

    public static string Thumbprint(string certificateDirectory)
    {
        var path = ThumbprintPath(certificateDirectory);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : "";
    }

    /// <summary>Whether the certificate already names every address the phone page answers on.</summary>
    private static bool Covers(X509Certificate2 certificate, IReadOnlyCollection<IPAddress>? addresses)
    {
        if (addresses is null || addresses.Count == 0) return true;
        var san = certificate.Extensions
            .OfType<X509SubjectAlternativeNameExtension>()
            .FirstOrDefault();
        if (san is null) return false;
        foreach (var address in addresses)
        {
            try
            {
                if (!san.EnumerateIPAddresses().Any(ip => ip.Equals(address))) return false;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
        return true;
    }

    private static X509Certificate2 CreateSelfSigned(string subject, IReadOnlyCollection<IPAddress>? addresses = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + subject, rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        san.AddDnsName(Environment.MachineName);
        san.AddIpAddress(IPAddress.Loopback);
        san.AddIpAddress(IPAddress.IPv6Loopback);
        // The address a phone on this WiFi opens, so the certificate it is shown names the address it is on.
        foreach (var address in addresses ?? Array.Empty<IPAddress>())
        {
            if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork) san.AddIpAddress(address);
        }
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, critical: false));
        // CA:true so this certificate can be handed to the tunnel client as its origin CA pool and
        // actually verify the loopback hop, instead of the client being told to skip verification.
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, critical: false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: false));

        var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(5));
        return certificate;
    }

    private static void WriteSecret(string path, string value)
    {
        File.WriteAllText(path, value);
        RestrictFile(path);
    }

    /// <summary>Owner-only permissions on Unix; on Windows the profile directory is already user-scoped.</summary>
    private static void RestrictFile(string path)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch { /* best effort */ }
    }
}
