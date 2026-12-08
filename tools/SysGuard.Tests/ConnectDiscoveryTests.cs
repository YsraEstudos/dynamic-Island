namespace SysGuard.Tests;

using System.Net;
using System.Text;
using SysGuard.Connect;

public sealed class DiscoveryCodecTests
{
    private static DiscoveryAnnouncement Sample(string name = "PC-TESTE") => new()
    {
        InstanceId = Guid.NewGuid(),
        Name = name,
        AppMajor = 1,
        AppMinor = 3,
        ServicePort = 0,
        Capabilities = ConnectCapability.Preview,
        Os = DiscoveryOs.Windows,
    };

    [Fact]
    public void Encode_and_decode_preserve_fields()
    {
        var original = Sample("NOTEBOOK-Ação");

        Assert.True(DiscoveryCodec.TryEncode(original, out var datagram, out var encodeError), encodeError);
        Assert.NotNull(datagram);
        Assert.True(DiscoveryCodec.TryDecode(datagram, out var decoded, out var decodeError), decodeError);

        Assert.NotNull(decoded);
        Assert.Equal(original.InstanceId, decoded.InstanceId);
        Assert.Equal(original.Name, decoded.Name);
        Assert.Equal(original.AppMajor, decoded.AppMajor);
        Assert.Equal(original.AppMinor, decoded.AppMinor);
        Assert.Equal(original.Capabilities, decoded.Capabilities);
        Assert.Equal(DiscoveryOs.Windows, decoded.Os);
        Assert.Equal(DiscoveryCodec.ProtocolVersion, decoded.ProtocolVersion);
    }

    [Fact]
    public void Encoded_length_is_header_plus_name_bytes()
    {
        var original = Sample("Ação");

        Assert.True(DiscoveryCodec.TryEncode(original, out var datagram, out _));
        Assert.Equal(DiscoveryCodec.HeaderBytes + Encoding.UTF8.GetByteCount(original.Name), datagram!.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    public void Encode_rejects_empty_or_control_names(string name)
    {
        Assert.False(DiscoveryCodec.TryEncode(Sample(name), out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorNameContent, error);
    }

    [Fact]
    public void Encode_rejects_names_over_the_limit()
    {
        Assert.False(DiscoveryCodec.TryEncode(Sample(new string('a', DiscoveryCodec.MaxNameBytes + 1)), out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorNameLength, error);
    }

    [Fact]
    public void Encode_rejects_empty_instance()
    {
        var announcement = Sample() with { InstanceId = Guid.Empty };

        Assert.False(DiscoveryCodec.TryEncode(announcement, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorInstanceId, error);
    }

    [Fact]
    public void Decode_rejects_short_datagram()
    {
        Assert.False(DiscoveryCodec.TryDecode(new byte[DiscoveryCodec.HeaderBytes - 1], out var announcement, out var error));
        Assert.Null(announcement);
        Assert.Equal(DiscoveryCodec.ErrorTooShort, error);
    }

    [Fact]
    public void Decode_rejects_oversized_datagram()
    {
        var oversized = new byte[DiscoveryCodec.MaxDatagramBytes + 1];

        Assert.False(DiscoveryCodec.TryDecode(oversized, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorTooLong, error);
    }

    [Fact]
    public void Decode_rejects_wrong_magic()
    {
        var bad = new byte[DiscoveryCodec.HeaderBytes + 1];

        Assert.False(DiscoveryCodec.TryDecode(bad, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorMagic, error);
    }

    [Fact]
    public void Decode_rejects_unknown_version()
    {
        Assert.True(DiscoveryCodec.TryEncode(Sample(), out var datagram, out _));
        var changed = (byte[])datagram!.Clone();
        changed[4] = 99;

        Assert.False(DiscoveryCodec.TryDecode(changed, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorVersion, error);
    }

    [Fact]
    public void Decode_rejects_unknown_kind()
    {
        Assert.True(DiscoveryCodec.TryEncode(Sample(), out var datagram, out _));
        var changed = (byte[])datagram!.Clone();
        changed[5] = 9;

        Assert.False(DiscoveryCodec.TryDecode(changed, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorKind, error);
    }

    [Fact]
    public void Decode_rejects_reserved_flags()
    {
        Assert.True(DiscoveryCodec.TryEncode(Sample(), out var datagram, out _));
        var changed = (byte[])datagram!.Clone();
        changed[7] = 1;

        Assert.False(DiscoveryCodec.TryDecode(changed, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorFlags, error);
    }

    [Fact]
    public void Decode_rejects_unknown_os()
    {
        Assert.True(DiscoveryCodec.TryEncode(Sample(), out var datagram, out _));
        var changed = (byte[])datagram!.Clone();
        changed[6] = 42;

        Assert.False(DiscoveryCodec.TryDecode(changed, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorOs, error);
    }

    [Fact]
    public void Decode_rejects_truncated_or_extended_datagram()
    {
        Assert.True(DiscoveryCodec.TryEncode(Sample(), out var datagram, out _));

        Assert.False(DiscoveryCodec.TryDecode(datagram.AsSpan(0, datagram!.Length - 1), out _, out var truncated));
        Assert.Equal(DiscoveryCodec.ErrorLength, truncated);

        var extended = new byte[datagram.Length + 1];
        datagram.CopyTo(extended, 0);
        Assert.False(DiscoveryCodec.TryDecode(extended, out _, out var extra));
        Assert.Equal(DiscoveryCodec.ErrorLength, extra);
    }

    [Fact]
    public void Decode_rejects_invalid_utf8_name()
    {
        Assert.True(DiscoveryCodec.TryEncode(Sample("AB"), out var datagram, out _));
        datagram![DiscoveryCodec.NameOffset] = 0xFF;
        datagram[DiscoveryCodec.NameOffset + 1] = 0xFE;

        Assert.False(DiscoveryCodec.TryDecode(datagram, out _, out var error));
        Assert.True(error is DiscoveryCodec.ErrorNameEncoding or DiscoveryCodec.ErrorNameContent);
    }

    [Fact]
    public void Decode_rejects_zero_name_length()
    {
        Assert.True(DiscoveryCodec.TryEncode(Sample("AB"), out var datagram, out _));
        datagram![30] = 0;

        Assert.False(DiscoveryCodec.TryDecode(datagram, out _, out var error));
        Assert.Equal(DiscoveryCodec.ErrorNameLength, error);
    }

    [Fact]
    public void Capabilities_are_described_for_display()
    {
        Assert.Equal("prévia", ConnectCapabilities.Describe(ConnectCapability.Preview));
        Assert.Equal("nenhuma", ConnectCapabilities.Describe(ConnectCapability.None));
        Assert.Contains("clipboard", ConnectCapabilities.Describe(ConnectCapability.Clipboard));
        Assert.Contains("desconhecida", ConnectCapabilities.Describe((ConnectCapability)(1 << 12)));
    }
}

public sealed class DiscoveryNetTests
{
    [Theory]
    [InlineData("192.168.0.10", "255.255.255.0", "192.168.0.255")]
    [InlineData("10.0.5.7", "255.255.254.0", "10.0.5.255")]
    [InlineData("172.16.30.4", "255.255.240.0", "172.16.31.255")]
    [InlineData("10.20.30.40", "255.0.0.0", "10.255.255.255")]
    [InlineData("192.168.1.1", "255.255.255.128", "192.168.1.127")]
    public void Broadcast_is_directed_to_the_subnet(string address, string mask, string expected)
    {
        Assert.True(DiscoveryNet.TryComputeBroadcast(IPAddress.Parse(address), IPAddress.Parse(mask), out var broadcast));
        Assert.Equal(expected, broadcast!.ToString());
    }

    [Theory]
    [InlineData("255.255.255.0", 24)]
    [InlineData("255.255.0.0", 16)]
    [InlineData("255.0.0.0", 8)]
    [InlineData("255.255.255.255", 32)]
    [InlineData("0.0.0.0", 0)]
    [InlineData("255.255.254.0", 23)]
    public void Prefix_length_comes_from_a_contiguous_mask(string mask, int expected)
    {
        Assert.True(DiscoveryNet.TryPrefixLength(IPAddress.Parse(mask), out int prefix));
        Assert.Equal(expected, prefix);
    }

    [Theory]
    [InlineData("255.0.255.0")]
    [InlineData("255.255.0.255")]
    [InlineData("0.255.255.255")]
    public void Non_contiguous_masks_are_rejected(string mask)
    {
        Assert.False(DiscoveryNet.TryPrefixLength(IPAddress.Parse(mask), out _));
    }

    [Theory]
    [InlineData("10.1.2.3", true)]
    [InlineData("172.16.0.1", true)]
    [InlineData("172.31.255.254", true)]
    [InlineData("172.32.0.1", false)]
    [InlineData("192.168.1.1", true)]
    [InlineData("169.254.1.1", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("8.8.8.8", false)]
    [InlineData("224.0.0.1", false)]
    public void Private_range_classification(string address, bool expected)
    {
        Assert.Equal(expected, DiscoveryNet.IsPrivateIPv4(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("192.168.0.20", false, true)]
    [InlineData("10.0.0.5", false, true)]
    [InlineData("127.0.0.1", false, false)]
    [InlineData("127.0.0.1", true, true)]
    [InlineData("8.8.8.8", true, false)]
    [InlineData("0.0.0.0", true, false)]
    [InlineData("224.0.0.251", true, false)]
    public void Acceptable_source_requires_a_private_origin(string address, bool allowLoopback, bool expected)
    {
        Assert.Equal(expected, DiscoveryNet.IsAcceptableSource(IPAddress.Parse(address), allowLoopback));
    }

    [Fact]
    public void Same_subnet_comparison_uses_the_mask()
    {
        var mask = IPAddress.Parse("255.255.255.0");

        Assert.True(DiscoveryNet.IsSameSubnet(IPAddress.Parse("192.168.0.10"), IPAddress.Parse("192.168.0.200"), mask));
        Assert.False(DiscoveryNet.IsSameSubnet(IPAddress.Parse("192.168.0.10"), IPAddress.Parse("192.168.1.200"), mask));
    }

    [Fact]
    public void Slash32_has_no_directed_broadcast()
    {
        Assert.False(DiscoveryNet.TryComputeBroadcast(
            IPAddress.Parse("192.168.0.10"), IPAddress.Parse("255.255.255.255"), out _));
    }

    [Fact]
    public void Enumerated_interfaces_have_a_reason_when_unusable()
    {
        foreach (var item in DiscoveryNet.EnumerateInterfaces())
        {
            if (item.IsUsable)
            {
                Assert.Equal(string.Empty, item.Reason);
                Assert.NotEqual(IPAddress.Any, item.Address);
                Assert.Equal(item.Address.ToString() + "/" + item.PrefixLength, item.Cidr);
            }
            else
            {
                Assert.False(string.IsNullOrWhiteSpace(item.Reason));
            }
        }
    }
}

public sealed class PeerTableTests
{
    private static readonly IPEndPoint Endpoint = new(IPAddress.Parse("192.168.0.20"), DiscoveryOptions.DefaultPort);

    [Fact]
    public void First_announcement_adds_a_peer()
    {
        var table = new PeerTable(TimeSpan.FromSeconds(8), maxPeers: 4);
        var announcement = new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "PC" };

        Assert.Equal(PeerUpdateResult.Added, table.Update(announcement, Endpoint, DateTimeOffset.UtcNow));
        Assert.Single(table.Snapshot(DateTimeOffset.UtcNow));
    }

    [Fact]
    public void Repeat_announcement_updates_and_counts()
    {
        var table = new PeerTable(TimeSpan.FromSeconds(8), maxPeers: 4);
        var now = DateTimeOffset.UtcNow;
        var announcement = new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "PC" };
        var moved = new IPEndPoint(IPAddress.Parse("192.168.0.21"), DiscoveryOptions.DefaultPort);

        table.Update(announcement, Endpoint, now);
        Assert.Equal(PeerUpdateResult.Updated, table.Update(announcement with { Name = "PC-2" }, moved, now.AddSeconds(1)));

        var peer = Assert.Single(table.Snapshot(now.AddSeconds(2)));
        Assert.Equal("PC-2", peer.Name);
        Assert.Equal("192.168.0.21", peer.Address.ToString());
        Assert.Equal(2, peer.AnnounceCount);
    }

    [Fact]
    public void Table_respects_its_capacity()
    {
        var table = new PeerTable(TimeSpan.FromSeconds(8), maxPeers: 1);
        var now = DateTimeOffset.UtcNow;

        Assert.Equal(PeerUpdateResult.Added, table.Update(new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "A" }, Endpoint, now));
        Assert.Equal(PeerUpdateResult.RejectedCapacity, table.Update(new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "B" }, Endpoint, now));
        Assert.Single(table.Snapshot(now));
    }

    [Fact]
    public void Peers_expire_after_the_presence_ttl()
    {
        var table = new PeerTable(TimeSpan.FromSeconds(8), maxPeers: 4);
        var now = DateTimeOffset.UtcNow;
        table.Update(new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "A" }, Endpoint, now);

        Assert.Single(table.Snapshot(now.AddSeconds(7)));
        Assert.Empty(table.Snapshot(now.AddSeconds(9)));
    }

    [Fact]
    public void Expired_rows_free_capacity_for_new_peers()
    {
        var table = new PeerTable(TimeSpan.FromSeconds(2), maxPeers: 1);
        var now = DateTimeOffset.UtcNow;
        table.Update(new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "A" }, Endpoint, now);

        Assert.Equal(PeerUpdateResult.Added,
            table.Update(new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "B" }, Endpoint, now.AddSeconds(3)));
    }

    [Fact]
    public void Snapshot_is_ordered_by_most_recent()
    {
        var table = new PeerTable(TimeSpan.FromSeconds(60), maxPeers: 4);
        var now = DateTimeOffset.UtcNow;
        var first = new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "Antigo" };
        var second = new DiscoveryAnnouncement { InstanceId = Guid.NewGuid(), Name = "Recente" };

        table.Update(first, Endpoint, now);
        table.Update(second, Endpoint, now.AddSeconds(1));

        var peers = table.Snapshot(now.AddSeconds(2));
        Assert.Equal("Recente", peers[0].Name);
        Assert.Equal("Antigo", peers[1].Name);
    }

    [Fact]
    public void Invalid_arguments_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeerTable(TimeSpan.Zero, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PeerTable(TimeSpan.FromSeconds(1), 0));
    }
}

public sealed class SourceRateLimiterTests
{
    [Fact]
    public void Limit_is_per_source_and_per_window()
    {
        var now = DateTimeOffset.UtcNow;
        var limiter = new SourceRateLimiter(maxPerWindow: 2, window: TimeSpan.FromSeconds(1));
        var first = IPAddress.Parse("192.168.0.20");
        var second = IPAddress.Parse("192.168.0.21");

        Assert.True(limiter.TryAcquire(first, now));
        Assert.True(limiter.TryAcquire(first, now));
        Assert.False(limiter.TryAcquire(first, now));
        Assert.True(limiter.TryAcquire(second, now));
        Assert.True(limiter.TryAcquire(first, now.AddSeconds(1)));
    }

    [Fact]
    public void Stale_sources_are_purged_and_capacity_is_bounded()
    {
        var now = DateTimeOffset.UtcNow;
        var limiter = new SourceRateLimiter(maxPerWindow: 10, window: TimeSpan.FromSeconds(1), maxSources: 2);

        Assert.True(limiter.TryAcquire(IPAddress.Parse("192.168.0.1"), now));
        Assert.True(limiter.TryAcquire(IPAddress.Parse("192.168.0.2"), now));
        Assert.False(limiter.TryAcquire(IPAddress.Parse("192.168.0.3"), now));
        Assert.Equal(2, limiter.SourceCount);

        Assert.True(limiter.TryAcquire(IPAddress.Parse("192.168.0.3"), now.AddSeconds(5)));
    }
}

public sealed class DiscoveryServiceTests
{
    [Fact]
    public void Repeated_presence_does_not_change_revision_and_still_expires()
    {
        var (first, second) = StartDiagnosticPair();
        using var a = first;
        using var b = second;

        Assert.True(SpinWait.SpinUntil(() => a.SnapshotPeers().Count == 1, TimeSpan.FromSeconds(5)));
        long revision = a.Revision;
        int count = a.SnapshotPeers()[0].AnnounceCount;
        Assert.True(SpinWait.SpinUntil(() => a.SnapshotPeers()[0].AnnounceCount > count, TimeSpan.FromSeconds(3)));
        Assert.Equal(revision, a.Revision);

        b.Stop();
        Assert.True(SpinWait.SpinUntil(() => a.Revision > revision, TimeSpan.FromSeconds(8)));
        Assert.Empty(a.SnapshotPeers());
    }

    [Fact]
    public void Two_peers_see_each_other_over_loopback()
    {
        var (first, second) = StartDiagnosticPair();
        using var a = first;
        using var b = second;

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline)
        {
            var seenByA = a.SnapshotPeers();
            var seenByB = b.SnapshotPeers();
            if (seenByA.Count == 1 && seenByB.Count == 1)
            {
                Assert.Equal("TESTE-B", seenByA[0].Name);
                Assert.Equal("TESTE-A", seenByB[0].Name);
                Assert.True(a.Stats.Sent > 0);
                Assert.True(a.Stats.Received > 0);
                return;
            }

            Thread.Sleep(100);
        }

        Assert.Fail($"Um par não viu o outro a tempo. A={a.SnapshotPeers().Count} pares, "
                    + $"B={b.SnapshotPeers().Count} pares, enviados {a.Stats.Sent}/{b.Stats.Sent}.");
    }

    [Fact]
    public void Own_announcement_is_ignored_as_echo()
    {
        int port = FreeUdpPort();
        using var service = new DiscoveryService(new DiscoveryOptions
        {
            Port = port,
            DeviceName = "ECO",
            AllowLoopback = true,
            SendToInterfaceBroadcast = false,
            AnnounceInterval = TimeSpan.FromMilliseconds(500),
            ExtraTargets = [new IPEndPoint(IPAddress.Loopback, port)],
        });

        Assert.True(service.Start(out var error), error);

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && service.Stats.OwnEcho == 0) Thread.Sleep(100);

        Assert.True(service.Stats.OwnEcho > 0, "o eco do próprio anúncio não foi contabilizado");
        Assert.Empty(service.SnapshotPeers());
    }

    [Fact]
    public void Selection_without_broadcast_has_no_targets()
    {
        int port = FreeUdpPort();
        using var service = new DiscoveryService(new DiscoveryOptions
        {
            Port = port,
            DeviceName = "SEM-DESTINO",
            SendToInterfaceBroadcast = false,
        });

        Assert.True(service.Start(out var error), error);
        Assert.Empty(service.Targets);

        service.UpdateSelection([], sendToBroadcast: false);
        Assert.Empty(service.Targets);
    }

    [Fact]
    public void Port_outside_the_range_is_refused()
    {
        using var service = new DiscoveryService(new DiscoveryOptions { Port = 0, DeviceName = "X" });

        Assert.False(service.Start(out var error));
        Assert.Contains("porta", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Statistics_start_at_zero()
    {
        using var service = new DiscoveryService(new DiscoveryOptions { DeviceName = "X" });
        var stats = service.Stats;

        Assert.Equal(0, stats.Sent);
        Assert.Equal(0, stats.Received);
        Assert.Equal(0, stats.Invalid);
        Assert.Equal(0, stats.Peers);
    }

    private static (DiscoveryService First, DiscoveryService Second) StartDiagnosticPair()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            int portA = FreeUdpPort();
            int portB = FreeUdpPort();
            if (portA == portB || portA == 0 || portB == 0) continue;

            var a = BuildPeer("TESTE-A", portA, portB);
            var b = BuildPeer("TESTE-B", portB, portA);

            if (!a.Start(out _) || !b.Start(out _))
            {
                a.Dispose();
                b.Dispose();
                continue;
            }

            return (a, b);
        }

        throw new InvalidOperationException("não foi possível abrir dois sockets UDP de teste");
    }

    private static DiscoveryService BuildPeer(string name, int port, int otherPort) =>
        new(new DiscoveryOptions
        {
            Port = port,
            DeviceName = name,
            AppMajor = 1,
            AppMinor = 3,
            AllowLoopback = true,
            SendToInterfaceBroadcast = false,
            AnnounceInterval = TimeSpan.FromMilliseconds(500),
            PresenceTtl = TimeSpan.FromSeconds(6),
            ExtraTargets = [new IPEndPoint(IPAddress.Loopback, otherPort)],
        });

    private static int FreeUdpPort()
    {
        try
        {
            using var probe = new System.Net.Sockets.Socket(
                System.Net.Sockets.AddressFamily.InterNetwork,
                System.Net.Sockets.SocketType.Dgram,
                System.Net.Sockets.ProtocolType.Udp);
            probe.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            return ((IPEndPoint)probe.LocalEndPoint!).Port;
        }
        catch (System.Net.Sockets.SocketException)
        {
            return 0;
        }
    }
}
