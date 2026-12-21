using Island.Core.Performance;
using Island.Windows.Performance;

namespace Island.Windows.Tests.Performance;

public sealed class JsonPerformanceSettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "DynamicIslandPerformanceTests", Guid.NewGuid().ToString("N"));

    private string FilePath => Path.Combine(_dir, "performance.json");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public void Save_then_Load_roundtrips_the_alert_settings()
    {
        var store = new JsonPerformanceSettingsStore(_dir);

        store.Save(new PerformanceAlertSettings(false, 88, 79));

        Assert.Equal(new PerformanceAlertSettings(false, 88, 79), new JsonPerformanceSettingsStore(_dir).Load());
    }

    [Fact]
    public void Missing_file_loads_the_defaults()
    {
        Assert.Equal(PerformanceAlertSettings.Default, new JsonPerformanceSettingsStore(_dir).Load());
    }

    [Fact]
    public void Corrupt_file_loads_the_defaults_and_is_quarantined()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ not json");
        byte[] corrupt = File.ReadAllBytes(FilePath);
        var store = new JsonPerformanceSettingsStore(_dir);

        Assert.Equal(PerformanceAlertSettings.Default, store.Load());

        Assert.False(File.Exists(FilePath));
        string bad = Assert.Single(Directory.GetFiles(_dir, "performance.json.bad*"));
        Assert.Equal(corrupt, File.ReadAllBytes(bad));
        Assert.Null(store.LoadError);

        // The corrupt copy was preserved; a later save writes a fresh file instead of overwriting it.
        store.Save(new PerformanceAlertSettings(false, 80, 80));
        Assert.Equal(corrupt, File.ReadAllBytes(bad));
        Assert.Equal(new PerformanceAlertSettings(false, 80, 80), new JsonPerformanceSettingsStore(_dir).Load());
    }

    [Fact]
    public void An_io_failure_blocks_the_next_save_so_recoverable_data_is_not_overwritten()
    {
        Directory.CreateDirectory(_dir);
        const string original = """{ "enabled": false, "cpuLimitC": 80, "gpuLimitC": 80 }""";
        File.WriteAllText(FilePath, original);
        var store = new JsonPerformanceSettingsStore(_dir);

        using (var locked = new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(PerformanceAlertSettings.Default, store.Load());
            Assert.NotNull(store.LoadError);
        }

        Assert.Throws<IOException>(() => store.Save(new PerformanceAlertSettings(false, 70, 70)));
        Assert.Equal(original, File.ReadAllText(FilePath));

        // Once the file is readable again, a load clears the block and saving works.
        Assert.Equal(new PerformanceAlertSettings(false, 80, 80), store.Load());
        Assert.Null(store.LoadError);
        store.Save(new PerformanceAlertSettings(false, 70, 70));
        Assert.Equal(new PerformanceAlertSettings(false, 70, 70), new JsonPerformanceSettingsStore(_dir).Load());
    }

    [Fact]
    public void Out_of_range_limits_in_the_file_are_brought_into_range()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(FilePath, "{ \"enabled\": true, \"cpuLimitC\": 5, \"gpuLimitC\": 500 }");

        Assert.Equal(new PerformanceAlertSettings(true, 60, 105), new JsonPerformanceSettingsStore(_dir).Load());
    }
}
