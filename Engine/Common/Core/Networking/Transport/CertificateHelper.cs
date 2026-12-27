using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Engine.Common.Core.Networking.Transport;

internal static class CertificateHelper
{
    // One ephemeral self-signed cert per process: avoids touching the OS certificate store (which is slow and
    // accumulates stale dev certs across runs) while giving every QUIC/TCP listener in the process a valid TLS 1.3 cert.
    private static readonly Lazy<X509Certificate2> ProcessCertificate = new(CreateSelfSignedCertificate);

    internal static X509Certificate2 GenerateManualCertificate() => ProcessCertificate.Value;

    private static X509Certificate2 CreateSelfSignedCertificate()
    {
        var now = DateTimeOffset.UtcNow;
        SubjectAlternativeNameBuilder sanBuilder = new();
        sanBuilder.AddDnsName("localhost");
        using var ec = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        CertificateRequest req = new("CN=localhost", ec, HashAlgorithmName.SHA256);
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.1") // serverAuth
        }, false));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, false));
        req.CertificateExtensions.Add(sanBuilder.Build());

        using var crt = req.CreateSelfSigned(now.AddMinutes(-1), now.AddDays(14));
        // Round-trip through PKCS12 so Schannel/MsQuic on Windows sees a CNG-backed private key without persisting to a store.
        var cert = X509CertificateLoader.LoadPkcs12(crt.Export(X509ContentType.Pkcs12), null,
            X509KeyStorageFlags.Exportable);
        Debug.Assert(cert.HasPrivateKey);
        return cert;
    }
}
