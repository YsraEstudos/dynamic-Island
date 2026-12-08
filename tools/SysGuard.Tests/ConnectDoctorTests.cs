namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class ConnectDoctorTests
{
    private static DoctorEntry E(string area, DoctorStatus status, string detail = "x") => new(area, status, detail);

    [Fact]
    public void A_report_lists_every_entry_with_its_status()
    {
        var report = ConnectDoctor.Format(
        [
            E("pasta de dados", DoctorStatus.Ok, @"C:\dados"),
            E("pares", DoctorStatus.Warning, "nenhum par"),
            E("porta TCP", DoctorStatus.Skip, "não testada"),
        ], DateTimeOffset.Parse("2026-12-01T10:00:00-03:00"));

        Assert.Contains("Guardion Connect", report, StringComparison.Ordinal);
        Assert.Contains("2026-12-01 10:00", report, StringComparison.Ordinal);
        Assert.Contains("OK    pasta de dados", report, StringComparison.Ordinal);
        Assert.Contains("AVISO pares", report, StringComparison.Ordinal);
        Assert.Contains("SKIP  porta TCP", report, StringComparison.Ordinal);
        Assert.Contains("Tudo pronto", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Failures_are_summarised_and_make_the_result_unhealthy()
    {
        var entries = new[] { E("pasta de dados", DoctorStatus.Failure, "negado"), E("pares", DoctorStatus.Ok) };

        Assert.False(ConnectDoctor.IsHealthy(entries));

        var report = ConnectDoctor.Format(entries);
        Assert.Contains("FALHA", report, StringComparison.Ordinal);
        Assert.Contains("impedem o Connect", report, StringComparison.Ordinal);
    }

    [Fact]
    public void Warnings_alone_keep_the_result_healthy()
    {
        var entries = new[] { E("pares", DoctorStatus.Warning), E("versão", DoctorStatus.Ok) };

        Assert.True(ConnectDoctor.IsHealthy(entries));
    }

    [Fact]
    public void A_writable_directory_passes_and_an_impossible_one_fails()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var ok = ConnectDoctor.ProbeDirectoryForTest(directory);
            Assert.Equal(DoctorStatus.Ok, ok.Status);

            string impossible = Path.Combine(directory, "arquivo.txt", "sub");
            File.WriteAllText(Path.Combine(directory, "arquivo.txt"), "x");
            var failure = ConnectDoctor.ProbeDirectoryForTest(impossible);
            Assert.Equal(DoctorStatus.Failure, failure.Status);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void The_report_file_is_written_with_a_timestamp()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string path = ConnectDoctorHost.WriteReport("conteúdo", directory, DateTimeOffset.Parse("2026-12-01T10:00:00-03:00"));

            Assert.True(File.Exists(path));
            Assert.EndsWith("SysGuard-connect-doctor-20261201-100000.txt", path);
            Assert.Equal("conteúdo", File.ReadAllText(path));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}
