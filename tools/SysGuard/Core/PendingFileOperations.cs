using System.Runtime.InteropServices;

namespace SysGuard;

/// <summary>
/// Remoção de arquivos que não podem ser apagados agora porque a imagem ainda está em uso (a bandeja
/// antiga continua rodando a partir do exe renomeado para <c>.old</c>). O Windows não apaga, mas
/// aceita agendar a remoção para o próximo boot via <c>MoveFileEx(MOVEFILE_DELAY_UNTIL_REBOOT)</c>,
/// que grava a operação em <c>PendingFileRenameOperations</c> no registro (exige administrador).
/// </summary>
internal static class PendingFileOperations
{
    private const int MoveFileDelayUntilReboot = 0x4;

    /// <summary>Agenda a remoção de <paramref name="path"/> no próximo boot; devolve se o Windows aceitou.</summary>
    public static bool DeleteOnReboot(string path)
    {
        try
        {
            if (MoveFileEx(path, null, MoveFileDelayUntilReboot)) return true;
            int error = Marshal.GetLastWin32Error();
            Log.Error($"Não foi possível agendar a remoção de '{path}' no próximo boot (erro {error}).");
        }
        catch (Exception ex)
        {
            Log.Error($"Falha ao agendar a remoção de '{path}' no próximo boot.", ex);
        }

        return false;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "MoveFileExW")]
    private static extern bool MoveFileEx(string existingFileName, string? newFileName, int flags);
}
