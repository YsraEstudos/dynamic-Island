using Island.Core.Abstractions;

namespace Island.Core.Fakes;

/// <summary>In-memory <see cref="IColorFilterService"/> for demo mode and tests. Records every call.</summary>
public sealed class FakeColorFilterService(ColorFilterState? initial = null) : IColorFilterService
{
    private readonly object _gate = new();
    private ColorFilterState _state = initial ?? new ColorFilterState(Active: false, FilterType: 0, HotkeyEnabled: 0, Configuration: string.Empty);

    public int ApplyInvertedCount { get; private set; }

    public int RestoreCount { get; private set; }

    public ColorFilterState? LastRestored { get; private set; }

    public ColorFilterState GetState()
    {
        lock (_gate) return _state;
    }

    public void ApplyInverted()
    {
        lock (_gate)
        {
            ApplyInvertedCount++;
            _state = _state with { Active = true, FilterType = 1, Configuration = "colorfiltering" };
        }
    }

    public void Restore(ColorFilterState previous)
    {
        lock (_gate)
        {
            RestoreCount++;
            LastRestored = previous;
            _state = previous;
        }
    }
}
