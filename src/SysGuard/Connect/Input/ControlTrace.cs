using System.Globalization;
using System.Text;
using System.Threading.Channels;

namespace SysGuard.Connect;

/// <summary>
/// Rastreio estruturado da sessão de controle remoto: uma linha JSON por evento em
/// %LocalAppData%\SysGuard\Connect\control-trace.log (rotação simples em 4 MB).
/// O connect.log comum só registra inícios/fins — enquanto a sessão está suprimindo o ponteiro
/// local ele fica mudo justamente quando o sintoma "mouse preso no outro PC" acontece. Este
/// arquivo registra captura, amostras periódicas do estimador de posição remota, heartbeat,
/// contadores de movimento e toda liberação, para reconstruir o estado depois.
/// A escrita é assíncrona (canal + tarefa única): o gancho só enfileira a linha pronta, nunca
/// toca o disco — diagnóstico lento não pode virar gancho lento (o Windows remove hooks lentos).
/// Falhas de E/S são engolidas: diagnóstico nunca derruba o controle.
/// </summary>
internal static class ControlTrace
{
    private static readonly Channel<string> Queue = Channel.CreateBounded<string>(
        new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropWrite,
        });
    private static int _started;

    private const long MaxBytes = 4 * 1024 * 1024;

    /// <summary>Caminho do arquivo (sobrescrevível em teste).</summary>
    internal static string? PathOverride;

    internal static string TracePath => PathOverride ?? Path.Combine(ConnectPaths.Root, "control-trace.log");

    /// <summary>Enfileira um evento. Nunca bloqueia nem lança para o chamador.</summary>
    public static void Write(string evt, params (string Key, object? Value)[] fields)
    {
        try
        {
            EnsureWorker();
            Queue.Writer.TryWrite(BuildLine(evt, fields));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
            // Diagnóstico é melhor-esforço.
        }
    }

    internal static string BuildLine(string evt, IReadOnlyList<(string Key, object? Value)> fields)
    {
        var sb = new StringBuilder(256);
        sb.Append('{');
        AppendField(sb, "ts", DateTimeOffset.Now.ToString("o", CultureInfo.InvariantCulture));
        AppendField(sb, "ev", evt);
        foreach (var (key, value) in fields) AppendField(sb, key, value);
        sb.Append('}');
        return sb.ToString();
    }

    /// <summary>Acrescenta UMA linha já formatada ao arquivo (tarefa de drenagem e teste).</summary>
    internal static void AppendLine(string line)
    {
        string path = TracePath;
        RotateIfNeeded(path);
        File.AppendAllText(path, line + Environment.NewLine);
    }

    private static void EnsureWorker()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0)
            _ = Task.Run(DrainAsync);
    }

    private static async Task DrainAsync()
    {
        try
        {
            await foreach (string line in Queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                try { AppendLine(line); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or InvalidOperationException) { }
    }

    private static void RotateIfNeeded(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < MaxBytes) return;
            string old = path + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(path, old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException) { }
    }

    private static void AppendField(StringBuilder sb, string key, object? value)
    {
        if (sb.Length > 1) sb.Append(',');
        sb.Append('"').Append(Escape(key)).Append("\":");
        switch (value)
        {
            case null:
                sb.Append("null");
                break;
            case string s:
                sb.Append('"').Append(Escape(s)).Append('"');
                break;
            case bool b:
                sb.Append(b ? "true" : "false");
                break;
            case double d when double.IsFinite(d):
                sb.Append(d.ToString("0.####", CultureInfo.InvariantCulture));
                break;
            case float f when float.IsFinite(f):
                sb.Append(((double)f).ToString("0.####", CultureInfo.InvariantCulture));
                break;
            case IFormattable f:
                sb.Append(f.ToString(null, CultureInfo.InvariantCulture));
                break;
            default:
                sb.Append('"').Append(Escape(value.ToString() ?? "")).Append('"');
                break;
        }
    }

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }

        return sb.ToString();
    }
}
