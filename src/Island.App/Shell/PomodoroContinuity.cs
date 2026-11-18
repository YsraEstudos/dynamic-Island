using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using Island.Core.Configuration;
using Island.Core.Pomodoro;
using Island.Windows.Pomodoro;

namespace Island.App.Shell;

/// <summary>Safely keeps normal sessions and pauses them when Windows reports inactivity or suspension.</summary>
internal sealed class PomodoroContinuity : IDisposable
{
    private readonly PomodoroTimer _timer;
    private readonly AngryPomodoro _angry;
    private readonly Func<IslandSettings> _settings;
    private readonly PomodoroNormalSessionStore _store;
    private readonly Action<string> _notice;
    private readonly DispatcherTimer _poll;
    private bool _suspended;
    private bool _ownsSnapshot;
    private bool _saveErrorReported;
    internal Func<TimeSpan> IdleTimeProvider { get; set; } = IdleTime;

    public PomodoroContinuity(PomodoroTimer timer, AngryPomodoro angry, Func<IslandSettings> settings,
        PomodoroNormalSessionStore store, Action<string> notice)
    {
        _timer = timer; _angry = angry; _settings = settings; _store = store; _notice = notice;
        _poll = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _poll.Tick += OnPoll;
    }

    public void Start(Window owner)
    {
        if (!_angry.IsSessionActive && _store.Load() is { } state)
        {
            _ownsSnapshot = true;
            if (System.Windows.MessageBox.Show(owner, "Deseja recuperar a sessão de foco anterior? Ela será retomada pausada.",
                "Recuperar Pomodoro", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                _timer.Restore(state with { Running = false });
            else { _store.Clear(); _ownsSnapshot = false; }
        }
        _poll.Start();
    }

    public void Suspend()
    {
        _suspended = PauseFocus();
        Save();
    }

    public void Resume()
    {
        if (_suspended) _notice("Foco pausado durante a suspensão. Clique em iniciar para continuar.");
        _suspended = false;
    }

    public void Lock() { if (PauseFocus()) _notice("Foco pausado enquanto a tela está bloqueada."); }

    private void OnPoll(object? sender, EventArgs e)
    {
        var settings = _settings();
        if (settings.PomodoroIdlePauseEnabled && IdleTimeProvider() >= TimeSpan.FromMinutes(Math.Clamp(settings.PomodoroIdleMinutes, 1, 120))
            && PauseFocus()) _notice("Foco pausado por inatividade. Clique em iniciar para continuar.");
        Save();
    }

    private bool PauseFocus()
    {
        if (_angry.IsSessionActive || !_timer.IsRunning || (_timer.Phase != PomodoroPhase.Focus && _timer.Phase != PomodoroPhase.FreeFocus)) return false;
        _timer.Pause();
        return true;
    }

    private void Save()
    {
        if (_angry.IsSessionActive) return;
        var state = _timer.Capture();
        if (state.Running || state.PlanTotal > 0 || state.AwaitingNextPhase || state.Phase == PomodoroPhase.FreeFocus || state.Remaining < state.PhaseDuration)
        {
            bool saved = _store.Save(state);
            _ownsSnapshot = saved || _ownsSnapshot;
            if (!saved && !_saveErrorReported) _notice("Não foi possível salvar a sessão para recuperação.");
            _saveErrorReported = !saved;
        }
        else if (_ownsSnapshot) { _store.Clear(); _ownsSnapshot = false; }
    }

    private static TimeSpan IdleTime()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - info.Tick)) : TimeSpan.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo { public uint Size; public uint Tick; }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    public void Dispose() { _poll.Stop(); Save(); }
}
