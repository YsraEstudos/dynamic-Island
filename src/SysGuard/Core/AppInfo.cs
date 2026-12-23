using System.Reflection;

namespace SysGuard;

/// <summary>Nome e versão usados pelo Guardion Connect e pela limpeza do bloqueio antigo.</summary>
internal static class AppInfo
{
    public const string AppName = "SysGuard";

    /// <summary>Versão do assembly, usada em logs e na UI.</summary>
    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "1.0.0";
}
