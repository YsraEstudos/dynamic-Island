using SysGuard;

namespace SysGuard.Tests;

public sealed class LegacyServiceResponderTests
{
    [Fact]
    public void Health_and_status_queries_keep_the_installer_contract()
    {
        Assert.Equal("OK", LegacyServiceResponder.Handle("PING"));
        Assert.Equal("OK", LegacyServiceResponder.Handle(" ping "));
        Assert.Equal("OK " + AppInfo.Version, LegacyServiceResponder.Handle("VERSION"));
        Assert.Equal("OK UNPROTECTED", LegacyServiceResponder.Handle("STATUS"));
        Assert.Equal("OK NONE", LegacyServiceResponder.Handle("VPN"));
    }

    [Fact]
    public void Retired_blocking_commands_are_refused_instead_of_reenabling_locks()
    {
        Assert.Equal("ERR UNSUPPORTED", LegacyServiceResponder.Handle("LOCK"));
        Assert.Equal("ERR UNSUPPORTED", LegacyServiceResponder.Handle("UNLOCK abc"));
        Assert.Equal("ERR UNSUPPORTED", LegacyServiceResponder.Handle("UNINSTALL abc"));
        Assert.Equal("ERR EMPTY", LegacyServiceResponder.Handle("   "));
    }
}
