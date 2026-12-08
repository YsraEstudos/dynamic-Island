using System.Runtime.InteropServices;

namespace SysGuard.Connect;

/// <summary>
/// Resolve a pasta de Downloads pelo shell (<c>SHGetKnownFolderPath</c>), nunca presumindo
/// <c>%USERPROFILE%\Downloads</c> — o usuário pode ter movido a pasta ou estar com OneDrive.
/// </summary>
internal static class KnownDownloads
{
    private static readonly Guid DownloadsFolderId = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>Caminho para receber arquivos. Sempre devolve algo utilizável (último recurso: TEMP).</summary>
    public static string Resolve() => TryResolve(out var path, out _) && path is not null ? path : Path.GetTempPath();

    public static bool TryResolve(out string? path, out string? error)
    {
        path = null;
        error = null;

        string? fromShell = null;
        try
        {
            var id = DownloadsFolderId;
            int result = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out IntPtr pointer);
            if (result == 0 && pointer != IntPtr.Zero)
            {
                try
                {
                    fromShell = Marshal.PtrToStringUni(pointer);
                }
                finally
                {
                    CoTaskMemFree(pointer);
                }
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            error = "shell32 indisponível: " + ex.Message;
        }

        foreach (var candidate in Candidates(fromShell))
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;

            try
            {
                Directory.CreateDirectory(candidate);
                if (Directory.Exists(candidate))
                {
                    path = candidate;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error ??= ex.Message;
            }
        }

        path = Path.GetTempPath();
        error ??= "Downloads do usuário indisponível; usando a pasta temporária";
        return false;
    }

    private static IEnumerable<string?> Candidates(string? fromShell)
    {
        yield return fromShell;

        string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(profile)) yield return Path.Combine(profile, "Downloads");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath(ref Guid folderId, uint flags, IntPtr token, out IntPtr path);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pointer);
}
