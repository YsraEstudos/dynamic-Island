using System.Net;
using System.Net.Sockets;

namespace SysGuard.Connect;

/// <summary>
/// Um pareamento pendente: a sessão já autenticada (TLS + handshake) e o código que o usuário tem que
/// conferir no outro dispositivo. O pareamento não pina nada sozinho — só depois de
/// <see cref="Confirm"/> com o código conferido dos dois lados.
/// </summary>
internal sealed class PairingAttempt : IDisposable
{
    private readonly SecureChannel _channel;
    private bool _disposed;

    public PairingAttempt(SecureChannel channel)
    {
        _channel = channel ?? throw new ArgumentNullException(nameof(channel));
        Sas = channel.PairingSas ?? string.Empty;
    }

    public string PeerName => _channel.RemoteName;

    public string PeerFingerprint => _channel.RemoteFingerprint;

    public string PeerAddress => _channel.RemoteAddress;

    /// <summary>Código de 6 dígitos; os dois dispositivos mostram o mesmo quando o par é o mesmo.</summary>
    public string Sas { get; }

    public string SasDisplay => HandshakeTranscript.FormatForDisplay(Sas);

    /// <summary>Confirma (ou recusa) e fecha a sessão. Bloqueia enquanto o outro lado não responde.</summary>
    public PairingOutcome Confirm(bool accept)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            return _channel.PairAsync(accept, CancellationToken.None).GetAwaiter().GetResult();
        }
        finally
        {
            Dispose();
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _channel.Dispose();
    }
}

/// <summary>
/// Agente do Connect: escuta TCP, aceita só sessões autenticadas, transforma em pareamento pendente o
/// que não é par pinado e atende as sessões confirmadas (heartbeat e recebimento de arquivos). A janela
/// de pareamento é um prazo curto aberto pelo usuário; sem janela e sem pin, o agente recusa —
/// descoberta nunca autoriza.
///
/// O agente não tem caminho de código para <c>PipeClient</c>, <c>GuardEngine</c>, hosts ou DNS: um bug
/// aqui não muda o estado da proteção.
/// </summary>
internal sealed class ConnectAgent : IDisposable
{
    /// <summary>Porta TCP de serviço anunciada na descoberta.</summary>
    public const int DefaultServicePort = 47654;

    /// <summary>Duração padrão da janela de pareamento (o usuário abre de novo se precisar).</summary>
    public static TimeSpan DefaultPairingWindow { get; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Teto de uma captura forçada (Shift na borda) com o destino em tela cheia: tempo para o usuário
    /// entrar, sair da tela cheia e devolver o controle. Não é bypass de autorização, só da pausa.
    /// </summary>
    internal static TimeSpan ForcedCaptureDuration { get; } = TimeSpan.FromSeconds(10);

    private readonly ConnectIdentity _identity;
    private readonly PeerStore _peers;
    private readonly string? _downloadFolder;
    private readonly Func<TransferOffer, bool>? _acceptOffer;
    private readonly TransferHistoryStore? _transferHistory;
    private readonly Func<ClipboardPolicy>? _clipboardPolicy;
    private readonly Func<bool>? _inputEnabled;
    private readonly bool _inputDryRun;
    private int _activeInput;
    private readonly GamePauseMonitor? _pauseMonitor;
    private readonly Func<bool>? _useDnsSd;
    private readonly ClipboardImageCache _clipImages = new();
    private readonly ClipboardInbox _clipboardInbox = new();
    private readonly ClipboardInbox _clipboardOutbox = new(cancelSuperseded: false);
    private readonly SemaphoreSlim _imageUploads = new(2);
    private readonly SemaphoreSlim _handshakes = new(8);
    private readonly SemaphoreSlim _fileDownloads = new(2);
    private readonly HashSet<string> _activeDownloads = new(StringComparer.Ordinal);
    private readonly Func<bool>? _discoveryEnabled;
    private bool _discoveryUsesDnsSd;
    private volatile IPeerSource? _discovery;
    private readonly ClipboardBridge? _clipboard;
    private readonly WindowsClipboardWatcher? _clipboardWatcher;
    private PartialTransferStore? _partials;
    private readonly object _gate = new();
    private readonly Dictionary<ConnectSession, CancellationTokenSource> _sessions = [];
    private readonly HashSet<ConnectSession> _clipboardSessions = [];
    private readonly Func<IInputSink> _createInputSink;
    private readonly CancellationTokenSource _stop = new();
    private TcpListener? _listener;
    private Task? _acceptLoop;
    private long _pairingUntilTicks;
    private int _pauseDemand;
    private volatile bool _suspended;
    private volatile bool _onBattery;
    private bool _disposed;

    public ConnectAgent(
        ConnectIdentity identity,
        PeerStore peers,
        int port = DefaultServicePort,
        string? downloadFolder = null,
        Func<TransferOffer, bool>? acceptOffer = null,
        TransferHistoryStore? transferHistory = null,
        Func<ClipboardPolicy>? clipboardPolicy = null,
        Func<bool>? inputEnabled = null,
        bool inputDryRun = false,
        Func<bool>? useDnsSd = null,
        Func<bool>? discoveryEnabled = null,
        Func<IInputSink>? createInputSink = null,
        ClipboardOutput? clipboardOutput = null,
        Func<int, ClipboardCapture?>? readClipboard = null)
    {
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _peers = peers ?? throw new ArgumentNullException(nameof(peers));
        Port = port;
        _downloadFolder = downloadFolder;
        _acceptOffer = acceptOffer;
        _transferHistory = transferHistory;
        _clipboardPolicy = clipboardPolicy;
        _inputEnabled = inputEnabled;
        _inputDryRun = inputDryRun;
        _useDnsSd = useDnsSd;
        _discoveryEnabled = discoveryEnabled;
        _createInputSink = createInputSink ?? (() => new Win32InputSink(dryRun: _inputDryRun));

        if (clipboardPolicy is not null || inputEnabled is not null)
        {
            try
            {
                _pauseMonitor = new GamePauseMonitor(new Win32ForegroundWindowSource(), DisplayLayout.Enumerate());
                _pauseMonitor.Changed += _ => RaiseChanged();
            }
            catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException)
            {
                ConnectLog.Warn("Connect: pausa em tela cheia indisponível: " + ex.Message);
            }
        }

        if (clipboardPolicy is not null)
        {
            Func<ClipboardPolicy> effectivePolicy = () =>
            {
                var policy = clipboardPolicy();
                return IsPaused ? policy with { Enabled = false } : policy;
            };

            _clipboard = new ClipboardBridge(
                effectivePolicy,
                () => Environment.TickCount64,
                BroadcastClipboard,
                IsClipboardAuthorized,
                clipboardOutput?.WriteText,
                writeImage: clipboardOutput?.WriteImage,
                writeRich: clipboardOutput?.WriteRich,
                offerImage: OfferClipboardImage);

            if (clipboardOutput is null)
            {
                _clipboardWatcher = new WindowsClipboardWatcher(CanCaptureClipboard, readClipboard);
                _clipboardWatcher.Updated += PublishClipboard;
            }
        }
    }

    public int Port { get; }

    public bool IsRunning => _listener is not null;

    /// <summary>Sem keystore de usuário o Schannel não serve TLS: o agente não pode escutar.</summary>
    public bool CanListen => _identity.CanServeTls;

    /// <summary>True enquanto um aplicativo em tela cheia está em primeiro plano (jogo, vídeo).</summary>
    public bool IsPaused => _pauseMonitor?.IsPaused == true;

    internal bool HasActiveSession
    {
        get { lock (_gate) return _sessions.Count > 0; }
    }

    internal bool HasClipboardSession
    {
        get { lock (_gate) return _clipboardSessions.Count > 0; }
    }

    /// <summary>Keeps the fullscreen pause monitor running while a caller needs live pause status (e.g. DevicesForm or remote input).</summary>
    public IDisposable AcquirePauseMonitor()
    {
        Interlocked.Increment(ref _pauseDemand);
        RefreshPauseMonitor();
        return new PauseDemandLease(this);
    }

    private sealed class PauseDemandLease(ConnectAgent owner) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            Interlocked.Decrement(ref owner._pauseDemand);
            owner.RefreshPauseMonitor();
        }
    }

    /// <summary>Propagates session lock/suspend and battery state to discovery.</summary>
    public void SetPowerState(bool suspended, bool onBattery)
    {
        _suspended = suspended;
        _onBattery = onBattery;
        ApplyDiscoveryPowerState(_discovery);
    }

    private void ApplyDiscoveryPowerState(IPeerSource? source)
    {
        if (source is MdnsDiscovery mdns) mdns.SetPowerState(_suspended, _onBattery);
        else if (source is DiscoveryService broadcast) broadcast.SetPowerState(_suspended, _onBattery);
    }

    public int SessionCount
    {
        get
        {
            lock (_gate) return _sessions.Count;
        }
    }

    /// <summary>Disparado quando chega um pareamento que precisa de confirmação do usuário.</summary>
    public event Action<PairingAttempt>? PairingRequested;

    /// <summary>Disparado quando o estado muda (sessão aberta/fechada, pareamento concluído).</summary>
    public event Action? Changed;

    /// <summary>Disparado ao fim de uma transferência recebida (para a UI atualizar o histórico).</summary>
    public event Action<TransferResult>? TransferCompleted;

    /// <summary>Descoberta que o agente mantém enquanto escuta (a janela usa a mesma).</summary>
    public IPeerSource? Discovery => _discovery;

    /// <summary>True enquanto a janela de pareamento aberta pelo usuário não venceu.</summary>
    public bool IsPairingOpen => PairingRemaining > TimeSpan.Zero;

    public TimeSpan PairingRemaining
    {
        get
        {
            var until = new DateTimeOffset(Interlocked.Read(ref _pairingUntilTicks), TimeSpan.Zero);
            var left = until - DateTimeOffset.UtcNow;
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>Abre a janela de pareamento por <paramref name="duration"/> (mínimo 15 s, máximo 10 min).</summary>
    public void OpenPairingWindow(TimeSpan? duration = null)
    {
        var span = duration ?? DefaultPairingWindow;
        if (span < TimeSpan.FromSeconds(15)) span = TimeSpan.FromSeconds(15);
        if (span > TimeSpan.FromMinutes(10)) span = TimeSpan.FromMinutes(10);

        Interlocked.Exchange(ref _pairingUntilTicks, DateTimeOffset.UtcNow.Add(span).UtcTicks);
        ConnectLog.Info("Connect: janela de pareamento aberta por " + Math.Round(span.TotalSeconds) + " s.");
        RaiseChanged();
    }

    public void ClosePairingWindow()
    {
        Interlocked.Exchange(ref _pairingUntilTicks, 0);
        ConnectLog.Info("Connect: janela de pareamento fechada.");
        RaiseChanged();
    }

    public bool Start(out string? error)
    {
        error = null;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsRunning) return true;

        if (!CanListen)
        {
            error = "sem keystore de usuário o TLS servidor não sobe; a sessão não pode ser aceita";
            ConnectLog.Warn("Connect: agente não iniciou: " + error);
            return false;
        }

        try
        {
            var listener = new TcpListener(IPAddress.Any, Port);
            listener.Start();
            _listener = listener;
        }
        catch (Exception ex) when (ex is SocketException or UnauthorizedAccessException)
        {
            error = "não foi possível escutar TCP " + Port + ": " + ex.Message;
            ConnectLog.Warn("Connect: " + error);
            return false;
        }

        var token = _stop.Token;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(token));
        ConnectLog.Info("Connect: agente escutando TCP " + Port + " como '" + Environment.MachineName + "'.");

        RefreshClipboardWatcher();
        RefreshDiscovery(out _);
        RaiseChanged();
        return true;
    }

    /// <summary>
    /// Anuncia o serviço enquanto o agente escuta. Sem isso, um par com autostart fica invisível até
    /// alguém abrir a janela de Dispositivos — anunciar porta sem escuta seria mentira, então só aqui.
    /// </summary>
    public bool RefreshDiscovery(out string? error)
    {
        error = null;
        bool enabled = _discoveryEnabled?.Invoke() != false;
        bool dnsSd = _useDnsSd?.Invoke() == true;
        if (enabled && _discovery is not null && _discoveryUsesDnsSd == dnsSd) return true;

        var old = _discovery;
        _discovery = null;
        old?.Dispose();
        if (!enabled) return true;

        if (!IsRunning)
        {
            error = "agente TCP indisponível";
            return false;
        }

        try
        {
            var (major, minor) = AppVersion();
            var options = new DiscoveryOptions
            {
                DeviceName = Environment.MachineName,
                AppMajor = (ushort)major,
                AppMinor = (ushort)minor,
                ServicePort = (ushort)Port,
                PublicId = _identity.Id,
            };

            IPeerSource source = dnsSd ? new MdnsDiscovery(options) : new DiscoveryService(options);
            if (!source.Start(out error))
            {
                source.Dispose();
                ConnectLog.Warn("Connect: descoberta não iniciou: " + error);
                return false;
            }

            _discoveryUsesDnsSd = dnsSd;
            _discovery = source;
            ApplyDiscoveryPowerState(source);
            ConnectLog.Info("Connect: anunciando serviço na porta " + Port + " (" + (dnsSd ? "DNS-SD" : "broadcast") + ").");
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or SocketException or PlatformNotSupportedException)
        {
            error = ex.Message;
            ConnectLog.Warn("Connect: descoberta indisponível: " + error);
            return false;
        }
    }

    public async Task<SecureChannelResult> ConnectToPeerAsync(string peerId, CancellationToken token)
    {
        if (!_peers.TryGet(peerId, out var record) || record is null)
            return new(null, "par revogado");

        var endpoints = ResolvePeerEndpoints(record, Discovery?.SnapshotPeers() ?? []);
        string error = "par não está visível na rede e não tem endereço salvo";
        foreach (var (address, port) in endpoints)
        {
            if (token.IsCancellationRequested) break;
            var result = await SecureChannel.ConnectAsync(address, port, _identity, _peers, peerId,
                pairingAllowed: false, TimeSpan.FromSeconds(4), token).ConfigureAwait(false);
            if (result.Ok) return result;
            error = result.Error ?? "sessão recusada";
        }

        return new(null, error);
    }

    internal static IReadOnlyList<(string Address, int Port)> ResolvePeerEndpoints(
        PeerRecord record, IReadOnlyList<PeerSnapshot> discovered)
    {
        var advertised = discovered.Where(peer => peer.ServicePort > 0).ToList();
        var matching = advertised.Where(peer => string.Equals(peer.PublicId, record.Id, StringComparison.OrdinalIgnoreCase))
            .Concat(advertised.Where(peer => peer.PublicId.Length == 0 && MatchesAddress(record, peer)))
            .Concat(advertised.Where(peer => peer.PublicId.Length == 0
                && string.Equals(peer.Name, record.DisplayName, StringComparison.OrdinalIgnoreCase)));
        var endpoints = matching.Select(peer => (SecureChannel.NormalizeHost(peer.Address.ToString()), (int)peer.ServicePort))
            .Distinct().Take(2);
        if (!string.IsNullOrWhiteSpace(record.LastAddress))
            endpoints = endpoints.Append((SecureChannel.NormalizeHost(record.LastAddress), DefaultServicePort));
        return endpoints.Distinct().ToList();
    }

    internal static bool MatchesAddress(PeerRecord record, PeerSnapshot peer) =>
        record.LastAddress is { Length: > 0 } address
        && string.Equals(SecureChannel.NormalizeHost(address), SecureChannel.NormalizeHost(peer.Address.ToString()),
            StringComparison.OrdinalIgnoreCase);

    private static (int Major, int Minor) AppVersion()
    {
        var parts = AppInfo.Version.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], out int parsedMajor) ? parsedMajor : 1;
        int minor = parts.Length > 1 && int.TryParse(parts[1], out int parsedMinor) ? parsedMinor : 0;
        return (major, minor);
    }

    public void Stop()
    {
        if (!IsRunning) return;

        try { _stop.Cancel(); } catch (ObjectDisposedException) { /* já parado */ }
        try { _listener?.Stop(); } catch (SocketException) { /* já parado */ }
        _listener = null;
        try { _clipboardWatcher?.Stop(); } catch (Exception ex) when (ex is IOException or InvalidOperationException) { /* já parado */ }
        _pauseMonitor?.Stop();
        _clipboardInbox.Clear();
        _clipboardOutbox.Clear();
        _clipImages.Clear();
        var discovery = _discovery;
        _discovery = null;
        discovery?.Dispose();

        lock (_gate)
        {
            _sessions.Clear();
            _clipboardSessions.Clear();
        }

        ConnectLog.Info("Connect: agente parado.");
        RaiseChanged();
    }

    public IReadOnlyList<(string Name, string Fingerprint, string Address)> SessionSnapshot()
    {
        lock (_gate)
        {
            return _sessions.Keys
                .Select(session => (session.RemoteName, session.RemoteFingerprint, session.RemoteAddress))
                .ToList();
        }
    }

    /// <summary>Encerra as sessões abertas com um par (usado na revogação). Devolve quantas fechou.</summary>
    public int DisconnectPeer(string peerId)
    {
        if (string.IsNullOrWhiteSpace(peerId)) return 0;

        List<KeyValuePair<ConnectSession, CancellationTokenSource>> closing;
        lock (_gate)
        {
            closing = _sessions
                .Where(entry => string.Equals(entry.Key.RemoteId, peerId, StringComparison.OrdinalIgnoreCase))
                .ToList();

            foreach (var session in closing)
            {
                _sessions.Remove(session.Key);
                _clipboardSessions.Remove(session.Key);
            }
        }

        foreach (var session in closing)
        {
            try { session.Value.Cancel(); }
            catch (ObjectDisposedException) { /* sessão já terminou */ }
        }
        _clipImages.Revoke(peerId);
        if (closing.Count > 0) RaiseChanged();
        return closing.Count;
    }

    /// <summary>Pareia com um par descoberto (lado cliente). Devolve o pareamento pendente para a UI.</summary>
    public async Task<(PairingAttempt? Attempt, string? Error)> ConnectForPairingAsync(
        string address,
        int servicePort,
        TimeSpan timeout,
        CancellationToken token)
    {
        var result = await SecureChannel.ConnectAsync(
            address,
            servicePort,
            _identity,
            _peers,
            expectedPeerId: null,
            pairingAllowed: true,
            timeout,
            token).ConfigureAwait(false);

        if (!result.Ok || result.Channel is null)
            return (null, result.Error ?? "sessão recusada");

        var channel = result.Channel;
        if (channel.PairingSas is null)
        {
            // Já é par conhecido: não há o que confirmar.
            channel.Dispose();
            return (null, "este dispositivo já está pareado");
        }

        return (new PairingAttempt(channel), null);
    }

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient tcp;
            try
            {
                tcp = await _listener!.AcceptTcpClientAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                if (token.IsCancellationRequested) break;
                await Task.Delay(250, CancellationToken.None).ConfigureAwait(false);
                continue;
            }

            if (!_handshakes.Wait(0))
            {
                tcp.Dispose();
                continue;
            }
            _ = HandleIncomingAsync(tcp, token);
        }
    }

    private async Task HandleIncomingAsync(TcpClient tcp, CancellationToken token)
    {
        SecureChannelResult result;
        try
        {
            result = await SecureChannel.AcceptAsync(tcp, _identity, _peers, IsPairingOpen,
                TimeSpan.FromSeconds(15), token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
            tcp.Dispose();
            return;
        }
        finally { _handshakes.Release(); }

        if (!result.Ok || result.Channel is null)
        {
            ConnectLog.Info("Connect: sessão recusada: " + (result.Error ?? "sem detalhe"));
            return;
        }

        var channel = result.Channel;

        if (channel.PairingSas is not null)
        {
            var handler = PairingRequested;
            if (handler is null)
            {
                // Sem UI para confirmar, não pina nada.
                channel.Dispose();
                return;
            }

            SafeRaise(PairingRequested, new PairingAttempt(channel));
            RaiseChanged();
            return;
        }

        using (channel)
            await ServeSessionAsync(channel.Session, heartbeat: null, token).ConfigureAwait(false);
    }

    public Task<bool> RunOutgoingSessionAsync(IPeerTransport transport, PeerLinkOptions options, CancellationToken token) =>
        ServeSessionAsync(((SecureChannel)transport).Session, options, token);

    internal async Task<bool> ServeSessionAsync(
        ConnectSession channel, PeerLinkOptions? heartbeat, CancellationToken token)
    {
        if (!channel.IsPaired || !_peers.IsPaired(channel.RemoteId)) return false;

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, _stop.Token);
        token = lifetime.Token;
        lock (_gate)
        {
            if (token.IsCancellationRequested) return false;
            _sessions.Add(channel, lifetime);
            if (heartbeat is not null) _clipboardSessions.Add(channel);
        }
        RefreshClipboardWatcher();

        ConnectLog.Info("Connect: sessão com '" + channel.RemoteName + "' em " + channel.RemoteAddress + ".");
        RaiseChanged();
        var pulse = heartbeat is null ? Task.CompletedTask
            : SendHeartbeatsAsync(channel, heartbeat.HeartbeatInterval, lifetime);
        int lastInputEpoch = -1;
        bool persistentRegistered = heartbeat is not null;
        if (persistentRegistered) ConnectPerformance.SessionRole("link-outgoing");

        try
        {
            while (!token.IsCancellationRequested && _peers.IsPaired(channel.RemoteId))
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(heartbeat is null ? TimeSpan.FromSeconds(60)
                    : heartbeat.HeartbeatInterval + heartbeat.HeartbeatTimeout);

                var (status, frame, _) = await channel.ReceiveAsync(deadline.Token).ConfigureAwait(false);
                if (status != ConnectFrameStatus.Frame || frame is null) return false;

                switch (frame.Kind)
                {
                    case ConnectKinds.Ping:
                        // O primeiro PING anuncia um link que pode receber clipboard, inclusive na entrada.
                        if (frame.PayloadJson is null)
                        {
                            if (!persistentRegistered)
                            {
                                persistentRegistered = true;
                                ConnectPerformance.SessionRole("link-incoming");
                            }
                            lock (_gate)
                            {
                                if (_sessions.ContainsKey(channel)) _clipboardSessions.Add(channel);
                            }
                            RefreshClipboardWatcher();
                        }
                        await channel.SendAsync(ConnectKinds.Pong, null, token).ConfigureAwait(false);
                        break;
                    case ConnectKinds.TransferOffer:
                        ConnectPerformance.SessionRole("file-incoming");
                        await HandleOfferAsync(channel, frame, token).ConfigureAwait(false);
                        break;
                    case ConnectKinds.ClipOffer:
                        QueueClipboard(channel.RemoteId, frame, token);
                        break;
                    case ConnectKinds.ClipGet:
                        ConnectPerformance.SessionRole("clipboard-upload");
                        await HandleClipGetAsync(channel, frame, token).ConfigureAwait(false);
                        break;
                    case ConnectKinds.Enter:
                        if (lastInputEpoch < 0) ConnectPerformance.SessionRole("input-incoming");
                        lastInputEpoch = await HandleInputAsync(channel, frame, lastInputEpoch, token).ConfigureAwait(false);
                        break;
                    case ConnectKinds.ClipInline:
                        QueueClipboard(channel.RemoteId, frame, token);
                        break;
                    case ConnectKinds.Revoke:
                        return true;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            lock (_gate)
            {
                _sessions.Remove(channel);
                _clipboardSessions.Remove(channel);
            }
            RefreshClipboardWatcher();
            await pulse.ConfigureAwait(false);
            ConnectLog.Info("Connect: sessão encerrada com '" + channel.RemoteName + "'.");
            RaiseChanged();
        }
    }

    private static async Task SendHeartbeatsAsync(ConnectSession channel, TimeSpan interval, CancellationTokenSource lifetime)
    {
        try
        {
            using var timer = new PeriodicTimer(interval);
            do
            {
                await channel.SendAsync(ConnectKinds.Ping, null, lifetime.Token).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            if (!lifetime.IsCancellationRequested) await lifetime.CancelAsync().ConfigureAwait(false);
        }
    }

    internal void PublishClipboard(ClipboardCapture capture)
    {
        if (CanCaptureClipboard()) _clipboard?.OnLocalCapture(capture);
    }

    private bool CanCaptureClipboard()
    {
        if (_clipboardPolicy?.Invoke().Enabled != true || IsPaused) return false;
        lock (_gate)
        {
            foreach (var session in _clipboardSessions)
                if (IsClipboardAuthorized(session.RemoteId)) return true;
        }
        return false;
    }

    private void QueueClipboard(string peerId, ConnectFrame frame, CancellationToken token)
    {
        if (_clipboard is null || !IsClipboardAuthorized(peerId) || _clipboardPolicy?.Invoke().Enabled != true || IsPaused) return;
        int? sequence = _clipboardWatcher is null ? null : WindowsClipboardWatcher.CurrentSequence;
        _clipboardInbox.Post(async workToken =>
        {
            bool IsCurrent() => !workToken.IsCancellationRequested
                && (sequence is null || sequence == WindowsClipboardWatcher.CurrentSequence);
            if (!IsCurrent()) return;
            if (frame.Kind == ConnectKinds.ClipOffer)
                await HandleClipOfferAsync(peerId, frame, IsCurrent, workToken).ConfigureAwait(false);
            else if (!_clipboard.OnRemoteInline(peerId, frame.PayloadJson, out var error, IsCurrent))
                ConnectLog.Info("Connect: clipboard do par ignorado (" + error + ").");
        }, token);
    }

    /// <summary>
    /// Liga/desliga o watcher conforme a política atual e sessões ativas. Sem sessão de clipboard,
    /// a thread do watcher não fica residente.
    /// </summary>
    public void RefreshClipboardWatcher()
    {
        RefreshPauseMonitor();
        var watcher = _clipboardWatcher;
        bool enabled = _clipboardPolicy?.Invoke().Enabled == true;
        bool needed = IsRunning && enabled && HasClipboardSession;
        if (!enabled)
        {
            _clipImages.Clear();
            _clipboardInbox.Clear();
            _clipboardOutbox.Clear();
        }
        if (watcher is null) return;
        if (needed)
        {
            if (!watcher.IsListening) watcher.Start(out var error);
        }
        else if (watcher.IsListening)
        {
            watcher.Stop();
        }
    }

    public void RefreshPauseMonitor()
    {
        if (_pauseMonitor is null) return;
        bool hasDemand = HasActiveSession || Volatile.Read(ref _pauseDemand) > 0;
        if (IsRunning && hasDemand && (_clipboardPolicy?.Invoke().Enabled == true || _inputEnabled?.Invoke() == true))
            _pauseMonitor.Start();
        else
            _pauseMonitor.Stop();
    }

    public void RevokeClipboard(string peerId) => _clipImages.Revoke(peerId);

    /// <summary>Clipboard só vai para (e vem de) par com autorização explícita de clipboard.</summary>
    private bool IsClipboardAuthorized(string peerId) =>
        !string.IsNullOrWhiteSpace(peerId)
        && _peers.TryGet(peerId, out var record)
        && record is not null
        && record.Authorizations.Clipboard;

    private List<ConnectSession> ClipboardTargets()
    {
        lock (_gate)
        {
            return _clipboardSessions
                .Where(session => IsClipboardAuthorized(session.RemoteId))
                .DistinctBy(session => session.RemoteId, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    private void BroadcastClipboard(string kind, string? payload) => BroadcastClipboard(ClipboardTargets(), kind, payload);

    private void BroadcastClipboard(List<ConnectSession> targets, string kind, string? payload)
    {
        if (targets.Count == 0) return;

        _clipboardOutbox.Post(async token =>
        {
            await Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = token },
                async (session, sendToken) =>
                {
                    if (!IsClipboardAuthorized(session.RemoteId) || _clipboardPolicy?.Invoke().Enabled != true || IsPaused)
                        return;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(sendToken);
                    timeout.CancelAfter(TimeSpan.FromSeconds(3));
                    try
                    {
                        await session.SendAsync(kind, payload, timeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
                    {
                        // Uma escrita interrompida pode ter deixado um frame parcial.
                        CancellationTokenSource? sessionStop;
                        lock (_gate) _sessions.TryGetValue(session, out sessionStop);
                        try { sessionStop?.Cancel(); }
                        catch (ObjectDisposedException) { /* sessão encerrada */ }
                    }
                }).ConfigureAwait(false);
        }, CancellationToken.None);
    }

    /// <summary>
    /// Pedido de controle remoto: aceita só com o recurso ligado e o par autorizado, injeta pelo
    /// <see cref="Win32InputSink"/> (dry-run quando configurado) e devolve o controle ao receber LEAVE,
    /// RELEASE_ALL, erro ou queda do canal — sempre soltando o que foi injetado.
    /// </summary>
    private async Task<int> HandleInputAsync(ConnectSession channel, ConnectFrame frame, int lastEpoch, CancellationToken token)
    {
        if (!InputProtocol.TryParseEnter(frame.PayloadJson, out int epoch, out var x, out var y, out bool force, out var parseError))
        {
            ConnectLog.Warn("Connect: ENTER inválido: " + parseError);
            await TrySendAsync(channel, ConnectKinds.EnterAck, InputProtocol.BuildEnterAck(false, "ENTER inválido"), token)
                .ConfigureAwait(false);
            return lastEpoch;
        }

        bool paired = _peers.TryGet(channel.RemoteId, out var peer) && peer is not null;
        bool authorized = paired && peer!.Authorizations.Input;
        bool enabled = _inputEnabled?.Invoke() == true;
        bool paused = _pauseMonitor?.RefreshIfPaused() == true;
        if (!InputGate.CanAccept(enabled, paired, authorized, epoch, lastEpoch, paused, force, out var reason)
            || Interlocked.CompareExchange(ref _activeInput, 1, 0) != 0)
        {
            reason ??= "outra sessão está controlando este PC";
            ConnectLog.Info("Connect: controle remoto recusado (" + reason + ").");
            await TrySendAsync(channel, ConnectKinds.EnterAck, InputProtocol.BuildEnterAck(false, reason), token)
                .ConfigureAwait(false);
            return lastEpoch;
        }

        // Força vale só enquanto a tela cheia durar: se o usuário sair dela, a pausa cai e o limite
        // deixa de importar; se continuar, o controle volta sozinho ao fim do prazo.
        long forcedUntilMs = paused && force
            ? Environment.TickCount64 + (long)ForcedCaptureDuration.TotalMilliseconds
            : 0;
        if (forcedUntilMs != 0)
            ConnectLog.Info("Connect: captura forçada em tela cheia por " + ForcedCaptureDuration.TotalSeconds.ToString("0") + " s.");

        bool CanControl() => _inputEnabled?.Invoke() == true
            && (!IsPaused || Environment.TickCount64 < forcedUntilMs)
            && _peers.TryGet(channel.RemoteId, out var current) && current?.Authorizations.Input == true;

        try
        {
            var sink = _createInputSink();
            using var sinkLifetime = sink as IDisposable;
            using var receiver = new InputReceiver(channel, sink);
            var result = await receiver.RunAcceptedAsync(epoch, x, y, CanControl, token).ConfigureAwait(false);
            if (!result.Ok)
            {
                // Avisa o controlador para soltar o mouse local na hora. Sem isto, a sessão morre
                // em silêncio aqui (pausa/revogação) e o emissor pode seguir suprimindo o ponteiro
                // local enquanto o heartbeat de transporte responde — mouse preso até o canal cair.
                await TrySendAsync(channel, ConnectKinds.ReleaseAll, InputProtocol.BuildReleaseAll(), token).ConfigureAwait(false);
                throw new IOException(result.Error);
            }
            return epoch;
        }
        finally
        {
            Volatile.Write(ref _activeInput, 0);
        }
    }

    /// <summary>
    /// Imagem grande: guarda no cache e anuncia `CLIP_OFFER`. O par pede com `CLIP_GET` e recebe a imagem
    /// em blocos crus — nada de base64 de 30 MB em mensagem.
    /// </summary>
    private void OfferClipboardImage(byte[] png, string hash)
    {
        if (png.Length > ClipboardProtocol.MaxOfferedImageBytes)
        {
            ConnectLog.Info("Connect: imagem grande demais para oferecer (" + png.Length + " bytes).");
            return;
        }

        var targets = ClipboardTargets();
        string? id = _clipImages.Add(png, DateTimeOffset.UtcNow, targets.Select(target => target.RemoteId));
        if (id is null) return;
        var offer = new ClipboardOffer(id, "png", png.Length, hash, null);

        BroadcastClipboard(targets, ConnectKinds.ClipOffer, ClipboardProtocol.BuildOffer(offer));
        ConnectLog.Info("Connect: imagem oferecida (" + png.Length + " bytes).");
    }

    /// <summary>Recebeu `CLIP_OFFER`: pede a imagem e a escreve no clipboard se o par pode e o recurso está ligado.</summary>
    private async Task HandleClipOfferAsync(string peerId, ConnectFrame frame, Func<bool> isCurrent, CancellationToken token)
    {
        if (!ClipboardProtocol.TryParseOffer(frame.PayloadJson, out var offer, out var parseError) || offer is null)
        {
            ConnectLog.Warn("Connect: oferta de clipboard inválida: " + parseError);
            return;
        }

        bool authorized = IsClipboardAuthorized(peerId);
        bool enabled = _clipboardPolicy?.Invoke().Enabled == true;
        if (!authorized || !enabled || IsPaused || !string.Equals(offer.Format, "png", StringComparison.Ordinal)
            || offer.Bytes <= 0 || offer.Bytes > ClipboardProtocol.MaxOfferedImageBytes)
        {
            ConnectLog.Info("Connect: imagem oferecida recusada (" + (authorized ? "política" : "sem autorização") + ").");
            return;
        }

        // Um canal próprio mantém os blocos crus fora do fluxo de mensagens e do heartbeat.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        var connection = await ConnectToPeerAsync(peerId, deadline.Token).ConfigureAwait(false);
        using var imageChannel = connection.Channel;
        if (imageChannel is null)
        {
            ConnectLog.Warn("Connect: não foi possível abrir o canal da imagem: " + connection.Error);
            return;
        }
        await imageChannel.SendAsync(ConnectKinds.ClipGet, ClipboardProtocol.BuildRequest(offer.Id), deadline.Token)
            .ConfigureAwait(false);
        byte[]? png = await TryReadBulkImageAsync(imageChannel, offer, deadline.Token).ConfigureAwait(false);
        if (png is null || _clipboard is null) return;

        if (!_clipboard.OnRemoteImage(peerId, png, offer.Sha256, out var writeError, isCurrent))
            ConnectLog.Info("Connect: imagem recebida ignorada (" + writeError + ").");
    }

    /// <summary>Recebeu `CLIP_GET`: manda a imagem guardada em blocos crus.</summary>
    private async Task HandleClipGetAsync(ConnectSession channel, ConnectFrame frame, CancellationToken token)
    {
        if (!IsClipboardAuthorized(channel.RemoteId) || _clipboardPolicy?.Invoke().Enabled != true || IsPaused) return;
        if (!ClipboardProtocol.TryParseId(frame.PayloadJson, out var id, out _) || id is null) return;
        if (!_imageUploads.Wait(0)) return;

        try
        {
            if (!_clipImages.TryTake(id, channel.RemoteId, DateTimeOffset.UtcNow, out var png) || png is null) return;
            const int block = 64 * 1024;
            for (int offset = 0; offset < png.Length; offset += block)
            {
                if (!IsClipboardAuthorized(channel.RemoteId) || _clipboardPolicy?.Invoke().Enabled != true || IsPaused) return;
                int size = Math.Min(block, png.Length - offset);
                await channel.WriteBulkAsync(png.AsMemory(offset, size), token).ConfigureAwait(false);
            }

            await channel.WriteBulkEndAsync(token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            ConnectLog.Info("Connect: envio da imagem não terminou: " + ex.Message);
        }
        finally
        {
            _imageUploads.Release();
        }
    }

    private static async Task<byte[]?> TryReadBulkImageAsync(SecureChannel channel, ClipboardOffer offer, CancellationToken token)
    {
        var png = new byte[offer.Bytes];
        int written = 0;
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(
            System.Security.Cryptography.HashAlgorithmName.SHA256);

        try
        {
            while (true)
            {
                var data = await channel.ReadBulkAsync(token).ConfigureAwait(false);
                if (data is null) break;

                if (data.Length > png.Length - written) return null;
                hash.AppendData(data);
                data.CopyTo(png, written);
                written += data.Length;
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            ConnectLog.Warn("Connect: imagem não chegou completa: " + ex.Message);
            return null;
        }

        if (written != png.Length) return null;
        string actual = Convert.ToHexString(hash.GetHashAndReset());
        return string.Equals(actual, offer.Sha256, StringComparison.OrdinalIgnoreCase) ? png : null;
    }

    /// <summary>Aceita (ou não) uma oferta de arquivo e conduz o recebimento até o commit.</summary>
    private async Task HandleOfferAsync(ConnectSession channel, ConnectFrame frame, CancellationToken token)
    {
        if (!FileTransferProtocol.TryParseOffer(frame.PayloadJson, out var offer, out var parseError) || offer is null)
        {
            ConnectLog.Warn("Connect: oferta de arquivo inválida: " + parseError);
            await TrySendAsync(channel, ConnectKinds.TransferReject, FileTransferProtocol.BuildReject("00000000", "manifesto invalido"), token)
                .ConfigureAwait(false);
            return;
        }

        var accept = _acceptOffer;
        bool authorized = _peers.TryGet(channel.RemoteId, out var peer) && peer?.Authorizations.FileReceive == true;
        if (!authorized || accept is null || !accept(offer))
        {
            string reason = authorized ? "recebimento automático desligado ou tamanho acima do limite"
                : "par sem autorização para enviar arquivos";
            ConnectLog.Info("Connect: oferta recusada (" + offer.FileName + "): " + reason + ".");
            await TrySendAsync(channel, ConnectKinds.TransferReject, FileTransferProtocol.BuildReject(offer.TransferId, reason), token)
                .ConfigureAwait(false);
            return;
        }

        if (!_fileDownloads.Wait(0))
        {
            await TrySendAsync(channel, ConnectKinds.TransferReject,
                FileTransferProtocol.BuildReject(offer.TransferId, "limite de recebimentos simultâneos alcançado"), token)
                .ConfigureAwait(false);
            return;
        }

        try
        {
            string key = PartialTransferStore.ComputeKey(channel.RemoteId, offer.FileName, offer.Size, offer.Sha256);
            bool acquired;
            lock (_gate) acquired = _activeDownloads.Add(key);
            if (!acquired)
            {
                await TrySendAsync(channel, ConnectKinds.TransferReject,
                    FileTransferProtocol.BuildReject(offer.TransferId, "este arquivo já está sendo recebido"), token)
                    .ConfigureAwait(false);
                return;
            }

            try
            {
                // Transferência longa não pode morrer no timeout de sessão ociosa.
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(30));

                string downloadFolder = _downloadFolder ?? KnownDownloads.Resolve();
                PartialTransferStore partials;
                lock (_gate)
                    partials = _partials ??= new PartialTransferStore(StagingFile.StagingDirectory(downloadFolder));

                var result = await FileTransferDriver.ReceiveOfferedAsync(
                    channel,
                    offer,
                    downloadFolder,
                    channel.RemoteId,
                    accept: null,
                    _transferHistory,
                    progress: null,
                    DateTimeOffset.UtcNow,
                    deadline.Token,
                    partials,
                    canReceive: () => _peers.TryGet(channel.RemoteId, out var current)
                        && current?.Authorizations.FileReceive == true && accept(offer)).ConfigureAwait(false);

                ConnectLog.Info($"Connect: transferência de '{offer.FileName}': {result.Outcome} ({result.Bytes} bytes)"
                                + (result.LocalPath is null ? "." : " em " + result.LocalPath + "."));

                try
                {
                    SafeRaise(TransferCompleted, result);
                }
                catch (Exception ex)
                {
                    ConnectLog.Error("Connect: handler de transferência lançou.", ex);
                }
            }
            finally
            {
                lock (_gate) _activeDownloads.Remove(key);
            }
        }
        finally { _fileDownloads.Release(); }
    }

    private static async Task TrySendAsync(ConnectSession channel, string kind, string? payload, CancellationToken token)
    {
        try
        {
            await channel.SendAsync(kind, payload, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            // O fechamento do canal já comunica a recusa.
        }
    }

    private void RaiseChanged() => SafeRaise(Changed);

    private static void SafeRaise(Action? handler)
    {
        if (handler is null) return;
        foreach (Action subscriber in handler.GetInvocationList().Cast<Action>())
        {
            try { subscriber(); }
            catch (Exception ex) { ConnectLog.Error("Connect event handler failed.", ex); }
        }
    }

    private static void SafeRaise<T>(Action<T>? handler, T argument)
    {
        if (handler is null) return;
        foreach (Action<T> subscriber in handler.GetInvocationList().Cast<Action<T>>())
        {
            try { subscriber(argument); }
            catch (Exception ex) { ConnectLog.Error("Connect event handler failed.", ex); }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Stop();
        _clipboardWatcher?.Dispose();
        _clipboardInbox.Dispose();
        _clipboardOutbox.Dispose();
        _clipImages.Dispose();
        _clipboard?.Dispose();
        _pauseMonitor?.Dispose();
        try { _stop.Dispose(); } catch (ObjectDisposedException) { /* já descartado */ }

        try { _acceptLoop?.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { /* fim */ }
    }
}
