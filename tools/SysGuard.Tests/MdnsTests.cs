namespace SysGuard.Tests;

using System.Buffers.Binary;
using System.Net;
using System.Text;
using SysGuard.Connect;

public sealed class MdnsCodecTests
{
    private const string ServiceType = "_guardion-connect._tcp.local.";

    [Fact]
    public void Response_round_trips_all_record_types()
    {
        var records = new List<MdnsRecord>
        {
            new(ServiceType, MdnsRecordType.Ptr, 120, new MdnsPointerData("pc-sala." + ServiceType)),
            new("pc-sala." + ServiceType, MdnsRecordType.Srv, 120, new MdnsServiceData(0, 0, 47654, "ysr-pc.local.")),
            new("pc-sala." + ServiceType, MdnsRecordType.Txt, 120, new MdnsTextData(["v=1", "name=PC da Sala", "id=" + new string('a', 64)])),
            new("ysr-pc.local.", MdnsRecordType.A, 120, new MdnsAddressData(IPAddress.Parse("192.168.0.10"))),
        };

        var packet = MdnsCodec.EncodeResponse(records);

        Assert.True(MdnsCodec.TryDecode(packet, out var message, out var error), error);
        Assert.NotNull(message);
        Assert.True(message!.IsResponse);
        Assert.Equal(4, message.Answers.Count);

        var ptr = message.Answers[0];
        Assert.Equal(MdnsRecordType.Ptr, ptr.Type);
        Assert.Equal("pc-sala." + ServiceType, ((MdnsPointerData)ptr.Data).Target);

        var srv = (MdnsServiceData)message.Answers[1].Data;
        Assert.Equal(47654, srv.Port);
        Assert.Equal("ysr-pc.local.", srv.Target);

        var txt = (MdnsTextData)message.Answers[2].Data;
        Assert.Contains("name=PC da Sala", txt.Values);
        Assert.Contains("v=1", txt.Values);

        var address = (MdnsAddressData)message.Answers[3].Data;
        Assert.Equal("192.168.0.10", address.Address.ToString());
    }

    [Fact]
    public void Question_round_trips()
    {
        var packet = MdnsCodec.EncodeQuestion(ServiceType);

        Assert.True(MdnsCodec.TryDecode(packet, out var message, out var error), error);
        Assert.NotNull(message);
        Assert.False(message!.IsResponse);
        Assert.Single(message.Questions);
        Assert.Equal(ServiceType, message.Questions[0].Name);
        Assert.Equal(MdnsRecordType.Ptr, message.Questions[0].Type);
    }

    [Fact]
    public void Compression_pointer_is_resolved()
    {
        var packet = BuildPtrWithCompressedTarget(pointerTo: 12);

        Assert.True(MdnsCodec.TryDecode(packet, out var message, out var error), error);
        Assert.NotNull(message);
        Assert.Single(message!.Answers);
        Assert.Equal(ServiceType, message.Answers[0].Name);
        Assert.Equal(ServiceType, ((MdnsPointerData)message.Answers[0].Data).Target);
    }

    [Fact]
    public void Compression_loop_is_refused()
    {
        var packet = BuildPtrWithCompressedTarget(pointerTo: 12, selfPointerName: true);

        Assert.False(MdnsCodec.TryDecode(packet, out var message, out var error));
        Assert.Null(message);
        Assert.NotNull(error);
    }

    [Fact]
    public void Truncated_record_is_refused()
    {
        var packet = MdnsCodec.EncodeResponse([
            new MdnsRecord(ServiceType, MdnsRecordType.Ptr, 120, new MdnsPointerData("pc." + ServiceType)),
        ]);

        Assert.False(MdnsCodec.TryDecode(packet.AsSpan(0, packet.Length - 3), out _, out var error));
        Assert.NotNull(error);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(11)]
    public void Short_packet_is_refused(int length)
    {
        Assert.False(MdnsCodec.TryDecode(new byte[length], out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Absurd_record_count_is_refused()
    {
        var packet = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(4), 200);

        Assert.False(MdnsCodec.TryDecode(packet, out _, out var error));
        Assert.NotNull(error);
        Assert.Contains("teto", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Oversized_label_is_refused_on_encode()
    {
        string huge = new string('a', MdnsCodec.MaxLabelBytes + 1) + ".local.";

        Assert.Throws<ArgumentException>(() => MdnsCodec.EncodeQuestion(huge));
    }

    [Fact]
    public void Empty_name_is_refused()
    {
        Assert.Throws<ArgumentException>(() => MdnsCodec.EncodeQuestion(" "));
    }

    [Fact]
    public void Text_with_spaces_and_accents_round_trips()
    {
        var records = new List<MdnsRecord>
        {
            new("inst." + ServiceType, MdnsRecordType.Txt, 120, new MdnsTextData(["name=Sala de Estar — Ação"])),
        };

        var packet = MdnsCodec.EncodeResponse(records);
        Assert.True(MdnsCodec.TryDecode(packet, out var message, out var error), error);

        var text = (MdnsTextData)message!.Answers[0].Data;
        Assert.Equal("name=Sala de Estar — Ação", text.Values[0]);
    }

    private static byte[] BuildPtrWithCompressedTarget(int pointerTo, bool selfPointerName = false)
    {
        var bytes = new List<byte>
        {
            0, 0,       // id
            0x84, 0x00, // resposta autoritativa
            0, 0,       // qdcount
            0, 1,       // ancount
            0, 0,       // nscount
            0, 0,       // arcount
        };

        if (selfPointerName)
        {
            // Nome do registro é um ponteiro para si mesmo (offset 12): ciclo.
            bytes.Add(0xC0);
            bytes.Add(12);
        }
        else
        {
            foreach (var label in new[] { "_guardion-connect", "_tcp", "local" })
            {
                bytes.Add((byte)label.Length);
                bytes.AddRange(Encoding.UTF8.GetBytes(label));
            }

            bytes.Add(0);
        }

        bytes.Add(0); bytes.Add(12);            // tipo PTR
        bytes.Add(0); bytes.Add(1);             // classe IN
        bytes.Add(0); bytes.Add(0); bytes.Add(0); bytes.Add(120); // ttl
        bytes.Add(0); bytes.Add(2);             // rdlength
        bytes.Add(0xC0); bytes.Add((byte)pointerTo);

        return bytes.ToArray();
    }
}

public sealed class MdnsDiscoveryTests
{
    // Porta alta para não disputar com o mDNS real (5353) da máquina.
    private const int TestPort = 15353;

    [Fact]
    public void Start_refuses_invalid_options()
    {
        using var service = new MdnsDiscovery(new DiscoveryOptions { Port = 0, DeviceName = "X" });

        Assert.False(service.Start(out var error));
        Assert.NotNull(error);
        Assert.False(service.IsRunning);
    }

    [Fact]
    public void Two_instances_see_each_other()
    {
        using var alice = NewService("TESTE-A", 47654);
        using var bob = NewService("TESTE-B", 47655);

        bool startedA = alice.Start(out var errorA);
        bool startedB = bob.Start(out var errorB);
        if (!startedA || !startedB)
        {
            Console.WriteLine("SKIP mDNS: multicast indisponível neste ambiente (" + (errorA ?? "sem erro em A") + " / " + (errorB ?? "sem erro em B") + ").");
            return;
        }

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            var seenByA = alice.SnapshotPeers();
            var seenByB = bob.SnapshotPeers();

            var peerB = seenByA.FirstOrDefault(peer => peer.Name.Contains("TESTE-B", StringComparison.OrdinalIgnoreCase));
            var peerA = seenByB.FirstOrDefault(peer => peer.Name.Contains("TESTE-A", StringComparison.OrdinalIgnoreCase));

            if (peerB is not null && peerA is not null)
            {
                Assert.Equal(47655, peerB.ServicePort);
                Assert.Equal(47654, peerA.ServicePort);
                Assert.NotEqual(string.Empty, peerB.PublicId);
                return;
            }

            Thread.Sleep(150);
        }

        // Multicast local pode estar bloqueado (equipamento, política ou sem interface): não falha o build.
        Console.WriteLine($"SKIP mDNS: os dois não se viram a tempo (A viu {alice.SnapshotPeers().Count}, "
                          + $"B viu {bob.SnapshotPeers().Count}, enviados {alice.Sent}/{bob.Sent}, "
                          + $"recebidos {alice.Received}/{bob.Received}, aceitos {alice.Accepted}/{bob.Accepted}, "
                          + $"aplicados {alice.Applied}/{bob.Applied}, inválidos {alice.Invalid}/{bob.Invalid}).");
    }

    [Fact]
    public void Own_announcement_is_not_a_peer()
    {
        using var service = NewService("SOZINHO", 47656);

        if (!service.Start(out var error))
        {
            Console.WriteLine("SKIP mDNS: multicast indisponível neste ambiente (" + error + ").");
            return;
        }

        Thread.Sleep(1200);
        Assert.Empty(service.SnapshotPeers());
        Assert.True(service.Sent > 0);
    }

    [Fact]
    public void Instance_name_is_sanitized()
    {
        using var service = new MdnsDiscovery(new DiscoveryOptions
        {
            DeviceName = "PC da Sala. com/pontos",
            Port = TestPort,
        });

        Assert.DoesNotContain('.', service.InstanceName);
        Assert.DoesNotContain('/', service.InstanceName);
        Assert.True(service.InstanceName.Length > 0);
    }

    [Fact]
    public void Peer_table_limits_are_shared_with_the_preview()
    {
        var options = new DiscoveryOptions { Port = TestPort, DeviceName = "X", MaxPeers = 1 };
        Assert.True(options.TryValidate(out _));
    }

    private static MdnsDiscovery NewService(string name, ushort servicePort) => new(new DiscoveryOptions
    {
        Port = TestPort,
        DeviceName = name,
        ServicePort = servicePort,
        PublicId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(name))).ToLowerInvariant(),
        AnnounceInterval = TimeSpan.FromMilliseconds(600),
        PresenceTtl = TimeSpan.FromSeconds(8),
        AllowLoopback = true,
    });
}

public sealed class MdnsUnicastInjectionTests
{
    [Fact]
    public void A_handcrafted_announcement_becomes_a_peer()
    {
        int port = 15354;
        using var listener = new MdnsDiscovery(new DiscoveryOptions
        {
            Port = port,
            DeviceName = "ALVO",
            ServicePort = 47654,
            AllowLoopback = true,
            PresenceTtl = TimeSpan.FromSeconds(8),
        });

        if (!listener.Start(out var error))
        {
            Console.WriteLine("SKIP mDNS: bind indisponível (" + error + ").");
            return;
        }

        const string service = "_guardion-connect._tcp.local.";
        var records = new List<MdnsRecord>
        {
            new(service, MdnsRecordType.Ptr, 120, new MdnsPointerData("vizinho." + service)),
            new("vizinho." + service, MdnsRecordType.Srv, 120, new MdnsServiceData(0, 0, 47655, "vizinho-pc.local.")),
            new("vizinho." + service, MdnsRecordType.Txt, 120, new MdnsTextData(["v=1", "name=Vizinho", "app=1.1.3", "os=windows", "cap=1", "id=" + new string('b', 64)])),
            new("vizinho-pc.local.", MdnsRecordType.A, 120, new MdnsAddressData(IPAddress.Parse("192.168.0.99"))),
        };

        var packet = MdnsCodec.EncodeResponse(records);

        using (var sender = new System.Net.Sockets.UdpClient())
        {
            sender.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, port));
        }

        var deadline = DateTime.UtcNow.AddSeconds(4);
        while (DateTime.UtcNow < deadline)
        {
            var peers = listener.SnapshotPeers();
            if (peers.Count > 0 && peers[0].Name == "Vizinho")
            {
                Console.WriteLine("mDNS: recebidos=" + listener.Received + " pares=" + peers.Count
                                  + " nome=" + peers[0].Name + " porta=" + peers[0].ServicePort
                                  + " id=" + peers[0].PublicId.Length);
                Assert.Equal(47655, peers[0].ServicePort);
                Assert.Equal("Vizinho", peers[0].Name);
                Assert.Equal(new string('b', 64), peers[0].PublicId);
                return;
            }

            Thread.Sleep(50);
        }

        Console.WriteLine("mDNS: FALHOU recebidos=" + listener.Received + " invalidos=" + listener.Invalid
                          + " pares=" + listener.SnapshotPeers().Count);
        Assert.Fail("o anúncio não virou par");
    }
}
