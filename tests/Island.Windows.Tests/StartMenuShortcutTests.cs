using System.Runtime.InteropServices;
using Island.Windows.Shell;

namespace Island.Windows.Tests;

public sealed class StartMenuShortcutTests
{
    [Fact]
    public void Ensure_CreatesShortcutWithTargetIconAndWorkingDirectory()
    {
        string root = Path.Combine(Path.GetTempPath(), "island-shortcut-" + Guid.NewGuid().ToString("N"));
        try
        {
            string installDir = Path.Combine(root, "Programs", "DynamicIsland");
            Directory.CreateDirectory(installDir);
            string exe = Path.Combine(installDir, "DynamicIsland.exe");
            File.WriteAllBytes(exe, []);
            string lnk = Path.Combine(root, "Start Menu", "Dynamic Island.lnk");

            Assert.True(StartMenuShortcut.Ensure(lnk, exe));
            Assert.True(File.Exists(lnk));
            Assert.False(StartMenuShortcut.Ensure(lnk, exe));

            object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            object shortcut = shell.GetType().InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod,
                null, shell, [lnk])!;
            try
            {
                Type shortcutType = shortcut.GetType();
                object? Property(string name) => shortcutType.InvokeMember(name, System.Reflection.BindingFlags.GetProperty,
                    null, shortcut, null);

                Assert.Equal(exe, (string)Property("TargetPath")!, ignoreCase: true);
                Assert.Equal(installDir, (string)Property("WorkingDirectory")!, ignoreCase: true);
                Assert.Equal("Dynamic Island", (string)Property("Description")!);
                Assert.Equal($"{exe},0", (string)Property("IconLocation")!, ignoreCase: true);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shortcut);
                Marshal.FinalReleaseComObject(shell);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EnsureForInstalledApp_CreatesShortcutForCanonicalInstallFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "island-shortcut-" + Guid.NewGuid().ToString("N"));
        try
        {
            string installDir = Path.Combine(root, "Programs", "DynamicIsland");
            Directory.CreateDirectory(installDir);
            string exe = Path.Combine(installDir, "DynamicIsland.exe");
            File.WriteAllBytes(exe, []);
            string lnk = Path.Combine(root, "Dynamic Island.lnk");

            Assert.True(StartMenuShortcut.EnsureForInstalledApp(exe, installDir, lnk));
            Assert.True(File.Exists(lnk));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void EnsureForInstalledApp_SkipsExecutablesOutsideTheInstallFolder()
    {
        string root = Path.Combine(Path.GetTempPath(), "island-shortcut-" + Guid.NewGuid().ToString("N"));
        try
        {
            string installDir = Path.Combine(root, "Programs", "DynamicIsland");
            string devDir = Path.Combine(root, "bin", "Debug");
            Directory.CreateDirectory(installDir);
            Directory.CreateDirectory(devDir);
            string exe = Path.Combine(devDir, "DynamicIsland.exe");
            File.WriteAllBytes(exe, []);
            string lnk = Path.Combine(root, "Dynamic Island.lnk");

            Assert.False(StartMenuShortcut.EnsureForInstalledApp(exe, installDir, lnk));
            Assert.False(File.Exists(lnk));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }
}
