namespace Island.Core.Application;

/// <summary>
/// Raises an event one subscriber at a time, so a subscriber that throws neither skips the ones after it nor escapes
/// to the raiser. Events raised from a thread-pool timer must not throw: an unhandled exception there ends the process.
/// </summary>
public static class SafeEvents
{
    /// <summary>Calls every subscriber of <paramref name="handler"/>; each failure goes to <paramref name="onError"/>.</summary>
    public static void Raise(Action? handler, Action<Exception>? onError)
    {
        if (handler is null) return;
        foreach (Action subscriber in handler.GetInvocationList().Cast<Action>())
        {
            try { subscriber(); }
            catch (Exception ex) { Report(onError, ex); }
        }
    }

    /// <inheritdoc cref="Raise(Action?, Action{Exception}?)"/>
    public static void Raise<T>(Action<T>? handler, T argument, Action<Exception>? onError)
    {
        if (handler is null) return;
        foreach (Action<T> subscriber in handler.GetInvocationList().Cast<Action<T>>())
        {
            try { subscriber(argument); }
            catch (Exception ex) { Report(onError, ex); }
        }
    }

    private static void Report(Action<Exception>? onError, Exception ex)
    {
        try { onError?.Invoke(ex); }
        catch (Exception) { /* The error sink itself failed: nothing left to tell. */ }
    }
}
