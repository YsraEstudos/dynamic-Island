namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class ConnectActivationTests
{
    [Fact]
    public async Task An_existing_instance_receives_open_and_explorer_requests()
    {
        var temp = TestPaths.NewDirectory();
        try
        {
            string name = "GuardionConnect.test." + Guid.NewGuid().ToString("N");
            string file = Path.Combine(temp, "arquivo com espaços.txt");
            File.WriteAllText(file, "teste");
            var requests = System.Threading.Channels.Channel.CreateUnbounded<string?>();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var server = ConnectActivationPipe.ListenAsync(name, path => requests.Writer.TryWrite(path), timeout.Token);
            try
            {
                Assert.True(ConnectActivationPipe.Send(name, null));
                Assert.Null(await requests.Reader.ReadAsync(timeout.Token));
                Assert.True(ConnectActivationPipe.Send(name, file));
                Assert.Equal(file, await requests.Reader.ReadAsync(timeout.Token));
                string folder = Path.Combine(temp, "pasta com espaços");
                Directory.CreateDirectory(folder);
                Assert.True(ConnectActivationPipe.Send(name, folder));
                Assert.Equal(folder, await requests.Reader.ReadAsync(timeout.Token));
            }
            finally
            {
                await timeout.CancelAsync();
                await server;
            }
        }
        finally { TestPaths.TryDelete(temp); }
    }
}

public sealed class AutostartTests
{
    private const string Exe = @"C:\Program Files\SysGuard\SysGuard.exe";

    [Fact]
    public void The_command_quotes_a_path_with_spaces()
    {
        string command = AutostartManager.BuildCommand(Exe, AutostartManager.Arguments);

        Assert.StartsWith("\"" + Exe + "\"", command, StringComparison.Ordinal);
        Assert.Contains("--connect-agent", command, StringComparison.Ordinal);
        Assert.Contains("--autostart", command, StringComparison.Ordinal);
    }

    [Fact]
    public void An_already_quoted_path_is_not_quoted_twice()
    {
        string command = AutostartManager.BuildCommand("\"" + Exe + "\"", "--connect-agent");

        Assert.Equal("\"" + Exe + "\" --connect-agent", command);
    }

    [Fact]
    public void Enabled_reports_whether_the_value_points_here()
    {
        var store = new MemoryAutostartStore();
        var manager = new AutostartManager(store, Exe);

        Assert.False(manager.IsEnabled);
        Assert.Null(manager.CurrentCommand);

        Assert.True(manager.Enable(out var error), error);
        Assert.True(manager.IsEnabled);
        Assert.False(manager.IsStale);
        Assert.Equal(manager.ExpectedCommand, store.Read(AutostartManager.ValueName));

        Assert.True(manager.Disable(out error), error);
        Assert.False(manager.IsEnabled);
        Assert.False(manager.IsStale);
    }

    [Fact]
    public void A_value_pointing_elsewhere_is_stale_not_enabled()
    {
        var store = new MemoryAutostartStore();
        var manager = new AutostartManager(store, Exe);

        store.Write(AutostartManager.ValueName, "\"C:\\Outro Lugar\\SysGuard.exe\" --connect-agent --autostart", out _);

        Assert.False(manager.IsEnabled);
        Assert.True(manager.IsStale);

        // Reativar corrige o caminho.
        Assert.True(manager.Enable(out _));
        Assert.True(manager.IsEnabled);
        Assert.False(manager.IsStale);
    }

    [Fact]
    public void Disabling_when_nothing_is_set_is_harmless()
    {
        var manager = new AutostartManager(new MemoryAutostartStore(), Exe);

        Assert.True(manager.Disable(out var error), error);
        Assert.False(manager.IsEnabled);
    }
}

public sealed class StartupCleanupTests
{
    [Fact]
    public void Old_orphan_parts_are_removed_and_fresh_ones_are_kept()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string oldPart = Path.Combine(directory, "velho.part");
            string freshPart = Path.Combine(directory, "novo.part");
            File.WriteAllBytes(oldPart, new byte[16]);
            File.WriteAllBytes(freshPart, new byte[16]);

            DateTime twoDaysAgo = DateTime.UtcNow.AddDays(-2);
            File.SetLastWriteTimeUtc(oldPart, twoDaysAgo);

            int removed = ConnectStartupCleanup.Run(extraStagingDirectories: [directory]);

            Assert.True(removed >= 1);
            Assert.False(File.Exists(oldPart), "o .part órfão vencido deveria sair");
            Assert.True(File.Exists(freshPart), "o .part novo não pode sair");
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void A_part_with_a_sidecar_is_left_to_the_partial_store()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string part = Path.Combine(directory, "retomavel.part");
            string sidecar = Path.Combine(directory, "retomavel" + PartialTransferStore.SidecarSuffix);
            File.WriteAllBytes(part, new byte[8]);
            File.WriteAllText(sidecar, "{\"verifiedBytes\":8}");

            DateTime twoDaysAgo = DateTime.UtcNow.AddDays(-2);
            File.SetLastWriteTimeUtc(part, twoDaysAgo);
            File.SetLastWriteTimeUtc(sidecar, DateTime.UtcNow);

            ConnectStartupCleanup.Run(extraStagingDirectories: [directory]);

            Assert.True(File.Exists(part), "um parcial ainda válido não pode ser apagado como órfão");
            Assert.True(File.Exists(sidecar));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Expired_partials_with_sidecars_are_removed()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PartialTransferStore(directory, ttl: TimeSpan.FromSeconds(1));
            Assert.True(store.TryCreate("abc", out var partial, out var error), error);
            File.WriteAllBytes(partial!.PartPath, new byte[4]);
            partial.Save(4, out _);

            File.SetLastWriteTimeUtc(partial.PartPath, DateTime.UtcNow.AddMinutes(-10));
            File.SetLastWriteTimeUtc(Path.Combine(directory, "abc" + PartialTransferStore.SidecarSuffix), DateTime.UtcNow.AddMinutes(-10));

            int removed = ConnectStartupCleanup.Run(maxAge: TimeSpan.FromSeconds(1), extraStagingDirectories: [directory]);

            Assert.True(removed >= 1);
            Assert.False(File.Exists(partial.PartPath));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Old_temporary_staging_directories_are_removed()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string oldDirectory = Path.Combine(directory, "sysguard-old");
            Directory.CreateDirectory(oldDirectory);
            File.WriteAllBytes(Path.Combine(oldDirectory, "pedaco.part"), new byte[4]);
            Directory.SetLastWriteTimeUtc(oldDirectory, DateTime.UtcNow.AddDays(-3));

            string freshDirectory = Path.Combine(directory, "sysguard-new");
            Directory.CreateDirectory(freshDirectory);

            ConnectStartupCleanup.Run(extraStagingDirectories: [directory]);

            Assert.False(Directory.Exists(oldDirectory), "pasta de staging velha deveria sair");
            Assert.True(Directory.Exists(freshDirectory), "pasta recente não pode sair");
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void A_missing_directory_is_not_an_error()
    {
        Assert.Equal(0, ConnectStartupCleanup.Run(extraStagingDirectories: [Path.Combine(Path.GetTempPath(), "nao-existe-" + Guid.NewGuid().ToString("N"))]));
    }
}
