using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SysGuard.Connect;

/// <summary>
/// Persistência da identidade em <c>%LocalAppData%\SysGuard\Connect\identity</c>. A chave privada sai
/// daqui só cifrada por DPAPI (CurrentUser); o certificado e o ID ficam em claro de propósito — são
/// públicos e servem para diagnosticar pin sem abrir segredo. Nunca lança: sem identidade o Connect
/// simplesmente não inicia sessão.
/// </summary>
internal sealed class IdentityStore
{
    public const string KeyFileName = "identity.key";
    public const string CertificateFileName = "identity.cer";
    public const string IdFileName = "identity.id";

    private readonly string _directory;

    public IdentityStore(string? directory = null) =>
        _directory = directory ?? Path.Combine(ConnectPaths.Root, "identity");

    public string Directory => _directory;

    /// <summary>Carrega a identidade salva ou cria uma nova. <paramref name="created"/> diz qual foi.</summary>
    public ConnectIdentity? LoadOrCreate(out bool created, out string? error)
    {
        created = false;
        error = null;

        string keyPath = Path.Combine(_directory, KeyFileName);
        string certificatePath = Path.Combine(_directory, CertificateFileName);

        if (File.Exists(keyPath))
        {
            if (TryLoad(keyPath, certificatePath, out var identity, out var loadError) && identity is not null)
                return identity;

            ConnectLog.Warn("Connect: identidade salva não pôde ser usada (" + loadError + "); criando outra.");
            Quarantine(keyPath);
        }

        var fresh = ConnectIdentity.CreateNew();
        if (!TrySave(fresh, out var saveError))
        {
            // Sem disco não há como reconectar depois; a sessão atual ainda funciona com a chave em memória.
            error = "identidade criada, mas não foi possível gravar: " + saveError;
            ConnectLog.Warn("Connect: " + error);
        }

        created = true;
        return fresh;
    }

    /// <summary>Lê a identidade do disco sem criar nada (para diagnóstico e teste).</summary>
    public ConnectIdentity? TryLoad(out string? error)
    {
        string keyPath = Path.Combine(_directory, KeyFileName);
        string certificatePath = Path.Combine(_directory, CertificateFileName);
        if (!File.Exists(keyPath))
        {
            error = "sem identidade salva";
            return null;
        }

        return TryLoad(keyPath, certificatePath, out var identity, out error) ? identity : null;
    }

    public bool TryDelete()
    {
        // Apaga também o contêiner de chave do Windows, se a identidade usava um (sem órfãos no perfil).
        if (TryReadContainerName() is { Length: > 0 } container) ConnectIdentity.TryDeleteKeyContainer(container);

        try
        {
            if (System.IO.Directory.Exists(_directory)) System.IO.Directory.Delete(_directory, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível apagar a pasta de identidade: " + ex.Message);
            return false;
        }
    }

    private string? TryReadContainerName()
    {
        try
        {
            string keyPath = Path.Combine(_directory, KeyFileName);
            if (!File.Exists(keyPath)) return null;

            if (!Dpapi.TryUnprotect(File.ReadAllBytes(keyPath), out var secret, out _) || secret is null) return null;

            string descriptor = Encoding.UTF8.GetString(secret);
            return descriptor.StartsWith("container=", StringComparison.Ordinal)
                ? descriptor["container=".Length..].Trim()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private bool TryLoad(string keyPath, string certificatePath, out ConnectIdentity? identity, out string? error)
    {
        identity = null;
        error = null;

        byte[] protectedKey;
        try
        {
            protectedKey = File.ReadAllBytes(keyPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = "não foi possível ler a chave: " + ex.Message;
            return false;
        }

        if (protectedKey.Length is 0 or > 16 * 1024)
        {
            error = "arquivo de chave com tamanho inesperado";
            return false;
        }

        if (!Dpapi.TryUnprotect(protectedKey, out var secret, out var dpapiError) || secret is null)
        {
            error = "DPAPI recusou a chave: " + dpapiError;
            return false;
        }

        byte[]? certificate = null;
        try
        {
            if (File.Exists(certificatePath))
            {
                var raw = File.ReadAllBytes(certificatePath);
                if (raw.Length is > 0 and <= 8 * 1024) certificate = raw;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Sem certificado, a chave basta: o certificado é recriado com o mesmo SPKI.
            ConnectLog.Warn("Connect: certificado ilegível, recriando a partir da chave: " + ex.Message);
        }

        string descriptor;
        try
        {
            descriptor = Encoding.UTF8.GetString(secret);
        }
        catch (ArgumentException)
        {
            error = "descrição da chave ilegível";
            return false;
        }

        // Duas formas: contêiner de chave do Windows (produção) ou PKCS#8 (modo efêmero).
        if (descriptor.StartsWith("container=", StringComparison.Ordinal))
        {
            string name = descriptor["container=".Length..].Trim();
            if (ConnectIdentity.TryOpenKeyContainer(name, certificate, out identity, out var openError) && identity is not null)
                return true;

            error = openError;
            return false;
        }

        if (!descriptor.StartsWith("pkcs8=", StringComparison.Ordinal))
        {
            error = "formato de chave desconhecido";
            return false;
        }

        byte[] pkcs8;
        try
        {
            pkcs8 = Convert.FromBase64String(descriptor["pkcs8=".Length..]);
        }
        catch (FormatException)
        {
            error = "chave em base64 inválida";
            return false;
        }

        if (!ConnectIdentity.TryLoad(pkcs8, certificate, out identity, out var loadError) || identity is null)
        {
            error = loadError;
            return false;
        }

        return true;
    }

    private bool TrySave(ConnectIdentity identity, out string? error)
    {
        error = null;
        try
        {
            System.IO.Directory.CreateDirectory(_directory);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            return false;
        }

        string descriptor;
        if (identity.KeyContainerName is { Length: > 0 } container)
        {
            // A chave privada fica no keystore do Windows (protegido pelo SO); aqui vai só o nome.
            descriptor = "container=" + container;
        }
        else
        {
            descriptor = "pkcs8=" + Convert.ToBase64String(identity.ExportPrivateKey());
        }

        if (!Dpapi.TryProtect(Encoding.UTF8.GetBytes(descriptor), out var protectedKey, out var protectError) || protectedKey is null)
        {
            error = "DPAPI não protegeu a chave: " + protectError;
            return false;
        }

        return TryWrite(Path.Combine(_directory, KeyFileName), protectedKey, out error)
               && TryWrite(Path.Combine(_directory, CertificateFileName), identity.Certificate.Export(X509ContentType.Cert), out error)
               && TryWrite(Path.Combine(_directory, IdFileName), Encoding.UTF8.GetBytes(identity.Id + Environment.NewLine), out error);
    }

    /// <summary>Grava em temporário e troca com <c>File.Move</c>: um crash não deixa chave pela metade.</summary>
    private static bool TryWrite(string path, byte[] content, out string? error)
    {
        error = null;
        string temporary = path + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, content);
            File.Move(temporary, path, overwrite: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = ex.Message;
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Fica para a próxima gravação.
            }

            return false;
        }
    }

    /// <summary>Guarda a chave ruim ao lado para diagnóstico em vez de apagá-la em silêncio.</summary>
    private static void Quarantine(string keyPath)
    {
        try
        {
            File.Move(keyPath, keyPath + ".invalid-" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            try
            {
                File.Delete(keyPath);
            }
            catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException)
            {
                ConnectLog.Warn("Connect: chave antiga não pôde ser movida nem apagada: " + ex.Message);
            }
        }
    }
}
