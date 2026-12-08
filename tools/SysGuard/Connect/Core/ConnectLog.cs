using System.Text;

namespace SysGuard.Connect;

/// <summary>
/// Log próprio do Connect. Não usa <see cref="Log"/> de propósito: aquele guarda um caminho estático
/// por processo e rotaciona com <c>File.Move</c>, então dois processos (bandeja e agente) disputariam
/// o mesmo arquivo. Aqui o arquivo é <c>%LocalAppData%\SysGuard\Connect\connect.log</c>, com um gate
/// em memória para as threads do Connect e sem nunca lançar — log não pode derrubar a UI.
/// </summary>
internal static class ConnectLog
{
    private const long MaxBytes = 256 * 1024;

    private static readonly object Gate = new();
    private static string? _filePath;

    /// <summary>Caminho em uso; <c>null</c> enquanto o log não foi inicializado.</summary>
    public static string? FilePath
    {
        get
        {
            lock (Gate) return _filePath;
        }
    }

    public static void Init(string path)
    {
        lock (Gate)
        {
            _filePath = path;
            try
            {
                var directory = System.IO.Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            }
            catch
            {
                // Sem pasta de log o módulo continua funcionando, só fica sem diagnóstico.
            }
        }
    }

    public static void Info(string message) => Write("INFO ", message, null);

    public static void Warn(string message) => Write("WARN ", message, null);

    public static void Error(string message, Exception? exception = null) => Write("ERROR", message, exception);

    private static void Write(string level, string message, Exception? exception)
    {
        lock (Gate)
        {
            if (_filePath is null) return;

            try
            {
                RotateIfNeeded();
                var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] {message}";
                if (exception is not null)
                {
                    line += Environment.NewLine + "  " + exception.GetType().FullName + ": " + exception.Message
                        + Environment.NewLine + "  " + exception.StackTrace;
                }

                File.AppendAllText(_filePath, line + Environment.NewLine, Encoding.UTF8);
            }
            catch
            {
                // Ignorado de propósito: um problema de log não pode interromper a descoberta.
            }
        }
    }

    private static void RotateIfNeeded()
    {
        if (_filePath is null) return;
        var info = new FileInfo(_filePath);
        if (!info.Exists || info.Length < MaxBytes) return;

        try
        {
            var old = _filePath + ".1";
            if (File.Exists(old)) File.Delete(old);
            File.Move(_filePath, old);
        }
        catch
        {
            // Se não der para rotacionar, segue anexando.
        }
    }
}
