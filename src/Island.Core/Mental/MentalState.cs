using System.Text.Json.Serialization;

namespace Island.Core.Mental;

public static class MentalRules
{
    public const string JonesManoelRecipient = "Jones Manoel";
    public const decimal SupremeDebtBrl = 50m;
    public const decimal DespairPenaltyBrl = 10m;
    public const int DespairDurationSeconds = 120;
    public const int BrainDeltaSeconds = 60;
    public const int DefaultBridgePort = 47655;

    public const string ChoiceNaoOuvi = "nao_ouvi";
    public const string ChoiceOuvi = "ouvi";
    public const string ChoiceOuviSupremo = "ouvi_supremo";
    public const string ChoiceMentir = "mentir";

    public const string ReasonOuviSupremo = "ouvi_supremo";
    public const string ReasonDespairTimeout = "despair_timeout";

    public static int AvailableMinutes(int secondsRemaining) => Math.Max(0, secondsRemaining) / 60;
}

public sealed record BrainLogEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("choice")] string Choice,
    [property: JsonPropertyName("note")] string? Note,
    [property: JsonPropertyName("timestamp")] string Timestamp,
    [property: JsonPropertyName("dateKey")] string DateKey);

public sealed record DebtEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("amountBrl")] decimal AmountBrl,
    [property: JsonPropertyName("recipient")] string Recipient,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("description")] string Description,
    [property: JsonPropertyName("timestamp")] string Timestamp,
    [property: JsonPropertyName("paid")] bool Paid,
    [property: JsonPropertyName("paidAt")] string? PaidAt = null);

public sealed record DespairState(
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("startedAt")] string? StartedAt,
    [property: JsonPropertyName("endsAt")] string? EndsAt,
    [property: JsonPropertyName("durationSeconds")] int DurationSeconds,
    [property: JsonPropertyName("penalizedForRun")] bool PenalizedForRun)
{
    public static DespairState Inactive { get; } = new(false, null, null, MentalRules.DespairDurationSeconds, false);
}

public sealed record TwitterSessionState(
    [property: JsonPropertyName("active")] bool Active,
    [property: JsonPropertyName("sessionId")] string? SessionId,
    [property: JsonPropertyName("startedAtUtc")] string? StartedAtUtc,
    [property: JsonPropertyName("graceEndsAtUtc")] string? GraceEndsAtUtc,
    [property: JsonPropertyName("twitterSeen")] bool TwitterSeen,
    [property: JsonPropertyName("pauseReason")] string? PauseReason)
{
    public static TwitterSessionState Inactive { get; } = new(false, null, null, null, false, null);
}

public sealed record MentalStateSnapshot(
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("secondsRemaining")] int SecondsRemaining,
    [property: JsonPropertyName("availableMinutes")] int AvailableMinutes,
    [property: JsonPropertyName("windowStart")] string WindowStart,
    [property: JsonPropertyName("windowEnd")] string WindowEnd,
    [property: JsonPropertyName("brainHistory")] IReadOnlyList<BrainLogEntry> BrainHistory,
    [property: JsonPropertyName("debts")] IReadOnlyList<DebtEntry> Debts,
    [property: JsonPropertyName("despair")] DespairState Despair,
    [property: JsonPropertyName("lastExtensionReportUtc")] string? LastExtensionReportUtc,
    [property: JsonPropertyName("updatedAtUtc")] string UpdatedAtUtc,
    [property: JsonPropertyName("twitterBannedUntilUtc")] string? TwitterBannedUntilUtc = null,
    [property: JsonPropertyName("twitterSession")] TwitterSessionState? TwitterSession = null)
{
    public static MentalStateSnapshot Empty(DateTimeOffset now) => new(
        Version: 0,
        SecondsRemaining: 0,
        AvailableMinutes: 0,
        WindowStart: "19:00",
        WindowEnd: "20:00",
        BrainHistory: [],
        Debts: [],
        Despair: DespairState.Inactive,
        LastExtensionReportUtc: null,
        UpdatedAtUtc: now.ToUniversalTime().ToString("O"),
        TwitterBannedUntilUtc: null,
        TwitterSession: TwitterSessionState.Inactive);
}

/// <summary>
/// Thread-safe source of truth for the Rotina Blindada "Mental" tab:
/// Twitter time wallet, brain decisions, Jones Manoel debts and the 2-minute Desespero timer.
/// </summary>
public sealed class MentalTracker
{
    private const int MaxRecentRequestIds = 64;

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Queue<string> _recentRequestOrder = new();
    private readonly HashSet<string> _recentRequestIds = new(StringComparer.Ordinal);
    private MentalStateSnapshot _state;
    private DateTimeOffset? _lastExtensionReport;

    public MentalTracker(MentalStateSnapshot? initial = null, Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _state = initial is null ? MentalStateSnapshot.Empty(_clock()) : Normalize(initial);
        if (DateTimeOffset.TryParse(_state.LastExtensionReportUtc, out var parsedExt))
            _lastExtensionReport = parsedExt;
    }

    public event Action<MentalStateSnapshot>? Changed;
    public event Action<DebtEntry>? DebtCreated;
    public event Action<BrainLogEntry, DebtEntry?>? DecisionRecorded;

    public MentalStateSnapshot Snapshot
    {
        get { lock (_gate) return _state; }
    }

    public int SecondsRemaining
    {
        get { lock (_gate) return _state.SecondsRemaining; }
    }

    public bool IsTwitterSessionActive
    {
        get { lock (_gate) return _state.TwitterSession?.Active ?? false; }
    }

    public string? CurrentSessionId
    {
        get { lock (_gate) return _state.TwitterSession?.SessionId; }
    }

    public bool IsTwitterBanned(DateTimeOffset now)
    {
        lock (_gate) return IsTwitterBannedLocked(now.ToUniversalTime());
    }

    public bool ExtensionReportedRecently(DateTimeOffset now, TimeSpan maxAge)
    {
        lock (_gate)
        {
            return _lastExtensionReport is { } last && (now - last) <= maxAge;
        }
    }

    public MentalStateSnapshot RecordDecision(string choice, string? note = null, DateTimeOffset? now = null, string? clientRequestId = null)
    {
        string normalized = (choice ?? string.Empty).Trim().ToLowerInvariant();
        if (normalized is not (MentalRules.ChoiceNaoOuvi or MentalRules.ChoiceOuvi or MentalRules.ChoiceOuviSupremo or MentalRules.ChoiceMentir))
            throw new ArgumentException($"Unknown brain decision '{choice}'.", nameof(choice));

        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        string dateKey = ts.ToLocalTime().ToString("yyyy-MM-dd");
        string? cleanNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        if (cleanNote is { Length: > 200 }) cleanNote = cleanNote[..200];

        BrainLogEntry entry;
        DebtEntry? createdDebt = null;
        MentalStateSnapshot next;

        lock (_gate)
        {
            if (!TryRegisterRequestIdLocked(clientRequestId))
                return _state;

            entry = new BrainLogEntry($"brain-{ts.ToUnixTimeMilliseconds()}-{_state.BrainHistory.Count}", normalized, cleanNote, iso, dateKey);
            var history = new List<BrainLogEntry>(_state.BrainHistory.Count + 1) { entry };
            history.AddRange(_state.BrainHistory);

            int seconds = _state.SecondsRemaining;
            var debts = _state.Debts;
            string? bannedUntil = _state.TwitterBannedUntilUtc;
            TwitterSessionState session = _state.TwitterSession ?? TwitterSessionState.Inactive;

            if (normalized == MentalRules.ChoiceNaoOuvi)
            {
                seconds += MentalRules.BrainDeltaSeconds;
            }
            else if (normalized == MentalRules.ChoiceOuvi)
            {
                seconds -= MentalRules.BrainDeltaSeconds;
                if (seconds <= 0 && session.Active)
                    session = PauseSessionLocked(session, "no_balance");
            }
            else if (normalized == MentalRules.ChoiceOuviSupremo)
            {
                createdDebt = CreateDebt(MentalRules.ReasonOuviSupremo, ts, _state.Debts.Count);
                var nextDebts = new List<DebtEntry>(_state.Debts.Count + 1) { createdDebt };
                nextDebts.AddRange(_state.Debts);
                debts = nextDebts;
            }
            else if (normalized == MentalRules.ChoiceMentir)
            {
                DateTimeOffset baseTime = ts;
                if (DateTimeOffset.TryParse(bannedUntil, out var currentBan) && currentBan.ToUniversalTime() > ts)
                    baseTime = currentBan.ToUniversalTime();
                bannedUntil = baseTime.AddDays(1).ToString("O");
                if (session.Active)
                    session = PauseSessionLocked(session, "banned");
            }

            next = _state with
            {
                Version = _state.Version + 1,
                SecondsRemaining = seconds,
                AvailableMinutes = MentalRules.AvailableMinutes(seconds),
                BrainHistory = history,
                Debts = debts,
                TwitterBannedUntilUtc = bannedUntil,
                TwitterSession = session,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        if (createdDebt is not null) DebtCreated?.Invoke(createdDebt);
        DecisionRecorded?.Invoke(entry, createdDebt);
        return next;
    }

    public (bool Started, string? Error, MentalStateSnapshot Snapshot) StartTwitterSession(DateTimeOffset? now = null, string? clientRequestId = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;

        lock (_gate)
        {
            if (IsTwitterBannedLocked(ts))
                return (false, "banned", _state);

            if (_state.SecondsRemaining <= 0)
                return (false, "no_balance", _state);

            var currentSession = _state.TwitterSession ?? TwitterSessionState.Inactive;
            if (currentSession.Active)
                return (true, null, _state);

            if (!TryRegisterRequestIdLocked(clientRequestId))
                return (false, "duplicate", _state);

            var session = new TwitterSessionState(
                Active: true,
                SessionId: Guid.NewGuid().ToString("N")[..12],
                StartedAtUtc: iso,
                GraceEndsAtUtc: ts.AddSeconds(3).ToString("O"),
                TwitterSeen: false,
                PauseReason: null);

            next = _state with
            {
                Version = _state.Version + 1,
                TwitterSession = session,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return (true, null, next);
    }

    public MentalStateSnapshot MarkTwitterSeen(DateTimeOffset? now = null, string? sessionId = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;

        lock (_gate)
        {
            var current = _state.TwitterSession ?? TwitterSessionState.Inactive;
            if (!current.Active || current.TwitterSeen) return _state;
            if (sessionId is not null && !string.Equals(current.SessionId, sessionId, StringComparison.Ordinal))
                return _state;

            var updated = current with
            {
                TwitterSeen = true,
                GraceEndsAtUtc = ts.AddSeconds(3).ToString("O"),
            };

            next = _state with
            {
                Version = _state.Version + 1,
                TwitterSession = updated,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public MentalStateSnapshot PauseTwitterSession(string reason, string? expectedSessionId = null, DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;

        lock (_gate)
        {
            var current = _state.TwitterSession ?? TwitterSessionState.Inactive;
            if (!current.Active) return _state;
            if (expectedSessionId is not null && !string.Equals(current.SessionId, expectedSessionId, StringComparison.Ordinal))
                return _state;

            next = _state with
            {
                Version = _state.Version + 1,
                TwitterSession = PauseSessionLocked(current, reason),
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public MentalStateSnapshot ConsumeTwitterSeconds(int seconds, string? source = null, string? sessionId = null, DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        int safe = Math.Max(0, seconds);
        bool isExtension = string.Equals(source, "extension", StringComparison.OrdinalIgnoreCase);

        MentalStateSnapshot next;
        lock (_gate)
        {
            if (isExtension) _lastExtensionReport = ts;

            var session = _state.TwitterSession ?? TwitterSessionState.Inactive;
            if (safe <= 0 || !session.Active || IsTwitterBannedLocked(ts) || _state.SecondsRemaining <= 0)
                return _state;

            if (sessionId is not null && !string.Equals(session.SessionId, sessionId, StringComparison.Ordinal))
                return _state;

            if (DateTimeOffset.TryParse(session.GraceEndsAtUtc, out var graceEndsAt) && ts < graceEndsAt.ToUniversalTime())
                return _state;

            int nextSec = Math.Max(0, _state.SecondsRemaining - safe);
            var nextSession = nextSec == 0 ? PauseSessionLocked(session, "depleted") : session;
            bool changed = nextSec != _state.SecondsRemaining || nextSession != session;
            if (!changed) return _state;

            next = _state with
            {
                Version = _state.Version + 1,
                SecondsRemaining = nextSec,
                AvailableMinutes = MentalRules.AvailableMinutes(nextSec),
                TwitterSession = nextSession,
                LastExtensionReportUtc = isExtension ? iso : _state.LastExtensionReportUtc,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public MentalStateSnapshot DeductTwitterMinutes(int minutes, DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        int safeSeconds = Math.Max(0, minutes) * 60;

        MentalStateSnapshot next;
        lock (_gate)
        {
            int nextSec = Math.Max(0, _state.SecondsRemaining - safeSeconds);
            var session = _state.TwitterSession ?? TwitterSessionState.Inactive;
            var nextSession = nextSec <= 0 && session.Active ? PauseSessionLocked(session, "no_balance") : session;
            if (nextSec == _state.SecondsRemaining && nextSession == session)
                return _state;

            next = _state with
            {
                Version = _state.Version + 1,
                SecondsRemaining = nextSec,
                AvailableMinutes = MentalRules.AvailableMinutes(nextSec),
                TwitterSession = nextSession,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public MentalStateSnapshot ZeroWallet(DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;
        lock (_gate)
        {
            var session = _state.TwitterSession ?? TwitterSessionState.Inactive;
            var nextSession = session.Active ? PauseSessionLocked(session, "no_balance") : session;
            next = _state with
            {
                Version = _state.Version + 1,
                SecondsRemaining = 0,
                AvailableMinutes = 0,
                TwitterSession = nextSession,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public MentalStateSnapshot UpdateWindow(string windowStart, string windowEnd, DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;
        lock (_gate)
        {
            next = _state with
            {
                Version = _state.Version + 1,
                WindowStart = string.IsNullOrWhiteSpace(windowStart) ? _state.WindowStart : windowStart.Trim(),
                WindowEnd = string.IsNullOrWhiteSpace(windowEnd) ? _state.WindowEnd : windowEnd.Trim(),
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    /// <summary>Seeds initial wallet state from the HTML only when this store is still brand new (version 0).</summary>
    public MentalStateSnapshot SeedIfEmpty(int seconds, string? windowStart, string? windowEnd, DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;
        lock (_gate)
        {
            if (_state.Version > 0) return _state;
            int safe = Math.Max(0, seconds);
            next = _state with
            {
                Version = 1,
                SecondsRemaining = safe,
                AvailableMinutes = MentalRules.AvailableMinutes(safe),
                WindowStart = string.IsNullOrWhiteSpace(windowStart) ? _state.WindowStart : windowStart.Trim(),
                WindowEnd = string.IsNullOrWhiteSpace(windowEnd) ? _state.WindowEnd : windowEnd.Trim(),
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public MentalStateSnapshot StartDespair(DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;
        lock (_gate)
        {
            if (_state.Despair.Active) return _state;
            var despair = new DespairState(
                Active: true,
                StartedAt: iso,
                EndsAt: ts.AddSeconds(MentalRules.DespairDurationSeconds).ToString("O"),
                DurationSeconds: MentalRules.DespairDurationSeconds,
                PenalizedForRun: false);
            next = _state with
            {
                Version = _state.Version + 1,
                Despair = despair,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public MentalStateSnapshot CompleteDespair(DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;
        lock (_gate)
        {
            if (!_state.Despair.Active) return _state;
            next = _state with
            {
                Version = _state.Version + 1,
                Despair = DespairState.Inactive,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    public DebtEntry? CheckDespairExpired(DateTimeOffset? now = null)
    {
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        DebtEntry? created = null;
        MentalStateSnapshot? next = null;

        lock (_gate)
        {
            if (!_state.Despair.Active || _state.Despair.PenalizedForRun) return null;
            if (!DateTimeOffset.TryParse(_state.Despair.EndsAt, out var endsAt)) return null;
            if (ts < endsAt) return null;

            created = CreateDebt(MentalRules.ReasonDespairTimeout, ts, _state.Debts.Count);
            var debts = new List<DebtEntry>(_state.Debts.Count + 1) { created };
            debts.AddRange(_state.Debts);

            next = _state with
            {
                Version = _state.Version + 1,
                Debts = debts,
                Despair = DespairState.Inactive with { PenalizedForRun = true },
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        DebtCreated?.Invoke(created);
        return created;
    }

    public MentalStateSnapshot MarkDebtPaid(string id, DateTimeOffset? now = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return Snapshot;
        DateTimeOffset ts = (now ?? _clock()).ToUniversalTime();
        string iso = ts.ToString("O");
        MentalStateSnapshot next;

        lock (_gate)
        {
            bool found = false;
            var updated = new List<DebtEntry>(_state.Debts.Count);
            foreach (var debt in _state.Debts)
            {
                if (!debt.Paid && string.Equals(debt.Id, id, StringComparison.Ordinal))
                {
                    updated.Add(debt with { Paid = true, PaidAt = iso });
                    found = true;
                }
                else
                {
                    updated.Add(debt);
                }
            }

            if (!found) return _state;

            next = _state with
            {
                Version = _state.Version + 1,
                Debts = updated,
                UpdatedAtUtc = iso,
            };
            _state = next;
        }

        Changed?.Invoke(next);
        return next;
    }

    private static DebtEntry CreateDebt(string reason, DateTimeOffset ts, int count)
    {
        decimal amount = reason == MentalRules.ReasonOuviSupremo
            ? MentalRules.SupremeDebtBrl
            : MentalRules.DespairPenaltyBrl;
        string description = reason == MentalRules.ReasonOuviSupremo
            ? "Ouvi o meu cérebro supremo"
            : "Doação prévia — botão Desespero expirou sem concluir os 2 min";
        return new DebtEntry(
            Id: $"debt-{reason}-{ts.ToUnixTimeMilliseconds()}-{count}",
            AmountBrl: amount,
            Recipient: MentalRules.JonesManoelRecipient,
            Reason: reason,
            Description: description,
            Timestamp: ts.ToString("O"),
            Paid: false);
    }

    private bool IsTwitterBannedLocked(DateTimeOffset nowUtc) =>
        DateTimeOffset.TryParse(_state.TwitterBannedUntilUtc, out var until) && until.ToUniversalTime() > nowUtc;

    private bool TryRegisterRequestIdLocked(string? clientRequestId)
    {
        if (string.IsNullOrWhiteSpace(clientRequestId)) return true;
        string trimmed = clientRequestId.Trim();
        if (!_recentRequestIds.Add(trimmed)) return false;
        _recentRequestOrder.Enqueue(trimmed);
        while (_recentRequestOrder.Count > MaxRecentRequestIds)
        {
            string oldest = _recentRequestOrder.Dequeue();
            _recentRequestIds.Remove(oldest);
        }
        return true;
    }

    private static TwitterSessionState PauseSessionLocked(TwitterSessionState current, string reason) =>
        current with
        {
            Active = false,
            GraceEndsAtUtc = null,
            PauseReason = reason,
        };

    private static MentalStateSnapshot Normalize(MentalStateSnapshot state)
    {
        int signed = state.SecondsRemaining;
        return state with
        {
            SecondsRemaining = signed,
            AvailableMinutes = MentalRules.AvailableMinutes(signed),
            WindowStart = string.IsNullOrWhiteSpace(state.WindowStart) ? "19:00" : state.WindowStart,
            WindowEnd = string.IsNullOrWhiteSpace(state.WindowEnd) ? "20:00" : state.WindowEnd,
            BrainHistory = state.BrainHistory ?? [],
            Debts = state.Debts ?? [],
            Despair = state.Despair ?? DespairState.Inactive,
            TwitterSession = state.TwitterSession ?? TwitterSessionState.Inactive,
        };
    }
}
