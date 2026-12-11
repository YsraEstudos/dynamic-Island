using System.Diagnostics;
using System.Text;
using System.Threading;

namespace SysGuard;

/// <summary>
/// Manutenção do arquivo hosts: um bloco delimitado por marcadores, sempre precedido do conteúdo
/// original guardado em backup. A restauração devolve o arquivo exatamente como era.
/// </summary>
internal static class HostsFile
{
    public const string BeginMarker = "# >>> SysGuard protection (managed automatically) >>>";
    public const string EndMarker = "# <<< SysGuard protection <<<";

    /// <summary>Junta o conteúdo original com o bloco de bloqueio (idempotente).</summary>
    public static string Compose(string original, IEnumerable<string> sectionLines)
    {
        var builder = new StringBuilder(original.Length + 256 * 1024);

        var stripped = StripSection(original);
        if (stripped.Length > 0)
        {
            builder.Append(stripped.TrimEnd('\r', '\n'));
            builder.Append('\n');
        }

        builder.Append('\n').Append(BeginMarker).Append('\n');
        foreach (var line in sectionLines)
        {
            builder.Append(line).Append('\n');
        }

        builder.Append(EndMarker).Append('\n');
        return builder.ToString();
    }

    public static bool HasSection(string content) =>
        content.Contains(BeginMarker, StringComparison.Ordinal);

    /// <summary>
    /// Remove o bloco gerenciado (e a linha em branco de separação), preservando o resto. Sempre
    /// normaliza as quebras de linha para "\n", o que torna <see cref="Compose"/> idempotente.
    /// </summary>
    public static string StripSection(string content)
    {
        var normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
        if (!HasSection(normalized)) return normalized;

        var lines = normalized.Split('\n');
        var kept = new List<string>(lines.Length);
        var inside = false;
        foreach (var line in lines)
        {
            if (!inside && line.Trim() == BeginMarker)
            {
                inside = true;
                continue;
            }

            if (inside)
            {
                if (line.Trim() == EndMarker) inside = false;
                continue;
            }

            kept.Add(line);
        }

        // Tira a linha em branco extra que Compose coloca antes do bloco.
        while (kept.Count > 0 && kept[^1].Trim().Length == 0) kept.RemoveAt(kept.Count - 1);
        return kept.Count == 0 ? string.Empty : string.Join('\n', kept) + "\n";
    }

    /// <summary>
    /// Garante que o conteúdo atual (antes de qualquer bloqueio) está guardado. Se já existe backup,
    /// não sobrescreve: o original de uma instalação anterior continua valendo.
    /// </summary>
    public static void EnsureOriginalSnapshot(string hostsPath, string backupPath)
    {
        if (File.Exists(backupPath)) return;

        var directory = Path.GetDirectoryName(backupPath);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        var bytes = File.Exists(hostsPath) ? File.ReadAllBytes(hostsPath) : Array.Empty<byte>();
        var text = Encoding.UTF8.GetString(bytes);
        if (HasSection(text)) bytes = Encoding.UTF8.GetBytes(StripSection(text));

        File.WriteAllBytes(backupPath, bytes);
    }

    /// <summary>Aplica o bloco de bloqueio. Devolve false (e não lança) em erro de I/O.
    /// Travas transitórias (antivírus/DNS segurando o arquivo) são repetidas até o orçamento
    /// de repetição; o padrão é curto porque a reaplicação periódica do serviço tenta de novo.</summary>
    public static bool TryApply(string hostsPath, string backupPath, IReadOnlyList<string> sectionLines, out string? error, TimeSpan? retryBudget = null)
    {
        error = null;
        try
        {
            EnsureOriginalSnapshot(hostsPath, backupPath);
            var original = File.Exists(backupPath)
                ? File.ReadAllText(backupPath, Encoding.UTF8)
                : string.Empty;
            var content = Compose(original, sectionLines);
            WritePreservingAttributes(hostsPath, Encoding.UTF8.GetBytes(content), retryBudget ?? TimeSpan.FromSeconds(15));
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("Falha ao aplicar o arquivo hosts.", ex);
            return false;
        }
    }

    /// <summary>Volta o hosts ao original guardado (ou só remove o bloco, se o backup sumiu).
    /// O orçamento de repetição padrão é longo: este é o caminho do desbloqueio/desinstalação,
    /// onde o usuário está esperando e uma trava transitória não pode abortar a operação.</summary>
    public static bool TryRestore(string hostsPath, string backupPath, out string? error, TimeSpan? retryBudget = null)
    {
        error = null;
        try
        {
            if (File.Exists(backupPath))
            {
                byte[] original = File.ReadAllBytes(backupPath);
                string text = Encoding.UTF8.GetString(original);
                if (HasSection(text))
                {
                    if (!text.Contains(EndMarker, StringComparison.Ordinal))
                        throw new InvalidDataException("O backup do hosts contém um bloco de proteção incompleto.");
                    original = Encoding.UTF8.GetBytes(StripSection(text));
                }
                RestoreBytes(hostsPath, original, retryBudget);
                return true;
            }

            if (!File.Exists(hostsPath)) return true;
            var content = File.ReadAllText(hostsPath, Encoding.UTF8);
            if (!HasSection(content)) return true;
            if (!content.Contains(EndMarker, StringComparison.Ordinal))
                throw new InvalidDataException("O hosts contém um bloco de proteção incompleto.");
            RestoreBytes(hostsPath, Encoding.UTF8.GetBytes(StripSection(content)), retryBudget);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log.Error("Falha ao restaurar o arquivo hosts.", ex);
            return false;
        }
    }

    private static void RestoreBytes(string path, byte[] original, TimeSpan? retryBudget)
    {
        try
        {
            if (File.ReadAllBytes(path).AsSpan().SequenceEqual(original)) return;
        }
        catch (IOException)
        {
            // Arquivo ausente ou ocupado: a rotina de gravação ainda pode restaurá-lo.
        }

        WritePreservingAttributes(path, original, retryBudget ?? TimeSpan.FromSeconds(120));
        if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(original))
            throw new IOException("O conteúdo restaurado do hosts não pôde ser confirmado.");
    }

    /// <summary>
    /// Grava preservando atributos, repetindo enquanto outro processo segurar o arquivo.
    /// Cada tentativa usa a troca atômica (temp + move), que é o caminho normal; se o rename for
    /// negado — antivírus/CFA segurando o arquivo, por exemplo — reescreve **no lugar**, que só
    /// precisa de permissão de escrita no arquivo. O hosts é pequeno; reescrever não perde nada.
    /// Travas transitórias são o caso comum em desbloqueio (visto em log de campo: a restauração
    /// falhava na hora e a operação abortava, mesmo a trava se soltando segundos depois), por isso
    /// a repetição com espera exponencial até estourar o orçamento — a última exceção então sobe
    /// para quem chamou decidir (abortar ou tentar no próximo ciclo).
    /// </summary>
    private static void WritePreservingAttributes(string path, byte[] bytes, TimeSpan retryBudget)
    {
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        FileAttributes attributes = 0;
        var existed = File.Exists(path);
        if (existed) attributes = File.GetAttributes(path);

        var stopwatch = Stopwatch.StartNew();
        var loggedAtomicFailure = false;
        var retried = false;
        var delayMs = 100;
        while (true)
        {
            try
            {
                TryWriteOnce(path, bytes, attributes, existed, ref loggedAtomicFailure);
                if (retried) Log.Info("Hosts gravado após nova tentativa (arquivo estava ocupado por outro processo).");
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var remaining = retryBudget - stopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    try { File.Delete(path + ".sysguard.tmp"); } catch { }
                    throw;
                }

                retried = true;
                var sleepMs = (int)Math.Min(delayMs, Math.Max(1, remaining.TotalMilliseconds));
                Thread.Sleep(sleepMs);
                delayMs = Math.Min(delayMs * 2, 2000);
            }
        }
    }

    private static void TryWriteOnce(string path, byte[] bytes, FileAttributes attributes, bool existed, ref bool loggedAtomicFailure)
    {
        if (existed && (attributes & FileAttributes.ReadOnly) != 0
            && (File.GetAttributes(path) & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);

        try
        {
            try
            {
                var temp = path + ".sysguard.tmp";
                File.WriteAllBytes(temp, bytes);
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (!loggedAtomicFailure)
                {
                    Log.Info("Troca atômica do hosts falhou; reescrevendo no lugar: " + ex.Message);
                    loggedAtomicFailure = true;
                }
            }

            using var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            stream.SetLength(0);
            stream.Write(bytes, 0, bytes.Length);
            stream.Flush(flushToDisk: true);
        }
        finally
        {
            if (existed && File.Exists(path)) File.SetAttributes(path, attributes);
        }
    }
}
