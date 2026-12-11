using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SysGuard.Connect;

/// <summary>
/// Checks do Connect usados pelo <c>--selftest</c> do exe publicado e por <c>--connect-preview
/// --selftest</c>. Cobrem o que pode ser verificado sem dois computadores: codec (ida e volta e
/// recusas), aritmética de sub-rede, tabela de presença, limite por origem, preferências em HKCU,
/// diagnóstico JSON e um socket UDP real em loopback com dois pares.
/// </summary>
internal static class ConnectSelfTest
{
    public static void RunChecks(Action<string, Func<bool>> check)
    {
        ArgumentNullException.ThrowIfNull(check);

        try
        {
            check("Connect: codec do anúncio (ida e volta)", CodecRoundTrip);
            check("Connect: codec recusa datagramas inválidos", CodecRejectsInvalid);
            check("Connect: sub-rede e broadcast dirigido", SubnetMath);
            check("Connect: endereços privados e origem aceitável", SourcePolicy);
            check("Connect: tabela de pares (TTL e teto)", PeerTableBehavior);
            check("Connect: limite de taxa por origem", RateLimiterBehavior);
            check("Connect: preferências no HKCU (chave de teste)", SettingsRoundTrip);
            check("Connect: diagnóstico em JSON", JsonShape);
            check("Connect: socket UDP em loopback (dois pares)", LoopbackDiscovery);

            // Fase 1: identidade, handshake assinado, SAS, pin e as recusas que importam.
            check("Connect: identidade (ID, assinatura e certificado)", IdentityShape);
            check("Connect: identidade persiste entre execuções", IdentityPersistence);
            check("Connect: pareamento com SAS pina os dois lados", PairingRoundTrip);
            check("Connect: assinatura falsa é recusada (MITM)", ForgedSignatureRejected);
            check("Connect: payload antes do pareamento é recusado", PayloadBeforePairingRejected);
            check("Connect: TLS com pin entre duas identidades", TlsRoundTrip);

            // Fase 1 (agente): janela de pareamento, recusa sem keystore e o fluxo completo entre dois
            // agentes quando o TLS servidor pode subir.
            check("Connect: janela de pareamento do agente", AgentPairingWindow);
            check("Connect: agente recusa escuta sem keystore", AgentRefusesWithoutKeystore);
            check("Connect: dois agentes pareiam entre si", AgentPairingRoundTrip);

            // DNS-SD: codec e anúncio virando par (sem depender de multicast, que pode estar bloqueado).
            check("Connect: DNS-SD (codec e registros)", MdnsCodecRoundTrip);
            check("Connect: anúncio DNS-SD vira par", MdnsAnnouncementBecomesPeer);

            // Link persistente: heartbeat, queda, reconexão com backoff e revogação.
            check("Connect: link com heartbeat e reconexão", LinkRoundTrip);

            // Fase 2 (base, sem injetar nada): monitores, borda, máquina de captura e mensagens de input.
            check("Connect: monitores, borda e mapeamento", DisplayGeometry);
            check("Connect: captura só suprime depois do ACK", CaptureStateMachine);
            check("Connect: liberar apenas teclas injetadas", InjectedKeys);
            check("Connect: mensagens de input (limites)", InputMessages);
            check("Connect: sessão de input (ENTER, injeção e soltura)", InputSessionRoundTrip);
            check("Connect: ganchos de input e sink (dry-run)", InputHooksDryRun);
            check("Connect: coordenador de input (borda, escape e soltura)", InputCoordinatorCheck);
            check("Connect: limpeza de início e autostart", StartupAndAutostart);
            check("Connect: autorização de controle remoto", InputGateCheck);
            check("Connect: pausa em tela cheia", FullscreenPauseCheck);
            check("Connect: clipboard de imagem (PNG)", ClipboardImageCheck);
            check("Connect: clipboard de texto rico (HTML/RTF)", ClipboardRichCheck);

            // Fase 4 (recepção): nome seguro, staging com hash e histórico.
            check("Connect: nome de arquivo vindo do par", FileNameSafety);
            check("Connect: recebimento com staging e hash", IncomingFileRoundTrip);
            check("Connect: histórico de transferências", TransferHistoryRoundTrip);
            check("Connect: transferência ponta a ponta", FileTransferRoundTrip);

            // Fase 3 (base): mensagens, filtro de privacidade e regras de eco/ordem.
            check("Connect: clipboard (mensagens e limites)", ClipboardMessages);
            check("Connect: clipboard privado nunca é transmitido", ClipboardPrivacy);
            check("Connect: clipboard sem eco e em ordem", ClipboardSyncRules);
            check("Connect: clipboard do Windows (listener e leitura)", ClipboardWatcher);
            check("Connect: marcadores de privacidade do clipboard", ClipboardMarks);
            check("Connect: ponte de clipboard com o par", ClipboardBridgeCheck);
        }
        finally
        {
            // O selftest não deixa contêiner de chave órfão no perfil do usuário.
            DeleteCreatedContainers();
        }
    }

    private static readonly List<string> CreatedContainers = [];

    private static ConnectIdentity NewIdentity()
    {
        var identity = ConnectIdentity.CreateNew();
        if (identity.KeyContainerName is { Length: > 0 } container) CreatedContainers.Add(container);
        return identity;
    }

    private static void DeleteCreatedContainers()
    {
        foreach (var container in CreatedContainers) ConnectIdentity.TryDeleteKeyContainer(container);
        CreatedContainers.Clear();
    }

    private static bool CodecRoundTrip()
    {
        var announcement = new DiscoveryAnnouncement
        {
            InstanceId = Guid.NewGuid(),
            Name = "PC-TESTE-Ação",
            AppMajor = 1,
            AppMinor = 1,
            ServicePort = 0,
            Capabilities = ConnectCapability.Preview,
            Os = DiscoveryOs.Windows,
        };

        if (!DiscoveryCodec.TryEncode(announcement, out var datagram, out var encodeError) || datagram is null)
        {
            ConnectLog.Warn("Connect selftest: encode falhou: " + encodeError);
            return false;
        }

        if (!DiscoveryCodec.TryDecode(datagram, out var decoded, out var decodeError) || decoded is null)
        {
            ConnectLog.Warn("Connect selftest: decode falhou: " + decodeError);
            return false;
        }

        int expectedLength = DiscoveryCodec.HeaderBytes + Encoding.UTF8.GetByteCount(announcement.Name);
        return decoded.InstanceId == announcement.InstanceId
               && decoded.Name == announcement.Name
               && decoded.AppMajor == announcement.AppMajor
               && decoded.AppMinor == announcement.AppMinor
               && decoded.Capabilities == announcement.Capabilities
               && decoded.Os == DiscoveryOs.Windows
               && decoded.ProtocolVersion == DiscoveryCodec.ProtocolVersion
               && datagram.Length == expectedLength
               && datagram.Length <= DiscoveryCodec.MaxDatagramBytes;
    }

    private static bool CodecRejectsInvalid()
    {
        var valid = new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "PC" };
        if (!DiscoveryCodec.TryEncode(valid, out var datagram, out _) || datagram is null) return false;

        bool shortDatagram = !DiscoveryCodec.TryDecode(new byte[5], out _, out var shortError)
                             && shortError == DiscoveryCodec.ErrorTooShort;

        bool oversized = !DiscoveryCodec.TryDecode(new byte[DiscoveryCodec.MaxDatagramBytes + 1], out _, out var bigError)
                         && bigError == DiscoveryCodec.ErrorTooLong;

        bool badMagic = !DiscoveryCodec.TryDecode(new byte[DiscoveryCodec.HeaderBytes + 1], out _, out var magicError)
                        && magicError == DiscoveryCodec.ErrorMagic;

        var wrongVersion = (byte[])datagram.Clone();
        wrongVersion[4] = 99;
        bool version = !DiscoveryCodec.TryDecode(wrongVersion, out _, out var versionError)
                       && versionError == DiscoveryCodec.ErrorVersion;

        var wrongKind = (byte[])datagram.Clone();
        wrongKind[5] = 7;
        bool kind = !DiscoveryCodec.TryDecode(wrongKind, out _, out var kindError)
                    && kindError == DiscoveryCodec.ErrorKind;

        var dirtyFlags = (byte[])datagram.Clone();
        dirtyFlags[7] = 1;
        bool flags = !DiscoveryCodec.TryDecode(dirtyFlags, out _, out var flagError)
                     && flagError == DiscoveryCodec.ErrorFlags;

        bool truncated = !DiscoveryCodec.TryDecode(datagram.AsSpan(0, datagram.Length - 1), out _, out var lengthError)
                         && lengthError == DiscoveryCodec.ErrorLength;

        bool nameControl = !DiscoveryCodec.TryEncode(
                               new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "a\nb" },
                               out _,
                               out var nameError)
                           && nameError == DiscoveryCodec.ErrorNameContent;

        bool emptyId = !DiscoveryCodec.TryEncode(
                           new DiscoveryAnnouncement { InstanceId = Guid.Empty, Name = "PC" },
                           out _,
                           out var idError)
                       && idError == DiscoveryCodec.ErrorInstanceId;

        return shortDatagram && oversized && badMagic && version && kind && flags && truncated
               && nameControl && emptyId;
    }

    private static bool SubnetMath()
    {
        bool slash24 = DiscoveryNet.TryComputeBroadcast(
                           IPAddress.Parse("192.168.0.10"), IPAddress.Parse("255.255.255.0"), out var broadcast24)
                       && broadcast24?.ToString() == "192.168.0.255";

        bool slash23 = DiscoveryNet.TryComputeBroadcast(
                           IPAddress.Parse("10.0.5.7"), IPAddress.Parse("255.255.254.0"), out var broadcast23)
                       && broadcast23?.ToString() == "10.0.5.255";

        bool negativeish = DiscoveryNet.TryComputeBroadcast(
                               IPAddress.Parse("172.16.30.4"), IPAddress.Parse("255.255.240.0"), out var broadcast20)
                           && broadcast20?.ToString() == "172.16.31.255";

        bool prefix24 = DiscoveryNet.TryPrefixLength(IPAddress.Parse("255.255.255.0"), out int prefix)
                        && prefix == 24;

        bool prefixLoops = !DiscoveryNet.TryPrefixLength(IPAddress.Parse("255.0.255.0"), out _);

        bool noBroadcastOnSlash32 = !DiscoveryNet.TryComputeBroadcast(
            IPAddress.Parse("192.168.0.10"), IPAddress.Parse("255.255.255.255"), out _);

        bool same = DiscoveryNet.IsSameSubnet(
            IPAddress.Parse("192.168.0.10"), IPAddress.Parse("192.168.0.200"), IPAddress.Parse("255.255.255.0"));

        bool different = !DiscoveryNet.IsSameSubnet(
            IPAddress.Parse("192.168.0.10"), IPAddress.Parse("192.168.1.200"), IPAddress.Parse("255.255.255.0"));

        return slash24 && slash23 && negativeish && prefix24 && prefixLoops && noBroadcastOnSlash32 && same && different;
    }

    private static bool SourcePolicy()
    {
        bool privates = DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("10.1.2.3"))
                        && DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("172.16.0.1"))
                        && DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("172.31.255.254"))
                        && DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("192.168.1.1"))
                        && DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("169.254.1.1"));

        bool notPrivate = !DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("172.32.0.1"))
                          && !DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("8.8.8.8"))
                          && !DiscoveryNet.IsPrivateIPv4(IPAddress.Parse("127.0.0.1"));

        bool sources = DiscoveryNet.IsAcceptableSource(IPAddress.Parse("192.168.0.20"), allowLoopback: false)
                       && !DiscoveryNet.IsAcceptableSource(IPAddress.Parse("127.0.0.1"), allowLoopback: false)
                       && DiscoveryNet.IsAcceptableSource(IPAddress.Parse("127.0.0.1"), allowLoopback: true)
                       && !DiscoveryNet.IsAcceptableSource(IPAddress.Parse("8.8.8.8"), allowLoopback: true)
                       && !DiscoveryNet.IsAcceptableSource(IPAddress.Parse("0.0.0.0"), allowLoopback: true);

        return privates && notPrivate && sources;
    }

    private static bool PeerTableBehavior()
    {
        var now = DateTimeOffset.UtcNow;
        var table = new PeerTable(TimeSpan.FromSeconds(8), maxPeers: 2);
        var endpoint = new IPEndPoint(IPAddress.Parse("192.168.0.20"), DiscoveryOptions.DefaultPort);

        var first = new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "A" };
        bool added = table.Update(first, endpoint, now) == PeerUpdateResult.Added;

        var moved = new IPEndPoint(IPAddress.Parse("192.168.0.21"), DiscoveryOptions.DefaultPort);
        bool updated = table.Update(first, moved, now.AddSeconds(1)) == PeerUpdateResult.Updated;

        var snapshot = table.Snapshot(now.AddSeconds(2));
        bool tracked = snapshot.Count == 1
                       && snapshot[0].Address.ToString() == "192.168.0.21"
                       && snapshot[0].AnnounceCount == 2;

        bool addedSecond = table.Update(
            new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "B" }, endpoint, now) == PeerUpdateResult.Added;

        bool rejectedThird = table.Update(
            new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "C" }, endpoint, now) == PeerUpdateResult.RejectedCapacity;

        bool expired = table.Snapshot(now.AddSeconds(12)).Count == 0;

        return added && updated && tracked && addedSecond && rejectedThird && expired;
    }

    private static bool RateLimiterBehavior()
    {
        var now = DateTimeOffset.UtcNow;
        var limiter = new SourceRateLimiter(maxPerWindow: 2, window: TimeSpan.FromSeconds(1));
        var source = IPAddress.Parse("192.168.0.20");

        return limiter.TryAcquire(source, now)
               && limiter.TryAcquire(source, now)
               && !limiter.TryAcquire(source, now)
               && limiter.TryAcquire(source, now.AddSeconds(1))
               && limiter.TryAcquire(IPAddress.Parse("192.168.0.21"), now);
    }

    private static bool SettingsRoundTrip()
    {
        // 1) A regra (consentimento antes de ligar) é testada sem registro, sempre.
        bool rules;
        var memory = new ConnectSettings(new MemoryConnectSettingsStore());
        bool offByDefault = !memory.PreviewEnabled && !memory.HasConsent;
        bool noConsentNoEnable = !memory.SetPreviewEnabled(true) && !memory.PreviewEnabled;
        bool granted = memory.GrantConsentAndEnable() && memory.PreviewEnabled && memory.HasConsent;
        bool disabled = memory.Disable() && !memory.PreviewEnabled && memory.HasConsent;
        rules = offByDefault && noConsentNoEnable && granted && disabled;
        if (!rules) return false;

        // 2) O round-trip no HKCU real só quando o ambiente permite gravar (sandbox é somente leitura).
        var settings = new ConnectSettings(@"Software\SysGuard\Connect-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (!settings.CanWrite)
            {
                ConnectLog.Warn("Connect selftest: HKCU somente leitura neste ambiente; "
                                + "round-trip do registro pulado (regra validada em memória).");
                return true;
            }

            bool registry = settings.GrantConsentAndEnable()
                            && settings.PreviewEnabled
                            && settings.HasConsent
                            && settings.Disable()
                            && !settings.PreviewEnabled
                            && settings.HasConsent;
            return registry;
        }
        finally
        {
            settings.Reset();
        }
    }

    private static bool JsonShape()
    {
        var settings = new ConnectSettings(@"Software\SysGuard\Connect-selftest-" + Guid.NewGuid().ToString("N"));
        try
        {
            string json = ConnectJson.Diagnostics(
                AppInfo.Version,
                new DiscoveryOptions { DeviceName = "SELFTEST" },
                running: false,
                DiscoveryNet.EnumerateInterfaces(),
                [],
                new DiscoveryStats(),
                settings,
                DateTimeOffset.UtcNow);

            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            return root.GetProperty("schema").GetInt32() == ConnectJson.SchemaVersion
                   && root.GetProperty("device").GetProperty("name").GetString() == "SELFTEST"
                   && root.GetProperty("peers").ValueKind == JsonValueKind.Array
                   && root.GetProperty("interfaces").ValueKind == JsonValueKind.Array
                   && root.GetProperty("stats").GetProperty("sent").GetInt64() == 0;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            ConnectLog.Warn("Connect selftest: JSON inválido: " + ex.Message);
            return false;
        }
        finally
        {
            settings.Reset();
        }
    }

    private static bool LoopbackDiscovery()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            int portA = FreeUdpPort();
            int portB = FreeUdpPort();
            if (portA == portB || portA is < 1024 or > 65535 || portB is < 1024 or > 65535) continue;

            using var a = BuildDiagnosticPeer("SELFTEST-A", portA, portB);
            using var b = BuildDiagnosticPeer("SELFTEST-B", portB, portA);
            if (!a.Start(out var errorA))
            {
                ConnectLog.Warn("Connect selftest: par A não abriu: " + errorA);
                continue;
            }

            if (!b.Start(out var errorB))
            {
                ConnectLog.Warn("Connect selftest: par B não abriu: " + errorB);
                continue;
            }

            var deadline = DateTime.UtcNow.AddSeconds(6);
            while (DateTime.UtcNow < deadline)
            {
                var seenByA = a.SnapshotPeers();
                var seenByB = b.SnapshotPeers();
                if (seenByA.Count == 1 && seenByB.Count == 1
                    && seenByA[0].Name == "SELFTEST-B" && seenByB[0].Name == "SELFTEST-A")
                {
                    return true;
                }

                Thread.Sleep(100);
            }

            ConnectLog.Warn($"Connect selftest: loopback não se viu a tempo (A viu {a.SnapshotPeers().Count}, "
                            + $"B viu {b.SnapshotPeers().Count}; enviados {a.Stats.Sent}/{b.Stats.Sent}).");
        }

        return false;
    }

    private static void Note(string message)
    {
        ConnectLog.Warn(message);
        try
        {
            Console.WriteLine("SKIP " + message);
        }
        catch
        {
            // Sem console: o log acima já registrou.
        }
    }

    private static bool IdentityShape()
    {
        using var identity = NewIdentity();
        var payload = Encoding.UTF8.GetBytes("guardion-connect-selftest");
        var signature = identity.Sign(payload);

        bool ok = identity.Id.Length == 64
                  && identity.Certificate.HasPrivateKey
                  && identity.Fingerprint.Split(' ').Length == 16
                  && ConnectIdentity.TryVerify(identity.Spki, payload, signature)
                  && !ConnectIdentity.TryVerify(identity.Spki, Encoding.UTF8.GetBytes("outro"), signature)
                  && string.Equals(ConnectIdentity.ComputeIdFromBase64(identity.SpkiBase64), identity.Id, StringComparison.Ordinal);

        if (!identity.CanServeTls)
            Note("keystore do usuário indisponível; esta identidade não pode servir TLS aqui.");

        return ok;
    }

    private static bool IdentityPersistence()
    {
        string directory = TempDirectory();
        ConnectIdentity? first = null;
        ConnectIdentity? second = null;
        try
        {
            var store = new IdentityStore(directory);
            first = store.LoadOrCreate(out bool created, out var createError);
            if (first is null || !created)
            {
                ConnectLog.Warn("Connect selftest: identidade não foi criada: " + createError);
                return false;
            }

            string id = first.Id;
            first.Dispose();
            first = null;

            second = store.LoadOrCreate(out bool createdAgain, out var loadError);
            if (second is null)
            {
                ConnectLog.Warn("Connect selftest: identidade não foi recarregada: " + loadError);
                return false;
            }

            return !createdAgain && second.Id == id;
        }
        finally
        {
            first?.Dispose();
            second?.Dispose();
            Cleanup(directory);
        }
    }

    private static bool PairingRoundTrip()
    {
        string directoryA = TempDirectory();
        string directoryB = TempDirectory();
        TcpListener? listener = null;
        ConnectSession? accepted = null;
        try
        {
            using var alice = NewIdentity();
            using var bob = NewIdentity();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(() =>
            {
                var tcp = listener.AcceptTcpClient();
                var session = new ConnectSession(tcp.GetStream(), bob, storeB, isClient: false, pairingAllowed: true, "127.0.0.1");
                var handshake = session.HandshakeAsync(CancellationToken.None).GetAwaiter().GetResult();
                if (!handshake.Ok)
                {
                    session.Dispose();
                    return (Session: (ConnectSession?)null, Error: handshake.Error);
                }

                var outcome = session.PairAsync(true, CancellationToken.None).GetAwaiter().GetResult();
                return (Session: session, Error: outcome.Error);
            });

            using var clientTcp = new TcpClient();
            clientTcp.Connect(IPAddress.Loopback, port);
            using var client = new ConnectSession(clientTcp.GetStream(), alice, storeA, isClient: true, pairingAllowed: true, "127.0.0.1");

            var clientHandshake = client.HandshakeAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!clientHandshake.Ok)
            {
                ConnectLog.Warn("Connect selftest: handshake do cliente falhou: " + clientHandshake.Error);
                return false;
            }

            bool sasPresent = client.PairingSas is { Length: 6 };
            var outcomeClient = client.PairAsync(true, CancellationToken.None).GetAwaiter().GetResult();

            var serverResult = serverTask.GetAwaiter().GetResult();
            accepted = serverResult.Session;

            bool pinned = storeA.IsPaired(bob.Id) && storeB.IsPaired(alice.Id);
            if (!(sasPresent && outcomeClient.Success && accepted is not null && pinned))
            {
                ConnectLog.Warn($"Connect selftest: pareamento falhou (cliente: {outcomeClient.Error}; servidor: {serverResult.Error}).");
                return false;
            }

            return true;
        }
        finally
        {
            accepted?.Dispose();
            listener?.Stop();
            Cleanup(directoryA);
            Cleanup(directoryB);
        }
    }

    private static bool ForgedSignatureRejected()
    {
        // "Mallory" responde como se fosse Bob, mas assina com a própria chave: o cliente tem que recusar.
        string directory = TempDirectory();
        try
        {
            using var alice = NewIdentity();
            using var bob = NewIdentity();
            using var mallory = NewIdentity();
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var attacker = Task.Run(() =>
            {
                using var tcp = listener.AcceptTcpClient();
                var stream = tcp.GetStream();
                var (status, hello, _) = ConnectFrameCodec
                    .ReadAsync(stream, ConnectFrameCodec.MaxControlBytes, CancellationToken.None)
                    .GetAwaiter().GetResult();
                if (status != ConnectFrameStatus.Frame || hello is null) return;

                using var document = JsonDocument.Parse(hello.PayloadJson!);
                var root = document.RootElement;
                var clientNonce = Convert.FromBase64String(root.GetProperty("nonce").GetString()!);
                string clientId = ConnectIdentity.ComputeIdFromBase64(root.GetProperty("spki").GetString());

                var serverNonce = HandshakeTranscript.RandomNonce();
                var transcript = HandshakeTranscript.Build(
                    HandshakeTranscript.StageServer, ConnectSession.ProtocolMajor, 0,
                    ConnectIdentity.Hash(clientId), ConnectIdentity.Hash(bob.Id), clientNonce, serverNonce);

                string payload = ConnectSession.BuildJson(writer =>
                {
                    writer.WriteNumber("protocolMajor", ConnectSession.ProtocolMajor);
                    writer.WriteNumber("protocolMinor", 0);
                    writer.WriteString("name", "Bob-falso");
                    writer.WriteString("spki", bob.SpkiBase64);
                    writer.WriteString("nonce", Convert.ToBase64String(serverNonce));
                    writer.WriteBoolean("paired", false);
                    writer.WriteBoolean("pairingAllowed", true);
                    writer.WriteString("signature", Convert.ToBase64String(mallory.Sign(transcript)));
                });

                var bytes = ConnectFrameCodec.Encode(ConnectKinds.HelloAck, payload, 1);
                stream.Write(bytes);
                stream.Flush();
                Thread.Sleep(200);
            });

            using var tcp = new TcpClient();
            tcp.Connect(IPAddress.Loopback, port);
            using var session = new ConnectSession(tcp.GetStream(), alice, new PeerStore(directory), isClient: true, pairingAllowed: true, "127.0.0.1");
            var (ok, error) = session.HandshakeAsync(CancellationToken.None).GetAwaiter().GetResult();
            attacker.Wait(TimeSpan.FromSeconds(5));

            return !ok && error is not null && error.Contains("assinatura", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(directory);
        }
    }

    private static bool PayloadBeforePairingRejected()
    {
        string directoryA = TempDirectory();
        string directoryB = TempDirectory();
        TcpListener? listener = null;
        ConnectSession? accepted = null;
        try
        {
            using var alice = NewIdentity();
            using var bob = NewIdentity();

            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(() =>
            {
                var tcp = listener.AcceptTcpClient();
                var session = new ConnectSession(tcp.GetStream(), bob, new PeerStore(directoryB), isClient: false, pairingAllowed: true, "127.0.0.1");
                var handshake = session.HandshakeAsync(CancellationToken.None).GetAwaiter().GetResult();
                return handshake.Ok ? session : null;
            });

            using var clientTcp = new TcpClient();
            clientTcp.Connect(IPAddress.Loopback, port);
            using var client = new ConnectSession(clientTcp.GetStream(), alice, new PeerStore(directoryA), isClient: true, pairingAllowed: true, "127.0.0.1");
            var clientHandshake = client.HandshakeAsync(CancellationToken.None).GetAwaiter().GetResult();
            if (!clientHandshake.Ok) return false;

            accepted = serverTask.GetAwaiter().GetResult();
            if (accepted is null) return false;

            client.SendAsync(ConnectKinds.Revoke, null, CancellationToken.None).GetAwaiter().GetResult();
            var (status, _, error) = accepted.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();

            return status == ConnectFrameStatus.Invalid
                   && error is not null
                   && error.Contains("antes do pareamento", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            accepted?.Dispose();
            listener?.Stop();
            Cleanup(directoryA);
            Cleanup(directoryB);
        }
    }

    private static bool TlsRoundTrip()
    {
        using var serverIdentity = NewIdentity();
        if (!serverIdentity.CanServeTls)
        {
            Note("TLS: sem keystore de usuário o Schannel não serve TLS neste ambiente; verificação fica para a máquina real.");
            return true;
        }

        string directory = TempDirectory();
        TcpListener? listener = null;
        try
        {
            using var clientIdentity = NewIdentity();
            var serverStore = new PeerStore(directory);
            var clientStore = new PeerStore(Path.Combine(directory, "cliente"));

            // Servidor já conhece o cliente; o cliente já conhece (pina) o servidor.
            if (!serverStore.Upsert(new PeerRecord
            {
                Id = clientIdentity.Id,
                DisplayName = "cliente",
                SpkiBase64 = clientIdentity.SpkiBase64,
                Fingerprint = clientIdentity.Fingerprint,
                Capabilities = ConnectCapability.Preview,
                PairedAtUtc = DateTimeOffset.UtcNow,
            }, out var serverPinError))
            {
                ConnectLog.Warn("Connect selftest: não foi possível gravar o pin do cliente: " + serverPinError);
                return false;
            }
            if (!clientStore.Upsert(new PeerRecord
            {
                Id = serverIdentity.Id,
                DisplayName = "servidor",
                SpkiBase64 = serverIdentity.SpkiBase64,
                Fingerprint = serverIdentity.Fingerprint,
                Capabilities = ConnectCapability.Preview,
                PairedAtUtc = DateTimeOffset.UtcNow,
            }, out var clientPinError))
            {
                ConnectLog.Warn("Connect selftest: não foi possível gravar o pin do servidor: " + clientPinError);
                return false;
            }

            listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;

            var serverTask = Task.Run(() =>
            {
                var tcp = listener.AcceptTcpClient();
                return SecureChannel.AcceptAsync(tcp, serverIdentity, serverStore, pairingWindowOpen: false,
                    TimeSpan.FromSeconds(15), CancellationToken.None).GetAwaiter().GetResult();
            });

            var clientResult = SecureChannel.ConnectAsync("127.0.0.1", port, clientIdentity, clientStore,
                serverIdentity.Id, pairingAllowed: false, TimeSpan.FromSeconds(15), CancellationToken.None).GetAwaiter().GetResult();

            var serverResult = serverTask.GetAwaiter().GetResult();
            bool ok = clientResult.Ok && serverResult.Ok
                      && clientResult.Channel!.IsPaired
                      && clientResult.Channel.RemoteId == serverIdentity.Id;

            if (!ok)
                ConnectLog.Warn($"Connect selftest: TLS falhou (cliente: {clientResult.Error}; servidor: {serverResult.Error}).");

            clientResult.Channel?.Dispose();
            serverResult.Channel?.Dispose();
            return ok;
        }
        finally
        {
            listener?.Stop();
            Cleanup(directory);
        }
    }

    private static bool MdnsCodecRoundTrip()
    {
        const string service = "_guardion-connect._tcp.local.";
        var records = new List<MdnsRecord>
        {
            new(service, MdnsRecordType.Ptr, 120, new MdnsPointerData("pc-sala." + service)),
            new("pc-sala." + service, MdnsRecordType.Srv, 120, new MdnsServiceData(0, 0, 47654, "pc-sala.local.")),
            new("pc-sala." + service, MdnsRecordType.Txt, 120, new MdnsTextData(["v=1", "name=PC da Sala", "cap=1"])),
            new("pc-sala.local.", MdnsRecordType.A, 120, new MdnsAddressData(IPAddress.Parse("192.168.0.10"))),
        };

        if (!MdnsCodec.TryDecode(MdnsCodec.EncodeResponse(records), out var message, out var error) || message is null)
        {
            ConnectLog.Warn("Connect selftest: DNS-SD não decodificou: " + error);
            return false;
        }

        bool response = message.IsResponse
                        && message.Answers.Count == 4
                        && message.Answers[0].Data is MdnsPointerData pointer
                        && pointer.Target == "pc-sala." + service
                        && message.Answers[1].Data is MdnsServiceData srv
                        && srv.Port == 47654
                        && message.Answers[2].Data is MdnsTextData txt
                        && txt.Values.Contains("name=PC da Sala")
                        && message.Answers[3].Data is MdnsAddressData address
                        && address.Address.ToString() == "192.168.0.10";

        if (!MdnsCodec.TryDecode(MdnsCodec.EncodeQuestion(service), out var question, out var questionError) || question is null)
        {
            ConnectLog.Warn("Connect selftest: consulta DNS-SD inválida: " + questionError);
            return false;
        }

        return response
               && !question.IsResponse
               && question.Questions.Count == 1
               && question.Questions[0].Name == service;
    }

    private static bool MdnsAnnouncementBecomesPeer()
    {
        const string service = "_guardion-connect._tcp.local.";
        int port = 15400 + Random.Shared.Next(200);
        using var listener = new MdnsDiscovery(new DiscoveryOptions
        {
            Port = port,
            DeviceName = "SELFTEST-MDNS",
            ServicePort = 47654,
            AllowLoopback = true,
        });

        if (!listener.Start(out var startError))
        {
            ConnectLog.Warn("Connect selftest: DNS-SD não abriu a porta de teste: " + startError);
            return false;
        }

        var records = new List<MdnsRecord>
        {
            new(service, MdnsRecordType.Ptr, 120, new MdnsPointerData("vizinho." + service)),
            new("vizinho." + service, MdnsRecordType.Srv, 120, new MdnsServiceData(0, 0, 47655, "vizinho.local.")),
            new("vizinho." + service, MdnsRecordType.Txt, 120, new MdnsTextData(["v=1", "name=Vizinho", "app=1.1.3", "os=windows", "cap=1"])),
            new("vizinho.local.", MdnsRecordType.A, 120, new MdnsAddressData(IPAddress.Parse("192.168.0.99"))),
        };

        var packet = MdnsCodec.EncodeResponse(records);

        try
        {
            using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sender.SendTo(packet, new IPEndPoint(IPAddress.Loopback, port));
        }
        catch (SocketException ex)
        {
            ConnectLog.Warn("Connect selftest: não foi possível enviar o anúncio de teste: " + ex.Message);
            return false;
        }

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < deadline)
        {
            var peers = listener.SnapshotPeers();
            if (peers.Count > 0 && peers[0].Name == "Vizinho")
                return peers[0].ServicePort == 47655 && peers[0].Address.ToString() == "192.168.0.99";

            Thread.Sleep(50);
        }

        ConnectLog.Warn("Connect selftest: anúncio DNS-SD não virou par (recebidos " + listener.Received + ").");
        return false;
    }

    private static bool LinkRoundTrip()
    {
        var options = new PeerLinkOptions
        {
            InitialBackoff = TimeSpan.FromMilliseconds(100),
            MaxBackoff = TimeSpan.FromMilliseconds(400),
            ConnectTimeout = TimeSpan.FromSeconds(2),
            HeartbeatInterval = TimeSpan.FromSeconds(1),
            HeartbeatTimeout = TimeSpan.FromSeconds(1),
        };

        var created = new List<EchoTransport>();
        bool trusted = true;
        int attempts = 0;

        using var link = new PersistentPeerLink(
            "par",
            "par-de-teste",
            _ =>
            {
                Interlocked.Increment(ref attempts);
                var transport = new EchoTransport("par");
                lock (created) created.Add(transport);
                return Task.FromResult<(IPeerTransport?, string?)>((transport, null));
            },
            () => trusted,
            options);

        link.Start();

        bool connected = WaitUntil(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(5));
        bool sendWorks = connected && link.SendAsync(ConnectKinds.Ping, null, CancellationToken.None).GetAwaiter().GetResult();

        // Derruba a sessão atual: o link tem que sair de Connected sozinho (heartbeat ou EOF).
        lock (created)
        {
            foreach (var transport in created) transport.Dispose();
        }

        bool dropped = WaitUntil(
            () => link.State is PeerLinkState.Degraded or PeerLinkState.Offline,
            TimeSpan.FromSeconds(8));

        // A próxima tentativa abre outra sessão e o link volta a conectar.
        bool reconnected = WaitUntil(() => link.State == PeerLinkState.Connected, TimeSpan.FromSeconds(8));

        trusted = false;
        bool revoked = WaitUntil(() => link.State == PeerLinkState.Revoked, TimeSpan.FromSeconds(6));

        link.Stop();

        if (!(connected && sendWorks && dropped && reconnected && revoked))
            ConnectLog.Warn($"Connect selftest: link falhou (conectado {connected}, envio {sendWorks}, queda {dropped}, "
                            + $"reconexão {reconnected}, revogação {revoked}, tentativas {attempts}).");

        return connected && sendWorks && dropped && reconnected && revoked;
    }
    /// <summary>Transporte falso para o selftest do link: responde PONG a PING e pode ser derrubado.</summary>
    private sealed class EchoTransport : IPeerTransport
    {
        private readonly Queue<ConnectFrame> _frames = new();
        private long _seq;
        private bool _disposed;

        public EchoTransport(string remoteId) => RemoteId = remoteId;

        public string RemoteId { get; }

        public bool Disposed => _disposed;

        public Task SendAsync(string kind, string? payloadJson, CancellationToken token)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(EchoTransport));

            if (kind == ConnectKinds.Ping)
            {
                lock (_frames) _frames.Enqueue(new ConnectFrame(ConnectKinds.Pong, null, null, ++_seq, null));
            }

            return Task.CompletedTask;
        }

        public async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (_disposed) return (ConnectFrameStatus.EndOfStream, null, "fechado");

                lock (_frames)
                {
                    if (_frames.Count > 0) return (ConnectFrameStatus.Frame, _frames.Dequeue(), null);
                }

                try
                {
                    await Task.Delay(20, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return (ConnectFrameStatus.EndOfStream, null, "cancelado");
                }
            }

            return (ConnectFrameStatus.EndOfStream, null, "timeout");
        }

        public void Dispose() => _disposed = true;
    }

    private static bool WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition()) return true;
            Thread.Sleep(50);
        }

        return condition();
    }

    private static bool ClipboardBridgeCheck()
    {
        var sent = new List<(string Kind, string? Payload)>();
        var written = new List<string>();
        bool authorized = true;
        var policy = new ClipboardPolicy();
        long now = 1000;

        using var bridge = new ClipboardBridge(
            () => policy,
            () => now,
            (kind, payload) => sent.Add((kind, payload)),
            _ => authorized,
            text => { written.Add(text); return true; });

        bool local = bridge.OnLocalCapture(new ClipboardCapture(1, "texto normal", false, false, null)) && sent.Count == 1;
        bool blocked = !bridge.OnLocalCapture(new ClipboardCapture(2, "segredo", true, false, null)) && sent.Count == 1;

        // Depois da janela de cópia local (2 s) um item do par pode ser aplicado.
        now = 5000;
        var payload = ClipboardProtocol.BuildInline(new ClipboardText("abc", "do par", ClipboardProtocol.HashText("do par")));
        bool applied = bridge.OnRemoteInline("par", payload, out _) && written.Count == 1;

        authorized = false;
        var second = ClipboardProtocol.BuildInline(new ClipboardText("def", "outro", ClipboardProtocol.HashText("outro")));
        bool refused = !bridge.OnRemoteInline("par", second, out _) && written.Count == 1;

        if (!(local && blocked && applied && refused))
            Note($"ponte de clipboard: local {local}, privado {blocked}, aplicado {applied}, autorização {refused}.");

        return local && blocked && applied && refused;
    }

    private static bool ClipboardWatcher()
    {
        using var watcher = new WindowsClipboardWatcher();

        if (!watcher.Start(out var error))
        {
            Note("clipboard watcher: não iniciou neste ambiente (" + error + ").");
            return true;
        }

        var received = new TaskCompletionSource<ClipboardCapture>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Updated += capture => received.TrySetResult(capture);

        if (!watcher.ForceUpdate())
        {
            Note("clipboard watcher: não conseguiu forçar uma atualização.");
            return false;
        }

        bool reached = received.Task.Wait(TimeSpan.FromSeconds(5));
        watcher.Stop();

        bool stopped = !watcher.IsListening;
        var capture = reached ? received.Task.Result : null;

        if (!(reached && stopped))
            Note($"clipboard watcher: evento {reached}, parado {stopped}.");

        return reached && stopped && capture is { Sequence: >= 0 };
    }

    private static bool ClipboardMarks()
    {
        var exclusion = ClipboardFormatClassifier.Classify(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ClipboardFormatClassifier.ExclusionFormat },
            null);

        var secret = ClipboardFormatClassifier.Classify(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ClipboardFormatClassifier.SecretFormat },
            null);

        var historyOff = ClipboardFormatClassifier.Classify(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ClipboardFormatClassifier.HistoryFormat },
            name => name == ClipboardFormatClassifier.HistoryFormat ? 0 : null);

        var clean = ClipboardFormatClassifier.Classify(
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "UnicodeText" },
            _ => 1);

        bool ok = exclusion.HasExclusionMarker && secret.HasSecretMarker && historyOff.HasSecretMarker
                  && !clean.HasExclusionMarker && !clean.HasSecretMarker;

        if (!ok) Note("marcadores do clipboard: classificação inesperada.");

        return ok;
    }

    private sealed class FixedWindowSource(ForegroundWindow? window) : IForegroundWindowSource
    {
        public ForegroundWindow? Window { get; set; } = window;

        public ForegroundWindow? Current() => Window;
    }

    private static bool ClipboardRichCheck()
    {
        const string html = "<meta charset=\"utf-8\"><b>negrito</b>";
        const string rtf = "{\\rtf1\\ansi\\b negrito}";

        string htmlPayload = ClipboardProtocol.BuildRich("rich1", "html", html);
        bool htmlOk = ClipboardProtocol.TryParseInlineRich(htmlPayload, out var id, out var format, out var content, out var hash, out _)
                      && id == "rich1" && format == "html" && content == html && hash == ClipboardProtocol.HashText(html);

        bool rtfOk = ClipboardProtocol.TryParseInlineRich(ClipboardProtocol.BuildRich("rich2", "rtf", rtf), out _, out var rtfFormat, out var rtfContent, out _, out _)
                     && rtfFormat == "rtf" && rtfContent == rtf;

        string plain = ClipboardProtocol.BuildInline(new ClipboardText("t1", "oi", ClipboardProtocol.HashText("oi")));
        bool separated = !ClipboardProtocol.TryParseInlineRich(plain, out _, out _, out _, out _, out _)
                         && !ClipboardProtocol.TryParseInline(htmlPayload, out _, out _);

        // Quando os dois formatos existem, envia texto puro com HTML no mesmo payload.
        var sent = new List<string?>();
        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 1000,
            (_, payload) => sent.Add(payload),
            _ => true,
            _ => true);

        bool precedence = bridge.OnLocalCapture(new ClipboardCapture(1, "texto puro", false, false, null, null, html, null))
                          && sent.Count == 1
                          && ClipboardProtocol.TryParseInline(sent[0], out var sentText, out _)
                          && sentText is { Text: "texto puro", Rich: { Format: "html" } rich }
                          && rich.Text == html;

        bool ok = htmlOk && rtfOk && separated && precedence;
        if (!ok) Note($"rico: html {htmlOk}, rtf {rtfOk}, separação {separated}, precedência {precedence}.");

        return ok;
    }

    private static bool ClipboardImageCheck()
    {
        // PNG 1x1 válido, só para exercitar o caminho sem tocar no clipboard do usuário.
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

        string payload = ClipboardProtocol.BuildInlineImage("img123", png, out string? hash);
        bool roundTrip = ClipboardProtocol.TryParseInlineImage(payload, out var id, out var data, out var parsedHash, out _)
                         && id == "img123" && data is not null && data.SequenceEqual(png) && parsedHash == hash;

        bool textRejectsImage = !ClipboardProtocol.TryParseInline(payload, out _, out _);

        bool oversize = false;
        try
        {
            ClipboardProtocol.BuildInlineImage("img123", new byte[ClipboardProtocol.MaxInlineImageBytes + 1], out _);
        }
        catch (ArgumentOutOfRangeException)
        {
            oversize = true;
        }

        bool allowed = ClipboardPrivacyFilter.Evaluate(
            new ClipboardCandidate(null, 0, false, "chrome", false, png), new ClipboardPolicy()) == ClipboardFilterResult.Allowed;

        bool blocked = ClipboardPrivacyFilter.Evaluate(
            new ClipboardCandidate(null, 0, true, "chrome", false, png), new ClipboardPolicy()) == ClipboardFilterResult.PrivateMarker;

        bool ok = roundTrip && textRejectsImage && oversize && allowed && blocked;
        if (!ok)
            Note($"imagem: ida/volta {roundTrip}, texto recusa imagem {textRejectsImage}, limite {oversize}, permitida {allowed}, marcador {blocked}.");

        return ok;
    }

    private static bool FullscreenPauseCheck()
    {
        var layout = DisplayLayout.Create(
        [
            new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), true, 96),
        ]);

        var fullscreen = new ForegroundWindow(0, 0, 1920, 1080, "GameWindow", true);
        var windowed = new ForegroundWindow(0, 0, 1920, 1040, "Notepad", true);

        bool detects = FullscreenDetector.IsFullscreen(fullscreen, layout);
        bool ignoresTaskbar = !FullscreenDetector.IsFullscreen(windowed, layout);
        bool ignoresShell = !FullscreenDetector.IsFullscreen(fullscreen with { ClassName = "Progman" }, layout);

        var source = new FixedWindowSource(fullscreen);
        using var monitor = new GamePauseMonitor(source, layout);
        bool first = !monitor.Sample();
        bool paused = monitor.Sample();
        source.Window = windowed;
        bool resumed = !monitor.Sample();

        bool ok = detects && ignoresTaskbar && ignoresShell && first && paused && resumed;
        if (!ok)
            Note($"pause: detecta {detects}, taskbar {ignoresTaskbar}, shell {ignoresShell}, 1ª amostra {first}, pausa {paused}, retoma {resumed}.");

        return ok;
    }

    private static bool InputGateCheck()
    {
        bool accepted = InputGate.CanAccept(true, true, true, 1, 0, out var reason) && reason is null;
        bool disabled = !InputGate.CanAccept(false, true, true, 1, 0, out reason) && reason == InputGate.DisabledReason;
        bool unpaired = !InputGate.CanAccept(true, false, false, 1, 0, out reason) && reason == InputGate.NotPairedReason;
        bool unauthorized = !InputGate.CanAccept(true, true, false, 1, 0, out reason) && reason == InputGate.NotAuthorizedReason;
        bool replayed = !InputGate.CanAccept(true, true, true, 3, 3, out reason) && reason == InputGate.BadEpochReason;
        bool pausedRefused = !InputGate.CanAccept(true, true, true, 1, 0, paused: true, out reason)
                             && reason == InputGate.PausedReason;
        bool forced = InputGate.CanAccept(true, true, true, 1, 0, paused: true, force: true, out reason) && reason is null;
        bool forceKeepsAuthorization = !InputGate.CanAccept(true, true, false, 1, 0, paused: true, force: true, out reason)
                                       && reason == InputGate.NotAuthorizedReason;

        bool ok = accepted && disabled && unpaired && unauthorized && replayed && pausedRefused && forced
                  && forceKeepsAuthorization;
        if (!ok)
            Note($"gate de input: aceita {accepted}, desligado {disabled}, sem par {unpaired}, sem autorização {unauthorized}, replay {replayed}, pausado {pausedRefused}, forçado {forced}, força sem autorização {forceKeepsAuthorization}.");

        return ok;
    }

    private static bool StartupAndAutostart()
    {
        string directory = TempDirectory();
        bool cleaned;
        try
        {
            Directory.CreateDirectory(directory);
            string oldPart = Path.Combine(directory, "velho.part");
            File.WriteAllBytes(oldPart, new byte[8]);
            File.SetLastWriteTimeUtc(oldPart, DateTime.UtcNow.AddDays(-2));

            int removed = ConnectStartupCleanup.Run(extraStagingDirectories: [directory], includeDownloads: false);
            cleaned = removed >= 1 && !File.Exists(oldPart);
        }
        finally
        {
            Cleanup(directory);
        }

        var store = new MemoryAutostartStore();
        var manager = new AutostartManager(store, @"C:\Program Files\SysGuard\SysGuard.exe");

        bool quoted = manager.ExpectedCommand.StartsWith("\"C:\\Program Files", StringComparison.Ordinal);
        bool enabled = manager.Enable(out _) && manager.IsEnabled && !manager.IsStale;
        bool disabled = manager.Disable(out _) && !manager.IsEnabled && !manager.IsStale;

        if (!(cleaned && quoted && enabled && disabled))
            Note($"limpeza/autostart: limpeza {cleaned}, aspas {quoted}, ligado {enabled}, desligado {disabled}.");

        return cleaned && quoted && enabled && disabled;
    }

    private static bool InputCoordinatorCheck()
    {
        var primary = new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), true, 96);
        var secondary = new DisplayInfo("B", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1040), false, 96);
        var layout = DisplayLayout.Create([primary, secondary]);

        var (toReceiver, atReceiver) = MemoryPipe.CreatePair();
        var sink = new RecordingInputSink();

        using var receiver = new InputReceiver(atReceiver, sink);
        var receiverRun = receiver.RunAsync(CancellationToken.None);

        long now = 1_000;
        using var coordinator = new InputCoordinator(toReceiver, layout, nowMs: () => now);
        coordinator.Start();

        // 1 px da borda direita do monitor A: pede captura.
        coordinator.OnMouse(new HookMouseEvent(1919, 540, HookMouseMessage.Move, 0, false));
        bool entered = WaitUntil(() => coordinator.State == CaptureState.Remote, TimeSpan.FromSeconds(5));
        bool suppresses = coordinator.IsSuppressing;

        // Movimento já no modo remoto: engolido aqui e injetado lá.
        bool swallowed = coordinator.OnMouse(new HookMouseEvent(1945, 545, HookMouseMessage.Move, 0, false));
        bool injected = WaitUntil(() => sink.Events.Any(item => item.StartsWith("move ")), TimeSpan.FromSeconds(5));

        // Escape: Ctrl+Alt+Pause devolve o controle e solta tudo.
        coordinator.OnKey(new HookKeyEvent(0x11, 0x1D, true, false, false));
        coordinator.OnKey(new HookKeyEvent(0x12, 0x38, true, false, false));
        coordinator.OnKey(new HookKeyEvent(0x13, 0x45, true, false, false));

        bool released = WaitUntil(() => !coordinator.IsSuppressing && sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5));

        toReceiver.Dispose();
        receiverRun.Wait(TimeSpan.FromSeconds(5));

        bool ok = entered && suppresses && swallowed && injected && released;
        if (!ok)
            Note($"coordenador: Remote {entered}, suprime {suppresses}, engoliu {swallowed}, injetou {injected}, soltou {released}.");

        _ = now;
        return ok;
    }

    private static bool InputHooksDryRun()
    {
        var (absoluteX, absoluteY) = InputCoordinates.ToAbsolute(0.25, 0.75);
        bool coordinates = absoluteX == (int)Math.Round(0.25 * 65535) && absoluteY == (int)Math.Round(0.75 * 65535);

        var sink = new Win32InputSink(dryRun: true);
        sink.Move(0.5, 0.5);
        sink.Key(0x1E, down: true, extended: false);
        sink.Button(InjectButton.Left, down: true);
        sink.ReleaseAll();
        bool sinkOk = sink.IsDryRun && sink.PendingKeys == 0 && sink.PendingButtons == 0;

        using var hooks = new InputHookThread(
            onMouse: _ => false,
            onKey: _ => false,
            dryRun: true);

        if (!hooks.Start(out var error))
        {
            Note("hooks de input: não instalaram neste ambiente (" + error + ").");
            return coordinates && sinkOk;
        }

        bool started = hooks.IsRunning && hooks.IsDryRun && hooks.SuppressedEvents == 0;
        hooks.Stop();
        bool stopped = !hooks.IsRunning;

        if (!(coordinates && sinkOk && started && stopped))
            Note($"input dry-run: coordenadas {coordinates}, sink {sinkOk}, ganchos {started}, parada {stopped}.");

        return coordinates && sinkOk && started && stopped;
    }

    private static bool InputSessionRoundTrip()
    {
        var (toReceiver, atReceiver) = MemoryPipe.CreatePair();
        var sink = new RecordingInputSink();

        using var receiver = new InputReceiver(atReceiver, sink);
        var run = receiver.RunAsync(CancellationToken.None);
        using var sender = new InputSender(toReceiver);

        bool entered = sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult();
        if (!entered)
        {
            Note("input: ENTER não foi confirmado.");
            return false;
        }

        sender.SendKeyAsync(0x1E, down: true, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendKeyAsync(0x1E, down: false, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendButtonAsync(InjectButton.Left, down: true, 0.6, 0.6, CancellationToken.None).GetAwaiter().GetResult();

        bool typed = WaitUntil(() => sink.Events.Any(item => item.StartsWith("key 30")), TimeSpan.FromSeconds(5));

        sender.LeaveAsync("selftest", CancellationToken.None).GetAwaiter().GetResult();
        bool released = WaitUntil(() => sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5));

        toReceiver.Dispose();
        run.Wait(TimeSpan.FromSeconds(5));

        bool ok = typed && released && !receiver.IsControlling;
        if (!ok)
            Note($"input: ENTER {entered}, tecla {typed}, soltura {released}, controlando {receiver.IsControlling}.");

        return ok;
    }

    private static bool ClipboardMessages()
    {
        const string text = "linha 1`nlinha 2 — ação";
        var item = new ClipboardText("abc123", text, ClipboardProtocol.HashText(text));

        bool roundTrip = ClipboardProtocol.TryParseInline(ClipboardProtocol.BuildInline(item), out var parsed, out _)
                         && parsed is not null
                         && parsed.Text == text
                         && parsed.Sha256 == item.Sha256;

        string atLimit = new('a', ClipboardProtocol.MaxInlineChars);
        bool limitOk = ClipboardProtocol.TryParseInline(
            ClipboardProtocol.BuildInline(new ClipboardText("abc123", atLimit, ClipboardProtocol.HashText(atLimit))), out _, out _);

        bool overLimitRefused = false;
        try
        {
            string over = new('a', ClipboardProtocol.MaxInlineChars + 1);
            ClipboardProtocol.BuildInline(new ClipboardText("abc123", over, ClipboardProtocol.HashText(over)));
        }
        catch (ArgumentOutOfRangeException)
        {
            overLimitRefused = true;
        }

        bool badHashRefused = false;
        try
        {
            ClipboardProtocol.BuildInline(new ClipboardText("abc123", "x", "curto"));
        }
        catch (ArgumentException)
        {
            badHashRefused = true;
        }

        if (!(roundTrip && limitOk && overLimitRefused && badHashRefused))
            Note($"clipboard: ida/volta {roundTrip}, limite {limitOk}, acima do limite {overLimitRefused}, hash {badHashRefused}.");

        return roundTrip && limitOk && overLimitRefused && badHashRefused;
    }

    private static bool ClipboardPrivacy()
    {
        var policy = new ClipboardPolicy { PausedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "keepass" } };

        bool normal = ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("texto", 0, false, "chrome"), policy) == ClipboardFilterResult.Allowed;
        bool disabled = ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("x", 0, false, null), ClipboardPolicy.Disabled) == ClipboardFilterResult.Disabled;
        bool marker = ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("x", 0, true, "chrome"), policy) == ClipboardFilterResult.PrivateMarker;
        bool secret = ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("x", 0, false, "chrome", true), policy) == ClipboardFilterResult.SecretMarker;
        bool paused = ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("x", 0, false, "KeePass"), policy) == ClipboardFilterResult.PausedApp;
        bool tooLarge = ClipboardPrivacyFilter.Evaluate(
            new ClipboardCandidate(new string('a', ClipboardProtocol.MaxInlineChars + 1), 0, false, "chrome"), policy) == ClipboardFilterResult.TooLarge;

        if (!(normal && disabled && marker && secret && paused && tooLarge))
            Note($"clipboard privacidade: normal {normal}, desligado {disabled}, marcador {marker}, secreto {secret}, pausado {paused}, grande {tooLarge}.");

        return normal && disabled && marker && secret && paused && tooLarge;
    }

    private static bool ClipboardSyncRules()
    {
        string Hash(char value) => new(value, 64);

        var state = new ClipboardSyncState();

        bool first = state.EvaluateLocal(Hash('a'), 1000) == ClipboardLocalDecision.Transmit;
        bool duplicate = state.EvaluateLocal(Hash('a'), 1100) == ClipboardLocalDecision.SuppressDuplicate;

        state.MarkApplied("par", 2, Hash('b'));
        bool echo = state.EvaluateLocal(Hash('b'), 1200) == ClipboardLocalDecision.SuppressEcho;

        bool applied = state.EvaluateRemote("par", 3, Hash('c'), 9000) == ClipboardRemoteDecision.Apply;
        state.MarkApplied("par", 3, Hash('c'));
        bool duplicateRemote = state.EvaluateRemote("par", 3, Hash('c'), 9100) == ClipboardRemoteDecision.IgnoreDuplicate;
        bool outOfOrder = state.EvaluateRemote("par", 2, Hash('d'), 9200) == ClipboardRemoteDecision.IgnoreOutOfOrder;

        var grace = new ClipboardSyncState();
        grace.MarkLocalCopy(Hash('e'), 1000);
        bool keepLocal = grace.EvaluateRemote("par", 9, Hash('f'), 1500) == ClipboardRemoteDecision.KeepLocalCopy;

        if (!(first && duplicate && echo && applied && duplicateRemote && outOfOrder && keepLocal))
            Note($"clipboard regras: primeiro {first}, duplicado {duplicate}, eco {echo}, aplicado {applied}, "
                 + $"duplicado remoto {duplicateRemote}, fora de ordem {outOfOrder}, cópia local {keepLocal}.");

        return first && duplicate && echo && applied && duplicateRemote && outOfOrder && keepLocal;
    }

    private static bool TransferResume()
    {
        string sourceDirectory = TempDirectory();
        string targetDirectory = TempDirectory();
        try
        {
            Directory.CreateDirectory(sourceDirectory);
            var content = new byte[80_000];
            Random.Shared.NextBytes(content);

            string source = Path.Combine(sourceDirectory, "retoma.bin");
            File.WriteAllBytes(source, content);

            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)).ToLowerInvariant();
            var store = new PartialTransferStore(StagingFile.StagingDirectory(targetDirectory));
            var offer = new TransferOffer("aaaa1111", "retoma.bin", content.Length, hash);

            // Primeira tentativa: dois blocos e o canal cai.
            var (firstSender, firstReceiver) = MemoryPipe.CreatePair();
            var firstReceive = FileTransferDriver.ReceiveAsync(firstReceiver, targetDirectory, "par", _ => true, partials: store);

            firstSender.SendAsync(ConnectKinds.TransferOffer, FileTransferProtocol.BuildOffer(offer), CancellationToken.None).GetAwaiter().GetResult();
            firstSender.ReceiveAsync(CancellationToken.None).GetAwaiter().GetResult();

            int chunk = FileSender.DefaultChunkBytes;
            firstSender.SendAsync(ConnectKinds.Chunk, FileTransferProtocol.BuildChunk(offer.TransferId, 0, 0, content[..chunk]), CancellationToken.None).GetAwaiter().GetResult();
            firstSender.SendAsync(ConnectKinds.Chunk, FileTransferProtocol.BuildChunk(offer.TransferId, 1, chunk, content[chunk..(chunk * 2)]), CancellationToken.None).GetAwaiter().GetResult();
            firstSender.Dispose();

            if (!firstReceive.Wait(TimeSpan.FromSeconds(10)))
            {
                Note("retomada: a primeira tentativa não terminou.");
                return false;
            }

            string key = PartialTransferStore.ComputeKey("par", offer.FileName, offer.Size, offer.Sha256);
            var partial = store.Find(key);
            if (partial is null || partial.VerifiedBytes != chunk * 2)
            {
                Note("retomada: parcial não ficou com os bytes esperados (" + (partial?.VerifiedBytes.ToString() ?? "nulo") + ").");
                return false;
            }

            // Segunda tentativa: retoma do offset verificado e conclui.
            if (!FileSender.TryCreate(source, out var sender, out var senderError) || sender is null)
            {
                Note("retomada: não preparou o emissor: " + senderError);
                return false;
            }

            using (sender)
            {
                var (secondSender, secondReceiver) = MemoryPipe.CreatePair();
                var send = FileTransferDriver.SendAsync(secondSender, sender, "par");
                var receive = FileTransferDriver.ReceiveAsync(secondReceiver, targetDirectory, "par", _ => true, partials: store);

                if (!Task.WaitAll([send, receive], TimeSpan.FromSeconds(20)))
                {
                    Note("retomada: não terminou a tempo.");
                    return false;
                }

                bool ok = receive.Result.Ok
                          && receive.Result.LocalPath is not null
                          && File.ReadAllBytes(receive.Result.LocalPath).SequenceEqual(content)
                          && store.Find(key) is null;

                if (!ok)
                    Note($"retomada: envio {send.Result.Outcome} ({send.Result.Error}), recebimento {receive.Result.Outcome} ({receive.Result.Error}).");

                return ok;
            }
        }
        finally
        {
            Cleanup(sourceDirectory);
            Cleanup(targetDirectory);
        }
    }

    private static bool FileTransferRoundTrip()
    {
        string sourceDirectory = TempDirectory();
        string targetDirectory = TempDirectory();
        try
        {
            var content = new byte[32 * 1024 + 7];
            Random.Shared.NextBytes(content);

            Directory.CreateDirectory(sourceDirectory);
            string source = Path.Combine(sourceDirectory, "selftest.bin");
            File.WriteAllBytes(source, content);

            if (!FileSender.TryCreate(source, out var sender, out var senderError) || sender is null)
            {
                Note("transferência: não preparou o emissor: " + senderError);
                return false;
            }

            using (sender)
            {
                var (senderSide, receiverSide) = MemoryPipe.CreatePair();
                var send = FileTransferDriver.SendAsync(senderSide, sender, "par");
                var receive = FileTransferDriver.ReceiveAsync(receiverSide, targetDirectory, "par", _ => true);

                if (!Task.WaitAll([send, receive], TimeSpan.FromSeconds(20)))
                {
                    Note("transferência: não terminou a tempo.");
                    return false;
                }

                bool ok = send.Result.Ok && receive.Result.Ok
                          && receive.Result.LocalPath is not null
                          && File.Exists(receive.Result.LocalPath)
                          && File.ReadAllBytes(receive.Result.LocalPath).SequenceEqual(content);

                if (!ok)
                    Note($"transferência: envio {send.Result.Outcome} ({send.Result.Error}), "
                         + $"recebimento {receive.Result.Outcome} ({receive.Result.Error}).");

                return ok;
            }
        }
        finally
        {
            Cleanup(sourceDirectory);
            Cleanup(targetDirectory);
        }
    }

    /// <summary>Par de transportes em memória para exercitar a transferência sem rede nem TLS.</summary>
    private sealed class MemoryPipe : IPeerTransport
    {
        private readonly System.Threading.Channels.Channel<ConnectFrame> _inbox =
            System.Threading.Channels.Channel.CreateUnbounded<ConnectFrame>();

        private MemoryPipe? _peer;

        public static (MemoryPipe Sender, MemoryPipe Receiver) CreatePair()
        {
            var first = new MemoryPipe();
            var second = new MemoryPipe();
            first._peer = second;
            second._peer = first;
            return (first, second);
        }

        public string RemoteId => "memoria";

        public Task SendAsync(string kind, string? payloadJson, CancellationToken token) =>
            _peer is null
                ? Task.FromException(new ObjectDisposedException(nameof(MemoryPipe)))
                : _peer._inbox.Writer.WriteAsync(new ConnectFrame(kind, null, null, 0, payloadJson), token).AsTask();

        public async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token)
        {
            try
            {
                var frame = await _inbox.Reader.ReadAsync(token).ConfigureAwait(false);
                return (ConnectFrameStatus.Frame, frame, null);
            }
            catch (System.Threading.Channels.ChannelClosedException)
            {
                return (ConnectFrameStatus.EndOfStream, null, "canal fechado");
            }
        }

        public void Dispose()
        {
            _inbox.Writer.TryComplete();
            _peer?._inbox.Writer.TryComplete();
        }
    }

    private static bool FileNameSafety()
    {
        bool cleaned = RemoteFileName.TryNormalize("C:\\\\pasta\\\\nota.txt", out var safe, out _)
                       && safe == "nota.txt";
        bool reserved = RemoteFileName.TryNormalize("CON.txt", out var reservedName, out _)
                        && reservedName == "_CON.txt";
        bool ads = !RemoteFileName.TryNormalize("nota.txt:stream", out _, out _);
        bool relative = !RemoteFileName.TryNormalize("..", out _, out _);
        bool longName = RemoteFileName.TryNormalize(new string('a', 300) + ".txt", out var truncated, out _)
                        && truncated!.Length <= RemoteFileName.MaxLength
                        && truncated.EndsWith(".txt", StringComparison.Ordinal);

        if (!(cleaned && reserved && ads && relative && longName))
            Note($"nome de arquivo: limpo {cleaned}, reservado {reserved}, ADS {ads}, relativo {relative}, longo {longName}.");

        return cleaned && reserved && ads && relative && longName;
    }

    private static bool IncomingFileRoundTrip()
    {
        string directory = TempDirectory();
        try
        {
            const string content = "arquivo de teste do selftest";
            string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

            if (!IncomingTransfer.TryCreate("st1", "selftest.txt", content.Length, hash, directory, out var transfer, out var createError) || transfer is null)
            {
                Note("recebimento: não criou a transferência: " + createError);
                return false;
            }

            string? finalPath;
            using (transfer)
            {
                if (!transfer.TryAppend(Encoding.UTF8.GetBytes(content), out var appendError))
                {
                    Note("recebimento: append falhou: " + appendError);
                    return false;
                }

                if (!transfer.TryComplete(out finalPath, out var completeError))
                {
                    Note("recebimento: conclusão falhou: " + completeError);
                    return false;
                }
            }

            bool ok = finalPath is not null
                      && File.Exists(finalPath)
                      && File.ReadAllText(finalPath) == content;

            // Hash errado não pode deixar arquivo final.
            if (!IncomingTransfer.TryCreate("st2", "quebrado.txt", content.Length, new string('0', 64), directory, out var broken, out _) || broken is null)
                return false;

            bool refused;
            using (broken)
            {
                broken.TryAppend(Encoding.UTF8.GetBytes(content), out _);
                refused = !broken.TryComplete(out var failedPath, out _) && failedPath is null;
            }

            bool clean = !File.Exists(Path.Combine(directory, "quebrado.txt"))
                         && !Directory.Exists(StagingFile.StagingDirectory(directory));

            if (!(ok && refused && clean))
                Note($"recebimento: publicado {ok}, hash recusado {refused}, pasta limpa {clean}.");

            return ok && refused && clean;
        }
        finally
        {
            Cleanup(directory);
        }
    }

    private static bool TransferHistoryRoundTrip()
    {
        string directory = TempDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);
            var record = new TransferRecord
            {
                TransferId = "st1",
                PeerId = new string('a', 64),
                Direction = TransferRecord.DirectionIncoming,
                FileName = "selftest.txt",
                Size = 10,
                VerifiedBytes = 10,
                State = "completed",
                StartedAtUtc = DateTimeOffset.UtcNow,
                FinishedAtUtc = DateTimeOffset.UtcNow,
            };

            if (!store.Append(record, out var error))
            {
                Note("histórico: append falhou: " + error);
                return false;
            }

            File.AppendAllText(store.FilePath, "{ linha quebrada" + Environment.NewLine);

            var recent = store.ReadRecent();
            return recent.Count == 1 && recent[0].TransferId == "st1" && recent[0].VerifiedBytes == 10;
        }
        finally
        {
            Cleanup(directory);
        }
    }

    private static DisplayLayout SyntheticLayout() => DisplayLayout.Create([
        new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080), true, 96),
        new DisplayInfo("B", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1080), false, 96),
    ]);

    private static bool DisplayGeometry()
    {
        var layout = DisplayLayout.Enumerate();
        if (layout.Monitors.Count == 0)
        {
            Note("monitores: este ambiente não expõe EnumDisplayMonitors; geometria sintética usada.");
            layout = SyntheticLayout();
        }

        bool sane = layout.Monitors.Count > 0
                    && !layout.VirtualBounds.IsEmpty
                    && layout.Monitors.All(monitor => !monitor.Bounds.IsEmpty && monitor.Dpi >= 48);

        var pair = SyntheticLayout();
        var left = pair.Monitors[0];
        var right = pair.Monitors[1];

        bool neighbor = pair.HasNeighborOn(left, ScreenEdge.Right) && !pair.HasNeighborOn(right, ScreenEdge.Right);
        bool crossing = EdgeGeometry.TryDetectCrossing(pair, left, 1919, 540, 2, out var edge) && edge.Edge == ScreenEdge.Right;

        var mapped = EdgeGeometry.MapToTarget(right, ScreenEdge.Right, edge.Fraction);
        bool inside = right.Bounds.Contains(mapped.X, mapped.Y);

        if (!(sane && neighbor && crossing && inside))
            Note($"geometria: monitores {layout.Monitors.Count} [{string.Join("; ", layout.Monitors.Select(m => m.Describe()))}]"
                 + $", virtual {layout.VirtualBounds}, vizinho {neighbor}, travessia {crossing}, destino dentro {inside}.");

        return sane && neighbor && crossing && inside;
    }

    private static bool CaptureStateMachine()
    {
        var layout = SyntheticLayout();
        var controller = new CaptureController();

        bool local = controller.State == CaptureState.Local && !controller.IsSuppressing;
        bool requested = controller.OnPointerMoved(layout, 1919, 540, 1000) == CaptureAction.SendEnter
                         && controller.State == CaptureState.EnterPending
                         && !controller.IsSuppressing;

        controller.OnEnterAck(accepted: true, 1010);
        bool remote = controller.State == CaptureState.Remote && controller.IsSuppressing;

        bool leave = controller.OnRemotePosition(0, 0.5, 1100) == CaptureAction.SendLeave
                     && controller.State == CaptureState.ReturnPending;

        controller.OnLeave(1200);
        bool back = controller.State == CaptureState.Local && !controller.IsSuppressing;

        controller.OnPointerMoved(layout, 1919, 540, 5000);
        bool released = controller.EmergencyRelease("selftest", 5100) == CaptureAction.ReleaseAll
                        && controller.State == CaptureState.Local;

        bool ok = local && requested && remote && leave && back && released;
        if (!ok)
            ConnectLog.Warn($"Connect selftest: captura falhou (local {local}, pedido {requested}, remoto {remote}, "
                            + $"leave {leave}, volta {back}, liberação {released}).");

        return ok;
    }

    private static bool InjectedKeys()
    {
        var state = new InjectedInputState();
        state.KeyDown(0x1E, extended: false);
        state.ButtonDown(InjectButton.Left);

        var releases = state.TakeReleaseAll();

        return releases.Count == 2
               && releases.Any(item => item.IsKey && item.ScanCode == 0x1E)
               && releases.Any(item => !item.IsKey && item.Button == InjectButton.Left)
               && state.IsEmpty;
    }

    private static bool InputMessages()
    {
        bool batch = InputProtocol.TryParseMoveBatch(
                         InputProtocol.BuildMoveBatch(1, 2, [new MovePoint(0.1, 0.9)]),
                         out var parsedBatch,
                         out _)
                     && parsedBatch is { Points.Count: 1 };

        bool key = InputProtocol.TryParseKey(InputProtocol.BuildKey(0x1E, down: true, extended: false), out var parsedKey, out _)
                   && parsedKey is { ScanCode: 0x1E, Down: true };

        bool rejectsOutside = !InputProtocol.TryParseMoveBatch("{\"epoch\":0,\"seq\":0,\"points\":[{\"x\":2,\"y\":0}]}", out _, out _);
        bool rejectsHuge = false;
        try
        {
            InputProtocol.BuildMoveBatch(0, 0, Enumerable.Range(0, InputProtocol.MaxMovePoints + 1).Select(_ => new MovePoint(0.5, 0.5)).ToList());
        }
        catch (ArgumentOutOfRangeException)
        {
            rejectsHuge = true;
        }

        return batch && key && rejectsOutside && rejectsHuge;
    }

    private static bool AgentPairingWindow()
    {
        string directory = TempDirectory();
        try
        {
            using var identity = NewIdentity();
            using var agent = new ConnectAgent(identity, new PeerStore(directory), port: 0);

            if (agent.IsPairingOpen) return false;

            agent.OpenPairingWindow(TimeSpan.FromSeconds(30));
            bool opened = agent.IsPairingOpen && agent.PairingRemaining > TimeSpan.FromSeconds(20);

            agent.OpenPairingWindow(TimeSpan.FromHours(2));
            bool capped = agent.PairingRemaining <= TimeSpan.FromMinutes(10);

            agent.ClosePairingWindow();
            return opened && capped && !agent.IsPairingOpen;
        }
        finally
        {
            Cleanup(directory);
        }
    }

    private static bool AgentRefusesWithoutKeystore()
    {
        string directory = TempDirectory();
        try
        {
            using var identity = NewIdentity();
            using var agent = new ConnectAgent(identity, new PeerStore(directory), port: 0);

            if (identity.CanServeTls)
            {
                Note("agente: este ambiente tem keystore; a recusa sem keystore não se aplica.");
                return true;
            }

            return !agent.CanListen
                   && !agent.Start(out var error)
                   && !agent.IsRunning
                   && error is not null
                   && error.Contains("keystore", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Cleanup(directory);
        }
    }

    private static bool AgentPairingRoundTrip()
    {
        string directoryA = TempDirectory();
        string directoryB = TempDirectory();
        try
        {
            using var alice = NewIdentity();
            using var bob = NewIdentity();
            if (!alice.CanServeTls || !bob.CanServeTls)
            {
                Note("agente: sem keystore de usuário o TLS servidor não sobe; pareamento entre agentes fica para a máquina real.");
                return true;
            }

            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);
            using var agentA = new ConnectAgent(alice, storeA, port: FreeTcpPort());
            using var agentB = new ConnectAgent(bob, storeB, port: FreeTcpPort());

            bool startedA = agentA.Start(out var errorA);
            bool startedB = agentB.Start(out var errorB);
            if (!startedA || !startedB)
            {
                ConnectLog.Warn("Connect selftest: agentes não subiram (" + (errorA ?? "sem erro em A") + " / " + (errorB ?? "sem erro em B") + ").");
                return false;
            }

            PairingAttempt? incoming = null;
            agentA.PairingRequested += attempt => incoming = attempt;
            agentA.OpenPairingWindow(TimeSpan.FromSeconds(30));

            var (outgoing, connectError) = agentB
                .ConnectForPairingAsync("127.0.0.1", agentA.Port, TimeSpan.FromSeconds(15), CancellationToken.None)
                .GetAwaiter().GetResult();

            if (outgoing is null)
            {
                ConnectLog.Warn("Connect selftest: conexão de pareamento falhou: " + connectError);
                return false;
            }

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (incoming is null && DateTime.UtcNow < deadline) Thread.Sleep(50);
            if (incoming is null)
            {
                ConnectLog.Warn("Connect selftest: o agente não entregou o pareamento pendente.");
                outgoing.Dispose();
                return false;
            }

            if (!string.Equals(outgoing.Sas, incoming.Sas, StringComparison.Ordinal))
            {
                ConnectLog.Warn("Connect selftest: SAS diferente entre os dois agentes.");
                outgoing.Dispose();
                incoming.Dispose();
                return false;
            }

            var left = Task.Run(() => outgoing.Confirm(true));
            var right = Task.Run(() => incoming.Confirm(true));
            Task.WaitAll([left, right], TimeSpan.FromSeconds(30));

            bool pinned = storeA.IsPaired(bob.Id) && storeB.IsPaired(alice.Id);
            if (!(left.Result.Success && right.Result.Success && pinned))
            {
                ConnectLog.Warn($"Connect selftest: pareamento entre agentes falhou ({left.Result.Error}; {right.Result.Error}).");
            }

            return left.Result.Success && right.Result.Success && pinned;
        }
        finally
        {
            Cleanup(directoryA);
            Cleanup(directoryB);
        }
    }

    private static int FreeTcpPort()
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }
        catch (SocketException)
        {
            return 0;
        }
    }

    private static string TempDirectory() =>
        Path.Combine(Path.GetTempPath(), "sysguard-connect-selftest-" + Guid.NewGuid().ToString("N"));

    private static void Cleanup(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // %TEMP% se vira.
        }
    }

    private static DiscoveryService BuildDiagnosticPeer(string name, int port, int otherPort) =>        new(new DiscoveryOptions
        {
            Port = port,
            DeviceName = name,
            AppMajor = 1,
            AppMinor = 1,
            AllowLoopback = true,
            SendToInterfaceBroadcast = false,
            AnnounceInterval = TimeSpan.FromMilliseconds(600),
            PresenceTtl = TimeSpan.FromSeconds(6),
            ExtraTargets = [new IPEndPoint(IPAddress.Loopback, otherPort)],
        });

    private static int FreeUdpPort()
    {
        try
        {
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)probe.LocalEndPoint!).Port;
        }
        catch (SocketException)
        {
            return 0;
        }
    }
}
