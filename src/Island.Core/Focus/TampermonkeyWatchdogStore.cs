using Island.Core.Abstractions;

namespace Island.Core.Focus;

/// <summary>
/// Persisted punishment: the sound/color state captured before the punishment, so an app restart can
/// re-apply it and a later heartbeat can still restore the original values. Written only while punished.
/// </summary>
public sealed record TampermonkeyWatchdogState(
    bool PreviousMuted,
    ColorFilterState PreviousColorFilter,
    DateTimeOffset? LastHeartbeatUtc,
    string Source = "");

/// <summary>Loads and clears the persisted watchdog punishment. A missing or unreadable file loads as null.</summary>
public interface ITampermonkeyWatchdogStore
{
    TampermonkeyWatchdogState? Load();

    void Save(TampermonkeyWatchdogState state);

    void Clear();
}
