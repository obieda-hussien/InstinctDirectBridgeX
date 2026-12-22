using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Bridge.Core.Security;

/// <summary>
/// The signature an approval has to carry.
///
/// A cookie proves a browser once opened the page; it does not prove the phone is in the owner's hand, and
/// it is worth nothing at all to whoever reads the tunnel provider's traffic. The key behind this signature
/// is generated in the phone's browser with <c>extractable: false</c>, so the private half cannot be read
/// back by any script, and the bridge only ever holds the public half. An approval that verifies here is
/// the owner's, and an approval that does not is refused no matter who sent it.
///
/// The signed message binds the answer to one request: its id, the nonce the request was created with, and
/// the decision. A signature captured from one approval cannot be replayed onto another.
/// </summary>
public static class MobileApproval
{
    public const string Approve = "approve";
    public const string Deny = "deny";

    public static string Message(string id, string nonce, string decision) => id + "." + nonce + "." + decision;

    public static bool IsDecision(string? decision)
        => decision is Approve or Deny;

    /// <summary>True only for a signature the registered key really made over this request and decision.</summary>
    public static bool Verify(string? publicKeyJson, string id, string? nonce, string? decision, string? signatureBase64Url)
    {
        if (string.IsNullOrWhiteSpace(publicKeyJson)) return false;
        if (string.IsNullOrWhiteSpace(nonce) || string.IsNullOrWhiteSpace(signatureBase64Url)) return false;
        if (!IsDecision(decision)) return false;

        byte[] signature;
        try { signature = Base64UrlDecode(signatureBase64Url!); }
        catch (FormatException) { return false; }

        try
        {
            using var document = JsonDocument.Parse(publicKeyJson!);
            var root = document.RootElement;
            var x = Base64UrlDecode(root.GetProperty("x").GetString()!);
            var y = Base64UrlDecode(root.GetProperty("y").GetString()!);

            using var ecdsa = ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = x, Y = y }
            });

            // WebCrypto signs the raw r||s pair, not a DER sequence: same curve, different envelope.
            return ecdsa.VerifyData(
                Encoding.UTF8.GetBytes(Message(id, nonce!, decision!)),
                signature,
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception)
        {
            // A malformed key or a signature of the wrong length is a refusal, never an exception upward.
            return false;
        }
    }

    private static byte[] Base64UrlDecode(string value)
    {
        var padded = value.Replace('-', '+').Replace('_', '/');
        switch (padded.Length % 4)
        {
            case 2: padded += "=="; break;
            case 3: padded += "="; break;
            case 1: throw new FormatException("not base64url");
        }
        return Convert.FromBase64String(padded);
    }
}
