using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Xml.Linq;

namespace Ecr.Api.Health;

/// <summary>
/// What protects the DataProtection ring keys — for display in <c>/health/db</c>.
/// </summary>
/// <remarks>
/// ⛔ A separate type, rather than reading configuration inside the check. The reason is not
/// stylistic: <c>/health/db</c> must answer the question "what the application
/// did", not "what is written in its settings". These two facts
/// diverge in exactly the most interesting case — the thumbprint is set, the certificate
/// is picked up — and a check that looks at configuration would show "protected"
/// even when registration fell back to the unprotected mode.
///
/// ⚠ The value is created by <c>AuthenticationSetup.AddEcrDataProtection</c> — the same
/// place where the decision is made. There is no other source of this fact.
/// </remarks>
/// <param name="IsProtected">Whether the keys are encrypted with a certificate.</param>
/// <param name="CertificateThumbprint">
/// Certificate thumbprint when <paramref name="IsProtected"/> is true.
/// </param>
/// <param name="ReadableThumbprints">
/// Thumbprints of the certificates with which the service can ACTUALLY decrypt the keys
/// (current + found previous ones, D-267); <c>null</c> — only the current one.
/// </param>
public sealed record DataProtectionKeyProtection(
    bool IsProtected, string? CertificateThumbprint, IReadOnlyCollection<string>? ReadableThumbprints = null)
{
    /// <summary>HTTP mode without a certificate: the keys in the table are open.</summary>
    public static DataProtectionKeyProtection Unprotected { get; } = new(IsProtected: false, null);

    /// <summary>The keys are encrypted with a certificate from <c>LocalMachine\My</c>.</summary>
    public static DataProtectionKeyProtection ProtectedBy(string thumbprint, IReadOnlyCollection<string>? readable = null)
        => new(IsProtected: true, thumbprint, readable);

    /// <summary>
    /// Thumbprints (SHA-1, uppercase) of the certificates with which the ring keys are encrypted:
    /// <c>EncryptedData/KeyInfo/EncryptedKey/KeyInfo/X509Data/X509Certificate</c>.
    /// Only the public part of the certificate — there are no secrets in the result.
    /// </summary>
    public static IReadOnlySet<string> ThumbprintsInKeyRing(IEnumerable<string> keyXml)
    {
        ArgumentNullException.ThrowIfNull(keyXml);
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        XNamespace ds = "http://www.w3.org/2000/09/xmldsig#";
        foreach (var xml in keyXml)
        {
            XElement root;
            try
            {
                root = XElement.Parse(xml);
            }
            catch (System.Xml.XmlException)
            {
                continue;
            }

            foreach (var element in root.Descendants(ds + "X509Certificate"))
            {
                try
                {
                    using var certificate = X509CertificateLoader.LoadCertificate(Convert.FromBase64String(element.Value.Trim()));
                    result.Add(certificate.Thumbprint);
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException)
                {
                    // Unrecognizable content is not invented: the thumbprint is unknown — skipped.
                }
            }
        }

        return result;
    }
}
