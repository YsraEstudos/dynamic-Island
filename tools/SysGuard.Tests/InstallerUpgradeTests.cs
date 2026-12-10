namespace SysGuard.Tests;

using System.Diagnostics;
using SysGuard;

/// <summary>
/// Regressão da atualização do SysGuard (1.0 → 1.1): a bandeja antiga continuava rodando a partir do
/// exe instalado e o Windows recusava substituir/apagar a imagem em uso ("Access to the path is
/// denied"), abortando a instalação. A troca agora renomeia o exe em uso antes de pôr o novo no lugar.
/// </summary>
public sealed class InstallerUpgradeTests
{
    [Fact]
    public void Replace_creates_target_when_it_does_not_exist()
    {
        string directory = TestPaths.NewDirectory();
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            string incoming = Path.Combine(directory, "novo.exe");
            File.WriteAllText(incoming, "novo");

            string? error = ServiceInstaller.ReplaceInstalledExecutable(
                incoming, target, out string? previous, allowDeleteOnReboot: false);

            Assert.Null(error);
            Assert.False(File.Exists(previous));
            Assert.Equal("novo", File.ReadAllText(target));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Replace_swaps_target_and_removes_previous_file()
    {
        string directory = TestPaths.NewDirectory();
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            File.WriteAllText(target, "antigo");
            string incoming = Path.Combine(directory, "novo.exe");
            File.WriteAllText(incoming, "novo");

            string? error = ServiceInstaller.ReplaceInstalledExecutable(
                incoming, target, out string? previous, allowDeleteOnReboot: false);

            Assert.Null(error);
            Assert.Equal("novo", File.ReadAllText(target));
            Assert.NotNull(previous);
            Assert.False(File.Exists(previous));
            Assert.Empty(Directory.GetFiles(directory, "*.old"));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Replace_works_while_target_image_is_running()
    {
        string directory = TestPaths.NewDirectory();
        Process? running = null;
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), target);
            running = StartInUse(target);

            string incoming = Path.Combine(directory, "novo.exe");
            File.WriteAllText(incoming, "novo exe");

            string? error = ServiceInstaller.ReplaceInstalledExecutable(
                incoming, target, out string? previous, allowDeleteOnReboot: false);

            Assert.Null(error);
            Assert.Equal("novo exe", File.ReadAllText(target));
            Assert.NotNull(previous);
            Assert.True(File.Exists(previous), "a imagem em uso deveria ter sido renomeada para .old");
            Assert.False(running.HasExited, "o processo antigo continua rodando depois de renomeado");
        }
        finally
        {
            Stop(running);
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Replace_again_while_previous_old_file_is_in_use_uses_unique_name()
    {
        string directory = TestPaths.NewDirectory();
        Process? running = null;
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), target);
            running = StartInUse(target);

            string first = Path.Combine(directory, "primeiro.exe");
            File.WriteAllText(first, "primeiro");
            string? firstError = ServiceInstaller.ReplaceInstalledExecutable(
                first, target, out string? firstPrevious, allowDeleteOnReboot: false);

            // A bandeja antiga (imagem em uso) mantém o .old travado: a segunda troca precisa de outro nome.
            string second = Path.Combine(directory, "segundo.exe");
            File.WriteAllText(second, "segundo");
            string? secondError = ServiceInstaller.ReplaceInstalledExecutable(
                second, target, out string? secondPrevious, allowDeleteOnReboot: false);

            Assert.Null(firstError);
            Assert.Null(secondError);
            Assert.Equal("segundo", File.ReadAllText(target));
            Assert.NotNull(firstPrevious);
            Assert.NotNull(secondPrevious);
            Assert.NotEqual(firstPrevious, secondPrevious);
            Assert.True(File.Exists(firstPrevious), "o .old em uso continua no lugar");
            Assert.False(running.HasExited);
        }
        finally
        {
            Stop(running);
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Replace_handles_read_only_target()
    {
        string directory = TestPaths.NewDirectory();
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            File.WriteAllText(target, "antigo");
            File.SetAttributes(target, FileAttributes.ReadOnly);
            string incoming = Path.Combine(directory, "novo.exe");
            File.WriteAllText(incoming, "novo");

            string? error = ServiceInstaller.ReplaceInstalledExecutable(
                incoming, target, out _, allowDeleteOnReboot: false);

            Assert.Null(error);
            Assert.Equal("novo", File.ReadAllText(target));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Replace_with_same_path_is_a_no_op()
    {
        string directory = TestPaths.NewDirectory();
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            File.WriteAllText(target, "conteudo");

            string? error = ServiceInstaller.ReplaceInstalledExecutable(
                target, target, out string? previous, allowDeleteOnReboot: false);

            Assert.Null(error);
            Assert.Null(previous);
            Assert.Equal("conteudo", File.ReadAllText(target));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Replace_can_defer_cleanup_so_the_rollback_can_restore()
    {
        string directory = TestPaths.NewDirectory();
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            File.WriteAllText(target, "antigo");
            string incoming = Path.Combine(directory, "novo.exe");
            File.WriteAllText(incoming, "novo");

            string? error = ServiceInstaller.ReplaceInstalledExecutable(
                incoming, target, out string? previous, allowDeleteOnReboot: false, retirePrevious: false);

            Assert.Null(error);
            Assert.Equal("novo", File.ReadAllText(target));
            Assert.NotNull(previous);
            Assert.True(File.Exists(previous));
            Assert.Equal("antigo", File.ReadAllText(previous));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Missing_target_is_recovered_from_the_previous_old_file()
    {
        string directory = TestPaths.NewDirectory();
        try
        {
            string target = Path.Combine(directory, "SysGuard.exe");
            string previous = Path.Combine(directory, "SysGuard.exe.123456789.old");
            File.WriteAllText(previous, "antigo");

            bool recovered = ServiceInstaller.RecoverMissingExecutable(target);

            Assert.True(recovered);
            Assert.Equal("antigo", File.ReadAllText(target));
            Assert.False(File.Exists(previous));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void ComponentIsNewer_is_false_when_no_stamp_was_installed() =>
        Assert.False(AppInfo.ComponentIsNewer(null, "1.1.3"));

    [Theory]
    [InlineData("1.1.3", "1.1.3", false)] // igual: em dia, sem refresh
    [InlineData("1.1.2", "1.1.3", true)] // instalado mais antigo que este exe: pede refresh
    [InlineData("1.1.4", "1.1.3", false)] // instalado mais novo: não regride
    [InlineData("ilegivel", "1.1.3", false)] // carimbo corrompido: sem decisão, sem refresh
    [InlineData("", "1.1.3", false)]
    public void ComponentIsNewer_compares_installed_with_current(string installed, string current, bool expected) =>
        Assert.Equal(expected, AppInfo.ComponentIsNewer(installed, current));

    private static Process StartInUse(string exePath)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = exePath,
            Arguments = "/c ping -n 30 127.0.0.1 > nul",
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };

        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException("Não foi possível iniciar o processo de teste.");
        Thread.Sleep(500);
        if (process.HasExited)
        {
            process.Dispose();
            throw new InvalidOperationException("O processo de teste terminou antes de segurar a imagem em uso.");
        }

        return process;
    }

    private static void Stop(Process? process)
    {
        if (process is null) return;

        try
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
        catch
        {
            // Já terminou; nada a fazer.
        }
        finally
        {
            process.Dispose();
        }
    }
}
