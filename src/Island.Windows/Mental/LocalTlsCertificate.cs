using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Mental;

/// <summary>
/// Manages a local ECDSA P-256 self-signed TLS certificate for <c>https://127.0.0.1:47655/</c>,
/// persisted in <c>%LocalAppData%\DynamicIsland\mental-cert.pfx</c>. Zero admin rights and zero netsh.
/// </summary>
internal static class LocalTlsCertificate
{
    private static readonly string CertPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "DynamicIsland",
        "mental-cert.pfx");

    private static readonly string TrustMarkerPath = CertPath + ".trusted";

    public static X509Certificate2 LoadOrCreate(bool tryTrustInCurrentUserRoot, ILogger? log = null)
    {
        X509Certificate2? cert = TryLoadExisting(log);
        if (cert is null)
        {
            cert = CreateSelfSigned();
            Save(cert, log);
        }

        if (tryTrustInCurrentUserRoot)
        {
            EnsureTrustedOnce(cert, log);
        }

        return cert;
    }

    private static X509Certificate2? TryLoadExisting(ILogger? log)
    {
        try
        {
            if (!File.Exists(CertPath)) return null;
            byte[] raw = File.ReadAllBytes(CertPath);
            var cert = LoadPfx(raw);
            if (!cert.HasPrivateKey || cert.NotAfter < DateTime.UtcNow.AddDays(30))
            {
                cert.Dispose();
                return null;
            }
            return cert;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            log?.LogDebug(ex, "Could not load existing local TLS certificate; regenerating.");
            return null;
        }
    }

    private static X509Certificate2 CreateSelfSigned()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest(
            "CN=127.0.0.1",
            ecdsa,
            HashAlgorithmName.SHA256);

        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(IPAddress.Loopback);
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], // Server Authentication
            critical: false));

        var now = DateTimeOffset.UtcNow;
        using var ephemeral = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(5));
        byte[] pfx = ephemeral.Export(X509ContentType.Pfx);
        return LoadPfx(pfx);
    }

    private static X509Certificate2 LoadPfx(byte[] pfx)
    {
        try
        {
            return X509CertificateLoader.LoadPkcs12(
                pfx,
                password: null,
                X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.PersistKeySet);
        }
        catch (CryptographicException)
        {
            try
            {
                return X509CertificateLoader.LoadPkcs12(
                    pfx,
                    password: null,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
            }
            catch (CryptographicException)
            {
                return X509CertificateLoader.LoadPkcs12(
                    pfx,
                    password: null,
                    X509KeyStorageFlags.Exportable | X509KeyStorageFlags.EphemeralKeySet);
            }
        }
    }

    private static void Save(X509Certificate2 cert, ILogger? log)
    {
        try
        {
            string? dir = Path.GetDirectoryName(CertPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            byte[] pfx = cert.Export(X509ContentType.Pfx);
            File.WriteAllBytes(CertPath, pfx);
            if (File.Exists(TrustMarkerPath)) File.Delete(TrustMarkerPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            log?.LogWarning(ex, "Could not persist local TLS certificate to {Path}", CertPath);
        }
    }

    /// <summary>
    /// Installs the certificate into CurrentUser\Root once (standard user scope, no UAC).
    /// Records the thumbprint marker regardless of the user's answer so we never nag on subsequent launches.
    /// </summary>
    private static void EnsureTrustedOnce(X509Certificate2 cert, ILogger? log)
    {
        try
        {
            if (File.Exists(TrustMarkerPath) &&
                string.Equals(File.ReadAllText(TrustMarkerPath).Trim(), cert.Thumbprint, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            bool alreadyTrusted = store.Certificates.Find(X509FindType.FindByThumbprint, cert.Thumbprint, validOnly: false).Count > 0;
            if (!alreadyTrusted)
            {
                using var publicOnly = X509CertificateLoader.LoadCertificate(cert.RawData);
                store.Add(publicOnly);
                log?.LogInformation("Installed local Rotina Blindada HTTPS certificate into CurrentUser\\Root.");
            }

            File.WriteAllText(TrustMarkerPath, cert.Thumbprint);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException)
        {
            log?.LogWarning(ex, "Local HTTPS certificate was not trusted in CurrentUser\\Root.");
            try { File.WriteAllText(TrustMarkerPath, cert.Thumbprint); } catch { }
        }
    }
}
