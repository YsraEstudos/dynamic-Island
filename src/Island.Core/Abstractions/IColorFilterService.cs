namespace Island.Core.Abstractions;

/// <summary>Snapshot of the Windows color-filter settings that the watchdog captures and later restores.</summary>
public sealed record ColorFilterState(bool Active, int FilterType, int HotkeyEnabled, string Configuration);

/// <summary>
/// Applies and restores the Windows color filter. The punishment path turns the <b>inverted</b> filter on;
/// the restore path puts every captured value back, so a user who already had a filter on keeps theirs.
/// </summary>
public interface IColorFilterService
{
    ColorFilterState GetState();

    /// <summary>Turns the inverted color filter on, whatever filter was selected before.</summary>
    void ApplyInverted();

    /// <summary>Returns the color filter to the captured state.</summary>
    void Restore(ColorFilterState previous);
}
