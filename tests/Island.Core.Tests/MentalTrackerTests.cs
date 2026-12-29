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

        // Goes negative when already at zero.
        var s3 = tracker.RecordDecision(MentalRules.ChoiceOuvi, null, t0.AddSeconds(20));
        Assert.Equal(-60, s3.SecondsRemaining);
        Assert.Equal(0, s3.AvailableMinutes);

        var s4 = tracker.RecordDecision(MentalRules.ChoiceOuviSupremo, "Escorreguei", t0.AddSeconds(30));
        Assert.Equal(-60, s4.SecondsRemaining);
        var debt = Assert.Single(s4.Debts);
        Assert.Equal(50m, debt.AmountBrl);
        Assert.Equal("Jones Manoel", debt.Recipient);
        Assert.Equal(MentalRules.ReasonOuviSupremo, debt.Reason);
        Assert.False(debt.Paid);
    }

    [Fact]
    public void RecordDecision_IdempotentWithClientRequestId()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);

        var first = tracker.RecordDecision(MentalRules.ChoiceNaoOuvi, null, t0, clientRequestId: "req-1");
        var dup = tracker.RecordDecision(MentalRules.ChoiceNaoOuvi, null, t0.AddMilliseconds(50), clientRequestId: "req-1");

        Assert.Equal(60, first.SecondsRemaining);
        Assert.Equal(60, dup.SecondsRemaining);
        Assert.Equal(first.Version, dup.Version);
        Assert.Single(dup.BrainHistory);
    }

    [Fact]
    public void RecordDecision_MentirBansForOneDayAndStacksWhenAlreadyBanned()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);
        tracker.SeedIfEmpty(120, "19:00", "20:00", t0);

        var (started, error, _) = tracker.StartTwitterSession(t0);
        Assert.True(started);
        Assert.Null(error);
        Assert.True(tracker.IsTwitterSessionActive);

        var s1 = tracker.RecordDecision(MentalRules.ChoiceMentir, "Menti", t0);
        Assert.True(tracker.IsTwitterBanned(t0));
        Assert.False(tracker.IsTwitterBanned(t0.AddDays(1)));
        Assert.False(s1.TwitterSession!.Active);
        Assert.Equal("banned", s1.TwitterSession.PauseReason);

        var (restartOk, restartErr, _) = tracker.StartTwitterSession(t0.AddHours(1));
        Assert.False(restartOk);
        Assert.Equal("banned", restartErr);

        // Stacking while still banned extends by another full day.
        tracker.RecordDecision(MentalRules.ChoiceMentir, "Menti de novo", t0.AddHours(2));
        Assert.True(tracker.IsTwitterBanned(t0.AddDays(1).AddHours(1)));
        Assert.False(tracker.IsTwitterBanned(t0.AddDays(2)));
    }

    [Fact]
    public void RecordDecision_OuviPausesActiveSessionWhenBalanceReachesZeroOrNegative()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);
        tracker.SeedIfEmpty(60, "19:00", "20:00", t0);

        var (started, _, _) = tracker.StartTwitterSession(t0);
        Assert.True(started);

        var after = tracker.RecordDecision(MentalRules.ChoiceOuvi, null, t0.AddSeconds(5));
        Assert.Equal(0, after.SecondsRemaining);
        Assert.False(after.TwitterSession!.Active);
        Assert.Equal("no_balance", after.TwitterSession.PauseReason);
    }

    [Fact]
    public void ConsumeTwitterSeconds_RespectsSessionGraceSeenAndPause()
    {
        var t0 = new DateTimeOffset(2026, 12, 18, 15, 0, 0, TimeSpan.Zero);
        var tracker = new MentalTracker(clock: () => t0);
        tracker.SeedIfEmpty(20 * 60, "19:00", "20:00", t0);

        // No active session -> does not deduct, does not bump version on extension ping.
        var vBefore = tracker.Snapshot.Version;
        var idle = tracker.ConsumeTwitterSeconds(30, source: "extension", now: t0);
        Assert.Equal(20 * 60, idle.SecondsRemaining);
        Assert.Equal(vBefore, idle.Version);
        Assert.True(tracker.ExtensionReportedRecently(t0.AddSeconds(1), TimeSpan.FromSeconds(3)));

        // Start session -> grace starts at t0+3s.
        var (started, err, sStarted) = tracker.StartTwitterSession(t0);
        Assert.True(started);
        Assert.Null(err);
        string sid = sStarted.TwitterSession!.SessionId!;

        // MarkTwitterSeen resets grace to seenAt+3s.
        var sSeen = tracker.MarkTwitterSeen(t0.AddSeconds(10), sid);
        Assert.True(sSeen.TwitterSession!.TwitterSeen);

        // Inside grace (t0+12s < t0+13s) -> no deduction.
        var duringGrace = tracker.ConsumeTwitterSeconds(10, source: "extension", sessionId: sid, now: t0.AddSeconds(12));
        Assert.Equal(20 * 60, duringGrace.SecondsRemaining);

        // Wrong sessionId -> ignored.
        var wrongSid = tracker.ConsumeTwitterSeconds(10, source: "extension", sessionId: "old-session", now: t0.AddSeconds(14));
        Assert.Equal(20 * 60, wrongSid.SecondsRemaining);

        // After grace -> deducts normally.
        var after19 = tracker.ConsumeTwitterSeconds(19 * 60, source: "extension", sessionId: sid, now: t0.AddMinutes(19));
        Assert.Equal(60, after19.SecondsRemaining);
        Assert.Equal(1, after19.AvailableMinutes);

        // Pause preserves balance and blocks further consumption.
        var paused = tracker.PauseTwitterSession("tab_closed", expectedSessionId: sid, now: t0.AddMinutes(19).AddSeconds(5));
        Assert.False(paused.TwitterSession!.Active);
        Assert.Equal("tab_closed", paused.TwitterSession.PauseReason);
        Assert.Equal(60, paused.SecondsRemaining);

        var afterPause = tracker.ConsumeTwitterSeconds(10, source: "extension", sessionId: sid, now: t0.AddMinutes(19).AddSeconds(10));
        Assert.Equal(60, afterPause.SecondsRemaining);

        // Cannot re-seed after version > 0.
        var afterReseed = tracker.SeedIfEmpty(50 * 60, "18:00", "21:00", t0.AddMinutes(20));
        Assert.Equal(60, afterReseed.SecondsRemaining);

        // Resume and over-consume -> clamps at 0 and pauses with "depleted".
        var (_, _, resumed) = tracker.StartTwitterSession(t0.AddMinutes(21));
        string sid2 = resumed.TwitterSession!.SessionId!;
        var afterOver = tracker.ConsumeTwitterSeconds(10 * 60, source: "extension", sessionId: sid2, now: t0.AddMinutes(21).AddSeconds(5));
        Assert.Equal(0, afterOver.SecondsRemaining);
        Assert.Equal(0, afterOver.AvailableMinutes);
        Assert.False(afterOver.TwitterSession!.Active);
        Assert.Equal("depleted", afterOver.TwitterSession.PauseReason);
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
