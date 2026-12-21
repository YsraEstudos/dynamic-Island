namespace SysGuard.Tests;

using System.Net;
using System.Net.Sockets;
using System.Text;
using SysGuard.Connect;

public sealed class ConnectIdentityTests
{
    [Fact]
    public void Id_is_the_sha256_of_the_spki()
    {
        using var identity = ConnectIdentity.CreateNew();

        string expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(identity.Spki)).ToLowerInvariant();

        Assert.Equal(expected, identity.Id);
        Assert.Equal(64, identity.Id.Length);
        Assert.Equal(identity.Id, ConnectIdentity.ComputeId(identity.Spki));
        Assert.Equal(identity.Id, ConnectIdentity.ComputeIdFromBase64(identity.SpkiBase64));
    }

    [Fact]
    public void Fingerprint_is_grouped_and_matches_the_id()
    {
        using var identity = ConnectIdentity.CreateNew();

        Assert.Equal(16, identity.Fingerprint.Split(' ').Length);
        Assert.Equal(identity.Id.ToUpperInvariant().Replace("-", string.Empty), identity.Fingerprint.Replace(" ", string.Empty));
    }

    [Fact]
    public void Signature_round_trip_works_and_rejects_tampering()
    {
        using var identity = ConnectIdentity.CreateNew();
        var payload = Encoding.UTF8.GetBytes("transcript de teste");

        var signature = identity.Sign(payload);

        Assert.True(ConnectIdentity.TryVerify(identity.Spki, payload, signature));
        Assert.False(ConnectIdentity.TryVerify(identity.Spki, Encoding.UTF8.GetBytes("outro"), signature));

        var other = ConnectIdentity.CreateNew();
        try
        {
            Assert.False(ConnectIdentity.TryVerify(other.Spki, payload, signature));
        }
        finally
        {
            other.Dispose();
        }
    }

    [Fact]
    public void Recreating_the_certificate_with_the_same_key_keeps_the_id()
    {
        using var identity = ConnectIdentity.CreateNew();
        var pkcs8 = identity.ExportPrivateKey();

        Assert.True(ConnectIdentity.TryLoad(pkcs8, null, out var reloaded, out var error), error);
        using var second = reloaded!;

        Assert.Equal(identity.Id, second.Id);
        Assert.Equal(identity.SpkiBase64, second.SpkiBase64);
        Assert.True(second.Certificate.HasPrivateKey);
    }

    [Fact]
    public void Certificate_from_another_key_is_discarded()
    {
        using var first = ConnectIdentity.CreateNew();
        using var second = ConnectIdentity.CreateNew();

        // Chave da segunda com o certificado da primeira: o certificado não casa e é refeito.
        Assert.True(ConnectIdentity.TryLoad(second.ExportPrivateKey(), first.Certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Cert), out var identity, out var error), error);
        using var loaded = identity!;

        Assert.Equal(second.Id, loaded.Id);
        Assert.Equal(second.SpkiBase64, loaded.SpkiBase64);
    }

    [Fact]
    public void Invalid_private_key_is_refused()
    {
        Assert.False(ConnectIdentity.TryLoad([1, 2, 3, 4], null, out var identity, out var error));
        Assert.Null(identity);
        Assert.NotNull(error);
    }

    [Fact]
    public void Identity_store_create_save_reload_keeps_the_id()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new IdentityStore(directory);
            var created = store.LoadOrCreate(out bool wasCreated, out var createError);
            Assert.NotNull(created);
            Assert.True(wasCreated, createError);

            string id = created!.Id;
            created.Dispose();

            var reloaded = store.TryLoad(out var loadError);
            Assert.True(reloaded is not null, loadError);
            Assert.Equal(id, reloaded!.Id);
            Assert.True(reloaded.Certificate.HasPrivateKey);
            reloaded.Dispose();

            Assert.True(File.Exists(Path.Combine(directory, IdentityStore.KeyFileName)));
            Assert.True(File.Exists(Path.Combine(directory, IdentityStore.CertificateFileName)));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Identity_store_recovers_from_a_corrupted_key()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllBytes(Path.Combine(directory, IdentityStore.KeyFileName), [9, 9, 9, 9, 9]);

            var store = new IdentityStore(directory);
            var identity = store.LoadOrCreate(out bool created, out _);

            Assert.NotNull(identity);
            Assert.True(created);
            Assert.True(identity!.Id.Length == 64);
            identity.Dispose();
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void The_private_key_file_is_not_plain_pkcs8()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new IdentityStore(directory);
            var identity = store.LoadOrCreate(out _, out _);
            Assert.NotNull(identity);

            var raw = identity!.ExportPrivateKey();
            var stored = File.ReadAllBytes(Path.Combine(directory, IdentityStore.KeyFileName));
            identity.Dispose();

            Assert.False(stored.AsSpan().SequenceEqual(raw));
            Assert.True(stored.Length > raw.Length);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}

public sealed class ConnectFrameTests
{
    [Fact]
    public void Encode_and_parse_round_trip()
    {
        var bytes = ConnectFrameCodec.Encode(ConnectKinds.Ping, "{\"a\":1}", seq: 7, requestId: "r1", sessionId: "s1");
        Assert.Equal(4 + System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(bytes), bytes.Length);

        var body = bytes.AsSpan(4);
        var (status, frame, error) = ConnectFrameCodec.Parse(body);

        Assert.Equal(ConnectFrameStatus.Frame, status);
        Assert.Null(error);
        Assert.NotNull(frame);
        Assert.Equal(ConnectKinds.Ping, frame!.Kind);
        Assert.Equal(7, frame.Seq);
        Assert.Equal("r1", frame.RequestId);
        Assert.Equal("s1", frame.SessionId);
        Assert.Equal("{\"a\":1}", frame.PayloadJson);
    }

    [Fact]
    public void Null_payload_round_trips()
    {
        var bytes = ConnectFrameCodec.Encode(ConnectKinds.Pong);
        var (status, frame, _) = ConnectFrameCodec.Parse(bytes.AsSpan(4));

        Assert.Equal(ConnectFrameStatus.Frame, status);
        Assert.Null(frame!.PayloadJson);
    }

    [Fact]
    public async Task Read_refuses_a_length_above_the_ceiling_before_allocating()
    {
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 0x7F, 0xFF, 0xFF, 0xFF });
        stream.Position = 0;

        var (status, frame, error) = await ConnectFrameCodec
            .ReadAsync(stream, ConnectFrameCodec.MaxControlBytes, CancellationToken.None);

        Assert.Equal(ConnectFrameStatus.TooLarge, status);
        Assert.Null(frame);
        Assert.NotNull(error);
    }

    [Fact]
    public async Task Read_reports_end_of_stream()
    {
        using var stream = new MemoryStream();

        var (status, frame, _) = await ConnectFrameCodec
            .ReadAsync(stream, ConnectFrameCodec.MaxControlBytes, CancellationToken.None);

        Assert.Equal(ConnectFrameStatus.EndOfStream, status);
        Assert.Null(frame);
    }

    [Fact]
    public async Task Read_reports_a_truncated_body()
    {
        var bytes = ConnectFrameCodec.Encode(ConnectKinds.Ping);
        using var stream = new MemoryStream(bytes.AsSpan(0, bytes.Length - 3).ToArray());

        var (status, _, _) = await ConnectFrameCodec
            .ReadAsync(stream, ConnectFrameCodec.MaxControlBytes, CancellationToken.None);

        Assert.Equal(ConnectFrameStatus.Invalid, status);
    }

    [Theory]
    [InlineData("{\"v\":1,\"kind\":\"PING\",\"requestId\":null,\"sessionId\":null,\"seq\":0,\"payload\":null,\"extra\":1}")]
    [InlineData("{\"v\":1,\"kind\":\"NOPE\",\"requestId\":null,\"sessionId\":null,\"seq\":0,\"payload\":null}")]
    [InlineData("{\"v\":2,\"kind\":\"PING\",\"requestId\":null,\"sessionId\":null,\"seq\":0,\"payload\":null}")]
    [InlineData("{\"v\":1,\"kind\":\"PING\",\"requestId\":null,\"sessionId\":null,\"seq\":-1,\"payload\":null}")]
    [InlineData("{\"v\":1,\"kind\":\"PING\",\"requestId\":null,\"sessionId\":null,\"payload\":null}")]
    [InlineData("{\"v\":1,\"kind\":\"PING\",\"requestId\":null,\"sessionId\":null,\"seq\":0}")]
    [InlineData("{\"v\":1,\"kind\":\"PING\",\"kind\":\"PONG\",\"requestId\":null,\"sessionId\":null,\"seq\":0,\"payload\":null}")]
    [InlineData("{\"v\":1,\"kind\":\"PING\",\"requestId\":\"a\",\"requestId\":\"b\",\"sessionId\":null,\"seq\":0,\"payload\":null}")]
    [InlineData("[]")]
    [InlineData("lixo")]
    [InlineData("{\"v\":1.5,\"kind\":\"PING\",\"requestId\":null,\"sessionId\":null,\"seq\":0,\"payload\":null}")]
    public void Parse_refuses_malformed_envelopes(string json)
    {
        var (status, frame, error) = ConnectFrameCodec.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal(ConnectFrameStatus.Invalid, status);
        Assert.Null(frame);
        Assert.NotNull(error);
    }

    [Fact]
    public void Parse_refuses_an_oversized_body()
    {
        var body = new byte[ConnectFrameCodec.MaxControlBytes + 1];

        var (status, _, _) = ConnectFrameCodec.Parse(body);

        Assert.Equal(ConnectFrameStatus.TooLarge, status);
    }

    [Fact]
    public void Parse_refuses_ids_with_control_characters()
    {
        string json = "{\"v\":1,\"kind\":\"PING\",\"requestId\":\"a\\u0001b\",\"sessionId\":null,\"seq\":0,\"payload\":null}";

        var (status, _, error) = ConnectFrameCodec.Parse(Encoding.UTF8.GetBytes(json));

        Assert.Equal(ConnectFrameStatus.Invalid, status);
        Assert.Contains("controle", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Encode_refuses_unknown_kind()
    {
        Assert.Throws<ArgumentException>(() => ConnectFrameCodec.Encode("NAO_EXISTE"));
    }

    [Fact]
    public void Only_control_messages_are_allowed_before_pairing()
    {
        Assert.True(ConnectKinds.IsAllowedBeforePairing(ConnectKinds.PairConfirm));
        Assert.True(ConnectKinds.IsAllowedBeforePairing(ConnectKinds.PairReject));
        Assert.True(ConnectKinds.IsAllowedBeforePairing(ConnectKinds.Error));
        Assert.True(ConnectKinds.IsAllowedBeforePairing(ConnectKinds.Ping));
        Assert.False(ConnectKinds.IsAllowedBeforePairing(ConnectKinds.Revoke));
        Assert.False(ConnectKinds.IsAllowedBeforePairing(ConnectKinds.Hello));
    }
}

public sealed class PeerStoreTests
{
    private static PeerRecord Sample(string name = "NOTEBOOK") => new()
    {
        Id = ConnectIdentity.ComputeId(Guid.NewGuid().ToByteArray().Concat(Guid.NewGuid().ToByteArray()).ToArray()),
        DisplayName = name,
        SpkiBase64 = Convert.ToBase64String(Guid.NewGuid().ToByteArray()),
        Fingerprint = "AAAA BBBB CCCC",
        Capabilities = ConnectCapability.Preview,
        Authorizations = new PeerAuthorizations(Input: false, Clipboard: true),
        PairedAtUtc = DateTimeOffset.UtcNow,
    };

    [Fact]
    public void Upsert_and_read_a_peer()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PeerStore(directory);
            var peer = Sample();

            Assert.True(store.Upsert(peer, out var error), error);
            Assert.True(store.TryGet(peer.Id, out var loaded));
            Assert.Equal(peer.DisplayName, loaded!.DisplayName);
            Assert.True(loaded.Authorizations.Clipboard);
            Assert.False(loaded.Authorizations.Input);
            Assert.True(store.IsPaired(peer.Id));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Peers_persist_across_instances()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var peer = Sample("PC-DA-SALA");
            Assert.True(new PeerStore(directory).Upsert(peer, out _));

            var reopened = new PeerStore(directory);
            Assert.True(reopened.TryGet(peer.Id, out var loaded));
            Assert.Equal("PC-DA-SALA", loaded!.DisplayName);
            Assert.Equal(peer.Authorizations, loaded.Authorizations);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Remove_revokes_the_peer_and_persists()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var peer = Sample();
            var store = new PeerStore(directory);
            store.Upsert(peer, out _);

            Assert.True(store.Remove(peer.Id, out bool removed));
            Assert.True(removed);
            Assert.False(store.IsPaired(peer.Id));
            Assert.False(new PeerStore(directory).IsPaired(peer.Id));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Corrupted_file_starts_empty_instead_of_throwing()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, PeerStore.FileName), "{ isto não é json");

            var store = new PeerStore(directory);

            Assert.Equal(0, store.Count);
            Assert.True(store.Upsert(Sample(), out _));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void A_peer_with_an_invalid_id_is_refused()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PeerStore(directory);
            var peer = Sample() with { Id = "curto" };

            Assert.False(store.Upsert(peer, out var error));
            Assert.NotNull(error);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void The_store_respects_its_capacity()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new PeerStore(directory);
            for (int index = 0; index < PeerStore.MaxPeers; index++) Assert.True(store.Upsert(Sample("P" + index), out _));

            Assert.False(store.Upsert(Sample("EXCEDENTE"), out var error));
            Assert.NotNull(error);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}

public sealed class HandshakeTranscriptTests
{
    private static string Id(byte seed) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData([seed])).ToLowerInvariant();

    [Fact]
    public void Sas_is_the_same_for_both_sides()
    {
        string clientId = Id(1);
        string serverId = Id(2);
        var clientNonce = HandshakeTranscript.RandomNonce();
        var serverNonce = HandshakeTranscript.RandomNonce();

        string fromClient = HandshakeTranscript.ComputeSas(1, 0, clientId, clientNonce, serverId, serverNonce);
        string fromServer = HandshakeTranscript.ComputeSas(1, 0, serverId, serverNonce, clientId, clientNonce);

        Assert.Equal(fromClient, fromServer);
        Assert.Equal(6, fromClient.Length);
        Assert.True(int.TryParse(fromClient, out _));
    }

    [Fact]
    public void Sas_changes_with_nonces_and_identities()
    {
        string clientId = Id(1);
        string serverId = Id(2);
        var nonce = HandshakeTranscript.RandomNonce();
        var other = HandshakeTranscript.RandomNonce();

        string baseline = HandshakeTranscript.ComputeSas(1, 0, clientId, nonce, serverId, other);
        Assert.NotEqual(baseline, HandshakeTranscript.ComputeSas(1, 0, clientId, other, serverId, nonce));
        Assert.NotEqual(baseline, HandshakeTranscript.ComputeSas(1, 0, Id(3), nonce, serverId, other));
        Assert.NotEqual(baseline, HandshakeTranscript.ComputeSas(2, 0, clientId, nonce, serverId, other));
    }

    [Fact]
    public void Transcript_differs_per_stage()
    {
        var clientHash = ConnectIdentity.Hash(Id(1));
        var serverHash = ConnectIdentity.Hash(Id(2));
        var clientNonce = HandshakeTranscript.RandomNonce();
        var serverNonce = HandshakeTranscript.RandomNonce();

        var server = HandshakeTranscript.Build(HandshakeTranscript.StageServer, 1, 0, clientHash, serverHash, clientNonce, serverNonce);
        var client = HandshakeTranscript.Build(HandshakeTranscript.StageClient, 1, 0, clientHash, serverHash, clientNonce, serverNonce);

        Assert.NotEqual(server, client);
        Assert.Equal(server.Length, client.Length);
        Assert.Equal(161, server.Length);
    }

    [Fact]
    public void Transcript_rejects_wrong_sizes()
    {
        var nonce = HandshakeTranscript.RandomNonce();

        Assert.Throws<ArgumentException>(() => HandshakeTranscript.Build(
            HandshakeTranscript.StageServer, 1, 0, new byte[31], new byte[32], nonce, nonce));
        Assert.Throws<ArgumentException>(() => HandshakeTranscript.Build(
            HandshakeTranscript.StageServer, 1, 0, new byte[32], new byte[32], new byte[16], nonce));
    }
}

public sealed class ConnectSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task Handshake_and_pairing_pin_both_sides()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            using var peer = new TestPeer(bob, storeB, pairingOpen: true);
            using var client = Connect(peer.Port, alice, storeA, pairingAllowed: true);
            using var server = peer.Accepted();

            Assert.True(client.HandshakeOk, client.HandshakeError);
            Assert.True(server.HandshakeOk, server.HandshakeError);
            var clientSession = client.Session!;
            var serverSession = server.Session!;
            Assert.NotEqual(string.Empty, clientSession.RemoteId);
            Assert.Equal(bob.Id, clientSession.RemoteId);
            Assert.Equal(alice.Id, serverSession.RemoteId);

            Assert.NotNull(clientSession.PairingSas);
            Assert.Equal(clientSession.PairingSas, serverSession.PairingSas);
            Assert.False(clientSession.IsPaired);

            var clientPair = Task.Run(() => clientSession.PairAsync(true, CancellationToken.None));
            var serverPair = Task.Run(() => serverSession.PairAsync(true, CancellationToken.None));
            await TestWait.WhenAll(TimeSpan.FromSeconds(25), null, clientPair, serverPair);

            var clientResult = await clientPair;
            var serverResult = await serverPair;
            Assert.True(clientResult.Success, clientResult.Error);
            Assert.True(serverResult.Success, serverResult.Error);
            Assert.True(storeA.IsPaired(bob.Id));
            Assert.True(storeB.IsPaired(alice.Id));
            Assert.Equal(bob.Fingerprint, storeA.All()[0].Fingerprint);
            Assert.Equal(PeerAuthorizations.None, storeA.All()[0].Authorizations);
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    [Fact]
    public void A_paired_session_skips_the_sas()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            Assert.True(storeA.Upsert(Record(bob.Id, bob.SpkiBase64, "Bob"), out _));
            Assert.True(storeB.Upsert(Record(alice.Id, alice.SpkiBase64, "Alice"), out _));

            using var peer = new TestPeer(bob, storeB, pairingOpen: false);
            using var client = Connect(peer.Port, alice, storeA, pairingAllowed: false);
            using var server = peer.Accepted();

            Assert.True(client.HandshakeOk, client.HandshakeError);
            Assert.True(client.Session!.IsPaired);
            Assert.Null(client.Session.PairingSas);
            Assert.Equal(string.Empty, client.Session.PairingSas ?? string.Empty);
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    [Fact]
    public void An_unknown_peer_is_refused_when_the_window_is_closed()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();

            using var peer = new TestPeer(bob, new PeerStore(directoryB), pairingOpen: false, expectFailure: true);
            var client = ConnectRaw(peer.Port, alice, new PeerStore(directoryA), pairingAllowed: true);

            Assert.False(client.Ok);
            Assert.Contains("pareamento", peer.AcceptedError ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    [Fact]
    public async Task Payload_before_pairing_is_refused()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();

            using var peer = new TestPeer(bob, new PeerStore(directoryB), pairingOpen: true);
            using var client = Connect(peer.Port, alice, new PeerStore(directoryA), pairingAllowed: true);
            using var server = peer.Accepted();

            await client.Session!.SendAsync(ConnectKinds.Revoke, null, CancellationToken.None);
            var (status, frame, error) = await server.Session!.ReceiveAsync(CancellationToken.None);

            Assert.Equal(ConnectFrameStatus.Invalid, status);
            Assert.Null(frame);
            Assert.Contains("antes do pareamento", error!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    [Fact]
    public async Task Payload_is_accepted_after_pairing()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            using var peer = new TestPeer(bob, storeB, pairingOpen: true);
            using var client = Connect(peer.Port, alice, storeA, pairingAllowed: true);
            using var server = peer.Accepted();

            var clientSession = client.Session!;
            var serverSession = server.Session!;
            var clientPair = Task.Run(() => clientSession.PairAsync(true, CancellationToken.None));
            var serverPair = Task.Run(() => serverSession.PairAsync(true, CancellationToken.None));
            await TestWait.WhenAll(TimeSpan.FromSeconds(25), null, clientPair, serverPair);

            await clientSession.SendAsync(ConnectKinds.Ping, null, CancellationToken.None);
            var (status, frame, error) = await serverSession.ReceiveAsync(CancellationToken.None);

            Assert.Equal(ConnectFrameStatus.Frame, status);
            Assert.Equal(ConnectKinds.Ping, frame!.Kind);
            Assert.Null(error);
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    [Fact]
    public async Task A_server_that_cannot_prove_the_identity_is_rejected()
    {
        // "Mallory" responde como se fosse Bob, mas assina com a própria chave.
        var directoryA = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            using var mallory = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);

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

                using var document = System.Text.Json.JsonDocument.Parse(hello.PayloadJson!);
                var root = document.RootElement;
                string clientSpki = root.GetProperty("spki").GetString()!;
                var clientNonce = Convert.FromBase64String(root.GetProperty("nonce").GetString()!);

                var serverNonce = HandshakeTranscript.RandomNonce();
                var transcript = HandshakeTranscript.Build(
                    HandshakeTranscript.StageServer, 1, 0,
                    ConnectIdentity.Hash(ConnectIdentity.ComputeIdFromBase64(clientSpki)),
                    ConnectIdentity.Hash(bob.Id),
                    clientNonce,
                    serverNonce);

                string payload = ConnectSession.BuildJson(writer =>
                {
                    writer.WriteNumber("protocolMajor", 1);
                    writer.WriteNumber("protocolMinor", 0);
                    writer.WriteString("name", "Bob-falso");
                    writer.WriteString("spki", bob.SpkiBase64);
                    writer.WriteString("nonce", Convert.ToBase64String(serverNonce));
                    writer.WriteBoolean("paired", false);
                    writer.WriteBoolean("pairingAllowed", true);
                    writer.WriteString("signature", Convert.ToBase64String(mallory.Sign(transcript)));
                });

                var frame = ConnectFrameCodec.Encode(ConnectKinds.HelloAck, payload, 1);
                stream.Write(frame);
                stream.Flush();
                Thread.Sleep(300);
            });

            var result = ConnectRaw(port, alice, storeA, pairingAllowed: true);

            Assert.False(result.Ok);
            Assert.Contains("assinatura do servidor", result.Error ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            await TestWait.WhenAll(TimeSpan.FromSeconds(10), null, attacker);
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
        }
    }

    [Fact]
    public async Task Revoking_removes_the_pin()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            using var peer = new TestPeer(bob, storeB, pairingOpen: true);
            using var client = Connect(peer.Port, alice, storeA, pairingAllowed: true);
            using var server = peer.Accepted();

            var clientSession = client.Session!;
            var serverSession = server.Session!;
            var clientPair = Task.Run(() => clientSession.PairAsync(true, CancellationToken.None));
            var serverPair = Task.Run(() => serverSession.PairAsync(true, CancellationToken.None));
            await TestWait.WhenAll(TimeSpan.FromSeconds(25), null, clientPair, serverPair);
            Assert.True(storeA.IsPaired(bob.Id));

            Assert.True(clientSession.Revoke());
            Assert.False(storeA.IsPaired(bob.Id));
            Assert.False(storeA.IsPaired(bob.Id));
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    private static PeerRecord Record(string id, string spkiBase64, string name) => new()
    {
        Id = id,
        DisplayName = name,
        SpkiBase64 = spkiBase64,
        Fingerprint = ConnectSession.FormatFingerprint(id),
        Capabilities = ConnectCapability.Preview,
        Authorizations = PeerAuthorizations.None,
        PairedAtUtc = DateTimeOffset.UtcNow,
    };
    [Fact]
    public async Task Pairing_clipboard_and_a_file_work_over_real_tcp()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        var targetDirectory = TestPaths.NewDirectory();
        var sourceDirectory = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            using var peer = new TestPeer(bob, storeB, pairingOpen: true);
            using var client = Connect(peer.Port, alice, storeA, pairingAllowed: true);
            using var server = peer.Accepted();

            var clientSession = client.Session!;
            var serverSession = server.Session!;
            var clientPair = Task.Run(() => clientSession.PairAsync(true, CancellationToken.None));
            var serverPair = Task.Run(() => serverSession.PairAsync(true, CancellationToken.None));
            await TestWait.WhenAll(TimeSpan.FromSeconds(25), null, clientPair, serverPair);
            Assert.True(clientSession.IsPaired);
            Assert.True(serverSession.IsPaired);

            // Clipboard pela rede: uma mensagem de texto.
            const string text = "olá pela rede — acentuação";
            string payload = ClipboardProtocol.BuildInline(
                new ClipboardText("abc123", text, ClipboardProtocol.HashText(text)));

            await clientSession.SendAsync(ConnectKinds.ClipInline, payload, CancellationToken.None);
            var (clipStatus, clipFrame, clipError) = await serverSession.ReceiveAsync(CancellationToken.None);

            Assert.Equal(ConnectFrameStatus.Frame, clipStatus);
            Assert.True(ClipboardProtocol.TryParseInline(clipFrame!.PayloadJson, out var received, out var clipParseError), clipParseError);
            Assert.Equal(text, received!.Text);
            Assert.Null(clipError);

            // Arquivo de 300 KB pelo mesmo socket (deve escolher o canal de blocos crus).
            var content = new byte[300 * 1024];
            Random.Shared.NextBytes(content);
            string source = Path.Combine(sourceDirectory, "pela-rede.bin");
            File.WriteAllBytes(source, content);

            Assert.True(FileSender.TryCreate(source, out var sender, out var senderError), senderError);
            using (sender)
            {
                var send = Task.Run(() => FileTransferDriver.SendAsync(clientSession, sender!, "par"));
                var receive = Task.Run(() => FileTransferDriver.ReceiveAsync(serverSession, targetDirectory, "par", accept: _ => true));

                await TestWait.WhenAll(TimeSpan.FromMinutes(2), "a transferência pela rede não terminou", send, receive);
                var receivedFile = await receive;
                Assert.True(receivedFile.Ok, receivedFile.Error);
                Assert.Equal(content, File.ReadAllBytes(receivedFile.LocalPath!));
            }
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
            TestPaths.TryDelete(targetDirectory);
            TestPaths.TryDelete(sourceDirectory);
        }
    }


    [Fact]
    public async Task A_refused_pairing_over_tcp_leaves_neither_side_paired()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            using var peer = new TestPeer(bob, storeB, pairingOpen: true);
            using var client = Connect(peer.Port, alice, storeA, pairingAllowed: true);
            using var server = peer.Accepted();

            // O usuário recusa dos dois lados: nada é pinado.
            var clientSession = client.Session!;
            var serverSession = server.Session!;
            var clientPair = Task.Run(() => clientSession.PairAsync(false, CancellationToken.None));
            var serverPair = Task.Run(() => serverSession.PairAsync(false, CancellationToken.None));
            await TestWait.WhenAll(TimeSpan.FromSeconds(25), null, clientPair, serverPair);

            Assert.False(clientSession.IsPaired);
            Assert.False(serverSession.IsPaired);
            Assert.Empty(storeA.All());
            Assert.Empty(storeB.All());

        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    [Fact]
    public async Task A_pinned_peer_reconnects_without_pairing_and_without_sas()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);

            // Primeira sessão: pareia.
            using (var peer = new TestPeer(bob, storeB, pairingOpen: true))
            using (var client = Connect(peer.Port, alice, storeA, pairingAllowed: true))
            using (var server = peer.Accepted())
            {
                var clientSession = client.Session!;
                var serverSession = server.Session!;
                var clientPair = Task.Run(() => clientSession.PairAsync(true, CancellationToken.None));
                var serverPair = Task.Run(() => serverSession.PairAsync(true, CancellationToken.None));
                await TestWait.WhenAll(TimeSpan.FromSeconds(25), null, clientPair, serverPair);
                Assert.True(storeB.IsPaired(alice.Id));
            }

            // Segunda sessão: pin existe, não há SAS e já pode trocar dados.
            using (var peer = new TestPeer(bob, storeB, pairingOpen: false))
            using (var client = Connect(peer.Port, alice, storeA, pairingAllowed: false))
            using (var server = peer.Accepted())
            {
                var clientSession = client.Session!;
                var serverSession = server.Session!;
                Assert.True(clientSession.IsPaired);
                Assert.True(serverSession.IsPaired);
                Assert.Null(clientSession.PairingSas);

                await clientSession.SendAsync(ConnectKinds.Ping, null, CancellationToken.None);
                var (status, frame, error) = await serverSession.ReceiveAsync(CancellationToken.None);

                Assert.Equal(ConnectFrameStatus.Frame, status);
                Assert.Equal(ConnectKinds.Ping, frame!.Kind);
                Assert.Null(error);
            }
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    private static SessionHandle ConnectRaw(int port, ConnectIdentity identity, PeerStore store, bool pairingAllowed)
    {
        var tcp = new TcpClient();
        tcp.Connect(IPAddress.Loopback, port);
        var session = new ConnectSession(tcp.GetStream(), identity, store, isClient: true, pairingAllowed, "127.0.0.1");
        var (ok, error) = session.HandshakeAsync(CancellationToken.None).GetAwaiter().GetResult();
        if (!ok)
        {
            session.Dispose();
            tcp.Dispose();
            return new SessionHandle(null, error);
        }

        return new SessionHandle(session, null);
    }

    private static SessionHandle Connect(int port, ConnectIdentity identity, PeerStore store, bool pairingAllowed) =>
        ConnectRaw(port, identity, store, pairingAllowed);

    private sealed record SessionHandle(ConnectSession? Session, string? Error) : IDisposable
    {
        public bool Ok => Session is not null;

        public bool HandshakeOk => Session is not null;

        public string? HandshakeError => Error;

        public void Dispose() => Session?.Dispose();
    }

    private sealed class TestPeer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly Task<ConnectSession?> _accept;

        public TestPeer(ConnectIdentity identity, PeerStore store, bool pairingOpen, bool expectFailure = false)
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;

            _accept = Task.Run(() =>
            {
                var tcp = _listener.AcceptTcpClient();
                var session = new ConnectSession(tcp.GetStream(), identity, store, isClient: false, pairingOpen, "127.0.0.1");
                var (ok, error) = session.HandshakeAsync(CancellationToken.None).GetAwaiter().GetResult();
                if (!ok)
                {
                    AcceptedError = error;
                    session.Dispose();
                    tcp.Dispose();
                    return null;
                }

                return session;
            });
        }

        public int Port { get; }

        public string? AcceptedError { get; private set; }

        public SessionHandle Accepted()
        {
            var session = _accept.GetAwaiter().GetResult();
            return session is null
                ? new SessionHandle(null, AcceptedError)
                : new SessionHandle(session, null);
        }

        public void Dispose()
        {
            _listener.Stop();
            try
            {
                _accept.Wait(TimeSpan.FromSeconds(3));
            }
            catch (AggregateException)
            {
                // Fim do teste.
            }
        }
    }
}

public sealed class SecureChannelCertificateTests
{
    [Fact]
    public void Matching_pin_is_accepted()
    {
        using var identity = ConnectIdentity.CreateNew();

        Assert.True(SecureChannel.ValidateServerCertificate(
            identity.Certificate, identity.Id, pairingAllowed: false, out var peerId, out var error));

        Assert.Equal(identity.Id, peerId);
        Assert.Null(error);
    }

    [Fact]
    public void A_different_fingerprint_is_refused()
    {
        using var identity = ConnectIdentity.CreateNew();
        using var other = ConnectIdentity.CreateNew();

        Assert.False(SecureChannel.ValidateServerCertificate(
            identity.Certificate, other.Id, pairingAllowed: true, out _, out var error));

        Assert.Contains("não corresponde", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_unknown_certificate_is_refused_outside_pairing()
    {
        using var identity = ConnectIdentity.CreateNew();

        Assert.False(SecureChannel.ValidateServerCertificate(identity.Certificate, null, pairingAllowed: false, out _, out var error));
        Assert.Contains("desconhecido", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_unknown_certificate_is_accepted_only_during_pairing()
    {
        using var identity = ConnectIdentity.CreateNew();

        Assert.True(SecureChannel.ValidateServerCertificate(identity.Certificate, null, pairingAllowed: true, out var peerId, out _));
        Assert.Equal(identity.Id, peerId);
    }

    [Fact]
    public void A_missing_certificate_is_refused()
    {
        Assert.False(SecureChannel.ValidateServerCertificate(null, null, pairingAllowed: true, out var peerId, out var error));
        Assert.Null(peerId);
        Assert.NotNull(error);
    }
}

public sealed class ConnectAgentTests
{
    [Fact]
    public void Pairing_window_opens_with_a_bounded_duration()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            using var identity = ConnectIdentity.CreateNew();
            using var agent = new ConnectAgent(identity, new PeerStore(directory), port: 0);

            Assert.False(agent.IsPairingOpen);

            agent.OpenPairingWindow(TimeSpan.FromSeconds(30));
            Assert.True(agent.IsPairingOpen);
            Assert.True(agent.PairingRemaining > TimeSpan.FromSeconds(25));

            agent.ClosePairingWindow();
            Assert.False(agent.IsPairingOpen);
            Assert.Equal(TimeSpan.Zero, agent.PairingRemaining);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void The_window_is_capped_between_15_seconds_and_10_minutes()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            using var identity = ConnectIdentity.CreateNew();
            using var agent = new ConnectAgent(identity, new PeerStore(directory), port: 0);

            agent.OpenPairingWindow(TimeSpan.FromMilliseconds(100));
            Assert.True(agent.PairingRemaining > TimeSpan.FromSeconds(10));

            agent.OpenPairingWindow(TimeSpan.FromHours(5));
            Assert.True(agent.PairingRemaining <= TimeSpan.FromMinutes(10));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void The_agent_refuses_to_listen_without_a_user_keystore()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            using var identity = ConnectIdentity.CreateNew();
            if (identity.CanServeTls)
            {
                Console.WriteLine("SKIP: este ambiente tem keystore; a recusa não se aplica.");
                return;
            }

            using var agent = new ConnectAgent(identity, new PeerStore(directory), port: 0);

            Assert.False(agent.CanListen);
            Assert.False(agent.Start(out var error));
            Assert.False(agent.IsRunning);
            Assert.NotNull(error);
            Assert.Contains("keystore", error!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Disconnecting_an_unknown_peer_is_a_no_op()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            using var identity = ConnectIdentity.CreateNew();
            using var agent = new ConnectAgent(identity, new PeerStore(directory), port: 0);

            Assert.Equal(0, agent.DisconnectPeer("nao-existe"));
            Assert.Equal(0, agent.DisconnectPeer(string.Empty));
            Assert.Equal(0, agent.SessionCount);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public async Task Two_agents_pair_over_loopback_when_the_keystore_allows()
    {
        var directoryA = TestPaths.NewDirectory();
        var directoryB = TestPaths.NewDirectory();
        try
        {
            using var alice = ConnectIdentity.CreateNew();
            using var bob = ConnectIdentity.CreateNew();
            if (!alice.CanServeTls || !bob.CanServeTls)
            {
                Console.WriteLine("SKIP: sem keystore de usuário o TLS servidor não sobe.");
                return;
            }

            var storeA = new PeerStore(directoryA);
            var storeB = new PeerStore(directoryB);
            using var agentA = new ConnectAgent(alice, storeA, port: FreePort());
            using var agentB = new ConnectAgent(bob, storeB, port: FreePort());

            Assert.True(agentA.Start(out var errorA), errorA);
            Assert.True(agentB.Start(out var errorB), errorB);

            PairingAttempt? incoming = null;
            agentA.PairingRequested += attempt => incoming = attempt;
            agentA.OpenPairingWindow(TimeSpan.FromSeconds(30));

            var (outgoing, error) = await agentB
                .ConnectForPairingAsync("127.0.0.1", agentA.Port, TimeSpan.FromSeconds(15), CancellationToken.None);

            Assert.True(outgoing is not null, error);

            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (incoming is null && DateTime.UtcNow < deadline) Thread.Sleep(50);

            Assert.NotNull(incoming);
            Assert.Equal(outgoing!.Sas, incoming!.Sas);

            var left = Task.Run(() => outgoing.Confirm(true));
            var right = Task.Run(() => incoming.Confirm(true));
            await TestWait.WhenAll(TimeSpan.FromSeconds(25), null, left, right);

            var leftResult = await left;
            var rightResult = await right;
            Assert.True(leftResult.Success, leftResult.Error);
            Assert.True(rightResult.Success, rightResult.Error);
            Assert.True(storeA.IsPaired(bob.Id));
            Assert.True(storeB.IsPaired(alice.Id));
        }
        finally
        {
            TestPaths.TryDelete(directoryA);
            TestPaths.TryDelete(directoryB);
        }
    }

    private static int FreePort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}
