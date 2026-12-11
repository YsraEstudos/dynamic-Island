namespace SysGuard.Connect;

/// <summary>
/// Pausa o Connect quando um aplicativo em tela cheia está em primeiro plano (jogo, vídeo, apresentação):
/// clipboard para de transmitir e o controle remoto passa a ser recusado — **sem derrubar o link**, para
/// voltar sozinho ao sair. Duas amostras seguidas para pausar (evita piscar em alt-tab) e uma para voltar.
/// </summary>
internal sealed class GamePauseMonitor : IDisposable
{
    private readonly IForegroundWindowSource _source;
    private readonly DisplayLayout _layout;
    private readonly Func<bool> _enabled;
    private readonly TimeSpan _interval;
    private readonly int _pauseAfterSamples;
    private readonly object _gate = new();

    private Thread? _thread;
    private CancellationTokenSource? _stop;
    private int _fullscreenSamples;
    private bool _paused;
    private bool _disposed;

    public GamePauseMonitor(
        IForegroundWindowSource source,
        DisplayLayout layout,
        Func<bool>? enabled = null,
        TimeSpan? interval = null,
        int pauseAfterSamples = 2)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _enabled = enabled ?? (() => true);
        _interval = interval ?? TimeSpan.FromSeconds(2);
        _pauseAfterSamples = Math.Max(1, pauseAfterSamples);
    }

    /// <summary>Disparado quando a pausa muda (true = pausado).</summary>
    public event Action<bool>? Changed;

    public bool IsPaused
    {
        get
        {
            lock (_gate) return _paused;
        }
    }

    /// <summary>Última janela observada, para diagnóstico.</summary>
    public string? LastWindowClass { get; private set; }

    /// <summary>Confere se a janela ainda está em tela cheia antes de recusar uma nova captura.</summary>
    public bool RefreshIfPaused() => IsPaused && Sample();

    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_thread is not null) return;

        var stop = new CancellationTokenSource();
        _stop = stop;
        var token = stop.Token;

        _thread = new Thread(() =>
        {
            try { Loop(token); }
            finally { stop.Dispose(); }
        })
        {
            IsBackground = true,
            Name = "Guardion-GamePause",
        };

        _thread.Start();
    }

    public void Stop()
    {
        var stop = _stop;
        _stop = null;
        try { stop?.Cancel(); } catch (ObjectDisposedException) { /* já parado */ }
        if (_thread != Thread.CurrentThread)
            _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        if (stop is not null)
        {
            lock (_gate)
            {
                _fullscreenSamples = 0;
                if (_paused) SetPausedLocked(false);
            }
        }
    }

    /// <summary>Uma amostra (usada no teste e pelo laço). Devolve o novo estado de pausa.</summary>
    internal bool Sample()
    {
        lock (_gate)
        {
            bool fullscreen = false;
            try
            {
                var window = _source.Current();
                LastWindowClass = window?.ClassName;
                // O navegador pode estar em F11 durante o uso normal do mouse e do clipboard.
                bool chromium = string.Equals(window?.ClassName, "Chrome_WidgetWin_1", StringComparison.OrdinalIgnoreCase);
                fullscreen = _enabled() && !chromium && FullscreenDetector.IsFullscreen(window, _layout);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // Uma leitura transitória indisponível não derruba uma pausa já ativa.
                return _paused;
            }

            if (fullscreen)
            {
                _fullscreenSamples++;
                if (!_paused && _fullscreenSamples >= _pauseAfterSamples) SetPausedLocked(true);
            }
            else
            {
                _fullscreenSamples = 0;
                if (_paused) SetPausedLocked(false);
            }

            return _paused;
        }
    }

    private void SetPausedLocked(bool paused)
    {
        _paused = paused;
        ConnectLog.Info("Connect: " + (paused ? "pausado (aplicativo em tela cheia, classe "
            + (LastWindowClass ?? "desconhecida") + ")." : "retomado (tela cheia saiu)."));

        try
        {
            Changed?.Invoke(paused);
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: handler da pausa lançou.", ex);
        }
    }

    private void Loop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            Sample();

            try
            {
                token.WaitHandle.WaitOne(_interval);
            }
            catch (ObjectDisposedException)
            {
                break;
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
