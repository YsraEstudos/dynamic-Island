using Microsoft.Win32;

namespace SysGuard.Connect;

/// <summary>Onde a entrada do Explorer mora. Só HKCU — sem admin, sem instalar nada.</summary>
internal interface IShellRegistry
{
    bool IsInstalled();

    string? ReadCommand();

    bool Install(string command, out string? error);

    bool Uninstall(out string? error);
}

/// <summary>
/// Entrada "Enviar pelo Guardion Connect" no menu de contexto de qualquer arquivo
/// (<c>HKCU\Software\Classes\*\shell\GuardionConnect</c>). O comando chama o exe com <c>--send "%1"</c>;
/// quem decide para qual par enviar é a janela que abre.
/// </summary>
internal sealed class ShellIntegration
{
    public const string MenuLabel = "Enviar pelo Guardion Connect";

    private readonly IShellRegistry _registry;

    public ShellIntegration(IShellRegistry registry, string executablePath)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("caminho vazio", nameof(executablePath));

        ExecutablePath = executablePath;
    }

    public string ExecutablePath { get; }

    public string ExpectedCommand => BuildCommand(ExecutablePath);

    public bool IsInstalled => _registry.IsInstalled();

    /// <summary>Instalada, mas apontando para outro caminho (app movido/atualizado).</summary>
    public bool IsStale =>
        _registry.ReadCommand() is { Length: > 0 } command
        && !string.Equals(command.Trim(), ExpectedCommand, StringComparison.OrdinalIgnoreCase);

    public string? CurrentCommand => _registry.ReadCommand();

    public bool Install(out string? error) => _registry.Install(ExpectedCommand, out error);

    public bool Uninstall(out string? error) => _registry.Uninstall(out error);

    /// <summary>Linha de comando do menu: caminho entre aspas e <c>%1</c> também entre aspas.</summary>
    public static string BuildCommand(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) throw new ArgumentException("caminho vazio", nameof(executablePath));

        string trimmed = executablePath.Trim();
        string quoted = trimmed.StartsWith('"') ? trimmed : '"' + trimmed.TrimEnd('"') + '"';
        return quoted + " " + Arguments;
    }

    /// <summary>Argumentos do menu: o Explorer substitui <c>%1</c> pelo arquivo selecionado.</summary>
    public const string Arguments = "--send \"%1\"";

    public static string ResolveExecutable() => Path.Combine(AppContext.BaseDirectory, "SysGuard.exe");

    /// <summary>Estado atual para a UI (nunca lança).</summary>
    public static bool IsInstalledForUi()
    {
        try
        {
            return new WindowsShellRegistry().IsInstalled();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return false;
        }
    }
}

/// <summary>Leitura/escrita em <c>HKCU\Software\Classes\*\shell\GuardionConnect</c>.</summary>
internal sealed class WindowsShellRegistry : IShellRegistry
{
    private const string MenuKey = @"Software\Classes\*\shell\GuardionConnect";
    private const string CommandKey = MenuKey + @"\command";

    public bool IsInstalled() => ReadCommand() is { Length: > 0 };

    public string? ReadCommand()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(CommandKey, writable: false);
            return key?.GetValue(null) as string;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            ConnectLog.Warn("Connect: não foi possível ler o menu do Explorer: " + ex.Message);
            return null;
        }
    }

    public bool Install(string command, out string? error)
    {
        error = null;
        try
        {
            using var menu = Registry.CurrentUser.CreateSubKey(MenuKey, writable: true);
            if (menu is null)
            {
                error = "chave do menu indisponível";
                return false;
            }

            menu.SetValue(null, ShellIntegration.MenuLabel, RegistryValueKind.String);
            menu.SetValue("Icon", '"' + ShellIntegration.ResolveExecutable() + '"', RegistryValueKind.String);

            using var commandKey = Registry.CurrentUser.CreateSubKey(CommandKey, writable: true);
            if (commandKey is null)
            {
                error = "chave do comando indisponível";
                return false;
            }

            commandKey.SetValue(null, command, RegistryValueKind.String);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }

    public bool Uninstall(out string? error)
    {
        error = null;
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(MenuKey, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            error = ex.Message;
            return false;
        }
    }
}

/// <summary>Store em memória, para teste e para ambiente sem HKCU gravável.</summary>
internal sealed class MemoryShellRegistry : IShellRegistry
{
    private string? _command;

    public bool IsInstalled() => _command is { Length: > 0 };

    public string? ReadCommand() => _command;

    public bool Install(string command, out string? error)
    {
        error = null;
        _command = command;
        return true;
    }

    public bool Uninstall(out string? error)
    {
        error = null;
        _command = null;
        return true;
    }
}
