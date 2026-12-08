namespace SysGuard.Tests;

using SysGuard;

public sealed class ServiceCompanionsTests
{
    [Fact]
    public void Companions_are_copied_next_to_the_installed_exe()
    {
        var source = TestPaths.NewDirectory();
        var target = TestPaths.NewDirectory();
        try
        {
            string exe = Path.Combine(source, "SysGuard.exe");
            File.WriteAllBytes(exe, [1, 2, 3]);
            File.WriteAllBytes(Path.Combine(source, "SysGuard.dll"), [4, 5]);
            File.WriteAllText(Path.Combine(source, "SysGuard.deps.json"), "{}");
            File.WriteAllText(Path.Combine(source, "SysGuard.runtimeconfig.json"), "{}");
            File.WriteAllBytes(Path.Combine(source, "UmaDependencia.dll"), [6]);
            File.WriteAllBytes(Path.Combine(source, "SysGuard.pdb"), [7]);
            File.WriteAllText(Path.Combine(source, "leiame.txt"), "não copiar");

            string? error = ServiceInstaller.CopyCompanions(exe, Path.Combine(target, "SysGuard.exe"));

            Assert.Null(error);
            Assert.True(File.Exists(Path.Combine(target, "SysGuard.dll")));
            Assert.True(File.Exists(Path.Combine(target, "SysGuard.deps.json")));
            Assert.True(File.Exists(Path.Combine(target, "SysGuard.runtimeconfig.json")));
            Assert.True(File.Exists(Path.Combine(target, "UmaDependencia.dll")));
            Assert.False(File.Exists(Path.Combine(target, "SysGuard.pdb")), "pdb não vai para a instalação");
            Assert.False(File.Exists(Path.Combine(target, "leiame.txt")), "arquivo qualquer não é copiado");
        }
        finally
        {
            TestPaths.TryDelete(source);
            TestPaths.TryDelete(target);
        }
    }

    [Fact]
    public void An_existing_companion_is_overwritten()
    {
        var source = TestPaths.NewDirectory();
        var target = TestPaths.NewDirectory();
        try
        {
            string exe = Path.Combine(source, "SysGuard.exe");
            File.WriteAllBytes(exe, [1]);
            File.WriteAllBytes(Path.Combine(source, "SysGuard.dll"), [9, 9, 9]);
            File.WriteAllBytes(Path.Combine(target, "SysGuard.dll"), [0]);

            Assert.Null(ServiceInstaller.CopyCompanions(exe, Path.Combine(target, "SysGuard.exe")));
            Assert.Equal([9, 9, 9], File.ReadAllBytes(Path.Combine(target, "SysGuard.dll")));
        }
        finally
        {
            TestPaths.TryDelete(source);
            TestPaths.TryDelete(target);
        }
    }

    [Fact]
    public void A_single_file_build_has_nothing_to_copy()
    {
        var source = TestPaths.NewDirectory();
        var target = TestPaths.NewDirectory();
        try
        {
            string exe = Path.Combine(source, "SysGuard.exe");
            File.WriteAllBytes(exe, [1]);

            Assert.Null(ServiceInstaller.CopyCompanions(exe, Path.Combine(target, "SysGuard.exe")));
            Assert.Empty(Directory.EnumerateFiles(target));
        }
        finally
        {
            TestPaths.TryDelete(source);
            TestPaths.TryDelete(target);
        }
    }

    [Fact]
    public void A_missing_target_directory_is_reported()
    {
        var source = TestPaths.NewDirectory();
        try
        {
            string exe = Path.Combine(source, "SysGuard.exe");
            File.WriteAllBytes(exe, [1]);

            string missing = Path.Combine(Path.GetTempPath(), "nao-existe-" + Guid.NewGuid().ToString("N"), "SysGuard.exe");
            Assert.False(string.IsNullOrWhiteSpace(ServiceInstaller.CopyCompanions(exe, missing)));
        }
        finally
        {
            TestPaths.TryDelete(source);
        }
    }
}
