using System.Diagnostics;
using Island.Windows.Audio;

namespace Island.Windows.Tests;

public sealed class FocusAudioOutputTests
{
    [Fact]
    public void A_stuck_device_call_times_out_with_the_fallback_and_marks_the_output_unavailable()
    {
        using var release = new ManualResetEventSlim(false);
        var clock = Stopwatch.StartNew();

        // The probe hangs like a driver stuck mid endpoint change; the constructor must not hang with it.
        using var output = new FocusAudioOutput(TimeSpan.FromMilliseconds(200), () =>
        {
            release.Wait(TimeSpan.FromSeconds(10));
            return (48000, 2);
        });

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"constructor waited {clock.Elapsed}");
        Assert.Equal(44100, output.SampleRate);
        Assert.False(output.IsAvailable);

        // Later calls queue behind the stuck one and time out too instead of blocking the caller.
        clock.Restart();
        output.Stop();
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Stop waited {clock.Elapsed}");

        // When the stuck call finally returns, it completes without throwing on the worker.
        release.Set();
    }

    [Fact]
    public void A_prompt_probe_sets_the_device_format()
    {
        using var output = new FocusAudioOutput(TimeSpan.FromSeconds(5), () => (48000, 2));

        Assert.Equal(48000, output.SampleRate);
        Assert.True(output.IsAvailable);
    }
}
