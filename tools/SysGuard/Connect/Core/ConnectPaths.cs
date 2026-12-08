namespace SysGuard.Connect;

/// <summary>
/// Caminhos do módulo Connect, todos sob <c>%LocalAppData%\SysGuard\Connect</c>.
/// O bloqueador guarda estado em <c>%ProgramData%\SysGuard</c> (SYSTEM/Administradores); nada do
/// Connect escreve lá e o agente não lê <c>config.dat</c>. Esta pasta pertence ao usuário, então não
/// há elevação e não há chance de um bug do Connect apagar estado da proteção.
/// </summary>
internal static class ConnectPaths
{
    public const string FolderName = "Connect";

    /// <summary>Raiz do módulo, por usuário.</summary>
    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        AppInfo.AppName,
        FolderName);

    /// <summary>Log próprio (nunca o <c>%TEMP%\SysGuard.log</c> da bandeja nem o log dos serviços).</summary>
    public static string LogPath => Path.Combine(Root, "connect.log");

    /// <summary>Diagnósticos exportados (JSON) — opcionais, gerados só por pedido explícito.</summary>
    public static string DiagnosticsDirectory => Path.Combine(Root, "diagnostics");

    /// <summary>Cria a pasta e devolve <c>null</c>; em falha devolve a mensagem (sem lançar).</summary>
    public static string? TryEnsure(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return ex.Message;
        }
    }
}
