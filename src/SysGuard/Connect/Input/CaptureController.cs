namespace SysGuard.Connect;

/// <summary>Estado do controle remoto do mouse/teclado.</summary>
internal enum CaptureState
{
    /// <summary>Controle local: o hook não suprime nada.</summary>
    Local,

    /// <summary>Pedido de captura enviado; o ponteiro continua local até o ACK.</summary>
    EnterPending,

    /// <summary>Controle no outro PC: o hook suprime os eventos locais.</summary>
    Remote,

    /// <summary>Devolvendo o controle (LEAVE enviado); ainda suprimindo até fechar.</summary>
    ReturnPending,
}

/// <summary>O que o controlador manda fazer à camada de rede.</summary>
internal enum CaptureAction
{
    None,
    SendEnter,
    SendLeave,
    ReleaseAll,
}

internal sealed class CaptureOptions
{
    /// <summary>Faixa, em pixels, encostada na borda que dispara a captura.</summary>
    public int EdgeInsetPx { get; init; } = 2;

    /// <summary>Borda externa ligada ao computador remoto.</summary>
    public ScreenEdge RemoteEdge { get; init; }

    /// <summary>Tempo máximo esperando o ENTER_ACK. Sem ACK, o ponteiro fica local.</summary>
    public TimeSpan EnterTimeout { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>Sem heartbeat nesse tempo, o controle remoto é liberado na marra.</summary>
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(6);

    /// <summary>Tempo em que a travessia é ignorada depois de devolver o controle (anti ping-pong).</summary>
    public TimeSpan Hysteresis { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Distância, em pixels, que o ponteiro precisa se afastar da borda para valer de novo.</summary>
    public int HysteresisPx { get; init; } = 12;

    /// <summary>Fração perto da borda de retorno que conta como "voltou" (no lado remoto).</summary>
    public double ReturnThreshold { get; init; } = 0.02;

    public bool TryValidate(out string? error)
    {
        error = null;
        if (EdgeInsetPx is < 0 or > 64) { error = "faixa de borda inválida"; return false; }
        if (EnterTimeout < TimeSpan.FromMilliseconds(50) || EnterTimeout > TimeSpan.FromSeconds(3)) { error = "timeout de captura inválido"; return false; }
        if (HeartbeatTimeout < TimeSpan.FromSeconds(1) || HeartbeatTimeout > TimeSpan.FromMinutes(1)) { error = "timeout de heartbeat inválido"; return false; }
        if (Hysteresis < TimeSpan.Zero || Hysteresis > TimeSpan.FromSeconds(5)) { error = "histerese inválida"; return false; }
        if (HysteresisPx is < 0 or > 256) { error = "histerese em pixels inválida"; return false; }
        if (ReturnThreshold is < 0 or > 0.5) { error = "limite de retorno inválido"; return false; }
        return true;
    }
}

/// <summary>
/// Máquina de estados do controle (§6.1): Local → EnterPending → Remote → ReturnPending → Local, com
/// <b>EmergencyRelease</b> de qualquer estado.
///
/// Regras que o código faz valer: só suprime depois do ACK de captura e enquanto o heartbeat estiver
/// saudável; sem ACK em <see cref="CaptureOptions.EnterTimeout"/> o ponteiro continua local; qualquer
/// motivo de liberação (tecla de escape, suspensão, sessão bloqueada, rede ruim, fila cheia) devolve o
/// controle e pede RELEASE_ALL. Não usa relógio interno: o tempo vem do chamador, então é testável.
/// </summary>
internal sealed class CaptureController
{
    private readonly CaptureOptions _options;
    private long _lastReleaseMs = long.MinValue;
    private long _lastHeartbeatMs;
    private long _enterSentMs;
    private int _pointerX;
    private int _pointerY;
    private bool _pointerSeen;
    private bool _armed = true;
    private ScreenEdge _refusedEdge;

    public CaptureController(CaptureOptions? options = null)
    {
        _options = options ?? new CaptureOptions();
        if (!_options.TryValidate(out var error)) throw new ArgumentException(error, nameof(options));
    }

    public CaptureOptions Options => _options;

    public CaptureState State { get; private set; } = CaptureState.Local;

    /// <summary>Monitor de onde o controle saiu (para desenhar/voltar ao lugar certo).</summary>
    public DisplayInfo? SourceMonitor { get; private set; }

    /// <summary>Monitor de destino da travessia pendente/ativa.</summary>
    public DisplayInfo? TargetMonitor { get; private set; }

    public EdgeCrossing Crossing { get; private set; }

    /// <summary>Último motivo de liberação (log e UI).</summary>
    public string? LastReleaseReason { get; private set; }

    /// <summary>True quando o hook deve engolir o evento local.</summary>
    public bool IsSuppressing => State is CaptureState.Remote or CaptureState.ReturnPending;

    /// <summary>
    /// Avalia o movimento local. Só dispara travessia em <see cref="CaptureState.Local"/>; devolve
    /// <see cref="CaptureAction.SendEnter"/> quando começa a pedir captura.
    /// </summary>
    public CaptureAction OnPointerMoved(DisplayLayout layout, int x, int y, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(layout);

        _pointerX = x;
        _pointerY = y;
        _pointerSeen = true;

        if (State != CaptureState.Local) return CaptureAction.None;
        if (!HysteresisAllows(x, y, layout, nowMs)) return CaptureAction.None;

        var monitor = layout.Containing(x, y);
        if (monitor is null) return CaptureAction.None;

        EdgeCrossing crossing;
        DisplayInfo? target;
        if (_options.RemoteEdge != ScreenEdge.None)
        {
            if (!EdgeGeometry.TryDetectExternalCrossing(layout, monitor, _options.RemoteEdge, x, y,
                    _options.EdgeInsetPx, out crossing)) return CaptureAction.None;
            target = monitor;
        }
        else
        {
            if (!EdgeGeometry.TryDetectCrossing(layout, monitor, x, y, _options.EdgeInsetPx, out crossing))
                return CaptureAction.None;
            target = layout.NeighborOn(monitor, crossing.Edge);
            if (target is null) return CaptureAction.None;
        }

        SourceMonitor = monitor;
        TargetMonitor = target;
        Crossing = crossing;
        State = CaptureState.EnterPending;
        _enterSentMs = nowMs;
        return CaptureAction.SendEnter;
    }

    /// <summary>Resultado do ENTER. Sem ACK o ponteiro nunca é suprimido.</summary>
    public CaptureAction OnEnterAck(bool accepted, long nowMs)
    {
        if (State != CaptureState.EnterPending) return CaptureAction.None;

        if (!accepted)
        {
            _refusedEdge = Crossing.Edge;
            Reset();
            LastReleaseReason = "captura recusada pelo outro PC";
            _lastReleaseMs = nowMs;
            return CaptureAction.None;
        }

        State = CaptureState.Remote;
        _lastHeartbeatMs = nowMs;
        return CaptureAction.None;
    }

    /// <summary>Heartbeat recebido enquanto o controle está remoto.</summary>
    public CaptureAction OnHeartbeat(long nowMs)
    {
        _lastHeartbeatMs = nowMs;
        return CaptureAction.None;
    }

    /// <summary>Idade do último heartbeat em ms (-1 se nunca houve); só diagnóstico (control-trace).</summary>
    internal long HeartbeatAgeMs(long nowMs) =>
        _lastHeartbeatMs == 0 ? -1 : Math.Max(0, nowMs - _lastHeartbeatMs);

    /// <summary>
    /// Ponto do outro lado (frações 0..1 do monitor de destino). Se voltar à borda de entrada, pede a
    /// devolução do controle.
    /// </summary>
    public CaptureAction OnRemotePosition(double relativeX, double relativeY, long nowMs)
    {
        if (State != CaptureState.Remote) return CaptureAction.None;

        bool atEdge = Crossing.Edge switch
        {
            ScreenEdge.Right => relativeX <= _options.ReturnThreshold,
            ScreenEdge.Left => relativeX >= 1 - _options.ReturnThreshold,
            ScreenEdge.Bottom => relativeY <= _options.ReturnThreshold,
            ScreenEdge.Top => relativeY >= 1 - _options.ReturnThreshold,
            _ => false,
        };

        return atEdge ? RequestReturn("ponteiro voltou pela borda", nowMs) : CaptureAction.None;
    }

    /// <summary>Devolução pedida (borda ou atalho de escape).</summary>
    public CaptureAction RequestReturn(string reason, long nowMs)
    {
        if (State != CaptureState.Remote) return CaptureAction.None;

        State = CaptureState.ReturnPending;
        LastReleaseReason = reason;
        _lastReleaseMs = nowMs;
        _armed = false;
        return CaptureAction.SendLeave;
    }

    /// <summary>O outro lado confirmou a devolução (ou o LEAVE foi dado como entregue).</summary>
    public CaptureAction OnLeave(long nowMs)
    {
        if (State is not (CaptureState.Remote or CaptureState.ReturnPending)) return CaptureAction.None;

        bool wasRemote = State == CaptureState.Remote;
        Reset();
        _lastReleaseMs = nowMs;
        _armed = false;
        return wasRemote ? CaptureAction.SendLeave : CaptureAction.None;
    }

    /// <summary>
    /// Libera o controle na marra (atalho, suspensão, bloqueio de sessão, UAC, rede ruim, fila cheia).
    /// Devolve RELEASE_ALL para o outro lado soltar só o que foi injetado.
    /// </summary>
    public CaptureAction EmergencyRelease(string reason, long nowMs)
    {
        bool wasActive = State != CaptureState.Local;

        Reset();
        LastReleaseReason = reason;
        _lastReleaseMs = nowMs;
        _armed = false;

        return wasActive ? CaptureAction.ReleaseAll : CaptureAction.None;
    }

    /// <summary>
    /// Verificações de tempo: ACK que não chegou e heartbeat que sumiu. Chamar periodicamente
    /// (o agente chama a cada ~100 ms).
    /// </summary>
    public CaptureAction Tick(long nowMs)
    {
        if (State == CaptureState.EnterPending && nowMs - _enterSentMs > _options.EnterTimeout.TotalMilliseconds)
        {
            Reset();
            LastReleaseReason = "sem ACK de captura";
            _lastReleaseMs = nowMs;
            return CaptureAction.None;
        }

        if (State is CaptureState.Remote or CaptureState.ReturnPending
            && nowMs - _lastHeartbeatMs > _options.HeartbeatTimeout.TotalMilliseconds)
        {
            return EmergencyRelease("heartbeat perdido", nowMs);
        }

        return CaptureAction.None;
    }

    private bool HysteresisAllows(int x, int y, DisplayLayout layout, long nowMs)
    {
        if (_refusedEdge != ScreenEdge.None)
        {
            var monitorAtPointer = layout.Containing(x, y);
            if (monitorAtPointer is null) return false;
            var bounds = monitorAtPointer.Bounds;
            int distanceFromRefusedEdge = _refusedEdge switch
            {
                ScreenEdge.Left => x - bounds.Left,
                ScreenEdge.Right => bounds.Right - 1 - x,
                ScreenEdge.Top => y - bounds.Top,
                _ => bounds.Bottom - 1 - y,
            };
            if (distanceFromRefusedEdge <= Math.Max(_options.HysteresisPx, _options.EdgeInsetPx))
                return false;

            _refusedEdge = ScreenEdge.None;
        }

        // Depois de devolver o controle, a borda fica desarmada: só rearma quando o ponteiro se afasta
        // da faixa ou quando o tempo de histerese passa (o que vier primeiro).
        if (_armed) return true;
        if (_lastReleaseMs != long.MinValue && nowMs - _lastReleaseMs > _options.Hysteresis.TotalMilliseconds)
        {
            _armed = true;
            return true;
        }

        if (!_pointerSeen) return true;

        var monitor = layout.Containing(x, y);
        if (monitor is null) return true;

        int distance = Math.Min(
            Math.Min(x - monitor.Bounds.Left, monitor.Bounds.Right - 1 - x),
            Math.Min(y - monitor.Bounds.Top, monitor.Bounds.Bottom - 1 - y));

        if (distance > _options.HysteresisPx)
        {
            _armed = true;
            return true;
        }

        return false;
    }

    private void Reset()
    {
        State = CaptureState.Local;
        SourceMonitor = null;
        TargetMonitor = null;
        Crossing = default;
    }
}
