using System.Text;

namespace SysGuard.Connect;

/// <summary>
/// Nome de arquivo vindo do outro lado. Nunca vira caminho: o último segmento é extraído, os caracteres
/// inválidos do Windows saem, nomes de dispositivo são prefixados e o resultado fica limitado a 255
/// caracteres com a extensão preservada. Rejeita ADS (dois-pontos), caminho relativo e nome vazio.
/// </summary>
internal static class RemoteFileName
{
    public const int MaxLength = 255;
    public const int MaxExtensionLength = 32;
    public const int MaxInputLength = 1024;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "CLOCK$",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Normaliza o nome recebido. Devolve false (e o motivo) em vez de adivinhar.</summary>
    public static bool TryNormalize(string? rawName, out string? safeName, out string? error)
    {
        safeName = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawName))
        {
            error = "nome vazio";
            return false;
        }

        if (rawName.Length > MaxInputLength)
        {
            error = "nome grande demais";
            return false;
        }

        // Um nome remoto pode vir com caminho inteiro: fica só o último segmento.
        string candidate = rawName.Trim();
        int separator = candidate.LastIndexOfAny(['\\', '/']);
        if (separator >= 0) candidate = candidate[(separator + 1)..];

        if (candidate is "." or "..")
        {
            error = "nome relativo";
            return false;
        }

        // ':' é fluxo alternativo de dados (ADS) no Windows — recusa em vez de tentar limpar.
        if (candidate.Contains(':'))
        {
            error = "nome com fluxo alternativo (ADS)";
            return false;
        }

        var builder = new StringBuilder(candidate.Length);
        foreach (char character in candidate)
        {
            if (char.IsControl(character)) continue;                       // inclui NUL
            if (character is '<' or '>' or '"' or '|' or '?' or '*') continue;
            builder.Append(character);
        }

        // Windows ignora ponto/espaço no fim; se não removermos, o nome final não seria o reservado.
        string name = builder.ToString().Trim().TrimEnd('.', ' ');

        if (name.Length == 0)
        {
            error = "nome ficou vazio depois da limpeza";
            return false;
        }

        // Regra do Windows: o nome de dispositivo vale para o trecho antes do primeiro ponto
        // ("LPT9.tar.gz" também é reservado).
        if (IsReserved(name.Split('.')[0])) name = "_" + name;

        if (name.Length > MaxLength) name = Truncate(name);

        safeName = name;
        return true;
    }

    /// <summary>Acrescenta sufixo de colisão preservando a extensão: <c>nota (2).txt</c>.</summary>
    public static string WithSuffix(string safeName, int suffix)
    {
        if (suffix <= 0) return safeName;

        string extension = Path.GetExtension(safeName);
        string stem = Path.GetFileNameWithoutExtension(safeName);
        string candidate = stem + " (" + suffix + ")" + extension;

        return candidate.Length > MaxLength ? Truncate(candidate) : candidate;
    }

    public static bool IsReserved(string? stemName) =>
        !string.IsNullOrWhiteSpace(stemName) && ReservedNames.Contains(stemName.Trim());

    private static string Truncate(string name)
    {
        string extension = Path.GetExtension(name);
        if (extension.Length > MaxExtensionLength) extension = extension[..MaxExtensionLength];

        int stemBudget = MaxLength - extension.Length;
        if (stemBudget < 1) return name[..MaxLength];

        string stem = Path.GetFileNameWithoutExtension(name);
        if (stem.Length > stemBudget) stem = stem[..stemBudget];
        return stem + extension;
    }
}
