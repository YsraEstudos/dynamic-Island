namespace SysGuard.Tests;

public class LegacySysGuardRemovalTests
{
    private const string Begin = LegacySysGuardRemoval.HostsBeginMarker;
    private const string End = LegacySysGuardRemoval.HostsEndMarker;

    [Fact]
    public void StripHostsSection_RemovesOnlyTheManagedBlock()
    {
        string content = $"127.0.0.1 before\r\n{Begin}\r\n0.0.0.0 x.com\r\n{End}\r\n127.0.0.1 after\r\n";

        Assert.Equal("127.0.0.1 before\r\n127.0.0.1 after\r\n", LegacySysGuardRemoval.StripHostsSection(content));
    }

    [Fact]
    public void StripHostsSection_RefusesAnUnterminatedBlock()
    {
        Assert.Throws<InvalidDataException>(() => LegacySysGuardRemoval.StripHostsSection($"{Begin}\n0.0.0.0 x.com\n"));
    }

    [Fact]
    public void OriginalServers_ReturnsTheSavedStaticDns_AndNothingForDhcp()
    {
        string[] lines = ["{A}\tEthernet\tipv4\tTrue\t9.9.9.9,185.228.168.10", "{A}\tEthernet\tipv6\tFalse\t"];

        Assert.Equal(["9.9.9.9"], LegacySysGuardRemoval.OriginalServers(lines, "{a}", "ipv4"));
        Assert.Empty(LegacySysGuardRemoval.OriginalServers(lines, "{A}", "ipv6"));
    }
}
