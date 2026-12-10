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
/// Entrada "Enviar pelo Guardion Connect" no menu de contexto de arquivos
/// (<c>HKCU\Software\Classes\*\shell\GuardionConnect</c>), de pastas na lista
/// (<c>...\Directory\shell\GuardionConnect</c>) e do fundo/árvore do Explorer
/// (<c>...\Folder\shell\GuardionConnect</c>) — as três raízes levam o mesmo verbo.
/// O comando chama o exe com <c>--send "%1"</c>; quem decide para qual par enviar é a janela que abre.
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

    /// <summary>
    /// Exe atual: no app publicado fundido o processo é o <c>DynamicIsland.exe</c>, então
    /// <see cref="Environment.ProcessPath"/> é a fonte; sem ele, cai para o exe publicado ao lado.
    /// </summary>
    public static string ResolveExecutable() =>
        !string.IsNullOrEmpty(Environment.ProcessPath)
            ? Environment.ProcessPath
            : Path.Combine(AppContext.BaseDirectory, "DynamicIsland.exe");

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

/// <summary>
/// Leitura/escrita do verbo nas três raízes do Explorer: arquivos (<c>*</c>), pasta na lista
/// (<c>Directory</c>) e fundo/árvore (<c>Folder</c>) — mesmo label, ícone e comando <c>--send "%1"</c>.
/// </summary>
internal sealed class WindowsShellRegistry : IShellRegistry
{
    // Ordem importa na leitura: arquivos primeiro, depois Directory, depois Folder.
    private static readonly string[] MenuRoots =
    [
        @"Software\Classes\*\shell\GuardionConnect",
        @"Software\Classes\Directory\shell\GuardionConnect",
        @"Software\Classes\Folder\shell\GuardionConnect",
    ];

    /// <summary>Raízes do registro onde o verbo mora (para teste; a leitura segue esta ordem).</summary>
    internal static IReadOnlyList<string> MenuRootPaths => MenuRoots;

    public bool IsInstalled() => ReadCommand() is { Length: > 0 };

    public string? ReadCommand()
    {
        foreach (string root in MenuRoots)
        {
            string? command = ReadCommand(root);
            if (command is { Length: > 0 }) return command;
        }

        return null;
    }

    private static string? ReadCommand(string menuRoot)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(menuRoot + @"\command", writable: false);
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
            // O mesmo verbo nas três raízes: arquivo, pasta na lista e fundo/árvore do Explorer.
            foreach (string root in MenuRoots)
            {
                using var menu = Registry.CurrentUser.CreateSubKey(root, writable: true);
                if (menu is null)
                {
                    error = "chave do menu indisponível";
                    return false;
                }

                menu.SetValue(null, ShellIntegration.MenuLabel, RegistryValueKind.String);
                menu.SetValue("Icon", '"' + ShellIntegration.ResolveExecutable() + '"', RegistryValueKind.String);

                using var commandKey = Registry.CurrentUser.CreateSubKey(root + @"\command", writable: true);
                if (commandKey is null)
                {
                    error = "chave do comando indisponível";
                    return false;
                }

                commandKey.SetValue(null, command, RegistryValueKind.String);
            }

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
            foreach (string root in MenuRoots)
            {
                Registry.CurrentUser.DeleteSubKeyTree(root, throwOnMissingSubKey: false);
            }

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
