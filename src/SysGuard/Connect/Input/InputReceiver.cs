namespace SysGuard.Connect;

/// <summary>
/// Onde o controle remoto é injetado. A sessão de input fala só com esta abstração: o teste usa um sink
/// que grava, e a produção usa o <c>SendInput</c>. Nada aqui conhece Win32.
/// </summary>
internal interface IInputSink
{
    /// <summary>Move o cursor para a fração (0..1) do monitor de destino.</summary>
    void Move(double relativeX, double relativeY);

    void Button(InjectButton button, bool down);

    void Key(int scanCode, bool down, bool extended);

    void Wheel(int delta, bool horizontal);

    /// <summary>Solta tudo o que foi injetado por esta sessão (nunca teclas físicas do usuário).</summary>
    void ReleaseAll();
}

/// <summary>Sink que só registra — usado no teste e no modo diagnóstico, sem tocar no input real.</summary>
internal sealed class RecordingInputSink : IInputSink
{
    private readonly InjectedInputState _state = new();

    public List<string> Events { get; } = [];

    public int ReleaseAllCount { get; private set; }

    /// <summary>Teclas que este sink ainda considera pressionadas (tem que zerar depois do ReleaseAll).</summary>
    public int HeldKeys => _state.KeyCount;

    /// <summary>Botões que este sink ainda considera pressionados.</summary>
    public int HeldButtons => _state.ButtonCount;

    public void Move(double relativeX, double relativeY) =>
        Events.Add($"move {relativeX:0.####},{relativeY:0.####}");

    public void Button(InjectButton button, bool down)
    {
        if (down) _state.ButtonDown(button); else _state.ButtonUp(button);
        Events.Add("button " + button + (down ? " down" : " up"));
    }

    public void Key(int scanCode, bool down, bool extended)
    {
        if (down) _state.KeyDown(scanCode, extended); else _state.KeyUp(scanCode, extended);
        Events.Add($"key {scanCode}" + (extended ? " ext" : string.Empty) + (down ? " down" : " up"));
    }

    public void Wheel(int delta, bool horizontal) =>
        Events.Add("wheel " + delta + (horizontal ? " h" : string.Empty));

    public void ReleaseAll()
    {
        ReleaseAllCount++;
        var releases = _state.TakeReleaseAll();
        Events.Add("release-all " + releases.Count);
    }
}

/// <summary>Estado de uma sessão de input.</summary>
internal sealed record InputSessionResult(bool Ok, string? Error);

/// <summary>
/// Lado receptor do controle remoto: recebe ENTER/ACK, injeta movimentos, botões, teclas e roda até
/// LEAVE, RELEASE_ALL, revogação ou erro. Valida epoch, sequência e limites antes de injetar, e
/// **sempre** solta o que injetou ao terminar — tecla presa é o pior resultado possível.
///
/// O lado emissor fica no <see cref="InputSender"/>; os dois conversam só por `IPeerTransport`, então
/// o teste roda o par inteiro em memória.
/// </summary>
internal sealed class InputReceiver : IDisposable
{
    private readonly IPeerTransport _transport;
    private readonly IInputSink _sink;
    private readonly Func<int, bool> _isEpochAllowed;
    private readonly int _maxPointsPerBatch = InputProtocol.MaxMovePoints;
    private int _epoch = -1;
    private long _lastSeq = -1;
    private bool _disposed;

    public InputReceiver(IPeerTransport transport, IInputSink sink, Func<int, bool>? isEpochAllowed = null)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _sink = sink ?? throw new ArgumentNullException(nameof(sink));
        _isEpochAllowed = isEpochAllowed ?? (_ => true);
    }

    public bool IsControlling { get; private set; }

    public int Epoch => _epoch;

    /// <summary>
    /// Recebe e injeta até LEAVE/RELEASE_ALL/erro. Devolve quando o controle acaba; o sink é liberado
    /// em qualquer saída.
    /// </summary>
    public Task<InputSessionResult> RunAsync(CancellationToken token) =>
        RunAsync(acceptedOnly: false, canControl: null, token);

    public async Task<InputSessionResult> RunAcceptedAsync(
        int epoch, double startX, double startY, Func<bool> canControl, CancellationToken token)
    {
        string? refusal = canControl() ? TryBeginCapture(epoch, startX, startY) : "controle desautorizado";
        if (refusal is not null)
        {
            ConnectLog.Warn("Connect: captura recusada no destino: " + refusal + ".");
            await _transport.SendAsync(ConnectKinds.EnterAck, InputProtocol.BuildEnterAck(false, refusal), token).ConfigureAwait(false);
            return new InputSessionResult(true, null);
        }
        try
        {
            await _transport.SendAsync(ConnectKinds.EnterAck, InputProtocol.BuildEnterAck(true), token).ConfigureAwait(false);
            ConnectLog.Info("Connect: controle remoto recebido (epoch " + epoch + ").");
            var result = await RunAsync(acceptedOnly: true, canControl, token).ConfigureAwait(false);
            ConnectLog.Info("Connect: controle remoto encerrado (" + (result.Error ?? "normal") + ").");
            return result;
        }
        finally
        {
            Finish(null);
        }
    }

    private string? TryBeginCapture(int epoch, double x, double y)
    {
        try
        {
            _sink.Move(x, y);
        }
        catch (IOException ex)
        {
            return ex.Message;
        }
        _epoch = epoch;
        _lastSeq = -1;
        IsControlling = true;
        return null;
    }

    private async Task<InputSessionResult> RunAsync(bool acceptedOnly, Func<bool>? canControl, CancellationToken token)
    {
        try
        {
            while (!_disposed)
            {
                using var idle = acceptedOnly ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
                idle?.CancelAfter(TimeSpan.FromSeconds(6));
                var (status, frame, error) = await ReadAsync(idle?.Token ?? token, canControl, returnPing: acceptedOnly)
                    .ConfigureAwait(false);
                if (canControl?.Invoke() == false) return Finish("controle desautorizado");
                if (status != ConnectFrameStatus.Frame || frame is null)
                    return Finish("canal encerrado: " + (error ?? status.ToString()));

                switch (frame.Kind)
                {
                    case ConnectKinds.Enter:
                    {
                        if (!InputProtocol.TryParseEnter(frame.PayloadJson, out int epoch, out double x, out double y, out var parseError))
                            return Finish("ENTER inválido: " + parseError);

                        if (acceptedOnly || !_isEpochAllowed(epoch))
                        {
                            await TrySendAsync(ConnectKinds.EnterAck, InputProtocol.BuildEnterAck(false, "epoch recusado"), token).ConfigureAwait(false);
                            continue;
                        }

                        string? refusal = TryBeginCapture(epoch, x, y);
                        if (refusal is not null)
                        {
                            await TrySendAsync(ConnectKinds.EnterAck, InputProtocol.BuildEnterAck(false, refusal), token).ConfigureAwait(false);
                            continue;
                        }
                        await TrySendAsync(ConnectKinds.EnterAck, InputProtocol.BuildEnterAck(true), token).ConfigureAwait(false);
                        ConnectLog.Info("Connect: controle remoto recebido (epoch " + epoch + ").");
                        break;
                    }

                    case ConnectKinds.MoveBatch:
                    {
                        if (!IsControlling) continue;
                        if (!InputProtocol.TryParseMoveBatch(frame.PayloadJson, out var batch, out var parseError) || batch is null)
                            return Finish("MOVE_BATCH inválido: " + parseError);

                        if (batch.Epoch != _epoch || batch.Seq <= _lastSeq || batch.Points.Count > _maxPointsPerBatch)
                        {
                            // Epoch antigo ou sequência repetida: descarta sem injetar.
                            continue;
                        }

                        _lastSeq = batch.Seq;
                        foreach (var point in batch.Points) _sink.Move(point.X, point.Y);
                        break;
                    }

                    case ConnectKinds.Button:
                    {
                        if (!IsControlling) continue;
                        if (!InputProtocol.TryParseButton(frame.PayloadJson, out var message, out var parseError) || message is null)
                            return Finish("BUTTON inválido: " + parseError);

                        _sink.Move(message.X, message.Y);
                        _sink.Button(message.Button, message.Down);
                        break;
                    }

                    case ConnectKinds.Key:
                    {
                        if (!IsControlling) continue;
                        if (!InputProtocol.TryParseKey(frame.PayloadJson, out var message, out var parseError) || message is null)
                            return Finish("KEY inválido: " + parseError);

                        _sink.Key(message.ScanCode, message.Down, message.Extended);
                        break;
                    }

                    case ConnectKinds.Wheel:
                    {
                        if (!IsControlling) continue;
                        if (!InputProtocol.TryParseWheel(frame.PayloadJson, out var message, out var parseError) || message is null)
                            return Finish("WHEEL inválido: " + parseError);

                        _sink.Wheel(message.Delta, message.Horizontal);
                        break;
                    }

                    case ConnectKinds.Revoke:
                        return Finish("pareamento encerrado");

                    case ConnectKinds.ReleaseAll:
                        if (acceptedOnly) return Finish(null);
                        // O outro lado desistiu: solta tudo e continua disponível para um novo ENTER.
                        IsControlling = false;
                        _lastSeq = -1;
                        _sink.ReleaseAll();
                        break;

                    case ConnectKinds.Leave:
                    {
                        if (acceptedOnly) return Finish(null);
                        int epoch = InputProtocol.TryParseLeave(frame.PayloadJson, out int leftEpoch, out _, out _) ? leftEpoch : _epoch;
                        IsControlling = false;
                        _lastSeq = -1;
                        _sink.ReleaseAll();
                        ConnectLog.Info("Connect: controle remoto devolvido (epoch " + epoch + ").");
                        break;
                    }

                    default:
                        // Outras mensagens da sessão (PING, clipboard, arquivo) não são desta máquina de estados.
                        break;
                }
            }

            return new InputSessionResult(true, null);
        }
        catch (OperationCanceledException)
        {
            return Finish("cancelado");
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            return Finish(ex.Message);
        }
    }

    private InputSessionResult Finish(string? error)
    {
        if (IsControlling)
        {
            IsControlling = false;
            _sink.ReleaseAll();
        }

        return new InputSessionResult(error is null, error);
    }

    private async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReadAsync(CancellationToken token, Func<bool>? canControl, bool returnPing)
    {
        while (true)
        {
            var result = await _transport.ReceiveAsync(token).ConfigureAwait(false);
            if (result.Status != ConnectFrameStatus.Frame || result.Frame is null) return result;
            if (result.Frame.Kind != ConnectKinds.Ping || canControl?.Invoke() == false) return result;

            await TrySendAsync(ConnectKinds.Pong, null, token).ConfigureAwait(false);
            if (returnPing) return result;
        }
    }

    private async Task TrySendAsync(string kind, string? payload, CancellationToken token)
    {
        try
        {
            await _transport.SendAsync(kind, payload, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Se o canal caiu, o RunAsync encerra na próxima leitura.
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (IsControlling)
        {
            IsControlling = false;
            _sink.ReleaseAll();
        }
    }
}
