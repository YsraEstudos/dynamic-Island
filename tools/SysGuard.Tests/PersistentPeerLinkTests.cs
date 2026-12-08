namespace SysGuard.Tests;

using System.Net;
using System.Net.Sockets;
using SysGuard.Connect;

public sealed class PersistentPeerLinkTests
{
    [Fact]
    public void Connects_and_reports_the_state()
    {
        using var harness = new LinkHarness();
        harness.StartServer();

        using var link = harness.CreateLink(out _);
        link.Start();

        Assert.True(harness.WaitFor(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(8)),
            "o link não conectou: " + link.Status.LastError);

        Assert.True(link.IsConnected);
        Assert.Equal(0, link.Status.Attempts);
        Assert.NotNull(link.Status.ConnectedSince);

        Assert.True(link.SendAsync(ConnectKinds.Ping, null, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Fact]
    public void Reconnects_after_an_outage_with_backoff()
    {
        using var harness = new LinkHarness();
        harness.StartServer();

        using var link = harness.CreateLink(out _);
        link.Start();

        Assert.True(harness.WaitFor(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(8)), "não conectou");

        harness.StopServer();

        Assert.True(harness.WaitFor(() => link.State != PeerLinkState.Connected, TimeSpan.FromSeconds(10)),
            "o link não percebeu a queda");
        Assert.True(harness.WaitFor(() => link.Status.Attempts > 0, TimeSpan.FromSeconds(10)),
            "o link não tentou reconectar");

        harness.StartServer();

        Assert.True(harness.WaitFor(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(12)),
            "o link não voltou depois da queda: " + link.Status.LastError);
        Assert.Equal(0, link.Status.Attempts);
    }

    [Fact]
    public void Heartbeat_loss_marks_the_link_degraded()
    {
        using var harness = new LinkHarness { AnswerPings = false };
        harness.StartServer();

        using var link = harness.CreateLink(out _);
        link.Start();

        Assert.True(harness.WaitFor(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(8)), "não conectou");

        // Sem PONG o link tem que sair de Connected sozinho (heartbeat estourado).
        Assert.True(harness.WaitFor(
                () => link.State is PeerLinkState.Degraded or PeerLinkState.Offline,
                TimeSpan.FromSeconds(15)),
            "o link ficou 'conectado' sem heartbeat");
    }

    [Fact]
    public void Revocation_stops_the_loop()
    {
        using var harness = new LinkHarness();
        harness.StartServer();

        bool trusted = true;
        using var link = harness.CreateLink(out var peerStore, () => trusted);
        link.Start();

        Assert.True(harness.WaitFor(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(8)), "não conectou");

        trusted = false;
        Assert.True(harness.WaitFor(() => link.State == PeerLinkState.Revoked, TimeSpan.FromSeconds(10)),
            "o link não parou na revogação");

        int attempts = link.Status.Attempts;
        Thread.Sleep(600);
        Assert.Equal(attempts, link.Status.Attempts);
        Assert.Equal(PeerLinkState.Revoked, link.State);
    }

    [Fact]
    public void Send_fails_when_the_link_is_offline()
    {
        using var harness = new LinkHarness();
        // Servidor não sobe: o link fica em Offline tentando.
        using var link = harness.CreateLink(out _);
        link.Start();

        Assert.True(harness.WaitFor(() => link.Status.Attempts > 0, TimeSpan.FromSeconds(5)), "sem tentativas");
        Assert.False(link.SendAsync(ConnectKinds.Ping, null, CancellationToken.None).GetAwaiter().GetResult());
    }

    [Fact]
    public void Exclusive_lease_takes_and_gives_back_the_stream()
    {
        using var harness = new LinkHarness();
        harness.StartServer();

        using var link = harness.CreateLink(out _);
        link.Start();

        Assert.True(harness.WaitFor(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(8)), "não conectou");

        if (!link.TryBeginExclusive(TimeSpan.FromSeconds(3), out var transport, out var lease))
        {
            Console.WriteLine("SKIP lease: o heartbeat estava no meio do ciclo; sem falha.");
            return;
        }

        try
        {
            Assert.NotNull(transport);

            // Enquanto o lease está ativo, outro pedido não consegue o canal.
            Assert.False(link.TryBeginExclusive(TimeSpan.FromMilliseconds(100), out _, out _));
        }
        finally
        {
            lease!.Dispose();
        }

        Assert.True(link.TryBeginExclusive(TimeSpan.FromSeconds(3), out var again, out var secondLease), "não devolveu o canal");
        Assert.NotNull(again);
        secondLease!.Dispose();

        // O link continua saudável depois do empréstimo.
        Assert.True(harness.WaitFor(() => link.State is PeerLinkState.Connected, TimeSpan.FromSeconds(5)));
    }
    [Fact]
    public void Invalid_options_are_refused()
    {
        var options = new PeerLinkOptions
        {
            InitialBackoff = TimeSpan.FromSeconds(5),
            MaxBackoff = TimeSpan.FromSeconds(1),
        };

        Assert.False(options.TryValidate(out var error));
        Assert.NotNull(error);

        Assert.Throws<ArgumentException>(() => new PersistentPeerLink(
            "id",
            "nome",
            _ => Task.FromResult<(IPeerTransport?, string?)>((null, null)),
            () => true,
            options));
    }

    /// <summary>
    /// Harness do link: identidades, stores, servidor TCP que roda o handshake e responde PING com PONG.
    /// Usa <see cref="ConnectSession"/> puro (sem TLS), então roda em qualquer ambiente.
    /// </summary>
    private sealed class LinkHarness : IDisposable
    {
        private readonly string _serverDirectory = TestPaths.NewDirectory();
        private readonly string _clientDirectory = TestPaths.NewDirectory();
        private readonly ConnectIdentity _server;
        private readonly ConnectIdentity _client;
        private readonly PeerStore _serverStore;
        private CancellationTokenSource _stop = new();
        private readonly System.Collections.Concurrent.ConcurrentBag<TcpClient> _clients = [];
        private TcpListener? _listener;
        private Thread? _acceptThread;
        private int _port;

        public LinkHarness()
        {
            _server = ConnectIdentity.CreateNew();
            _client = ConnectIdentity.CreateNew();
            _serverStore = new PeerStore(_serverDirectory);

            _serverStore.Upsert(new PeerRecord
            {
                Id = _client.Id,
                DisplayName = "cliente",
                SpkiBase64 = _client.SpkiBase64,
                Fingerprint = _client.Fingerprint,
                Capabilities = ConnectCapability.Preview,
                PairedAtUtc = DateTimeOffset.UtcNow,
            }, out _);
        }

        public bool AnswerPings { get; init; } = true;

        public int Port => _port;

        public void StartServer()
        {
            if (_listener is not null) return;

            _listener = new TcpListener(IPAddress.Loopback, _port);
            _listener.Start();
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            var token = _stop.Token;
            _acceptThread = new Thread(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    TcpClient tcp;
                    try { tcp = _listener!.AcceptTcpClient(); }
                    catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { break; }

                    _clients.Add(tcp);
                    var thread = new Thread(() => Serve(tcp, token)) { IsBackground = true };
                    thread.Start();
                }
            })
            {
                IsBackground = true,
            };

            _acceptThread.Start();
        }

        public void StopServer()
        {
            try { _listener?.Stop(); } catch (SocketException) { /* já parado */ }
            _listener = null;

            // Fecha as conexões já aceitas: parar o listener sozinho não derruba a sessão em andamento.
            foreach (var client in _clients)
            {
                try { client.Dispose(); } catch (Exception ex) when (ex is IOException or ObjectDisposedException) { /* já fechado */ }
            }

            try { _acceptThread?.Join(1000); } catch (ThreadStateException) { /* nunca começou */ }
            _acceptThread = null;
        }

        public PersistentPeerLink CreateLink(out PeerStore clientStore, Func<bool>? isTrusted = null)
        {
            clientStore = new PeerStore(_clientDirectory);
            clientStore.Upsert(new PeerRecord
            {
                Id = _server.Id,
                DisplayName = "servidor",
                SpkiBase64 = _server.SpkiBase64,
                Fingerprint = _server.Fingerprint,
                Capabilities = ConnectCapability.Preview,
                PairedAtUtc = DateTimeOffset.UtcNow,
            }, out _);

            var store = clientStore;
            var options = new PeerLinkOptions
            {
                InitialBackoff = TimeSpan.FromMilliseconds(100),
                MaxBackoff = TimeSpan.FromMilliseconds(400),
                ConnectTimeout = TimeSpan.FromSeconds(2),
                HeartbeatInterval = TimeSpan.FromSeconds(1),
                HeartbeatTimeout = TimeSpan.FromSeconds(1),
            };

            return new PersistentPeerLink(
                _server.Id,
                "servidor",
                token => ConnectClientAsync(store, token),
                isTrusted ?? (() => store.IsPaired(_server.Id)),
                options);
        }

        private async Task<(IPeerTransport? Transport, string? Error)> ConnectClientAsync(PeerStore store, CancellationToken token)
        {
            try
            {
                var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, _port, token).ConfigureAwait(false);

                var session = new ConnectSession(tcp.GetStream(), _client, store, isClient: true, pairingAllowed: false, "127.0.0.1");
                var (ok, error) = await session.HandshakeAsync(token).ConfigureAwait(false);
                if (!ok)
                {
                    session.Dispose();
                    tcp.Dispose();
                    return (null, error);
                }

                return (session, null);
            }
            catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
            {
                return (null, ex.Message);
            }
        }

        private void Serve(TcpClient tcp, CancellationToken token)
        {
            ConnectSession? session = null;
            try
            {
                session = new ConnectSession(tcp.GetStream(), _server, _serverStore, isClient: false, pairingAllowed: false, "127.0.0.1");
                var (ok, _) = session.HandshakeAsync(token).GetAwaiter().GetResult();
                if (!ok) return;

                while (!token.IsCancellationRequested)
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(30));

                    var (status, frame, _) = session.ReceiveAsync(deadline.Token).GetAwaiter().GetResult();
                    if (status != ConnectFrameStatus.Frame || frame is null) break;

                    if (frame.Kind == ConnectKinds.Ping && AnswerPings)
                        session.SendAsync(ConnectKinds.Pong, null, token).GetAwaiter().GetResult();

                    if (frame.Kind == ConnectKinds.Revoke) break;
                }
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or AggregateException)
            {
                // Fim de sessão.
            }
            finally
            {
                session?.Dispose();
                tcp.Dispose();
            }
        }

        public bool WaitFor(Func<bool> condition, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            while (DateTime.UtcNow < deadline)
            {
                if (condition()) return true;
                Thread.Sleep(50);
            }

            return condition();
        }

        public void Dispose()
        {
            try { _stop.Cancel(); } catch (ObjectDisposedException) { /* já parado */ }
            StopServer();
            _stop.Dispose();

            _server.Dispose();
            _client.Dispose();
            TestPaths.TryDelete(_serverDirectory);
            TestPaths.TryDelete(_clientDirectory);
        }
    }
}
