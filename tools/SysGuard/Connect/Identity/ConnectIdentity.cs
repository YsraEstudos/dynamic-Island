using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SysGuard.Connect;

/// <summary>
/// Identidade da instalação: uma chave ECDSA P-256 com certificado autoassinado. O identificador é o
/// SHA-256 do SubjectPublicKeyInfo — não é o nome do computador nem um hash do certificado inteiro:
/// recriar o certificado com a mesma chave mantém o mesmo ID e os mesmos pins.
///
/// A chave privada nunca sai daqui sem cifra: quem persiste usa DPAPI (ver <see cref="IdentityStore"/>).
/// </summary>
internal sealed class ConnectIdentity : IDisposable
{
    private const string Subject = "CN=Guardion Connect Device";
    private static readonly Oid ServerAuth = new("1.3.6.1.5.5.7.3.1");
    private static readonly Oid ClientAuth = new("1.3.6.1.5.5.7.3.2");

    private readonly ECDsa _key;

    private ConnectIdentity(ECDsa key, X509Certificate2 certificate, string? keyContainerName)
    {
        _key = key;
        Certificate = certificate;
        KeyContainerName = keyContainerName;
        Spki = key.ExportSubjectPublicKeyInfo();
        Id = ComputeId(Spki);
        Fingerprint = FormatFingerprint(Spki);
    }

    /// <summary>Certificado com a chave privada anexada, pronto para o <c>SslStream</c>.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>
    /// Nome do contêiner de chave do Windows quando a identidade usa um. O Schannel exige chave
    /// persistida para servir TLS: sem contêiner a identidade só serve para assinar (não para escutar).
    /// </summary>
    public string? KeyContainerName { get; }

    /// <summary>False quando a chave é efêmera (sem keystore) e o lado servidor do TLS não pode subir.</summary>
    public bool CanServeTls => KeyContainerName is not null;

    /// <summary>SubjectPublicKeyInfo em DER — a chave pública canônica.</summary>
    public byte[] Spki { get; }

    /// <summary>SHA-256 do SPKI em hex minúsculo. É o ID do par nas sessões e nos pins.</summary>
    public string Id { get; }

    /// <summary>Representação legível do ID (grupos de 4 em maiúsculas) para o usuário comparar.</summary>
    public string Fingerprint { get; }

    public string SpkiBase64 => Convert.ToBase64String(Spki);

    /// <summary>Assina com a chave da identidade (ECDSA P-256/SHA-256).</summary>
    public byte[] Sign(ReadOnlySpan<byte> data) => _key.SignData(data.ToArray(), HashAlgorithmName.SHA256);

    /// <summary>PKCS#8 da chave privada — só para o armazenamento cifrado.</summary>
    public byte[] ExportPrivateKey() => _key.ExportPkcs8PrivateKey();

    /// <summary>
    /// Apaga o contêiner de chave do usuário (reset de identidade, "esqueça este dispositivo" e
    /// limpeza do selftest). Depois disso a identidade não serve mais para TLS.
    /// </summary>
    public bool TryDeleteKeyContainer() => KeyContainerName is null || TryDeleteKeyContainer(KeyContainerName);

    /// <summary>Apaga um contêiner de chave pelo nome (a identidade não precisa estar carregada).</summary>
    public static bool TryDeleteKeyContainer(string containerName)
    {
        if (string.IsNullOrWhiteSpace(containerName)) return true;

        try
        {
            using var container = CngKey.Open(containerName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
            container.Delete();
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível apagar o contêiner de chave: " + ex.Message);
            return false;
        }
    }

    public void Dispose()
    {
        _key.Dispose();
        Certificate.Dispose();
    }

    /// <summary>Nova identidade (primeira execução ou recuperação depois de um arquivo corrompido).</summary>
    public static ConnectIdentity CreateNew()
    {
        // Caminho de produção: chave no keystore do usuário, que é o que o Schannel aceita para TLS.
        if (TryCreateKeyContainer(out var persistedKey, out var containerName, out var containerError) && persistedKey is not null)
        {
            try
            {
                return new ConnectIdentity(persistedKey, BuildCertificate(persistedKey), containerName);
            }
            catch (CryptographicException ex)
            {
                persistedKey.Dispose();
                ConnectLog.Warn("Connect: certificado a partir do contêiner falhou: " + ex.Message);
            }
        }
        else
        {
            ConnectLog.Warn("Connect: keystore indisponível (" + containerError + "); identidade efêmera, sem TLS servidor.");
        }

        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        try
        {
            return new ConnectIdentity(key, BuildCertificate(key), keyContainerName: null);
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>Reabre a chave persistida pelo nome do contêiner (após reinício do app ou do PC).</summary>
    public static bool TryOpenKeyContainer(string containerName, byte[]? certificateDer, out ConnectIdentity? identity, out string? error)
    {
        identity = null;
        error = null;

        if (string.IsNullOrWhiteSpace(containerName)) return false;

        CngKey? container = null;
        try
        {
            container = CngKey.Open(containerName, CngProvider.MicrosoftSoftwareKeyStorageProvider);
            var key = new ECDsaCng(container);

            var spki = key.ExportSubjectPublicKeyInfo();
            X509Certificate2 certificate = BuildCertificate(key);
            if (certificateDer is { Length: > 0 })
            {
                try
                {
                    var loaded = X509CertificateLoader.LoadCertificate(certificateDer);
                    if (loaded.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(spki))
                    {
                        var attached = AttachKey(loaded, key);
                        certificate.Dispose();
                        certificate = attached;
                    }
                    else
                    {
                        loaded.Dispose();
                    }
                }
                catch (CryptographicException)
                {
                    // Certificado salvo não casa com a chave: fica o recém-criado (mesma chave, mesmo ID).
                }
            }

            identity = new ConnectIdentity(key, certificate, containerName);
            container = null; // posse transferida para o ECDsaCng
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            error = "contêiner de chave indisponível: " + ex.Message;
            return false;
        }
        finally
        {
            container?.Dispose();
        }
    }

    private static bool TryCreateKeyContainer(out ECDsa? key, out string containerName, out string? error)
    {
        key = null;
        error = null;
        containerName = "GuardionConnect-" + Guid.NewGuid().ToString("N")[..16];

        try
        {
            var parameters = new CngKeyCreationParameters
            {
                Provider = CngProvider.MicrosoftSoftwareKeyStorageProvider,
                KeyCreationOptions = CngKeyCreationOptions.None,
                ExportPolicy = CngExportPolicies.AllowPlaintextExport,
                KeyUsage = CngKeyUsages.Signing,
            };
            parameters.Parameters.Add(new CngProperty("Length", BitConverter.GetBytes(256), CngPropertyOptions.None));

            var container = CngKey.Create(CngAlgorithm.ECDsaP256, containerName, parameters);
            key = new ECDsaCng(container);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or PlatformNotSupportedException or UnauthorizedAccessException)
        {
            error = ex.Message;
            key?.Dispose();
            key = null;
            return false;
        }
    }

    /// <summary>
    /// Reconstrói a identidade da chave privada e do certificado salvos. Se o certificado não
    /// corresponder à chave (arquivo trocado ou antigo), ele é recriado — o SPKI não muda.
    /// </summary>
    public static bool TryLoad(byte[] pkcs8, byte[]? certificateDer, out ConnectIdentity? identity, out string? error)
    {
        identity = null;
        error = null;

        ECDsa key;
        try
        {
            key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(pkcs8, out _);
            if (key.KeySize != 256)
            {
                key.Dispose();
                error = "a chave salva não é P-256";
                return false;
            }
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            error = "chave privada inválida: " + ex.Message;
            return false;
        }

        try
        {
            var spki = key.ExportSubjectPublicKeyInfo();
            X509Certificate2? certificate = null;

            if (certificateDer is { Length: > 0 })
            {
                try
                {
                    var loaded = X509CertificateLoader.LoadCertificate(certificateDer);
                    if (loaded.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(spki))
                    {
                        certificate = AttachKey(loaded, key);
                    }
                    else
                    {
                        loaded.Dispose();
                    }
                }
                catch (CryptographicException)
                {
                    // Certificado ilegível: recria a partir da chave (o ID continua o mesmo).
                }
            }

            certificate ??= BuildCertificate(key);
            identity = new ConnectIdentity(key, certificate, keyContainerName: null);
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            key.Dispose();
            error = "certificado inválido: " + ex.Message;
            return false;
        }
    }

    /// <summary>Verifica uma assinatura usando o SPKI informado (não confia em nada além da chave).</summary>
    public static bool TryVerify(ReadOnlySpan<byte> spki, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        if (spki.IsEmpty || signature.IsEmpty) return false;

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(spki, out _);
            return key.VerifyData(data.ToArray(), signature.ToArray(), HashAlgorithmName.SHA256);
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>ID (hex minúsculo) de um SPKI qualquer — é o que o pin guarda.</summary>
    public static string ComputeId(ReadOnlySpan<byte> spki) =>
        Convert.ToHexString(SHA256.HashData(spki)).ToLowerInvariant();

    /// <summary>ID a partir do base64 do SPKI vindo do fio; devolve string vazia se inválido.</summary>
    public static string ComputeIdFromBase64(string? spkiBase64)
    {
        if (string.IsNullOrWhiteSpace(spkiBase64) || spkiBase64.Length > 1024) return string.Empty;

        try
        {
            var spki = Convert.FromBase64String(spkiBase64);
            return spki.Length is < 32 or > 512 ? string.Empty : ComputeId(spki);
        }
        catch (FormatException)
        {
            return string.Empty;
        }
    }

    public static byte[] Hash(string idHex)
    {
        try
        {
            return Convert.FromHexString(idHex);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    private static string FormatFingerprint(ReadOnlySpan<byte> spki)
    {
        var hex = Convert.ToHexString(SHA256.HashData(spki));
        var parts = new string[hex.Length / 4];
        for (int index = 0; index < parts.Length; index++) parts[index] = hex.Substring(index * 4, 4);
        return string.Join(' ', parts);
    }

    /// <summary>Anexa a chave ao certificado carregado do disco (o DER não traz a chave privada).</summary>
    private static X509Certificate2 AttachKey(X509Certificate2 certificate, ECDsa key)
    {
        if (certificate.HasPrivateKey) return certificate;

        try
        {
            return certificate.CopyWithPrivateKey(key);
        }
        finally
        {
            certificate.Dispose();
        }
    }

    private static X509Certificate2 BuildCertificate(ECDsa key)
    {
        var request = new CertificateRequest(Subject, key, HashAlgorithmName.SHA256);

        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { ServerAuth, ClientAuth }, critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        var now = DateTimeOffset.UtcNow;
        // Sem using: a posse do certificado passa ao chamador (ele carrega a chave privada).
        var created = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        if (created.HasPrivateKey) return created;

        try
        {
            return created.CopyWithPrivateKey(key);
        }
        finally
        {
            created.Dispose();
        }
    }
}
