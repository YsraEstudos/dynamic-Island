using System.Threading.Channels;

namespace SysGuard.Connect;

/// <summary>O que o coordenador precisa mandar para o outro lado (processado fora do gancho).</summary>
internal enum InputOutbound
{
    None,
    Enter,
    Move,
    Button,
    Key,
    Wheel,
    Leave,
    ReleaseAll,
    Heartbeat,
}

/// <summary>Evento de saída já normalizado, drenado numa thread própria.</summary>
/// <param name="Force">Só no ENTER: captura forçada (Shift na travessia) mesmo com o destino em tela cheia.</param>
internal readonly record struct InputOutboundEvent(
    InputOutbound Kind,
    double X,
    double Y,
    InjectButton Button,
    bool Down,
    int ScanCode,
    bool Extended,
    int WheelDelta,
    bool Horizontal,
    bool Force = false,
    long QueuedAt = 0);

/// <summary>
/// Junta gancho, <see cref="CaptureController"/>, <see cref="InputSender"/> e o alvo num fluxo só.
///
/// O callback do gancho faz o mínimo: atualiza a máquina de estados, decide engolir e **enfileira** o
/// que precisa sair; uma tarefa separada conversa com a rede. Assim o gancho nunca bloqueia (o Windows
/// remove hook lento) e a ordem dos eventos é preservada.
///
/// Papel <c>Sender</c>: detecta a travessia, pede captura, converte o movimento local em delta
/// acumulado no monitor de destino e manda teclas/botões enquanto suprime os eventos locais.
///
/// Tecla de escape (Ctrl+Alt+Pause, VK 0x13) libera na hora: solta tudo no outro lado e destrava o
/// local, mesmo com o controle ativo.
/// </summary>
internal sealed class InputCoordinator : IDisposable
{
    private const int VirtualKeyControl = 0x11;
    private const int VirtualKeyMenu = 0x12;
    private const int VirtualKeyShift = 0x10;
    private const int VirtualKeyPause = 0x13;
    private const int VirtualKeyCancel = 0x03;
    private const int VirtualKeyEscape = 0x1B;

    private readonly IPeerTransport _transport;
    private readonly DisplayLayout _layout;
    private readonly CaptureController _capture;
    private readonly InputSender _sender;
    private readonly Func<long> _nowMs;
    private readonly bool _dryRun;
    private readonly Func<int, int, bool>? _anchorPointer;
    private readonly Func<bool>? _isPaused;
    private const int MaxPendingCommands = 128;
    private const int MaxMoveAgeMs = 75;
    private const int MouseMoveGapMs = 2_000;
    private const int StalledMovementMs = 20_000;
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMilliseconds(500);

    private readonly object _outboundGate = new();
    private readonly LinkedList<InputOutboundEvent> _outbound = [];
    private readonly Channel<bool> _wake = Channel.CreateBounded<bool>(1);
    private TaskCompletionSource? _releasePending;
    private bool _leavePending;
    private long _leaveDeadlineMs;
    private bool _pulseDue;
    private bool _closed;
    private readonly CancellationTokenSource _stop = new();
    private readonly HashSet<int> _heldKeys = [];

    private Task? _worker;
    private int _lastLocalX;
    private int _lastLocalY;
    private double _remoteX;
    private double _remoteY;
    private long _lastPulseQueued;
    private int _pulsePending;
    private int _enterQueued;
    private volatile bool _disconnected;
    private bool _movedAwayFromReturnEdge;

    // Diagnóstico (control-trace): saúde do gancho e fluxo de movimentos por amostra.
    private long _lastHookCallbackMs;
    private long? _lastMouseMoveMs;
    private long _mouseMovementStartMs;
    private long _lastTraceSampleMs;
    private long _movesEnqueued;
    private long _movesCoalesced;
    private long _movesStaleDropped;
    private long _movesZeroDelta;
    private long _snapMovesEnqueued;
    private long _snapMovesCoalesced;
    private long _snapMovesStaleDropped;
    private long _snapMovesZeroDelta;
    private double _outwardPushPx;
    private double _progressX;
    private double _progressY;
    private long _progressMs;
    private bool _progressInit;

    public InputCoordinator(
        IPeerTransport transport,
        DisplayLayout layout,
        CaptureOptions? options = null,
        Func<long>? nowMs = null,
        bool dryRun = false,
        Func<int, int, bool>? anchorPointer = null,
        Func<bool>? isPaused = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _layout = layout ?? throw new ArgumentNullException(nameof(layout));
        _capture = new CaptureController(options);
        _sender = new InputSender(transport);
        _nowMs = nowMs ?? (() => Environment.TickCount64);
        _dryRun = dryRun;
        _anchorPointer = anchorPointer;
        _isPaused = isPaused;
        _lastPulseQueued = _nowMs();
    }

    public CaptureState State { get { lock (_outboundGate) return _capture.State; } }

    /// <summary>True quando o gancho deve engolir o evento local.</summary>
    public bool IsSuppressing { get { lock (_outboundGate) return _capture.IsSuppressing; } }

    public string? LastReleaseReason { get { lock (_outboundGate) return _capture.LastReleaseReason; } }

    public string? CaptureRefusal => _sender.CaptureRefusal;

    public bool IsDryRun => _dryRun;

    public bool IsDisconnected => _disconnected;

    /// <summary>Eventos engolidos (diagnóstico).</summary>
    public long SuppressedEvents { get; private set; }

    public void Start()
    {
        lock (_outboundGate)
        {
            if (!_closed) _worker ??= Task.Run(() => DrainAsync(_stop.Token));
            ControlTrace.Write("coordinator-start", ("dryRun", _dryRun));
        }
    }

    /// <summary>
    /// Chamado no callback do gancho de mouse. Devolve <c>true</c> para engolir o evento local.
    /// Nunca bloqueia: o trabalho de rede fica com a tarefa de drenagem.
    /// </summary>
    public bool OnMouse(HookMouseEvent mouse)
    {
        lock (_outboundGate) return OnMouseLocked(mouse);
    }

    private bool OnMouseLocked(HookMouseEvent mouse)
    {
        if (mouse.Injected || _disconnected || _closed || _releasePending is not null || _leavePending) return false;

        long now = _nowMs();
        _lastHookCallbackMs = now;

        if (!_capture.IsSuppressing)
        {
            if (mouse.Message != HookMouseMessage.Move || Volatile.Read(ref _enterQueued) != 0) return false;
            var action = _capture.OnPointerMoved(_layout, mouse.X, mouse.Y, now);
            if (action == CaptureAction.None) return false;

            _lastMouseMoveMs = null;
            // Travessia detectada: guarda a posição de partida e pede captura.
            _lastLocalX = mouse.X;
            _lastLocalY = mouse.Y;
            var target = _capture.TargetMonitor;
            if (target is not null)
            {
                if (_capture.Options.RemoteEdge == ScreenEdge.None)
                {
                    (_remoteX, _remoteY) = EdgeGeometry.ToRelative(target, mouse.X, mouse.Y);
                }
                else
                {
                    double fraction = _capture.Crossing.Fraction;
                    (_remoteX, _remoteY) = _capture.Crossing.Edge switch
                    {
                        ScreenEdge.Left => (1d, fraction),
                        ScreenEdge.Right => (0d, fraction),
                        ScreenEdge.Top => (fraction, 1d),
                        _ => (fraction, 0d),
                    };
                    _movedAwayFromReturnEdge = false;
                    _outwardPushPx = 0;
                }
            }

            Volatile.Write(ref _enterQueued, 1);
            Enqueue(new InputOutboundEvent(InputOutbound.Enter, _remoteX, _remoteY, InjectButton.Left, false, 0, false, 0,
                false, IsShiftDown()));
            ControlTrace.Write("capture-request",
                ("edge", _capture.Crossing.Edge.ToString()),
                ("remoteEdgeMode", _capture.Options.RemoteEdge.ToString()),
                ("sourceL", _capture.SourceMonitor?.Bounds.Left), ("sourceT", _capture.SourceMonitor?.Bounds.Top),
                ("sourceW", _capture.SourceMonitor?.Bounds.Width), ("sourceH", _capture.SourceMonitor?.Bounds.Height),
                ("targetW", target?.Bounds.Width), ("targetH", target?.Bounds.Height),
                ("remoteX", _remoteX), ("remoteY", _remoteY),
                ("shift", IsShiftDown()), ("dryRun", _dryRun));
            return false;
        }

        if (!_capture.IsSuppressing) return false;
        if (_capture.State == CaptureState.ReturnPending) return true;

        switch (mouse.Message)
        {
            case HookMouseMessage.Move:
                if (_lastMouseMoveMs is not { } previousMove || now - previousMove > MouseMoveGapMs)
                    _mouseMovementStartMs = now;
                _lastMouseMoveMs = now;
                EnqueueMove(mouse);
                break;

            case HookMouseMessage.XDown or HookMouseMessage.XUp when mouse.XButton is not (1 or 2):
                return false;

            case HookMouseMessage.LeftDown:
            case HookMouseMessage.RightDown:
            case HookMouseMessage.MiddleDown:
            case HookMouseMessage.XDown:
                EnqueueButton(mouse, down: true);
                break;

            case HookMouseMessage.LeftUp:
            case HookMouseMessage.RightUp:
            case HookMouseMessage.MiddleUp:
            case HookMouseMessage.XUp:
                EnqueueButton(mouse, down: false);
                break;

            case HookMouseMessage.Wheel:
            case HookMouseMessage.HWheel:
                Enqueue(new InputOutboundEvent(
                    InputOutbound.Wheel, 0, 0, InjectButton.Left, false, 0, false,
                    mouse.WheelDelta, mouse.Message == HookMouseMessage.HWheel));
                break;
        }

        return RecordSuppression();
    }

    /// <summary>
    /// Chamado no callback do gancho de teclado. Escape (Ctrl+Alt+Pause) libera o controle na hora.
    /// </summary>
    public bool OnKey(HookKeyEvent key)
    {
        lock (_outboundGate) return OnKeyLocked(key);
    }

    private bool OnKeyLocked(HookKeyEvent key)
    {
        if (key.Injected || _disconnected || _closed) return false;
        _lastHookCallbackMs = _nowMs();

        bool escape = key.Down
                      && key.VirtualKey is VirtualKeyPause or VirtualKeyCancel or VirtualKeyEscape
                      && IsControlDown()
                      && IsAltDown();

        if (escape)
        {
            _ = EmergencyReleaseAsync("tecla de escape");
            return false;
        }

        TrackModifier(key);

        if (!_capture.IsSuppressing) return false;
        if (_capture.State == CaptureState.ReturnPending) return true;

        Enqueue(new InputOutboundEvent(
            InputOutbound.Key, 0, 0, InjectButton.Left, key.Down, key.ScanCode, key.Extended, 0, false));

        return RecordSuppression();
    }

    private bool RecordSuppression()
    {
        if (_disconnected || _releasePending is not null) return false;
        SuppressedEvents++;
        ConnectPerformance.InputSuppressed();
        return true;
    }

    /// <summary>
    /// Tempo: ACK que não chegou, heartbeat perdido e liberação. Chamar a cada ~100 ms.
    /// </summary>
    public async Task TickAsync(CancellationToken token)
    {
        Task? release = null;
        lock (_outboundGate)
        {
            long now = _nowMs();
            if (_capture.IsSuppressing && _isPaused?.Invoke() == true)
            {
                // Tela cheia neste PC no meio da sessão: devolve o controle na hora. Sem isto, se o
                // gancho parar de entregar movimento (input bruto de jogo/vídeo em tela cheia), o
                // ponteiro local fica suprimido para sempre — o heartbeat do canal continuaria
                // respondendo e nada mais liberaria o mouse deste lado.
                ConnectLog.Info("Connect: controle devolvido — tela cheia neste PC pausou o Connect.");
                release = RequestRelease("tela cheia neste PC");
            }
            else
            {
                var action = _capture.Tick(now);
                if (action == CaptureAction.ReleaseAll)
                    release = RequestRelease(_capture.LastReleaseReason ?? "tempo");
                else if (_capture.Options.RemoteEdge != ScreenEdge.None && !_disconnected && !_closed
                    && now - _lastPulseQueued >= 1000 && Interlocked.CompareExchange(ref _pulsePending, 1, 0) == 0)
                {
                    _lastPulseQueued = now;
                    _pulseDue = true;
                    _wake.Writer.TryWrite(true);
                }
            }
            Task? sampleRelease = WriteSuppressSampleLocked(now);
            if (sampleRelease is not null) release = sampleRelease;
        }
        if (release is not null) await release.WaitAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    /// Amostra periódica (a cada 2 s) do estado de supressão para o control-trace. É o que faltava
    /// para diagnosticar o "mouse preso": enquanto suprime, o connect.log fica mudo — aqui ficam o
    /// estimador de posição remota, a idade do heartbeat, a idade do último evento do gancho e o
    /// fluxo de movimentos (enfileirados × coalescidos × descartados por idade × delta zero).
    /// </summary>
    private Task? WriteSuppressSampleLocked(long now)
    {
        if (!_capture.IsSuppressing)
        {
            _progressInit = false;
            return null;
        }

        if (!_progressInit)
        {
            _progressInit = true;
            _progressX = _remoteX;
            _progressY = _remoteY;
            _progressMs = now;
        }

        double progress = Math.Abs(_remoteX - _progressX) + Math.Abs(_remoteY - _progressY);
        if (progress >= 0.003)
        {
            _progressX = _remoteX;
            _progressY = _remoteY;
            _progressMs = now;
        }

        // Só uma sequência contínua de movimentos sem progresso indica um ponteiro travado.
        // Digitação e o primeiro movimento depois de uma pausa não iniciam uma liberação.
        if (_lastMouseMoveMs is { } lastMove && now - lastMove <= MouseMoveGapMs
            && now - Math.Max(_progressMs, _mouseMovementStartMs) >= StalledMovementMs)
            return RequestRelease("ponteiro travado sem progresso na borda remota");

        if (now - _lastTraceSampleMs < 2000) return null;

        _lastTraceSampleMs = now;

        long enq = Interlocked.Read(ref _movesEnqueued);
        long coa = Interlocked.Read(ref _movesCoalesced);
        long stale = Interlocked.Read(ref _movesStaleDropped);
        long zero = Interlocked.Read(ref _movesZeroDelta);
        ControlTrace.Write("suppress-sample",
            ("state", _capture.State.ToString()),
            ("edge", _capture.Crossing.Edge.ToString()),
            ("remoteX", Math.Round(_remoteX, 4)), ("remoteY", Math.Round(_remoteY, 4)),
            ("movedAway", _movedAwayFromReturnEdge),
            ("heartbeatAgeMs", _capture.HeartbeatAgeMs(now)),
            ("hookAgeMs", Math.Max(0, now - _lastHookCallbackMs)),
            ("movesEnq", enq - _snapMovesEnqueued),
            ("movesCoalesced", coa - _snapMovesCoalesced),
            ("movesStale", stale - _snapMovesStaleDropped),
            ("movesZeroDelta", zero - _snapMovesZeroDelta),
            ("outbound", _outbound.Count),
            ("suppressedTotal", SuppressedEvents),
            ("leavePending", _leavePending),
            ("releasePending", _releasePending is not null),
            ("disconnected", _disconnected),
            ("dryRun", _dryRun));
        _snapMovesEnqueued = enq;
        _snapMovesCoalesced = coa;
        _snapMovesStaleDropped = stale;
        _snapMovesZeroDelta = zero;
        return null;
    }

    /// <summary>Resultado do ENTER (a UI/rede chama quando o ACK chega).</summary>
    public void OnEnterAck(bool accepted)
    {
        lock (_outboundGate) _capture.OnEnterAck(accepted, _nowMs());
    }

    public Task EmergencyReleaseAsync(string reason, CancellationToken token = default)
    {
        lock (_outboundGate) return RequestRelease(reason).WaitAsync(token);
    }

    private Task RequestRelease(string reason)
    {
        ControlTrace.Write("release-requested",
            ("reason", reason), ("stateBefore", _capture.State.ToString()),
            ("remoteX", _remoteX), ("remoteY", _remoteY),
            ("movedAway", _movedAwayFromReturnEdge), ("dryRun", _dryRun));
        _capture.EmergencyRelease(reason, _nowMs());
        _heldKeys.Clear();
        if (_outbound.First?.Value.Kind == InputOutbound.Enter) _enterQueued = 0;
        _outbound.Clear();
        _leavePending = false;
        if (_disconnected || _closed || _worker is null) return Task.CompletedTask;

        _releasePending ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        _wake.Writer.TryWrite(true);
        return _releasePending.Task;
    }

    private void EnqueueMove(HookMouseEvent mouse)
    {
        var target = _capture.TargetMonitor;
        if (target is null) return;

        int dx = mouse.X - _lastLocalX;
        int dy = mouse.Y - _lastLocalY;
        if (_capture.Options.RemoteEdge == ScreenEdge.None)
        {
            _lastLocalX = mouse.X;
            _lastLocalY = mouse.Y;
        }
        else if (dx == 0 && dy == 0)
        {
            Interlocked.Increment(ref _movesZeroDelta);
            return;
        }

        int width = Math.Max(1, target.Bounds.Width);
        int height = Math.Max(1, target.Bounds.Height);

        _remoteX = Math.Clamp(_remoteX + (dx / (double)width), 0, 1);
        _remoteY = Math.Clamp(_remoteY + (dy / (double)height), 0, 1);

        // Reancora DEPOIS de medir o delta (modo borda externa): o próximo evento do gancho sai
        // da âncora outra vez, então dx/dy é sempre o delta DESTE evento. Sem isto, o delta vira
        // deslocamento acumulado desde a captura — strokes longos somam offsets inteiros no
        // estimador, o cursor remoto cola no canto e a borda de retorno nunca é alcançada.
        if (_capture.Options.RemoteEdge != ScreenEdge.None)
            _anchorPointer?.Invoke(_lastLocalX, _lastLocalY);

        Enqueue(new InputOutboundEvent(InputOutbound.Move, _remoteX, _remoteY, InjectButton.Left, false, 0, false, 0, false));
        if (_capture.Options.RemoteEdge == ScreenEdge.None) return;

        double distanceFromReturnEdge = _capture.Crossing.Edge switch
        {
            ScreenEdge.Left => 1 - _remoteX,
            ScreenEdge.Right => _remoteX,
            ScreenEdge.Top => 1 - _remoteY,
            _ => _remoteY,
        };
        if (distanceFromReturnEdge > _capture.Options.ReturnThreshold)
        {
            _movedAwayFromReturnEdge = true;
            _outwardPushPx = 0;
        }
        else
        {
            // Cruzou e já quer voltar (nunca penetrou além da faixa): empurrar contra a borda de
            // retorno acumula até valer como "foi e voltou". Sem isto, quem entra e tenta sair
            // na hora fica preso na borda de entrada para sempre.
            double push = _capture.Crossing.Edge switch
            {
                ScreenEdge.Left => dx,
                ScreenEdge.Right => -dx,
                ScreenEdge.Top => dy,
                _ => -dy,
            };
            _outwardPushPx = push > 0 ? _outwardPushPx + push : 0;
            if (_outwardPushPx > Math.Max(width, height) * 0.10)
                _movedAwayFromReturnEdge = true;
        }
        if (_movedAwayFromReturnEdge
            && _capture.OnRemotePosition(_remoteX, _remoteY, _nowMs()) == CaptureAction.SendLeave)
        {
            // O ponteiro local volta já. Feche a captura remota após os comandos pendentes
            // que ainda couberem no prazo, descartando o movimento solto ao final.
            if (_outbound.Last?.Value.Kind == InputOutbound.Move) _outbound.RemoveLast();
            ControlTrace.Write("return-triggered",
                ("edge", _capture.Crossing.Edge.ToString()),
                ("remoteX", _remoteX), ("remoteY", _remoteY), ("dryRun", _dryRun));
            _capture.OnLeave(_nowMs());
            _leavePending = true;
            _leaveDeadlineMs = _nowMs() + (long)WriteTimeout.TotalMilliseconds;
            _wake.Writer.TryWrite(true);
        }
    }

    private void EnqueueButton(HookMouseEvent mouse, bool down)
    {
        var button = mouse.Message switch
        {
            HookMouseMessage.LeftDown or HookMouseMessage.LeftUp => InjectButton.Left,
            HookMouseMessage.RightDown or HookMouseMessage.RightUp => InjectButton.Right,
            HookMouseMessage.XDown or HookMouseMessage.XUp => mouse.XButton == 1 ? InjectButton.X1 : InjectButton.X2,
            _ => InjectButton.Middle,
        };

        Enqueue(new InputOutboundEvent(InputOutbound.Button, _remoteX, _remoteY, button, down, 0, false, 0, false));
    }

    private void Enqueue(InputOutboundEvent item)
    {
        if (_disconnected || _closed) return;

        if (item.Kind == InputOutbound.Move)
        {
            item = item with { QueuedAt = _nowMs() };
            if (_outbound.Last is { Value.Kind: InputOutbound.Move } last)
            {
                last.Value = item;
                ConnectPerformance.MoveDiscarded();
                Interlocked.Increment(ref _movesCoalesced);
                return;
            }
        }

        if (_outbound.Count >= MaxPendingCommands)
        {
            if (item.Kind == InputOutbound.Move)
            {
                ConnectPerformance.MoveDiscarded();
                Interlocked.Increment(ref _movesCoalesced);
                return;
            }

            _ = RequestRelease("fila de controle saturada");
            return;
        }
        if (item.Kind == InputOutbound.Move) Interlocked.Increment(ref _movesEnqueued);
        _outbound.AddLast(item);
        _wake.Writer.TryWrite(true);
    }

    private bool TryDequeue(out InputOutboundEvent item)
    {
        lock (_outboundGate)
        {
            item = default;
            if (_disconnected || _closed) return false;
            if (_releasePending is not null)
            {
                item = item with { Kind = InputOutbound.ReleaseAll };
                return true;
            }
            if (_leavePending && (_outbound.Count == 0 || _nowMs() >= _leaveDeadlineMs))
            {
                _outbound.Clear();
                item = item with { Kind = InputOutbound.Leave };
                return true;
            }
            if (_pulseDue && !_leavePending)
            {
                _pulseDue = false;
                item = item with { Kind = InputOutbound.Heartbeat };
                return true;
            }
            while (_outbound.First is { } node)
            {
                item = node.Value;
                _outbound.RemoveFirst();
                ConnectPerformance.InputQueueDepth(_outbound.Count + 1);
                if (item.Kind != InputOutbound.Move) return true;

                long age = Math.Max(0, _nowMs() - item.QueuedAt);
                ConnectPerformance.InputMoveAge(age);
                if (age <= MaxMoveAgeMs) return true;
                ConnectPerformance.MoveDiscarded();
                Interlocked.Increment(ref _movesStaleDropped);
            }
            if (!_leavePending) return false;
            item = item with { Kind = InputOutbound.Leave };
            return true;
        }
    }

    private async Task DrainAsync(CancellationToken token)
    {
        try
        {
            while (!_disconnected && await _wake.Reader.WaitToReadAsync(token).ConfigureAwait(false))
            {
                _wake.Reader.TryRead(out _);
                while (TryDequeue(out var item))
                {
                    if (item.Kind is InputOutbound.Enter or InputOutbound.Heartbeat)
                    {
                        await DispatchAsync(item, token).ConfigureAwait(false);
                        continue;
                    }

                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(WriteTimeout);
                    await DispatchAsync(item, deadline.Token).ConfigureAwait(false);
                    deadline.Token.ThrowIfCancellationRequested();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            if (!token.IsCancellationRequested)
                Disconnect("canal de controle encerrado");
        }
        finally
        {
            lock (_outboundGate)
            {
                _releasePending?.TrySetResult();
                _releasePending = null;
            }
        }
    }

    private void Disconnect(string reason)
    {
        lock (_outboundGate)
        {
            _disconnected = true;
            _capture.EmergencyRelease(reason, _nowMs());
            ControlTrace.Write("disconnect", ("reason", reason), ("dryRun", _dryRun));
            _heldKeys.Clear();
            _outbound.Clear();
        }

        // Uma leitura ou escrita interrompida torna o fluxo inadequado para outra captura.
        _transport.Dispose();
    }

    private async Task DispatchAsync(InputOutboundEvent item, CancellationToken token)
    {
        switch (item.Kind)
        {
            case InputOutbound.Enter:
            {
                try
                {
                    var ackStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    bool accepted = await _sender.TryEnterAsync(item.X, item.Y, _capture.Options.EnterTimeout, token, item.Force)
                        .ConfigureAwait(false);
                    ConnectPerformance.InputAck(System.Diagnostics.Stopwatch.GetElapsedTime(ackStarted).TotalMilliseconds);
                    if (_sender.ChannelFailed)
                    {
                        Disconnect("canal sem confirmação de captura");
                        break;
                    }
                    if (accepted && _capture.State == CaptureState.EnterPending && _anchorPointer is not null
                        && _capture.SourceMonitor is { } monitor)
                    {
                        _lastLocalX = monitor.Bounds.Left + monitor.Bounds.Width / 2;
                        _lastLocalY = monitor.Bounds.Top + monitor.Bounds.Height / 2;
                        accepted = _anchorPointer(_lastLocalX, _lastLocalY);
                    }
                    OnEnterAck(accepted);
                    ControlTrace.Write("capture-ack",
                        ("accepted", accepted), ("state", _capture.State.ToString()),
                        ("suppressing", IsSuppressing), ("dryRun", _dryRun));
                    if (IsSuppressing)
                        ConnectLog.Info("Connect: controle remoto iniciado no par.");
                    else
                    {
                        using var releaseDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                        releaseDeadline.CancelAfter(WriteTimeout);
                        if (!await _sender.EmergencyReleaseAsync(releaseDeadline.Token).ConfigureAwait(false))
                            Disconnect("canal encerrado durante a liberação");
                    }
                }
                finally
                {
                    Volatile.Write(ref _enterQueued, 0);
                }
                break;
            }

            case InputOutbound.Move:
                await _sender.SendMoveAsync(item.X, item.Y, token).ConfigureAwait(false);
                break;

            case InputOutbound.Button:
                await _sender.SendButtonAsync(item.Button, item.Down, item.X, item.Y, token).ConfigureAwait(false);
                break;

            case InputOutbound.Key:
                await _sender.SendKeyAsync(item.ScanCode, item.Down, item.Extended, token).ConfigureAwait(false);
                break;

            case InputOutbound.Wheel:
                await _sender.SendWheelAsync(item.WheelDelta, item.Horizontal, token).ConfigureAwait(false);
                break;

            case InputOutbound.Leave:
                await _sender.LeaveAsync("ponteiro voltou pela borda", token).ConfigureAwait(false);
                ControlTrace.Write("leave-sent", ("dryRun", _dryRun));
                lock (_outboundGate) _leavePending = false;
                ConnectLog.Info("Connect: controle devolvido pela borda.");
                break;

            case InputOutbound.Heartbeat:
                try
                {
                    if (await _sender.PulseAsync(token).ConfigureAwait(false))
                    {
                        lock (_outboundGate) _capture.OnHeartbeat(_nowMs());
                    }
                    else
                    {
                        Disconnect("heartbeat perdido");
                    }
                }
                finally
                {
                    Volatile.Write(ref _pulsePending, 0);
                }
                break;

            case InputOutbound.ReleaseAll:
                if (!await _sender.EmergencyReleaseAsync(token).ConfigureAwait(false))
                    Disconnect("canal encerrado durante a liberação");
                lock (_outboundGate)
                {
                    _releasePending?.TrySetResult();
                    _releasePending = null;
                }
                break;
        }
    }

    private bool IsControlDown() => _heldKeys.Contains(VirtualKeyControl) || _heldKeys.Contains(0xA2) || _heldKeys.Contains(0xA3);

    private bool IsAltDown() => _heldKeys.Contains(VirtualKeyMenu) || _heldKeys.Contains(0xA4) || _heldKeys.Contains(0xA5);

    /// <summary>Shift na travessia = captura forçada (o destino aceita mesmo em tela cheia por 10 s).</summary>
    private bool IsShiftDown() => _heldKeys.Contains(VirtualKeyShift) || _heldKeys.Contains(0xA0) || _heldKeys.Contains(0xA1);

    private void TrackModifier(HookKeyEvent key)
    {
        if (key.VirtualKey is VirtualKeyControl or VirtualKeyMenu or VirtualKeyShift or 0xA0 or 0xA1 or 0xA2 or 0xA3 or 0xA4 or 0xA5)
        {
            if (key.Down) _heldKeys.Add(key.VirtualKey);
            else _heldKeys.Remove(key.VirtualKey);
        }
    }

    public void Dispose()
    {
        lock (_outboundGate)
        {
            if (_closed) return;
            _closed = true;
            ControlTrace.Write("coordinator-dispose", ("stateBefore", _capture.State.ToString()));
            _capture.EmergencyRelease("coordenador encerrado", _nowMs());
            _outbound.Clear();
        }
        _stop.Cancel();
        _wake.Writer.TryComplete();

        try { _worker?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { /* fim */ }

        _sender.Dispose();
        try { _stop.Dispose(); } catch (ObjectDisposedException) { /* já descartado */ }
    }
}
