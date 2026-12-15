using Island.App.Composition;
using Island.Core.Abstractions;
using Island.Core.Configuration;
using Island.Core.Models;

namespace Island.Windows.Tests;

public sealed class PhoneBlockFlowTests
{
    private sealed class FakeNotifier : IPhoneBlockNotifier
    {
        public List<(TimeSpan Duration, string Token, TimeSpan Adult)> Calls { get; } = new();
        public TaskCompletionSource<PhoneBlockOutcome>? Pending { get; set; }
        public PhoneBlockOutcome Outcome { get; set; } =
            new(true, "enviado", "msg-1", DateTimeOffset.Now + TimeSpan.FromMinutes(30));

        public Task<PhoneBlockOutcome> NotifyAsync(TimeSpan duration, string fcmToken, TimeSpan adultDuration = default,
            CancellationToken ct = default)
        {
            Calls.Add((duration, fcmToken, adultDuration));
            return Pending?.Task ?? Task.FromResult(Outcome);
        }
    }

    private sealed class Harness : IDisposable
    {
        public FakeNotifier Notifier { get; } = new();
        public IslandSettings Settings { get; set; } = new() { PhoneBlockEnabled = true, PhoneFcmToken = "tok" };
        public PhoneSessionSnapshot Session { get; set; }
        public List<Notice> Notices { get; } = new();
        public PhoneBlockFlow Flow { get; }

        public Harness()
        {
            Flow = new PhoneBlockFlow(Notifier, ackListener: null, tokenSync: null, () => Settings, () => Session,
                () => Session.Active, Notices.Add, work => work(), _ => { });
            Flow.Start();
        }

        public void Dispose() => Flow.Dispose();
    }

    private static PhoneSessionSnapshot Focus(TimeSpan phone, TimeSpan adult) =>
        new(Active: true, Locked: true, BreakRunning: false, phone, adult, TimeSpan.Zero);

    private static PhoneSessionSnapshot Break(TimeSpan remaining) =>
        new(Active: true, Locked: false, BreakRunning: true, TimeSpan.Zero, TimeSpan.Zero, remaining);

    [Fact]
    public void A_locked_focus_sends_one_block_with_its_spans()
    {
        using var h = new Harness { Session = Focus(TimeSpan.FromMinutes(47), TimeSpan.FromMinutes(55)) };

        h.Flow.Sync();
        h.Flow.Sync(); // Same state again: no second block.

        var call = Assert.Single(h.Notifier.Calls);
        Assert.Equal(TimeSpan.FromMinutes(47), call.Duration);
        Assert.Equal(TimeSpan.FromMinutes(55), call.Adult);
        Assert.Equal("tok", call.Token);
        Assert.Contains(h.Notices, n => n.Title.StartsWith("Celular bloqueado até", StringComparison.Ordinal));
    }

    [Fact]
    public void A_running_break_blocks_all_but_its_last_three_minutes()
    {
        using var h = new Harness { Session = Break(TimeSpan.FromMinutes(10)) };

        h.Flow.Sync();

        var call = Assert.Single(h.Notifier.Calls);
        Assert.Equal(TimeSpan.FromMinutes(7), call.Duration);
        Assert.Equal(TimeSpan.FromMinutes(10), call.Adult);
    }

    [Fact]
    public void A_short_break_sends_nothing()
    {
        using var h = new Harness { Session = Break(TimeSpan.FromMinutes(3)) };

        h.Flow.Sync();

        Assert.Empty(h.Notifier.Calls);
    }

    [Fact]
    public void Nothing_is_sent_when_the_phone_block_is_off()
    {
        using var h = new Harness { Session = Focus(TimeSpan.FromMinutes(25), TimeSpan.Zero) };
        h.Settings = h.Settings with { PhoneBlockEnabled = false };

        h.Flow.Sync();

        Assert.Empty(h.Notifier.Calls);
    }

    [Fact]
    public async Task A_result_that_arrives_after_the_session_ended_is_dropped()
    {
        using var h = new Harness { Session = Focus(TimeSpan.FromMinutes(25), TimeSpan.Zero) };
        h.Notifier.Pending = new TaskCompletionSource<PhoneBlockOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);

        h.Flow.Sync();
        h.Session = default; // Session over before FCM answered.
        h.Flow.Sync();
        h.Notifier.Pending.SetResult(new PhoneBlockOutcome(false, "falhou"));
        await Task.Delay(100);

        Assert.DoesNotContain(h.Notices, n => n.Title == "Bloqueio NÃO aplicado no celular");
    }

    [Fact]
    public void An_undelivered_block_is_reported_as_not_applied()
    {
        using var h = new Harness { Session = Focus(TimeSpan.FromMinutes(25), TimeSpan.Zero) };
        h.Notifier.Outcome = new PhoneBlockOutcome(false, "token inválido");

        h.Flow.Sync();

        Notice failure = Assert.Single(h.Notices, n => n.Title == "Bloqueio NÃO aplicado no celular");
        Assert.Equal("token inválido", failure.Subtitle);
        Assert.True(failure.Urgent);
    }

    [Fact]
    public void Spans_follow_the_plan_rules()
    {
        Assert.Equal(TimeSpan.Zero, PhoneBlockFlow.PhoneSpanFromBreak(TimeSpan.FromMinutes(2)));
        Assert.Equal(TimeSpan.FromMinutes(12), PhoneBlockFlow.PhoneSpanFromBreak(TimeSpan.FromMinutes(15)));
    }
}
