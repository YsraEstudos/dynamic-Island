using System.Net.Sockets;

namespace SysGuard.Connect;

/// <summary>Estado de um link com um par pinado.</summary>
internal enum PeerLinkState
{
    /// <summary>Desligado ou aguardando a próxima tentativa.</summary>
    Offline,

    /// <summary>Tentando abrir sessão.</summary>
    Connecting,

    Connected,

    /// <summary>A sessão caiu ou o heartbeat falhou; vai reconectar.</summary>
    Degraded,

    /// <summary>O pin foi revogado: o link para de tentar.</summary>
    Revoked,
}

/// <summary>Foto do link para a UI (sem conteúdo de sessão).</summary>
internal sealed record PeerLinkStatus(
    PeerLinkState State,
    int Attempts,
    DateTimeOffset? ConnectedSince,
    DateTimeOffset? NextAttemptUtc,
    string? LastError);

/// <summary>Parâmetros do link. Os padrões seguem o plano (§5.1): 0,5/1/2/4/8 s até 30 s.</summary>
internal sealed class PeerLinkOptions
{
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromMilliseconds(500);

    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan HeartbeatInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Tempo para o PONG chegar antes de considerar a sessão degradada.</summary>
    public TimeSpan HeartbeatTimeout { get; init; } = TimeSpan.FromSeconds(10);

    public bool TryValidate(out string? error)
    {
        error = null;
        if (InitialBackoff < TimeSpan.FromMilliseconds(50) || MaxBackoff < InitialBackoff)
        {
            error = "backoff inválido";
            return false;
        }

        if (HeartbeatInterval < TimeSpan.FromSeconds(1) || HeartbeatTimeout < TimeSpan.FromSeconds(1))
        {
            error = "heartbeat inválido";
            return false;
        }

        return true;
    }
}

/// <summary>
/// Mantém uma sessão com um par pinado: conecta, faz heartbeat (PING/PONG) e reconecta com backoff
/// exponencial até 30 s, zerando o backoff quando volta. Se o pin for revogado, para de tentar —
/// reconexão não é autorização, é transporte.
/// </summary>
internal sealed class PersistentPeerLink : IDisposable
{
    private readonly string _peerId;
    private readonly string _peerName;
    private readonly Func<CancellationToken, Task<(IPeerTransport? Transport, string? Error)>> _connect;
    private readonly Func<bool> _isTrusted;
    private readonly PeerLinkOptions _options;
    private readonly Func<IPeerTransport, PeerLinkOptions, CancellationToken, Task<bool>>? _runSession;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private readonly SemaphoreSlim _streamGate = new(1, 1);

    private Task? _loop;
    private IPeerTransport? _transport;
    private PeerLinkState _state = PeerLinkState.Offline;
    private int _attempts;
    private DateTimeOffset? _connectedSince;
    private DateTimeOffset? _nextAttempt;
    private string? _lastError;
    private bool _disposed;

    public PersistentPeerLink(
        string peerId,
        string peerName,
        Func<CancellationToken, Task<(IPeerTransport? Transport, string? Error)>> connect,
        Func<bool> isTrusted,
        PeerLinkOptions? options = null,
        Func<IPeerTransport, PeerLinkOptions, CancellationToken, Task<bool>>? runSession = null)
    {
        _peerId = peerId ?? throw new ArgumentNullException(nameof(peerId));
        _peerName = peerName ?? string.Empty;
        _connect = connect ?? throw new ArgumentNullException(nameof(connect));
        _isTrusted = isTrusted ?? throw new ArgumentNullException(nameof(isTrusted));
        _options = options ?? new PeerLinkOptions();
        _runSession = runSession;

        if (!_options.TryValidate(out var error)) throw new ArgumentException(error, nameof(options));
    }

    public string PeerId => _peerId;

    public string PeerName => _peerName;

    public PeerLinkState State
    {
        get
        {
            lock (_gate) return _state;
        }
    }

    public bool IsConnected => State == PeerLinkState.Connected;

    public PeerLinkStatus Status
    {
        get
        {
            lock (_gate) return new PeerLinkStatus(_state, _attempts, _connectedSince, _nextAttempt, _lastError);
        }
    }

    public event Action<PeerLinkStatus>? Changed;

    public void Start()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_loop is not null) return;
            _loop = Task.Run(() => RunAsync(_stop.Token));
        }
    }

    public void Stop()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { /* já parado */ }

        IPeerTransport? transport;
        lock (_gate) transport = _transport;

        try { transport?.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* já fechado */ }

        try { _loop?.Wait(TimeSpan.FromSeconds(3)); }
        catch (AggregateException) { /* fim normal */ }
    }

    /// <summary>Envia uma mensagem de controle pelo link; false quando não há sessão saudável.</summary>
    public async Task<bool> SendAsync(string kind, string? payloadJson, CancellationToken token)
    {
        IPeerTransport? transport;
        lock (_gate)
        {
            if (_disposed) return false;
            transport = _state == PeerLinkState.Connected ? _transport : null;
        }
        if (transport is null) return false;

        try
        {
            await transport.SendAsync(kind, payloadJson, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            return false;
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        var backoff = _options.InitialBackoff;

        bool attempted = false;
        while (!token.IsCancellationRequested)
        {
            if (!_isTrusted())
            {
                SetState(PeerLinkState.Revoked, error: "pin revogado");
                return;
            }

            SetState(PeerLinkState.Connecting);
            if (attempted) ConnectPerformance.LinkReconnect();
            attempted = true;
            IPeerTransport? transport = null;
            string? error = null;

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(_options.ConnectTimeout);
                (transport, error) = await _connect(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is IOException or SocketException or InvalidOperationException)
            {
                error = ex.Message;
            }

            if (transport is null)
            {
                lock (_gate)
                {
                    _attempts++;
                    _nextAttempt = DateTimeOffset.UtcNow.Add(backoff);
                }

                SetState(PeerLinkState.Offline, error ?? "não foi possível conectar");
                ConnectLog.Info($"Connect: link com '{_peerName}' falhou ({error}); nova tentativa em "
                                + Math.Round(backoff.TotalSeconds, 1) + " s.");

                if (!await DelayAsync(backoff, token).ConfigureAwait(false)) return;
                backoff = TimeSpan.FromMilliseconds(Math.Min(backoff.TotalMilliseconds * 2, _options.MaxBackoff.TotalMilliseconds));
                continue;
            }

            backoff = _options.InitialBackoff;
            lock (_gate)
            {
                _transport = transport;
                _attempts = 0;
                _nextAttempt = null;
                _connectedSince = DateTimeOffset.UtcNow;
                _state = PeerLinkState.Connected;
                _lastError = null;
            }

            NotifyChanged();
            ConnectLog.Info($"Connect: link com '{_peerName}' conectado.");

            bool healthy;
            try
            {
                healthy = await (_runSession is null ? HeartbeatAsync(transport, token)
                    : _runSession(transport, _options, token)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                healthy = false;
            }

            try { transport.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* já fechado */ }

            lock (_gate)
            {
                _transport = null;
                _connectedSince = null;
            }

            if (token.IsCancellationRequested) return;

            SetState(healthy ? PeerLinkState.Offline : PeerLinkState.Degraded,
                error: healthy ? "sessão encerrada" : "heartbeat perdido");

            if (!await DelayAsync(_options.InitialBackoff, token).ConfigureAwait(false)) return;
        }
    }

    /// <summary>PING/PONG enquanto a sessão viver. False quando a sessão caiu ou o heartbeat estourou.</summary>
    private async Task<bool> HeartbeatAsync(IPeerTransport transport, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (!_isTrusted())
            {
                SetState(PeerLinkState.Revoked, error: "pin revogado");
                return true;
            }

            // O canal é exclusivo durante o ciclo de PING/PONG: uma transferência pode tomar o canal
            // para si (TryBeginExclusive) sem que o heartbeat leia os bytes dela.
            bool acquired = false;
            try
            {
                await _streamGate.WaitAsync(token).ConfigureAwait(false);
                acquired = true;

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(_options.HeartbeatInterval + _options.HeartbeatTimeout);

                await transport.SendAsync(ConnectKinds.Ping, null, token).ConfigureAwait(false);

                while (true)
                {
                    var (status, frame, error) = await transport.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                    if (status != ConnectFrameStatus.Frame || frame is null)
                        return false;

                    if (frame.Kind == ConnectKinds.Pong) break;

                    // Outra mensagem (payload) não atrapalha o heartbeat.
                    _ = error;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return false;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                return false;
            }
            finally
            {
                if (acquired) _streamGate.Release();
            }

            if (!await DelayAsync(_options.HeartbeatInterval, token).ConfigureAwait(false)) return true;
        }

        return true;
    }

    /// <summary>
    /// Toma o canal para si (ex.: enviar um arquivo): o heartbeat fica parado até o lease ser
    /// descartado. Devolve false quando não há sessão saudável ou o heartbeat está no meio de um ciclo.
    /// </summary>
    public bool TryBeginExclusive(TimeSpan wait, out IPeerTransport? transport, out IDisposable? lease)
    {
        transport = null;
        lease = null;

        lock (_gate)
        {
            if (_disposed) return false;
        }
        if (_runSession is not null || !_streamGate.Wait(wait)) return false;

        lock (_gate)
        {
            if (_disposed) transport = null;
            else transport = _state == PeerLinkState.Connected ? _transport : null;
        }
        if (transport is null)
        {
            _streamGate.Release();
            return false;
        }

        lease = new ExclusiveLease(_streamGate);
        return true;
    }

    private sealed class ExclusiveLease(SemaphoreSlim gate) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }

    private static async Task<bool> DelayAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
    }

    private void SetState(PeerLinkState state, string? error = null)
    {
        lock (_gate)
        {
            _state = state;
            if (error is not null) _lastError = error;
            if (state == PeerLinkState.Revoked) _nextAttempt = null;
        }

        NotifyChanged();
    }

    private void NotifyChanged()
    {
        var handler = Changed;
        if (handler is null) return;

        try
        {
            handler(Status);
        }
        catch (Exception ex)
        {
            ConnectLog.Error("Connect: teu handler do link lançou.", ex);
        }
    }

    public void Dispose()
    {
        Task? loop;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            loop = _loop;
        }

        Stop();
        if (loop is null || loop.IsCompleted)
        {
            try { _stop.Dispose(); } catch (ObjectDisposedException) { /* já descartado */ }
            _streamGate.Dispose();
            return;
        }

        // A slow heartbeat/session may still be exiting; only release the gate/CTS after it finishes so a
        // delayed Release() cannot touch a disposed semaphore.
        _ = loop.ContinueWith(_ =>
        {
            try { _stop.Dispose(); } catch (ObjectDisposedException) { }
            try { _streamGate.Dispose(); } catch (ObjectDisposedException) { }
        }, TaskScheduler.Default);
    }
}
