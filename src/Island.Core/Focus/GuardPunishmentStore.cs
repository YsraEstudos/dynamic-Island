using Island.Core.Abstractions;

namespace Island.Core.Focus;

/// <summary>Sound and color settings captured right before the punishment, so they can be put back exactly.</summary>
public sealed record GuardPunishmentState(bool PreviousMuted, ColorFilterState PreviousColorFilter, string Source = "");

/// <summary>
/// Persists the captured settings while a punishment is active, so a restart (or a crash) mid-punishment still
/// restores them. A missing or unreadable file loads as null.
/// </summary>
public interface IGuardPunishmentStore
{
    GuardPunishmentState? Load();

    void Save(GuardPunishmentState state);

    void Clear();
}
