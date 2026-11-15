using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ZenithLauncher;

internal static class ServerCertificate
{
    public static X509Certificate2? FindInstalled(X509Store store, string sha256)
    {
        X509Certificate2? match = null;
        foreach (var certificate in store.Certificates)
        {
            if (match is null && string.Equals(certificate.GetCertHashString(HashAlgorithmName.SHA256), sha256,
                    StringComparison.OrdinalIgnoreCase))
                match = certificate;
            else
                certificate.Dispose();
        }
        return match;
    }

    public static async Task<X509Certificate2> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        // A single DER root certificate is small. Bound the download and reject other container formats.
        const int maxBytes = 16 * 1024;
        var buffer = new byte[maxBytes + 1];
        var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
        if (length == 0 || length > maxBytes)
            throw new CryptographicException("Expected a single public Zenith CA certificate.");

        var raw = buffer[..length];
        if (X509Certificate2.GetCertContentType(raw) != X509ContentType.Cert)
            throw new CryptographicException("Choose the public .cer file.");

        var certificate = new X509Certificate2(raw);
        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(certificate);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            if (!certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData) ||
                !certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(extension => extension.CertificateAuthority) ||
                !certificate.Extensions.OfType<X509KeyUsageExtension>().Any(extension => extension.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign)) ||
                !chain.Build(certificate) || chain.ChainElements.Count != 1)
                throw new CryptographicException("This file is not a valid, self-issued CA certificate.");
            return certificate;
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }
}
