using Microsoft.Win32;

namespace SysGuard.Connect;

/// <summary>Onde o autostart do Connect mora. Só HKCU (o plano não quer Task Scheduler nem serviço).</summary>
internal interface IAutostartStore
{
    string? Read(string name);

    bool Write(string name, string value, out string? error);

    bool Delete(string name, out string? error);
}

/// <summary>Leitura/escrita em <c>HKCU\Software\Microsoft\Windows\CurrentVersion\Run</c>.</summary>
internal sealed class WindowsAutostartStore : IAutostartStore
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public string? Read(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: false);
            return key?.GetValue(name) as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            ConnectLog.Warn("Connect: não foi possível ler o autostart: " + ex.Message);
            return null;
        }
    }

    public bool Write(string name, string value, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (key is null)
            {
                error = "chave Run indisponível";
                return false;
            }

            key.SetValue(name, value, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool Delete(string name, out string? error)
    {
        error = null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(name, throwOnMissingValue: false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }
}

/// <summary>Store em memória, para teste e para ambientes sem HKCU gravável.</summary>
internal sealed class MemoryAutostartStore : IAutostartStore
{
    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public string? Read(string name) => _values.TryGetValue(name, out var value) ? value : null;

    public bool Write(string name, string value, out string? error)
    {
        error = null;
        _values[name] = value;
        return true;
    }

    public bool Delete(string name, out string? error)
    {
        error = null;
        _values.Remove(name);
        return true;
    }
}

/// <summary>
/// Autostart do Connect: grava/remove o valor em HKCU e sabe dizer se o que está lá aponta para **este**
/// executável (upgrade em outro diretório conta como desatualizado).
/// </summary>
internal sealed class AutostartManager
{
    public const string ValueName = "SysGuardConnect";
    public const string Arguments = "--connect-agent --autostart";

    private readonly IAutostartStore _store;

    public AutostartManager(IAutostartStore store, string executablePath, string arguments = Arguments)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("caminho vazio", nameof(executablePath));

        ExecutablePath = executablePath;
        ArgumentsValue = arguments;
    }

    public string ExecutablePath { get; }

    public string ArgumentsValue { get; }

    public string ExpectedCommand => BuildCommand(ExecutablePath, ArgumentsValue);

    public string? CurrentCommand => _store.Read(ValueName);

    /// <summary>True quando o valor existe e aponta para o executável atual (mesmo caminho e argumentos).</summary>
    public bool IsEnabled =>
        CurrentCommand is { Length: > 0 } command
        && string.Equals(command.Trim(), ExpectedCommand, StringComparison.OrdinalIgnoreCase);

    /// <summary>Gravado, mas apontando para outro caminho/versão.</summary>
    public bool IsStale =>
        CurrentCommand is { Length: > 0 } command
        && !string.Equals(command.Trim(), ExpectedCommand, StringComparison.OrdinalIgnoreCase);

    public bool Enable(out string? error) => _store.Write(ValueName, ExpectedCommand, out error);

    public bool Disable(out string? error) => _store.Delete(ValueName, out error);

    /// <summary>
    /// Comando de linha do Run. Caminho sempre entre aspas: espaço no diretório é o que quebra autostart.
    /// </summary>
    public static string BuildCommand(string executablePath, string arguments)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("caminho vazio", nameof(executablePath));

        string trimmed = executablePath.Trim();
        string quoted = trimmed.StartsWith('"') ? trimmed : '"' + trimmed.TrimEnd('"') + '"';
        return string.IsNullOrWhiteSpace(arguments) ? quoted : quoted + " " + arguments.Trim();
    }

    /// <summary>
    /// Exe atual: no app publicado fundido o processo é o <c>DynamicIsland.exe</c>, então
    /// <see cref="Environment.ProcessPath"/> é a fonte; sem ele, cai para o exe publicado ao lado.
    /// </summary>
    public static string ResolveExecutable() =>
        !string.IsNullOrEmpty(Environment.ProcessPath)
            ? Environment.ProcessPath
            : Path.Combine(AppContext.BaseDirectory, "DynamicIsland.exe");
}
