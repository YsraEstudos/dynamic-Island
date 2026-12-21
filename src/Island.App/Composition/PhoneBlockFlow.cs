using Island.Core.Abstractions;
using Island.Core.Configuration;
using Island.Core.Models;
using Island.Core.Phone;
using Island.Core.Pomodoro;
using Island.Windows.Phone;

namespace Island.App.Composition;

/// <summary>What the phone block needs to know about the Angry session and the timer at one moment.</summary>
/// <param name="Active">An Angry session is running.</param>
/// <param name="Locked">The session is in a locked focus.</param>
/// <param name="BreakRunning">The session's timer is running a break.</param>
/// <param name="FocusPhoneSpan">Full phone block for a focus starting now (see <see cref="PhoneBlockFlow.PhoneSpanFromFocus"/>).</param>
/// <param name="FocusAdultSpan">Adult-content block for a focus starting now (see <see cref="PhoneBlockFlow.AdultSpanFromFocus"/>).</param>
/// <param name="BreakRemaining">Time left in the running break.</param>
public readonly record struct PhoneSessionSnapshot(bool Active, bool Locked, bool BreakRunning,
    TimeSpan FocusPhoneSpan, TimeSpan FocusAdultSpan, TimeSpan BreakRemaining)
{
    public static PhoneSessionSnapshot From(AngryPomodoro angry, PomodoroTimer timer)
    {
        bool active = angry.IsSessionActive;
        return new PhoneSessionSnapshot(
            active,
            active && angry.IsLocked,
            active && timer.Phase == PomodoroPhase.Break && timer.IsRunning,
            PhoneBlockFlow.PhoneSpanFromFocus(timer),
            PhoneBlockFlow.AdultSpanFromFocus(timer),
            timer.Remaining);
    }
}

/// <summary>
/// The phone side of an Angry session, owned in one place: a phone block follows each Angry focus and each timed break,
/// the island shows "enviando…" and then waits for the phone's ntfy ack with the same message id, and the FCM token the
/// phone publishes is applied to the settings.
/// <para>
/// With automatic advance, the focus block already covers the break up to its final three minutes; the break notification
/// refreshes that deadline when the break starts. Manual plans start a break block only when the user starts that timer,
/// so an indefinite wait is not counted as a break. Adult content stays blocked through each focus and its break,
/// including the phone's final free minutes. Breaks of three minutes or less have no full-phone block. Leaving Angry early
/// never sends an unblock; the phone honors the original deadline (or the phrase entered on the phone).
/// </para>
/// <para>
/// Every block attempt has a generation: a session that stops, a newer block or the setting turned off bumps it, and a
/// late result of an older attempt is then dropped. All state is guarded by one lock; <see cref="Sync"/> may run on any
/// thread (timer and Angry events).
/// </para>
/// </summary>
public sealed class PhoneBlockFlow : IDisposable
{
    private static readonly TimeSpan PhoneFreeBreakTail = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DuplicateNoticeWindow = TimeSpan.FromSeconds(3);

    private readonly IPhoneBlockNotifier _notifier;
    private readonly PhoneBlockAckListener? _ackListener;
    private readonly PhoneTokenSyncListener? _tokenSync;
    private readonly Func<IslandSettings> _settings;
    private readonly Func<PhoneSessionSnapshot> _snapshot;
    private readonly Func<bool> _isSessionActive;
    private readonly Action<Notice> _post;
    private readonly Action<Action> _onUiThread;
    private readonly Action<string> _applyToken;

    private readonly object _gate = new();
    private readonly PhoneBlockTracker _tracker = new();
    private long _generation;
    private bool _attemptPending;
    private CancellationTokenSource? _ackLifetime;
    private readonly CancellationTokenSource _lifetime = new();
    private string? _lastNotice;
    private DateTime _lastNoticeAt;
    private bool _wasActive;
    private bool _wasLocked;
    private bool _wasBreakRunning;
    private bool _disposed;

    /// <param name="isSessionActive">Whether the Angry session still runs; read under the flow's lock, so it must be cheap.</param>
    /// <param name="ackListener">Null in demo/smoke runs: the block is then shown as sent, without the seal.</param>
    /// <param name="tokenSync">Null in demo/smoke runs.</param>
    /// <param name="onUiThread">Runs the token update on the UI thread, where settings are applied.</param>
    /// <param name="applyToken">Saves a token the phone published (only called when it differs from the current one).</param>
    public PhoneBlockFlow(IPhoneBlockNotifier notifier, PhoneBlockAckListener? ackListener, PhoneTokenSyncListener? tokenSync,
        Func<IslandSettings> settings, Func<PhoneSessionSnapshot> snapshot, Func<bool> isSessionActive, Action<Notice> post,
        Action<Action> onUiThread, Action<string> applyToken)
    {
        _notifier = notifier ?? throw new ArgumentNullException(nameof(notifier));
        _ackListener = ackListener;
        _tokenSync = tokenSync;
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _snapshot = snapshot ?? throw new ArgumentNullException(nameof(snapshot));
        _isSessionActive = isSessionActive ?? throw new ArgumentNullException(nameof(isSessionActive));
        _post = post ?? throw new ArgumentNullException(nameof(post));
        _onUiThread = onUiThread ?? throw new ArgumentNullException(nameof(onUiThread));
        _applyToken = applyToken ?? throw new ArgumentNullException(nameof(applyToken));
    }

    /// <summary>Listens for acks and for the phone's FCM token. Call once, before the first <see cref="Sync"/>.</summary>
    public void Start()
    {
        if (_ackListener is not null) _ackListener.AckReceived += OnAckReceived;

        // The phone publishes its FCM token whenever the app starts (a reinstall always creates a new one). Applying it
        // here is what keeps the block working without anyone copying the token into the settings again.
        if (_tokenSync is not null)
        {
            _tokenSync.TokenReceived += OnTokenReceived;
            _tokenSync.Start();
        }
    }

    /// <summary>
    /// Compares the session with the last call and sends a block when a locked focus or a timed break starts. Timer and
    /// Angry events both call this, because a manually started break does not change the lock.
    /// </summary>
    public void Sync()
    {
        PhoneSessionSnapshot now = _snapshot();
        bool startFocus;
        bool startBreak;
        long generation;
        lock (_gate)
        {
            if (_disposed) return;
            startFocus = now.Locked && !_wasLocked;
            startBreak = now.BreakRunning && !_wasBreakRunning;
            bool stopped = _wasActive && !now.Active;
            _wasActive = now.Active;
            _wasLocked = now.Locked;
            _wasBreakRunning = now.BreakRunning;

            if (startFocus || startBreak)
            {
                generation = Interlocked.Increment(ref _generation);
                _attemptPending = true;
                ResetTrackingLocked();
            }
            else
            {
                generation = Volatile.Read(ref _generation);
            }

            // A tracker belongs to one session: an ack heartbeat for an ended session must not re-seal the island,
            // and the stream can be closed while there is nothing to wait for.
            if (stopped) CancelAttemptLocked();

            if (!_settings().PhoneBlockEnabled && (_attemptPending || _tracker.MessageId is not null)) CancelAttemptLocked();
        }

        IslandSettings settings = _settings();
        if (!settings.PhoneBlockEnabled) return;

        TimeSpan duration = startFocus ? now.FocusPhoneSpan : startBreak ? PhoneSpanFromBreak(now.BreakRemaining) : TimeSpan.Zero;
        if (!startFocus && !startBreak) return;
        if (duration <= TimeSpan.Zero)
        {
            lock (_gate) _attemptPending = false;
            return;
        }

        TimeSpan adult = startFocus ? now.FocusAdultSpan : now.BreakRemaining;
        _ = BlockAsync(duration, adult, settings.PhoneFcmToken, generation, _lifetime.Token);
    }

    public void Dispose()
    {
        if (_ackListener is not null) _ackListener.AckReceived -= OnAckReceived;
        if (_tokenSync is not null) _tokenSync.TokenReceived -= OnTokenReceived;
        lock (_gate)
        {
            _disposed = true;
            Interlocked.Increment(ref _generation);
            StopAckLifetimeLocked();
            _ackListener?.Dispose();
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
        _tokenSync?.Dispose();
    }

    /// <summary>
    /// How long the phone keeps adult content blocked from now: the focus that is starting, then its break. The break is
    /// the one the plan captured when it started (a weekly block has its own), not the current setting. A plan ends
    /// after its last break, so the last focus counts its break too. A single focus (no plan) gives zero, because the
    /// session ends with it and the full block already covers it.
    /// </summary>
    public static TimeSpan AdultSpanFromFocus(PomodoroTimer timer)
    {
        if (!timer.PlanActive) return TimeSpan.Zero;
        return timer.Remaining + timer.PlanBreakDuration;
    }

    /// <summary>Fully blocks the phone through a focus and all but the final three minutes of its automatically timed break.</summary>
    public static TimeSpan PhoneSpanFromFocus(PomodoroTimer timer)
    {
        TimeSpan remaining = timer.Remaining;
        if (!timer.PlanActive || !timer.AutoAdvance) return remaining;
        return remaining + TimeSpan.FromTicks(Math.Max(0, timer.PlanBreakDuration.Ticks - PhoneFreeBreakTail.Ticks));
    }

    /// <summary>Leaves the final three minutes of a running break available on the phone.</summary>
    public static TimeSpan PhoneSpanFromBreak(TimeSpan remaining) =>
        remaining > PhoneFreeBreakTail ? remaining - PhoneFreeBreakTail : TimeSpan.Zero;

    private bool IsSessionActive() => _isSessionActive() && _settings().PhoneBlockEnabled;

    /// <summary>
    /// Fire-and-forget phone block. The FCM HTTP 2xx only proves Google accepted the message, so the island shows
    /// "enviando…" and then waits for the phone's ntfy ack with the same message id: only <c>applied &amp;&amp; a11y</c>
    /// becomes "Celular bloqueado ✓" (PC-11). A failed ack or the 20 s timeout says the block was NOT applied.
    /// The notifier and the listener never throw, so Angry keeps running either way.
    /// </summary>
    private async Task BlockAsync(TimeSpan remaining, TimeSpan adultRemaining, string token, long generation, CancellationToken ct)
    {
        PostNotice("Enviando bloqueio ao celular…", "Aguardando a confirmação do celular", urgent: false);

        PhoneBlockOutcome outcome = await _notifier.NotifyAsync(remaining, token, adultRemaining, ct).ConfigureAwait(false);
        string messageId;
        lock (_gate)
        {
            if (generation != Volatile.Read(ref _generation) || !IsSessionActive()) return;
            _attemptPending = false;
            if (!outcome.Delivered || string.IsNullOrEmpty(outcome.MessageId))
            {
                PostFailure(outcome.Detail);
                return;
            }

            messageId = outcome.MessageId;
            DateTimeOffset end = outcome.End ?? DateTimeOffset.Now + remaining;
            _tracker.Expect(messageId, end);
            if (!_tracker.IsActive)
            {
                _tracker.Reset();
                PostFailure("o bloqueio do celular expirou antes de ser confirmado");
                return;
            }
            StartAckLifetimeLocked(messageId, generation);

            if (_ackListener is null)
            {
                // Only demo/smoke reach this: there is no ack channel, so the old "sent" result is shown without the seal.
                PostNotice($"Celular bloqueado até {end.ToLocalTime():HH:mm}", outcome.Detail, urgent: false);
                return;
            }

            _ackListener.TrackBlock(messageId);
            _ackListener.Start(token);
        }

        PhoneBlockAck? ack = await _ackListener.WaitForAckAsync(messageId, PhoneBlockTracker.AckTimeout, ct).ConfigureAwait(false);
        lock (_gate)
        {
            if (generation != Volatile.Read(ref _generation) || !IsSessionActive()) return;
            if (ack is null)
            {
                if (_tracker.CheckTimeout()) PostStatusLocked();
                return;
            }

            // The AckReceived handler usually already posted the status; this covers the race where the wait completed first.
            _tracker.Observe(ack, out _);
            PostStatusLocked();
        }
    }

    private void OnTokenReceived(string token) => _onUiThread(() =>
    {
        if (string.Equals(_settings().PhoneFcmToken, token, StringComparison.Ordinal)) return;
        _applyToken(token);
        // Keep the ACK channel closed while idle. If a block is already being tracked, restart it on the new
        // token-derived topic without losing the expected message id or early-ACK cache.
        lock (_gate)
        {
            if (!_disposed && _tracker.MessageId is not null) _ackListener?.Start(token);
        }
    });

    // Heartbeats (about every 60 s from the phone) keep the seal fresh: the notice is shown again for a confirmed block
    // and a heartbeat that reports failure downgrades it. Acks for another block are ignored by the tracker.
    private void OnAckReceived(PhoneBlockAck ack)
    {
        lock (_gate)
        {
            if (_disposed || !_tracker.IsActive) return;
            if (!_tracker.Observe(ack, out bool changed)) return;
            if (changed || _tracker.Status == PhoneBlockStatus.Confirmed) PostStatusLocked();
        }
    }

    private void CancelAttemptLocked()
    {
        Interlocked.Increment(ref _generation);
        _attemptPending = false;
        ResetTrackingLocked();
    }

    private void ResetTrackingLocked()
    {
        _tracker.Reset();
        StopAckLifetimeLocked();
        _ackListener?.Stop();
    }

    private void StartAckLifetimeLocked(string messageId, long generation)
    {
        StopAckLifetimeLocked();
        var lifetime = new CancellationTokenSource();
        _ackLifetime = lifetime;
        _ = MonitorAckLifetimeAsync(messageId, generation, lifetime.Token);
    }

    /// <summary>Closes the ack stream once the block's deadline passes, so nothing stays open between sessions.</summary>
    private async Task MonitorAckLifetimeAsync(string messageId, long generation, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                TimeSpan remaining;
                lock (_gate)
                {
                    if (generation != Volatile.Read(ref _generation)
                        || !string.Equals(_tracker.MessageId, messageId, StringComparison.Ordinal)) return;
                    remaining = _tracker.End - DateTimeOffset.Now;
                    if (remaining <= TimeSpan.Zero)
                    {
                        _tracker.Reset();
                        _ackListener?.Stop();
                        return;
                    }
                }

                await Task.Delay(remaining, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private void StopAckLifetimeLocked()
    {
        CancellationTokenSource? lifetime = Interlocked.Exchange(ref _ackLifetime, null);
        if (lifetime is null) return;
        try { lifetime.Cancel(); } catch (ObjectDisposedException) { }
        lifetime.Dispose();
    }

    private void PostStatusLocked()
    {
        switch (_tracker.Status)
        {
            case PhoneBlockStatus.Confirmed:
                PostNotice($"Celular bloqueado ✓ {_tracker.End.ToLocalTime():HH:mm}", "Confirmado pelo celular", urgent: false);
                break;
            case PhoneBlockStatus.Failed:
                PostFailure(_tracker.FailureReason ?? "o celular não confirmou o bloqueio");
                break;
        }
    }

    private void PostFailure(string reason) =>
        _post(new Notice("Bloqueio NÃO aplicado no celular", reason, NoticeGlyphs.Timer, Urgent: true));

    // A duplicate toast can happen when the ack arrives between the wait and the event; same text twice in a row is noise.
    private void PostNotice(string title, string? subtitle, bool urgent)
    {
        DateTime now = DateTime.UtcNow;
        lock (_gate)
        {
            if (string.Equals(title, _lastNotice, StringComparison.Ordinal) && now - _lastNoticeAt < DuplicateNoticeWindow) return;
            _lastNotice = title;
            _lastNoticeAt = now;
        }
        _post(new Notice(title, subtitle, NoticeGlyphs.Timer, urgent));
    }
}
