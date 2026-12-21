using Island.Windows.Shell;
using Microsoft.Extensions.Logging.Abstractions;

namespace Island.Windows.Tests;

public sealed class StartupRegistrationTests
{
    private const string Exe = @"C:\Program Files\DynamicIsland\DynamicIsland.exe";

    private static (StartupRegistrationReconciler Reconciler, List<bool> Writes) Create(string? registered)
    {
        List<bool> writes = [];
        var reconciler = new StartupRegistrationReconciler(
            readCommand: () => registered,
            setEnabled: enabled => writes.Add(enabled),
            processPath: () => Exe,
            log: NullLogger.Instance);
        return (reconciler, writes);
    }

    [Fact]
    public void Setting_on_WithMissing_key_Registers_Startup()
    {
        var (reconciler, writes) = Create(registered: null);

        Assert.True(reconciler.Reconcile(shouldStartWithWindows: true));
        Assert.Equal([true], writes);
    }

    [Fact]
    public void Setting_on_WithStale_path_Reregisters_Startup()
    {
        var (reconciler, writes) = Create(registered: @"""C:\Old\DynamicIsland.exe""");

        Assert.True(reconciler.Reconcile(shouldStartWithWindows: true));
        Assert.Equal([true], writes);
    }

    [Fact]
    public void Setting_on_WithMatching_path_DoesNotRewrite()
    {
        var (reconciler, writes) = Create(registered: $"\"{Exe.ToUpperInvariant()}\"");

        Assert.False(reconciler.Reconcile(shouldStartWithWindows: true));
        Assert.Empty(writes);
    }

    [Fact]
    public void Setting_off_WithExisting_entry_Removes_Startup()
    {
        var (reconciler, writes) = Create(registered: $"\"{Exe}\"");

        Assert.True(reconciler.Reconcile(shouldStartWithWindows: false));
        Assert.Equal([false], writes);
    }

    [Fact]
    public void Setting_off_WithNo_entry_Writes_Nothing()
    {
        var (reconciler, writes) = Create(registered: null);

        Assert.False(reconciler.Reconcile(shouldStartWithWindows: false));
        Assert.Empty(writes);
    }

    [Fact]
    public void Setting_on_WithoutProcessPath_SkipsRegistering()
    {
        var writes = new List<bool>();
        var reconciler = new StartupRegistrationReconciler(
            readCommand: () => null,
            setEnabled: enabled => writes.Add(enabled),
            processPath: () => null,
            log: NullLogger.Instance);

        Assert.False(reconciler.Reconcile(shouldStartWithWindows: true));
        Assert.Empty(writes);
    }

    [Fact]
    public void Registry_failure_IsLoggedAndDoesNotThrow()
    {
        var reconciler = new StartupRegistrationReconciler(
            readCommand: () => null,
            setEnabled: _ => throw new UnauthorizedAccessException("denied"),
            processPath: () => Exe,
            log: NullLogger.Instance);

        Assert.False(reconciler.Reconcile(shouldStartWithWindows: true));
    }
}
