namespace Island.Core.Abstractions;

public interface IDisplayService : IDisposable
{
    /// <summary>Raised when a foreground fullscreen app appears/disappears. Arbitrary thread.</summary>
    event EventHandler<bool>? FullscreenChanged;

    bool IsFullscreenAppActive { get; }

    /// <summary>
    /// True when the foreground fullscreen app is a game (not a browser, editor, shell or other everyday app).
    /// Games hide the island even when <c>HideInFullscreen</c> is off.
    /// </summary>
    bool IsGameFullscreenActive { get; }

    /// <summary>
    /// Recomputes fullscreen state for the current foreground window now and returns whether a fullscreen app is
    /// active. Raises <see cref="FullscreenChanged"/> only when the state actually changed. Safe to call from any thread.
    /// </summary>
    bool Evaluate();

    void Start();
}
