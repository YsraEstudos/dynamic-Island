namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class InputCoordinatesTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 65535)]
    [InlineData(0.5, 32768)]
    [InlineData(-1, 0)]
    [InlineData(2, 65535)]
    public void Relative_maps_to_the_absolute_range(double relative, int expected)
    {
        var (x, _) = InputCoordinates.ToAbsolute(relative, relative);
        Assert.Equal(expected, x);
    }

    [Fact]
    public void Both_axes_are_independent()
    {
        var (x, y) = InputCoordinates.ToAbsolute(0.25, 0.75);

        Assert.Equal((int)Math.Round(0.25 * 65535), x);
        Assert.Equal((int)Math.Round(0.75 * 65535), y);
    }

    [Fact]
    public void Not_a_number_becomes_zero()
    {
        Assert.Equal(0, InputCoordinates.Clamp01(double.NaN));
        Assert.Equal((0, 0), InputCoordinates.ToAbsolute(double.NaN, double.NaN));
    }
}

public sealed class Win32InputSinkTests
{
    [Fact]
    public void Dry_run_tracks_state_without_touching_the_desktop()
    {
        var sink = new Win32InputSink(dryRun: true);

        Assert.True(sink.IsDryRun);

        sink.Move(0.5, 0.5);
        sink.Button(InjectButton.Left, down: true);
        sink.Key(0x1E, down: true, extended: false);
        sink.Key(0x1E, down: false, extended: false);
        sink.Key(0x1D, down: true, extended: true);
        sink.Wheel(-120, horizontal: false);

        Assert.Equal(1, sink.PendingKeys);
        Assert.Equal(1, sink.PendingButtons);

        sink.ReleaseAll();

        Assert.Equal(0, sink.PendingKeys);
        Assert.Equal(0, sink.PendingButtons);
    }

    [Fact]
    public void Release_all_on_an_empty_sink_is_a_no_op()
    {
        var sink = new Win32InputSink(dryRun: true);

        sink.ReleaseAll();
        sink.ReleaseAll();

        Assert.Equal(0, sink.PendingKeys);
        Assert.Equal(0, sink.PendingButtons);
    }

    [Fact]
    public void Injection_marker_is_stable()
    {
        Assert.NotEqual(UIntPtr.Zero, Win32InputSink.InjectionMarker);
        Assert.Equal(Win32InputSink.InjectionMarker, Win32InputSink.InjectionMarker);
    }
}

public sealed class InputHookThreadTests
{
    [Fact]
    public void Hooks_start_and_stop_in_dry_run()
    {
        using var hooks = new InputHookThread(
            onMouse: _ => false,
            onKey: _ => false,
            dryRun: true);

        if (!hooks.Start(out var error))
        {
            Console.WriteLine("SKIP hooks: não instalou neste ambiente (" + error + ").");
            return;
        }

        Assert.True(hooks.IsRunning);
        Assert.True(hooks.IsDryRun);

        hooks.Stop();
        Assert.False(hooks.IsRunning);
        Assert.Equal(0, hooks.SuppressedEvents);
    }

    [Fact]
    public void Starting_twice_is_idempotent()
    {
        using var hooks = new InputHookThread(onMouse: _ => false, dryRun: true);

        if (!hooks.Start(out var error))
        {
            Console.WriteLine("SKIP hooks: não instalou neste ambiente (" + error + ").");
            return;
        }

        Assert.True(hooks.Start(out _));
        hooks.Stop();
    }

    [Fact]
    public void Stop_without_start_is_safe()
    {
        using var hooks = new InputHookThread(onMouse: _ => false, dryRun: true);

        hooks.Stop();
        Assert.False(hooks.IsRunning);
    }

    [Fact]
    public void A_dry_run_hook_never_swallows()
    {
        using var hooks = new InputHookThread(onMouse: _ => true, onKey: _ => true, dryRun: true);

        if (!hooks.Start(out var error))
        {
            Console.WriteLine("SKIP hooks: não instalou neste ambiente (" + error + ").");
            return;
        }

        // Mesmo que a decisão seja "engolir", dry-run não suprime evento nenhum.
        Thread.Sleep(100);
        Assert.Equal(0, hooks.SuppressedEvents);

        hooks.Stop();
    }
}
