using System.Runtime.InteropServices;
using System.Text;

namespace Island.Windows.Shell;

/// <summary>
/// Keeps the per-user Start Menu shortcut ("Dynamic Island") in sync with the installed executable.
/// Only the canonical per-user install folder (%LocalAppData%\Programs\DynamicIsland) is handled, so demo,
/// smoke-test, dev and test runs never repoint or create the user's Start Menu entry.
/// </summary>
public static class StartMenuShortcut
{
    public const string ShortcutFileName = "Dynamic Island.lnk";
    private const string Description = "Dynamic Island";
    private const uint SlgpRawPath = 4;
    private static readonly Guid ShellLinkClsid = new("00021401-0000-0000-C000-000000000046");

    /// <summary>%APPDATA%\Microsoft\Windows\Start Menu\Programs\Dynamic Island.lnk</summary>
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutFileName);

    /// <summary>%LocalAppData%\Programs\DynamicIsland</summary>
    public static string InstalledDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "DynamicIsland");

    /// <summary>
    /// Creates or repairs the Start Menu shortcut when the running executable is the installed copy.
    /// Returns true when the shortcut was written; false when it was skipped or already up to date.
    /// </summary>
    public static bool EnsureForInstalledApp() =>
        EnsureForInstalledApp(Environment.ProcessPath, InstalledDirectory, DefaultPath);

    internal static bool EnsureForInstalledApp(string? processPath, string installedDirectory, string shortcutPath)
    {
        if (string.IsNullOrWhiteSpace(processPath)) return false;
        string fullExe = Path.GetFullPath(processPath);
        if (!Path.GetFileName(fullExe).Equals("DynamicIsland.exe", StringComparison.OrdinalIgnoreCase)) return false;
        if (!File.Exists(fullExe)) return false;

        string fullInstall = Path.TrimEndingDirectorySeparator(Path.GetFullPath(installedDirectory));
        string? exeDirectory = Path.GetDirectoryName(fullExe);
        if (!string.Equals(exeDirectory, fullInstall, StringComparison.OrdinalIgnoreCase)) return false;

        return Ensure(shortcutPath, fullExe);
    }

    /// <summary>
    /// Creates or updates a shortcut at <paramref name="shortcutPath"/> pointing to <paramref name="targetPath"/>,
    /// using the target executable's embedded icon. Returns true when the shortcut was written, false when the
    /// existing shortcut already matches.
    /// </summary>
    public static bool Ensure(string shortcutPath, string targetPath)
    {
        string fullShortcut = Path.GetFullPath(shortcutPath);
        string fullTarget = Path.GetFullPath(targetPath);
        if (IsUpToDate(fullShortcut, fullTarget)) return false;

        string? directory = Path.GetDirectoryName(fullShortcut);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        object com = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellLinkClsid, throwOnError: true)!)!;
        try
        {
            var link = (IShellLinkW)com;
            link.SetPath(fullTarget);
            link.SetWorkingDirectory(Path.GetDirectoryName(fullTarget) ?? string.Empty);
            link.SetDescription(Description);
            link.SetIconLocation(fullTarget, 0);
            ((IPersistFile)com).Save(fullShortcut, fRemember: true);
        }
        finally
        {
            Marshal.FinalReleaseComObject(com);
        }

        return true;
    }

    private static bool IsUpToDate(string shortcutPath, string targetPath)
    {
        if (!File.Exists(shortcutPath)) return false;

        object? com = null;
        try
        {
            com = Activator.CreateInstance(Type.GetTypeFromCLSID(ShellLinkClsid, throwOnError: true)!)!;
            ((IPersistFile)com).Load(shortcutPath, 0);
            var link = (IShellLinkW)com;

            var target = new StringBuilder(1024);
            link.GetPath(target, target.Capacity, IntPtr.Zero, SlgpRawPath);
            var icon = new StringBuilder(1024);
            link.GetIconLocation(icon, icon.Capacity, out int iconIndex);

            return string.Equals(target.ToString(), targetPath, StringComparison.OrdinalIgnoreCase)
                && string.Equals(icon.ToString(), targetPath, StringComparison.OrdinalIgnoreCase)
                && iconIndex == 0;
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            // Unreadable or foreign .lnk: overwrite it with a fresh shortcut.
            return false;
        }
        finally
        {
            if (com is not null) Marshal.FinalReleaseComObject(com);
        }
    }

    [ComImport]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, uint fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out ushort pwHotkey);
        void SetHotkey(ushort wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, uint dwReserved);
        void Resolve(IntPtr hwnd, uint fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }

    [ComImport]
    [Guid("0000010b-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFile
    {
        void GetClassID(out Guid pClassID);
        [PreserveSig]
        int IsDirty();
        void Load([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, uint dwMode);
        void Save([MarshalAs(UnmanagedType.LPWStr)] string pszFileName, [MarshalAs(UnmanagedType.Bool)] bool fRemember);
        void SaveCompleted([MarshalAs(UnmanagedType.LPWStr)] string pszFileName);
        void GetCurFile([MarshalAs(UnmanagedType.LPWStr)] out string ppszFileName);
    }
}
