using System.Diagnostics;
using Island.Windows.Guardian;

namespace Island.Windows.Tests;

public sealed class GuardianExitCodeTests
{
    [Fact]
    public void Exit_code_of_a_finished_process_is_read_from_its_handle()
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", "/c exit 7")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        });
        Assert.NotNull(process);
        Assert.True(process.WaitForExit(5000));

        Assert.True(GuardianHost.TryGetExitCode(process, out int code));
        Assert.Equal(7, code);
    }

    [Fact]
    public void Running_process_has_no_exit_code_to_read()
    {
        using var current = Process.GetCurrentProcess();

        Assert.False(GuardianHost.TryGetExitCode(current, out int code));
        Assert.Equal(0, code);
    }
}
