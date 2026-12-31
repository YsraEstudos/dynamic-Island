using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace SysGuard.Connect;

/// <summary>
/// Contadores da descoberta. Nenhum conteúdo sensível: números, instantes e a última mensagem de erro.
/// </summary>
internal sealed record DiscoveryStats
{
    public long Sent { get; init; }

    public long Received { get; init; }

    /// <summary>Datagramas recebidos que não passaram no codec.</summary>
    public long Invalid { get; init; }

    /// <summary>Recusados por origem não aceitável, limite de taxa ou tabela cheia.</summary>
    public long Rejected { get; init; }

    public long Oversized { get; init; }

    /// <summary>Anúncios da própria instância (o broadcast volta para quem enviou).</summary>
    public long OwnEcho { get; init; }

    public DateTimeOffset? LastSentUtc { get; init; }

    public DateTimeOffset? LastReceivedUtc { get; init; }

    public DateTimeOffset? StartedUtc { get; init; }

    public int Peers { get; init; }

    public int Sources { get; init; }

    public string? LastError { get; init; }
}

/// <summary>
/// Descoberta da prévia: um socket UDP recebe anúncios e outro laço envia o nosso para o broadcast
/// dirigido de cada interface. Não abre TLS, não conecta, não autentica e não troca conteúdo — o
/// anúncio é a única coisa que sai, e ele é recusado antes de qualquer alocação grande.
///
/// Recepção cancelável e anúncios periódicos fora da thread da interface.
/// </summary>
internal sealed class DiscoveryService : IPeerSource, IDisposable
{
    private const int InterfaceRefreshCycles = 30;
    private const long InvalidLogIntervalTicks = TimeSpan.TicksPerSecond * 5;

    private readonly DiscoveryOptions _options;
    private readonly PeerTable _peers;
    private readonly SourceRateLimiter _limiter;
    private readonly SemaphoreSlim _powerWake = new(0, 1);
    private readonly object _gate = new();

    private CancellationTokenSource? _stop;
    private Socket? _socket;
    private Task? _receiveTask;
    private Task? _announceTask;
    private IReadOnlyList<DiscoveryInterface> _interfaces = [];
    private IReadOnlyList<IPEndPoint> _targets = [];
    private IReadOnlyList<string> _filters = [];
    private bool _sendToBroadcast;
    private volatile bool _running;
    private volatile bool _suspended;
    private volatile bool _onBattery;
    private bool _disposed;

    private long _sent;
    private long _received;
    private long _invalid;
    private long _rejected;
    private long _oversized;
    private long _ownEcho;
    private long _revision;
    private long _lastSentTicks;
    private long _lastReceivedTicks;
    private long _startedTicks;
    private long _lastInvalidLogTicks;
    private string? _lastError;

    public DiscoveryService(DiscoveryOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _peers = new PeerTable(options.PresenceTtl, options.MaxPeers);
        _limiter = new SourceRateLimiter(options.MaxPacketsPerSecondPerSource);
        _filters = options.InterfaceFilters;
        _sendToBroadcast = options.SendToInterfaceBroadcast;
    }

    public DiscoveryOptions Options => _options;

    public int Port => _options.Port;

    public string DeviceName => _options.DeviceName;

    public bool IsRunning => _running;

    /// <summary>Suspends announcements while the session is locked/asleep and slows them on battery.</summary>
    public void SetPowerState(bool suspended, bool onBattery)
    {
        bool wasSuspended = _suspended;
        _suspended = suspended;
        _onBattery = onBattery;
        if (wasSuspended && !suspended && _powerWake.CurrentCount == 0)
        {
            try { _powerWake.Release(); }
            catch (SemaphoreFullException) { }
            catch (ObjectDisposedException) { }
        }
    }

    /// <summary>Revisão dos dados visíveis, incluindo a saída de pares vencidos.</summary>
    public long Revision
    {
        get
        {
            lock (_gate)
            {
                ExpirePeers(DateTimeOffset.UtcNow);
                return _revision;
            }
        }
    }

    /// <summary>Interfaces selecionadas para envio (apenas as utilizáveis).</summary>
    public IReadOnlyList<DiscoveryInterface> Interfaces
    {
        get
        {
            lock (_gate) return _interfaces;
        }
    }

    public IReadOnlyList<IPEndPoint> Targets
    {
        get
        {
            lock (_gate) return _targets;
        }
    }

    public DiscoveryStats Stats
    {
        get
        {
            int peers;
            lock (_gate)
            {
                ExpirePeers(DateTimeOffset.UtcNow);
                peers = _peers.Count;
            }

            return new DiscoveryStats
            {
                Sent = Interlocked.Read(ref _sent),
                Received = Interlocked.Read(ref _received),
                Invalid = Interlocked.Read(ref _invalid),
                Rejected = Interlocked.Read(ref _rejected),
                Oversized = Interlocked.Read(ref _oversized),
                OwnEcho = Interlocked.Read(ref _ownEcho),
                LastSentUtc = FromTicks(Interlocked.Read(ref _lastSentTicks)),
                LastReceivedUtc = FromTicks(Interlocked.Read(ref _lastReceivedTicks)),
                StartedUtc = FromTicks(Interlocked.Read(ref _startedTicks)),
                Peers = peers,
                Sources = _limiter.SourceCount,
                LastError = _lastError,
            };
        }
    }

    /// <summary>Abre o socket e começa a anunciar. Falha devolve a mensagem em vez de lançar.</summary>
    public bool Start(out string? error)
    {
        error = null;
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_running) return true;

        if (!_options.TryValidate(out error)) return false;

        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            // ReuseAddress permite duas instâncias na mesma máquina (diagnóstico e selftest).
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.EnableBroadcast = true;
            socket.Bind(new IPEndPoint(IPAddress.Any, _options.Port));
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            socket?.Dispose();
            error = "não foi possível abrir UDP " + _options.Port + ": " + ex.Message;
            RecordError(error);
            return false;
        }

        lock (_gate)
        {
            _interfaces = SelectInterfaces(_filters);
            _targets = BuildTargets();
        }

        if (_targets.Count == 0)
            ConnectLog.Warn("Connect: nenhuma interface utilizável para anunciar; a descoberta só vai receber.");

        var stop = new CancellationTokenSource();
        _stop = stop;
        _socket = socket;
        Interlocked.Exchange(ref _startedTicks, DateTimeOffset.UtcNow.UtcTicks);
        _running = true;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        var token = stop.Token;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(socket, token));
        _announceTask = Task.Run(() => AnnounceLoopAsync(socket, token));

        ConnectLog.Info($"Connect: descoberta iniciada em UDP {_options.Port} como '{_options.DeviceName}'"
                        + $" (instância {_options.InstanceId:N}), {_targets.Count} destino(s): "
                        + string.Join(", ", _targets.Select(endpoint => endpoint.ToString())));
        return true;
    }

    /// <summary>Para as threads e fecha o socket. Seguro chamar mais de uma vez.</summary>
    public void Stop()
    {
        if (!_running) return;
        _running = false;
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;

        try { _stop?.Cancel(); } catch (ObjectDisposedException) { /* já parado */ }
        try { _socket?.Close(); } catch (ObjectDisposedException) { /* já fechado */ }

        DiscoveryTasks.Join(_receiveTask, _announceTask, _stop!);
        _receiveTask = null;
        _announceTask = null;
        _stop = null;

        _socket?.Dispose();
        _socket = null;

        ConnectLog.Info("Connect: descoberta parada.");
    }

    /// <summary>
    /// Troca a seleção de interfaces sem parar a descoberta (a lista de pares é preservada). Sem
    /// interface marcada o serviço só escuta: melhor não anunciar do que anunciar na rede errada.
    /// </summary>
    public void UpdateSelection(IReadOnlyList<string> filters, bool sendToBroadcast)
    {
        ArgumentNullException.ThrowIfNull(filters);

        lock (_gate)
        {
            _filters = filters.ToList();
            _sendToBroadcast = sendToBroadcast;
            _interfaces = SelectInterfaces(_filters);
            _targets = BuildTargets();
        }

        ConnectLog.Info("Connect: seleção de interfaces atualizada: "
                        + (Interfaces.Count == 0 ? "nenhuma" : string.Join(", ", Interfaces.Select(item => item.Cidr)))
                        + (sendToBroadcast ? "; envio ligado." : "; só escutando."));
    }

    public IReadOnlyList<PeerSnapshot> SnapshotPeers()
    {
        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            ExpirePeers(now);
            return _peers.Snapshot(now);
        }
    }

    private void ExpirePeers(DateTimeOffset now)
    {
        int expired = _peers.Prune(now);
        if (expired == 0) return;
        _revision++;
        ConnectLog.Info($"Connect: {expired} par(es) expiraram no broadcast.");
    }

    public void ClearPeers()
    {
        lock (_gate)
        {
            _peers.Clear();
            _revision++;
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken token)
    {
        var buffer = new byte[DiscoveryCodec.MaxDatagramBytes + 1];
        while (!token.IsCancellationRequested)
        {
            try
            {
                EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
                var packet = await socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, remote, token)
                    .ConfigureAwait(false);
                int read = packet.ReceivedBytes;
                remote = packet.RemoteEndPoint;
                if (read <= 0) continue;

                Interlocked.Increment(ref _received);
                if (read > DiscoveryCodec.MaxDatagramBytes)
                {
                    Interlocked.Increment(ref _oversized);
                    LogInvalid("datagrama de " + ((IPEndPoint)remote).Address + " maior que o teto (" + read + " bytes)");
                    continue;
                }

                HandleDatagram(buffer.AsSpan(0, read), (IPEndPoint)remote);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
            {
                Interlocked.Increment(ref _received);
                Interlocked.Increment(ref _oversized);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested) break;
                RecordError("recepção: " + ex.Message);
                await Task.Delay(200, token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (token.IsCancellationRequested) break;
                RecordError("recepção inesperada: " + ex.Message);
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
    }

    private void HandleDatagram(ReadOnlySpan<byte> datagram, IPEndPoint source)
    {
        if (!DiscoveryCodec.TryDecode(datagram, out var announcement, out var decodeError) || announcement is null)
        {
            Interlocked.Increment(ref _invalid);
            LogInvalid("anúncio inválido de " + source.Address + ": " + decodeError);
            return;
        }

        if (announcement.InstanceId == _options.InstanceId)
        {
            // O broadcast volta para a própria máquina; não é par, é eco.
            Interlocked.Increment(ref _ownEcho);
            return;
        }

        if (!DiscoveryNet.IsAcceptableSource(source.Address, _options.AllowLoopback))
        {
            Interlocked.Increment(ref _rejected);
            LogInvalid("origem fora da rede privada: " + source.Address);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (!_limiter.TryAcquire(source.Address, now))
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        PeerUpdateResult result;
        lock (_gate)
        {
            now = DateTimeOffset.UtcNow;
            ExpirePeers(now);
            result = _peers.Update(announcement, source, now);
            if (result is PeerUpdateResult.Added or PeerUpdateResult.Updated) _revision++;
        }

        if (result == PeerUpdateResult.RejectedCapacity)
        {
            Interlocked.Increment(ref _rejected);
            return;
        }

        Interlocked.Exchange(ref _lastReceivedTicks, now.UtcTicks);
        if (result == PeerUpdateResult.Refreshed) return;
        ConnectLog.Info((result == PeerUpdateResult.Added ? "Connect: par visto" : "Connect: par atualizado")
                        + $" '{announcement.Name}' em {source.Address}:{source.Port} (app {announcement.AppVersion}, "
                        + $"capacidades: {ConnectCapabilities.Describe(announcement.Capabilities)}).");
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs args)
    {
        if (_running) RefreshInterfaces();
    }

    private async Task AnnounceLoopAsync(Socket socket, CancellationToken token)
    {
        int cycles = 0;
        while (!token.IsCancellationRequested)
        {
            if (_suspended)
            {
                try { await _powerWake.WaitAsync(token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                continue;
            }

            SendAnnouncement(socket);
            if (++cycles % InterfaceRefreshCycles == 0) RefreshInterfaces();
            var baseInterval = _onBattery ? TimeSpan.FromTicks(_options.AnnounceInterval.Ticks * 2) : _options.AnnounceInterval;
            var delay = Jitter(baseInterval);
            try { await _powerWake.WaitAsync(delay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
    }

    private void SendAnnouncement(Socket socket)
    {
        var announcement = new DiscoveryAnnouncement
        {
            InstanceId = _options.InstanceId,
            Name = _options.DeviceName,
            AppMajor = _options.AppMajor,
            AppMinor = _options.AppMinor,
            ServicePort = _options.ServicePort,
            Capabilities = _options.Capabilities,
            Os = DiscoveryOs.Windows,
        };

        if (!DiscoveryCodec.TryEncode(announcement, out var datagram, out var encodeError) || datagram is null)
        {
            RecordError("anúncio não pôde ser montado: " + encodeError);
            return;
        }

        IReadOnlyList<IPEndPoint> targets;
        lock (_gate) targets = _targets;

        int sent = 0;
        foreach (var target in targets)
        {
            try
            {
                socket.SendTo(datagram, target);
                sent++;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                RecordError("envio para " + target + ": " + ex.Message);
                if (ex is ObjectDisposedException) return;
            }
        }

        if (sent == 0) return;

        Interlocked.Add(ref _sent, sent);
        Interlocked.Exchange(ref _lastSentTicks, DateTimeOffset.UtcNow.UtcTicks);
    }

    /// <summary>Reenumerar detecta troca de IP/NIC sem reiniciar o socket (a prévia não rebinda).</summary>
    private void RefreshInterfaces()
    {
        IReadOnlyList<IPEndPoint> before;
        lock (_gate) before = _targets;

        IReadOnlyList<IPEndPoint> after;
        lock (_gate)
        {
            _interfaces = SelectInterfaces(_filters);
            _targets = BuildTargets();
            after = _targets;
        }

        if (!before.SequenceEqual(after))
            ConnectLog.Info("Connect: interfaces mudaram; novos destinos: "
                            + (after.Count == 0 ? "nenhum" : string.Join(", ", after.Select(endpoint => endpoint.ToString()))));
    }

    private IReadOnlyList<IPEndPoint> BuildTargets()
    {
        var targets = new List<IPEndPoint>();

        if (_sendToBroadcast)
        {
            foreach (var item in _interfaces.Where(item => item.IsUsable))
                Add(new IPEndPoint(item.Broadcast, _options.Port));
        }

        foreach (var extra in _options.ExtraTargets) Add(extra);

        return targets.OrderBy(endpoint => endpoint.ToString(), StringComparer.Ordinal).ToList();

        void Add(IPEndPoint endpoint)
        {
            if (!targets.Contains(endpoint)) targets.Add(endpoint);
        }
    }

    private static IReadOnlyList<DiscoveryInterface> SelectInterfaces(IReadOnlyList<string> filters)
    {
        var usable = DiscoveryNet.EnumerateInterfaces().Where(item => item.IsUsable).ToList();
        if (filters.Count == 0) return usable;

        // Um filtro que não casa com nada não deve virar "todas": melhor não anunciar do que
        // anunciar na rede errada.
        return usable.Where(item => filters.Any(item.Matches)).ToList();
    }

    private static TimeSpan Jitter(TimeSpan interval)
    {
        double factor = 0.8 + (Random.Shared.NextDouble() * 0.4);
        return TimeSpan.FromMilliseconds(Math.Max(500, interval.TotalMilliseconds * factor));
    }

    private void LogInvalid(string message)
    {
        long now = DateTimeOffset.UtcNow.UtcTicks;
        long previous = Interlocked.Read(ref _lastInvalidLogTicks);
        if (now - previous < InvalidLogIntervalTicks) return;
        if (Interlocked.CompareExchange(ref _lastInvalidLogTicks, now, previous) != previous) return;

        ConnectLog.Warn("Connect: " + message);
    }

    private void RecordError(string message)
    {
        _lastError = message;
        ConnectLog.Warn("Connect: " + message);
    }

    private static DateTimeOffset? FromTicks(long ticks) =>
        ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Stop();
        _powerWake.Dispose();
    }
}
