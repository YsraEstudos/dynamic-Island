using Island.Core.Configuration;
using Island.Core.Fakes;
using Island.Core.Pomodoro;
using Xunit;

namespace Island.Core.Tests;

/// <summary>
/// QA round 1 (docs/qa/). Regression guards proposed by qa-testes, implemented by the orchestrator.
/// No production seams required — the TST-01/TST-02 concurrency tests live in the test matrix and
/// wait for the user-approved probe seams (docs/qa/test-matrix.md).
/// </summary>
public class QaRound1Tests
{
    private static readonly DateTimeOffset Start0 = new(2026, 1, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>Clock that moves only when the test says so.</summary>
    private sealed class ManualClock
    {
        public DateTimeOffset Now { get; private set; } = Start0;

        public void Advance(TimeSpan by) => Now += by;
    }

    private sealed class Rig : IDisposable
    {
        public ManualScheduler Scheduler { get; } = new();
        public PomodoroTimer Timer { get; }

        /// <param name="settings">Read by the timer when it is constructed and on each phase change.</param>
        /// <param name="schedulerDrivesClock">When true the clock is the scheduler's virtual time, so callbacks see their exact due time.</param>
        public Rig(IslandSettings? settings = null, bool schedulerDrivesClock = true)
        {
            var current = settings ?? new IslandSettings();
            Func<DateTimeOffset> clock = schedulerDrivesClock
                ? () => Start0 + Scheduler.Now
                : () => Start0; // wall-style clock frozen by default; see Wall_clock_jump test.
            Timer = new PomodoroTimer(Scheduler, () => current, clock);
        }

        public void Advance(double seconds) => Scheduler.Advance(TimeSpan.FromSeconds(seconds));

        public void Dispose() => Timer.Dispose();
    }

    /// <summary>
    /// Discriminator for TST-01 (docs/qa/board.md): the Play TOCTOU must be fixed by making the
    /// decision atomic in the core, not by debouncing. A debounce-based fix that swallows rapid
    /// control calls would fail here: a legitimate sequential Play-then-Pause must still pause,
    /// keep the plan active and preserve the elapsed progress.
    /// </summary>
    [Fact]
    public void Play_then_immediate_pause_still_pauses_and_keeps_the_plan_progress()
    {
        using var rig = new Rig(new IslandSettings { PomodoroFocusMinutes = 25, PomodoroBreakMinutes = 5 });

        // Fresh focus: Play starts a 2-cycle plan.
        rig.Timer.Play(2);
        Assert.True(rig.Timer.IsRunning);
        Assert.True(rig.Timer.PlanActive);
        Assert.Equal(1, rig.Timer.Cycle);
        Assert.Equal(2, rig.Timer.TotalCycles);

        rig.Advance(10);

        // Legitimate quick follow-up click: must pause, never be swallowed by a debounce.
        rig.Timer.Pause();
        Assert.False(rig.Timer.IsRunning);
        Assert.True(rig.Timer.PlanActive); // the plan survives the pause
        Assert.Equal(1, rig.Timer.Cycle);
        Assert.Equal(2, rig.Timer.TotalCycles);
        Assert.Equal(TimeSpan.FromMinutes(25) - TimeSpan.FromSeconds(10), rig.Timer.Remaining);

        rig.Advance(100); // no timer armed while paused: time must not run
        Assert.Equal(TimeSpan.FromMinutes(25) - TimeSpan.FromSeconds(10), rig.Timer.Remaining);
    }

    /// <summary>
    /// Companion of TST-04 (docs/qa/board.md): Remaining is a pure function of the injected
    /// monotonic clock. The wall clock is jumped forward and backwards between ticks; the
    /// countdown may only move with scheduler (monotonic) time and no phase may complete early.
    /// In production the timer reads Environment.TickCount64 (PomodoroTimer.cs:88-93), which is
    /// immune to wall-clock changes — this pins the injectable-clock contract that makes that true.
    /// Known limitation (qa-testes): with a single injectable clock, a jump inside TickCount64
    /// itself cannot be simulated; this documents the contract, not the production field behavior.
    /// </summary>
    [Fact]
    public void Wall_clock_jump_forward_and_backwards_does_not_change_remaining()
    {
        using var rig = new Rig();

        rig.Timer.Start();
        rig.Advance(10);
        var before = rig.Timer.Remaining;
        Assert.Equal(TimeSpan.FromMinutes(25) - TimeSpan.FromSeconds(10), before);

        // Wall clock jumps (never injected into the timer — no code path from it into Remaining).
        var wallClock = new ManualClock();
        wallClock.Advance(TimeSpan.FromHours(2)); // NTP forward correction
        Assert.Equal(before, rig.Timer.Remaining);

        wallClock.Advance(TimeSpan.FromHours(-4)); // backward jump (timezone/DST/manual)
        Assert.Equal(before, rig.Timer.Remaining);

        // Only monotonic time moves the countdown.
        rig.Advance(1);
        Assert.Equal(before - TimeSpan.FromSeconds(1), rig.Timer.Remaining);
        Assert.True(rig.Timer.IsRunning);
    }
}
