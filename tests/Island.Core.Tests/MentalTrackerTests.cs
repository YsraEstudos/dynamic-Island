using Island.Core.Mental;

namespace Island.Core.Tests;

public sealed class MentalTrackerTests
{
    [Fact]
    public void RecordDecision_AppliesRewardsPenaltiesAndSupremeDebt()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);

        var s1 = tracker.RecordDecision(MentalRules.ChoiceNaoOuvi, "Fui treinar", t0);
        Assert.Equal(60, s1.SecondsRemaining);
        Assert.Equal(1, s1.AvailableMinutes);
        Assert.Empty(s1.Debts);

        var s2 = tracker.RecordDecision(MentalRules.ChoiceOuvi, null, t0.AddSeconds(10));
        Assert.Equal(0, s2.SecondsRemaining);
        Assert.Equal(0, s2.AvailableMinutes);

        // Cannot go negative when already at zero.
        var s3 = tracker.RecordDecision(MentalRules.ChoiceOuvi, null, t0.AddSeconds(20));
        Assert.Equal(0, s3.SecondsRemaining);

        var s4 = tracker.RecordDecision(MentalRules.ChoiceOuviSupremo, "Escorreguei", t0.AddSeconds(30));
        Assert.Equal(0, s4.SecondsRemaining);
        var debt = Assert.Single(s4.Debts);
        Assert.Equal(50m, debt.AmountBrl);
        Assert.Equal("Jones Manoel", debt.Recipient);
        Assert.Equal(MentalRules.ReasonOuviSupremo, debt.Reason);
        Assert.False(debt.Paid);
    }

    [Fact]
    public void ConsumeTwitterSeconds_ReconcilesExactUsageAndClampsAtZero()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);
        tracker.SeedIfEmpty(20 * 60, "19:00", "20:00", t0);

        var after19 = tracker.ConsumeTwitterSeconds(19 * 60, source: "extension", now: t0.AddMinutes(19));
        Assert.Equal(60, after19.SecondsRemaining);
        Assert.Equal(1, after19.AvailableMinutes);
        Assert.True(tracker.ExtensionReportedRecently(t0.AddMinutes(19).AddSeconds(1), TimeSpan.FromSeconds(3)));

        // Cannot re-seed after version > 0.
        var afterReseed = tracker.SeedIfEmpty(50 * 60, "18:00", "21:00", t0.AddMinutes(20));
        Assert.Equal(60, afterReseed.SecondsRemaining);

        // Clamps at 0 even if over-consumed.
        var afterOver = tracker.ConsumeTwitterSeconds(10 * 60, source: "extension", now: t0.AddMinutes(21));
        Assert.Equal(0, afterOver.SecondsRemaining);
        Assert.Equal(0, afterOver.AvailableMinutes);
    }

    [Fact]
    public void Despair_ExpiresAfterTwoMinutesWithTenReaisDebtOnce()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);

        var started = tracker.StartDespair(t0);
        Assert.True(started.Despair.Active);
        Assert.Null(tracker.CheckDespairExpired(t0.AddSeconds(119)));

        var penalty = tracker.CheckDespairExpired(t0.AddSeconds(120));
        Assert.NotNull(penalty);
        Assert.Equal(10m, penalty!.AmountBrl);
        Assert.Equal("Jones Manoel", penalty.Recipient);
        Assert.Equal(MentalRules.ReasonDespairTimeout, penalty.Reason);

        // Never double-charges.
        Assert.Null(tracker.CheckDespairExpired(t0.AddSeconds(180)));
        Assert.Single(tracker.Snapshot.Debts);

        var paid = tracker.MarkDebtPaid(penalty.Id, t0.AddSeconds(200));
        Assert.True(Assert.Single(paid.Debts).Paid);
    }

    [Fact]
    public void Despair_CompletedBeforeDeadlineCreatesNoDebt()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);

        tracker.StartDespair(t0);
        var done = tracker.CompleteDespair(t0.AddSeconds(95));
        Assert.False(done.Despair.Active);
        Assert.Null(tracker.CheckDespairExpired(t0.AddSeconds(180)));
        Assert.Empty(tracker.Snapshot.Debts);
    }
}
