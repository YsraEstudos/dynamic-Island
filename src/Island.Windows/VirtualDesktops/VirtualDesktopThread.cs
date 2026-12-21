using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace Island.Windows.VirtualDesktops;

/// <summary>
/// The one thread that touches the virtual desktop COM objects. Work arrives as queued actions and runs in order.
/// Callers wait for a result only for a bounded time and abandon it when the shell is busy, so the UI and the
/// Angry sampler never block on EXPLORER.EXE. With nothing queued the thread blocks and costs no CPU.
/// </summary>
internal sealed class VirtualDesktopThread
{
    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private readonly ILogger? _logger;
    private int _started;

    public VirtualDesktopThread(ILogger? logger)
    {
        _logger = logger;
        _thread = new Thread(Run) { IsBackground = true, Name = "Island.VirtualDesktops" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    /// <summary>Starts the thread. Idempotent.</summary>
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) _thread.Start();
    }

    /// <summary>Queues work. Returns false once the thread has been stopped.</summary>
    public bool Post(Action action)
    {
        try
        {
            return _queue.TryAdd(action);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Lets queued work finish, then ends the thread. Waits at most three seconds.</summary>
    public void Stop()
    {
        try
        {
            _queue.CompleteAdding();
        }
        catch (InvalidOperationException)
        {
            // Already stopped.
        }

        if (Volatile.Read(ref _started) == 1) _thread.Join(TimeSpan.FromSeconds(3));
    }

    private void Run()
    {
        foreach (Action action in _queue.GetConsumingEnumerable()) Invoke(action);
    }

    /// <summary>One failing action must not stop the thread: the rest of the service keeps working.</summary>
    private void Invoke(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Virtual desktop work failed.");
        }
    }
}
