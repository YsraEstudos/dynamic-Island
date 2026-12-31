using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace SysGuard.Connect;

/// <summary>Fonte de pares descobertos: broadcast da prévia (Fase 0) ou DNS-SD (produção).</summary>
internal interface IPeerSource : IDisposable
{
    bool Start(out string? error);

    long Revision { get; }

    IReadOnlyList<PeerSnapshot> SnapshotPeers();
}

/// <summary>
/// Descoberta DNS-SD (mDNS) do Connect: publica <c>_guardion-connect._tcp.local.</c> com PTR, SRV, TXT
/// e A, responde a consultas e mantém a presença com a mesma expiração da prévia. Continua sendo
/// descoberta <b>não autenticada</b>: o ID no TXT é só uma dica para a tela; quem autentica é o
/// handshake com pareamento.
/// </summary>
internal sealed class MdnsDiscovery : IPeerSource
{
    public const string ServiceType = "_guardion-connect._tcp.local.";
    public static readonly IPAddress MulticastGroup = IPAddress.Parse("224.0.0.251");

    private const int QueryEveryCycles = 6;
    private const uint RecordTtlSeconds = 120;

    private readonly DiscoveryOptions _options;
    private readonly string _instanceName;
    private readonly string _hostName;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _peers = new(StringComparer.OrdinalIgnoreCase);
    private readonly SourceRateLimiter _limiter;
    private readonly SemaphoreSlim _powerWake = new(0, 1);
    private CancellationTokenSource? _stop;
    private volatile bool _suspended;
    private volatile bool _onBattery;

    private Socket? _socket;
    private Task? _receiveTask;
    private Task? _announceTask;
    private long _revision;
    private long _received;
    private long _invalid;
    private long _sent;
    private long _accepted;
    private long _applied;
    private string? _lastError;
    private DateTimeOffset _lastAnswer = DateTimeOffset.MinValue;
    private volatile bool _running;

    public MdnsDiscovery(DiscoveryOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _limiter = new SourceRateLimiter(options.MaxPacketsPerSecondPerSource);
        _instanceName = BuildInstanceName(options.DeviceName);
        _hostName = BuildHostName();
    }

    public string InstanceName => _instanceName;

    public int Port => _options.Port;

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

    private void ExpirePeers(DateTimeOffset now)
    {
        int expired = 0;
        foreach (var (key, entry) in _peers)
        {
            if (now - entry.LastSeen <= _options.PresenceTtl) continue;
            if (_peers.Remove(key) && entry.IsVisible) expired++;
        }
        if (expired == 0) return;
        _revision++;
        ConnectLog.Info($"Connect: {expired} par(es) expiraram no DNS-SD.");
    }

    public long Received => Interlocked.Read(ref _received);

    public long Invalid => Interlocked.Read(ref _invalid);

    public long Sent => Interlocked.Read(ref _sent);

    /// <summary>Datagramas que passaram pelos filtros de origem e de taxa.</summary>
    public long Accepted => Interlocked.Read(ref _accepted);

    /// <summary>Registros aplicados na tabela de presença.</summary>
    public long Applied => Interlocked.Read(ref _applied);

    public string? LastError => _lastError;

    public bool Start(out string? error)
    {
        error = null;
        if (_running) return true;

        if (!_options.TryValidate(out error)) return false;

        Socket? socket = null;
        try
        {
            socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            socket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastLoopback, true);
            socket.Bind(new IPEndPoint(IPAddress.Any, _options.Port));
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            socket?.Dispose();
            error = "não foi possível abrir UDP " + _options.Port + " para mDNS: " + ex.Message;
            _lastError = error;
            ConnectLog.Warn("Connect: " + error);
            return false;
        }

        // Entra no grupo em cada interface utilizável; sem nenhuma, o socket só não recebe multicast.
        int joined = 0;
        foreach (var item in DiscoveryNet.EnumerateInterfaces().Where(item => item.IsUsable))
        {
            try
            {
                socket.SetSocketOption(
                    SocketOptionLevel.IP,
                    SocketOptionName.AddMembership,
                    new MulticastOption(MulticastGroup, item.Address));
                joined++;
            }
            catch (Exception ex) when (ex is SocketException or InvalidOperationException or System.Net.NetworkInformation.NetworkInformationException)
            {
                ConnectLog.Warn("Connect: mDNS não entrou no grupo em " + item.Name + ": " + ex.Message);
            }
        }

        if (joined == 0) ConnectLog.Warn("Connect: mDNS sem interface para o grupo multicast; só envio.");

        _socket = socket;
        _running = true;
        var stop = new CancellationTokenSource();
        _stop = stop;
        var token = stop.Token;
        _receiveTask = Task.Run(() => ReceiveLoopAsync(socket, token));
        _announceTask = Task.Run(() => AnnounceLoopAsync(socket, token));

        ConnectLog.Info($"Connect: DNS-SD ativo em {MulticastGroup}:{_options.Port} como '{_instanceName}'"
                        + $", serviço {_options.ServicePort}, {joined} interface(s).");
        return true;
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;

        try { _stop?.Cancel(); } catch (ObjectDisposedException) { /* já parado */ }
        try { _socket?.Close(); } catch (ObjectDisposedException) { /* já fechado */ }

        DiscoveryTasks.Join(_receiveTask, _announceTask, _stop!);
        _receiveTask = null;
        _announceTask = null;
        _stop = null;

        _socket?.Dispose();
        _socket = null;
        ConnectLog.Info("Connect: DNS-SD parado.");
    }

    public IReadOnlyList<PeerSnapshot> SnapshotPeers()
    {
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            ExpirePeers(now);
            return _peers.Values
                .Where(entry => entry.IsVisible)
                .OrderByDescending(entry => entry.LastSeen)
                .ThenBy(entry => entry.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(entry => new PeerSnapshot
                {
                    InstanceId = entry.Key,
                    Name = entry.DisplayName,
                    Address = entry.Address!,
                    Port = entry.Port,
                    ServicePort = (ushort)Math.Clamp(entry.Port, 0, 65535),
                    PublicId = entry.PublicId,
                    AppVersion = entry.AppVersion.Length > 0 ? entry.AppVersion : "?",
                    Capabilities = entry.Capabilities,
                    Os = entry.Os,
                    FirstSeenUtc = entry.FirstSeen,
                    LastSeenUtc = entry.LastSeen,
                    AnnounceCount = entry.AnnounceCount,
                })
                .ToList();
        }
    }

    private async Task ReceiveLoopAsync(Socket socket, CancellationToken token)
    {
        var buffer = new byte[MdnsCodec.MaxDatagramBytes];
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
                var source = (IPEndPoint)remote;

                if (!DiscoveryNet.IsAcceptableSource(source.Address, _options.AllowLoopback))
                {
                    _limiter.TryAcquire(source.Address, DateTimeOffset.UtcNow);
                    continue;
                }

                if (!_limiter.TryAcquire(source.Address, DateTimeOffset.UtcNow)) continue;
                Interlocked.Increment(ref _accepted);

                if (!MdnsCodec.TryDecode(buffer.AsSpan(0, read), out var message, out var decodeError) || message is null)
                {
                    Interlocked.Increment(ref _invalid);
                    ConnectLog.Warn("Connect: mDNS inválido de " + source.Address + ": " + decodeError);
                    continue;
                }

                HandleMessage(message, source);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize)
            {
                Interlocked.Increment(ref _received);
                Interlocked.Increment(ref _invalid);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                if (token.IsCancellationRequested) break;
                _lastError = "mDNS recepção: " + ex.Message;
                await Task.Delay(200, token).ConfigureAwait(false);
            }
        }
    }

    private void HandleMessage(MdnsMessage message, IPEndPoint source)
    {
        if (!message.IsResponse)
        {
            // Consulta de alguém procurando o serviço: responde (limitado) para acelerar a descoberta.
            bool asksForUs = message.Questions.Any(question =>
                question.Type is MdnsRecordType.Ptr or MdnsRecordType.Any
                && question.Name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase));

            if (asksForUs && DateTimeOffset.UtcNow - _lastAnswer > TimeSpan.FromMilliseconds(500))
            {
                _lastAnswer = DateTimeOffset.UtcNow;
                SendAnnouncement();
            }

            return;
        }

        lock (_gate)
        {
            var now = DateTimeOffset.UtcNow;
            ExpirePeers(now);
            bool applied = false;
            foreach (var record in message.Answers) applied |= ApplyRecord(record, source, now);
            if (applied) Interlocked.Increment(ref _applied);
        }
    }

    private bool ApplyRecord(MdnsRecord record, IPEndPoint source, DateTimeOffset now)
    {
        string name = record.Name;

        if (record.Type == MdnsRecordType.Ptr && name.Equals(ServiceType, StringComparison.OrdinalIgnoreCase)
            && record.Data is MdnsPointerData pointer)
        {
            string instanceKey = ServiceTypeOf(pointer.Target);
            if (instanceKey.Length == 0) return false;
            if (instanceKey.Equals(_instanceName, StringComparison.OrdinalIgnoreCase)) return false;

            var key = DeterministicKey(instanceKey);
            if (!_peers.ContainsKey(key.ToString("N")) && _peers.Count >= _options.MaxPeers) return false;
            var entry = GetOrCreate(key, pointer.Target);
            entry.LastSeen = now;
            entry.Instance = pointer.Target.TrimEnd('.');

            return true;
        }

        if (record.Type == MdnsRecordType.A && record.Data is MdnsAddressData address)
        {
            string host = name.TrimEnd('.');
            var entry = _peers.Values.FirstOrDefault(candidate =>
                candidate.Host.Equals(host, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return false;

            if (entry.IsVisible && !Equals(entry.Address, address.Address)) _revision++;
            entry.Address = address.Address;
            entry.LastSeen = now;
            return true;
        }

        if (record.Type is MdnsRecordType.Srv or MdnsRecordType.Txt)
        {
            string instanceKey = ServiceTypeOf(name);
            if (instanceKey.Length == 0) return false;
            if (instanceKey.Equals(_instanceName, StringComparison.OrdinalIgnoreCase)) return false;

            var key = DeterministicKey(instanceKey);
            if (!_peers.ContainsKey(key.ToString("N")) && _peers.Count >= _options.MaxPeers) return false;
            var entry = GetOrCreate(key, instanceKey);
            entry.LastSeen = now;
            entry.AnnounceCount++;
            bool wasVisible = entry.IsVisible;
            var previous = entry.VisibleFields;

            switch (record.Data)
            {
                case MdnsServiceData service:
                    entry.Port = service.Port;
                    entry.Host = service.Target.TrimEnd('.');
                    break;

                case MdnsTextData text:
                    ApplyText(entry, text);
                    break;
            }

            entry.Address ??= source.Address;
            if ((wasVisible || entry.IsVisible) && !previous.Equals(entry.VisibleFields))
            {
                _revision++;
                ConnectLog.Info(wasVisible ? "Connect: dados de par DNS-SD mudaram." : "Connect: par DNS-SD descoberto.");
            }

            return true;
        }

        return false;
    }

    private static void ApplyText(Entry entry, MdnsTextData text)
    {
        foreach (var value in text.Values)
        {
            int separator = value.IndexOf('=');
            if (separator <= 0) continue;

            string key = value[..separator];
            string content = value[(separator + 1)..];

            switch (key)
            {
                case "name" when content.Length > 0:
                    entry.DisplayName = ConnectSession.SanitizeName(content);
                    break;

                case "app":
                    entry.AppVersion = content.Length <= 16 ? content : content[..16];
                    break;

                case "os":
                    entry.Os = content switch
                    {
                        "windows" => DiscoveryOs.Windows,
                        "android" => DiscoveryOs.Android,
                        "linux" => DiscoveryOs.Linux,
                        _ => DiscoveryOs.Unknown,
                    };
                    break;

                case "cap" when ushort.TryParse(content, out ushort mask):
                    entry.Capabilities = (ConnectCapability)mask;
                    break;

                case "id" when content.Length == 64 && content.All(IsHex):
                    entry.PublicId = content.ToLowerInvariant();
                    break;
            }
        }
    }

    private static bool IsHex(char character) =>
        character is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F';

    private Entry GetOrCreate(Guid key, string instance)
    {
        if (_peers.TryGetValue(key.ToString("N"), out var existing)) return existing;

        var entry = new Entry
        {
            Key = key,
            Instance = instance,
            DisplayName = InstanceToDisplayName(instance),
            FirstSeen = DateTimeOffset.UtcNow,
            LastSeen = DateTimeOffset.UtcNow,
        };

        _peers[key.ToString("N")] = entry;
        return entry;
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
            if (cycles == 0 || cycles % QueryEveryCycles == 0) SendQuery();
            cycles++;

            double baseMs = _onBattery ? _options.AnnounceInterval.TotalMilliseconds * 2.0 : _options.AnnounceInterval.TotalMilliseconds;
            double factor = 0.8 + Random.Shared.NextDouble() * 0.4;
            var delay = TimeSpan.FromMilliseconds(Math.Max(700, baseMs * factor));
            try { await _powerWake.WaitAsync(delay, token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
        }
    }

    private void SendAnnouncement(Socket? socket = null)
    {
        socket ??= _socket;
        if (socket is null) return;

        try
        {
            var records = BuildRecords();
            var packet = MdnsCodec.EncodeResponse(records);
            socket.SendTo(packet, new IPEndPoint(MulticastGroup, _options.Port));
            Interlocked.Increment(ref _sent);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
            _lastError = "mDNS anúncio: " + ex.Message;
        }
    }

    private void SendQuery()
    {
        var socket = _socket;
        if (socket is null) return;

        try
        {
            var packet = MdnsCodec.EncodeQuestion(ServiceType);
            socket.SendTo(packet, new IPEndPoint(MulticastGroup, _options.Port));
            Interlocked.Increment(ref _sent);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException or ArgumentException)
        {
            _lastError = "mDNS consulta: " + ex.Message;
        }
    }

    private string InstanceFqdn => _instanceName + "." + ServiceType;

    private List<MdnsRecord> BuildRecords()
    {
        var instance = InstanceFqdn;
        var host = _hostName + ".local.";
        var address = PrimaryAddress();

        var text = new List<string>(6)
        {
            "v=1",
            "name=" + ConnectSession.SanitizeName(_options.DeviceName),
            "app=" + _options.AppMajor + "." + _options.AppMinor,
            "os=windows",
            "cap=" + (int)_options.Capabilities,
        };

        if (_options.PublicId.Length == 64 && _options.PublicId.All(IsHex)) text.Add("id=" + _options.PublicId.ToLowerInvariant());

        var records = new List<MdnsRecord>(4)
        {
            new(ServiceType, MdnsRecordType.Ptr, RecordTtlSeconds, new MdnsPointerData(instance)),
            new(instance, MdnsRecordType.Srv, RecordTtlSeconds, new MdnsServiceData(0, 0, _options.ServicePort, host)),
            new(instance, MdnsRecordType.Txt, RecordTtlSeconds, new MdnsTextData(text)),
        };

        if (address is not null)
            records.Add(new MdnsRecord(host, MdnsRecordType.A, RecordTtlSeconds, new MdnsAddressData(address)));

        return records;
    }

    private IPAddress? PrimaryAddress() =>
        DiscoveryNet.EnumerateInterfaces().FirstOrDefault(item => item.IsUsable)?.Address;

    private static string BuildInstanceName(string deviceName)
    {
        var builder = new StringBuilder(40);
        foreach (char character in ConnectSession.SanitizeName(deviceName))
        {
            if (character is '.' or '\\' or '/') continue;
            builder.Append(character);
            if (builder.Length >= 40) break;
        }

        var name = builder.ToString().Trim();
        return name.Length == 0 ? "guardion-device" : name;
    }

    private string BuildHostName()
    {
        var builder = new StringBuilder(40);
        foreach (char character in (Environment.MachineName ?? "guardion").ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character) || character == '-') builder.Append(character);
            if (builder.Length >= 40) break;
        }

        return builder.Length == 0 ? "guardion" : builder.ToString();
    }

    /// <summary>Trecho do nome que identifica a instância: PTR→instância, SRV/TXT/A são da instância/host.</summary>
    private static string ServiceTypeOf(string recordName)
    {
        var name = recordName.TrimEnd('.');
        int index = name.IndexOf(ServiceType.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
        if (index <= 0) return string.Empty;

        return name[..index].TrimEnd('.');
    }

    private static string InstanceToDisplayName(string instance)
    {
        string name = instance.TrimEnd('.');
        int index = name.IndexOf(ServiceType.TrimEnd('.'), StringComparison.OrdinalIgnoreCase);
        if (index > 0) name = name[..index].TrimEnd('.');
        return name.Length == 0 ? "dispositivo" : name;
    }

    private static Guid DeterministicKey(string instance)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(instance.TrimEnd('.').ToLowerInvariant()));
        return new Guid(hash.AsSpan(0, 16));
    }

    public void Dispose()
    {
        Stop();
        _limiter.Clear();
        _powerWake.Dispose();
    }

    private sealed class Entry
    {
        public required Guid Key { get; init; }
        public required string Instance { get; set; }
        public required string DisplayName { get; set; }
        public string Host { get; set; } = string.Empty;
        public int Port { get; set; }
        public string PublicId { get; set; } = string.Empty;
        public string AppVersion { get; set; } = string.Empty;
        public ConnectCapability Capabilities { get; set; } = ConnectCapability.None;
        public DiscoveryOs Os { get; set; } = DiscoveryOs.Unknown;
        public IPAddress? Address { get; set; }
        public required DateTimeOffset FirstSeen { get; init; }
        public DateTimeOffset LastSeen { get; set; }
        public int AnnounceCount { get; set; }
        public bool IsVisible => Port > 0 && Address is not null;
        public (string Name, IPAddress? Address, int Port, string Id, string Version, ConnectCapability Capabilities, DiscoveryOs Os)
            VisibleFields => (DisplayName, Address, Port, PublicId, AppVersion, Capabilities, Os);
    }
}
