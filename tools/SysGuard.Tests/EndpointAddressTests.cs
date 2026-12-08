namespace SysGuard.Tests;

using System.Net;
using SysGuard.Connect;

public sealed class EndpointAddressTests
{
    [Theory]
    [InlineData("::ffff:192.168.200.7", "192.168.200.7")]
    [InlineData("[::ffff:192.168.200.7]", "192.168.200.7")]
    [InlineData("::ffff:10.0.0.5", "10.0.0.5")]
    [InlineData("192.168.0.10", "192.168.0.10")]
    [InlineData(" 192.168.0.11 ", "192.168.0.11")]
    public void An_ipv4_mapped_address_becomes_the_plain_ipv4(string input, string expected)
    {
        Assert.Equal(expected, SecureChannel.NormalizeHost(input));
    }

    [Fact]
    public void A_real_ipv6_address_is_kept()
    {
        Assert.Equal("fe80::1", SecureChannel.NormalizeHost("fe80::1"));
        Assert.Equal("2001:db8::1", SecureChannel.NormalizeHost("[2001:db8::1]"));
    }

    [Fact]
    public void An_empty_or_hostname_value_is_returned_as_is()
    {
        Assert.Equal(string.Empty, SecureChannel.NormalizeHost(string.Empty));
        Assert.Equal("notebook.local", SecureChannel.NormalizeHost("notebook.local"));
    }

    [Fact]
    public void A_legacy_mapped_address_finds_a_broadcast_and_survives_discovery_expiry()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string id = new('a', 64);
            File.WriteAllText(Path.Combine(directory, PeerStore.FileName), $$"""
                {"schema":1,"peers":[{"id":"{{id}}","name":"Notebook","spki":"YQ==","fingerprint":"ABCD",
                "pairedAtUtc":"2026-12-01T17:00:00Z","lastAddress":"::ffff:192.168.200.7"}]}
                """);
            var store = new PeerStore(directory);
            Assert.True(store.TryGet(id, out var record));
            Assert.Equal("192.168.200.7", record!.LastAddress);
            var broadcast = new PeerSnapshot
            {
                InstanceId = Guid.NewGuid(),
                Name = "Notebook renamed",
                Address = IPAddress.Parse("192.168.200.7"),
                Port = 47653,
                ServicePort = 50000,
                AppVersion = "1",
                Os = default,
                Capabilities = ConnectCapability.Preview,
                FirstSeenUtc = DateTimeOffset.UtcNow,
                LastSeenUtc = DateTimeOffset.UtcNow,
                AnnounceCount = 1,
            };
            Assert.Equal(new[] { ("192.168.200.7", 50000), ("192.168.200.7", 47654) },
                ConnectAgent.ResolvePeerEndpoints(record, new[] { broadcast }));
            Assert.Equal(("192.168.200.7", 47654), Assert.Single(ConnectAgent.ResolvePeerEndpoints(record, [])));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}
