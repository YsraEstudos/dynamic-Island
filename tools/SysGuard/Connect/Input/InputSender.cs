namespace SysGuard.Connect;

/// <summary>
/// Lado emissor do controle remoto: pede captura (ENTER), espera o ACK e só então considera o controle
/// ativo; envia movimentos coalescidos, botões, teclas e roda; devolve o controle com LEAVE ou solta
/// tudo com RELEASE_ALL em caso de emergência. Nunca suprime input por conta própria — quem decide isso
/// é o <see cref="CaptureController"/>, e só depois do ACK.
/// </summary>
internal sealed class InputSender : IDisposable
{
    private readonly IPeerTransport _transport;
    private int _epoch;
    private long _seq;
    private bool _active;
    private bool _disposed;

    public InputSender(IPeerTransport transport) =>
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));

    public int Epoch => _epoch;

    public bool IsActive => _active;

    public bool ChannelFailed { get; private set; }

    public string? CaptureRefusal { get; private set; }

    /// <summary>
    /// Pede a captura e espera o ACK. Sem ACK dentro do prazo, o controle **não** fica ativo (o ponteiro
    /// continua local). <paramref name="force"/> vai junto quando o usuário segura Shift na travessia:
    /// o destino decide se aceita mesmo em tela cheia e por quanto tempo.
    /// </summary>
    public async Task<bool> TryEnterAsync(double x, double y, TimeSpan timeout, CancellationToken token, bool force = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _epoch++;
        _seq = 0;
        _active = false;
        CaptureRefusal = null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);

        try
        {
            await _transport.SendAsync(ConnectKinds.Enter, InputProtocol.BuildEnter(_epoch, x, y, force), deadline.Token).ConfigureAwait(false);
            while (true)
            {
                var (status, frame, _) = await ReadAsync(deadline.Token).ConfigureAwait(false);
                if (status != ConnectFrameStatus.Frame || frame is null) break;
                if (frame.Kind != ConnectKinds.EnterAck) continue;

                if (!InputProtocol.TryParseEnterAck(frame.PayloadJson, out bool accepted, out var reason, out _))
                    break;

                _active = accepted;
                if (!accepted)
                {
                    CaptureRefusal = reason ?? "o outro PC não informou o motivo";
                    ConnectLog.Info("Connect: captura recusada pelo outro lado (" + CaptureRefusal + ").");
                }
                return accepted;
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            ConnectLog.Info("Connect: sem ACK de captura no prazo; o ponteiro continua local.");
        }

        // Uma leitura cancelada ou inválida pode deixar bytes ou um ACK atrasado no fluxo.
        ChannelFailed = true;
        return false;
    }

    public async Task<bool> PulseAsync(CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            await _transport.SendAsync(ConnectKinds.Ping, "{\"purpose\":\"input\"}", deadline.Token).ConfigureAwait(false);
            var (status, frame, _) = await ReadAsync(deadline.Token).ConfigureAwait(false);
            return status == ConnectFrameStatus.Frame && frame?.Kind == ConnectKinds.Pong;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    public Task SendMoveBatchAsync(IReadOnlyList<MovePoint> points, CancellationToken token)
    {
        if (!_active || points.Count == 0) return Task.CompletedTask;

        _seq++;
        return _transport.SendAsync(ConnectKinds.MoveBatch, InputProtocol.BuildMoveBatch(_epoch, _seq, points), token);
    }

    public Task SendMoveAsync(double x, double y, CancellationToken token) =>
        SendMoveBatchAsync([new MovePoint(x, y)], token);

    public Task SendButtonAsync(InjectButton button, bool down, double x, double y, CancellationToken token)
    {
        if (!_active) return Task.CompletedTask;
        return _transport.SendAsync(ConnectKinds.Button, InputProtocol.BuildButton(button, down, x, y), token);
    }

    public Task SendKeyAsync(int scanCode, bool down, bool extended, CancellationToken token)
    {
        if (!_active) return Task.CompletedTask;
        return _transport.SendAsync(ConnectKinds.Key, InputProtocol.BuildKey(scanCode, down, extended), token);
    }

    public Task SendWheelAsync(int delta, bool horizontal, CancellationToken token)
    {
        if (!_active) return Task.CompletedTask;
        return _transport.SendAsync(ConnectKinds.Wheel, InputProtocol.BuildWheel(delta, horizontal), token);
    }

    /// <summary>Devolve o controle (LEAVE). O outro lado solta o que injetou.</summary>
    public async Task LeaveAsync(string reason, CancellationToken token)
    {
        if (!_active) return;

        _active = false;
        await _transport.SendAsync(ConnectKinds.Leave, InputProtocol.BuildLeave(_epoch, reason), token).ConfigureAwait(false);
    }

    /// <summary>Emergência: manda RELEASE_ALL e sai do modo remoto, sem esperar resposta.</summary>
    public async Task<bool> EmergencyReleaseAsync(CancellationToken token)
    {
        bool wasActive = _active;
        _active = false;
        if (!wasActive) return true;

        try
        {
            await _transport.SendAsync(ConnectKinds.ReleaseAll, InputProtocol.BuildReleaseAll(), token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // Fechar o canal libera o receptor mesmo sem entregar a mensagem.
            return false;
        }
    }

    private async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReadAsync(CancellationToken token)
    {
        while (true)
        {
            var result = await _transport.ReceiveAsync(token).ConfigureAwait(false);
            if (result.Status != ConnectFrameStatus.Frame || result.Frame is null) return result;
            if (result.Frame.Kind != ConnectKinds.Ping) return result;

            await _transport.SendAsync(ConnectKinds.Pong, null, token).ConfigureAwait(false);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _active = false;
    }
}
