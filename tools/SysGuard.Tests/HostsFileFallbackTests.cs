namespace SysGuard.Tests;

using SysGuard;

public sealed class HostsFileFallbackTests
{
    [Fact]
    public void Hosts_is_rewritten_in_place_when_the_rename_is_blocked()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string hosts = Path.Combine(directory, "hosts");
            string backup = Path.Combine(directory, "hosts.original");
            File.WriteAllText(hosts, "127.0.0.1 localhost\r\n");

            // Segura o arquivo permitindo leitura/escrita mas NÃO delete: o rename atômico falha e o
            // fallback no lugar precisa funcionar (é o caso de antivírus segurando o hosts).
            using (var holder = new FileStream(hosts, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                bool ok = HostsFile.TryApply(hosts, backup, ["0.0.0.0 exemplo.test"], out var error);

                Assert.True(ok, error);
                string content = File.ReadAllText(hosts);
                Assert.Contains("exemplo.test", content);
                Assert.Contains("localhost", content);
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void The_normal_path_still_writes_the_section_and_the_backup()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string hosts = Path.Combine(directory, "hosts");
            string backup = Path.Combine(directory, "hosts.original");
            File.WriteAllText(hosts, "127.0.0.1 localhost\r\n");

            Assert.True(HostsFile.TryApply(hosts, backup, ["0.0.0.0 bloqueado.test"], out var error), error);

            string content = File.ReadAllText(hosts);
            Assert.Contains("bloqueado.test", content);
            Assert.True(File.Exists(backup));

            // Restaurar volta ao original.
            Assert.True(HostsFile.TryRestore(hosts, backup, out var restoreError), restoreError);
            Assert.DoesNotContain("bloqueado.test", File.ReadAllText(hosts));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}
