namespace SysGuard.Tests;

using SysGuard;

public sealed class GuardExtensionPoliciesTests
{
    private const string Edge = @"SOFTWARE\Policies\Microsoft\Edge";
    private const string Chrome = @"SOFTWARE\Policies\Google\Chrome";

    [Fact]
    public void Edge_extensions_page_is_blocked_under_both_names()
    {
        var policies = GuardExtension.Policies("", "");
        Assert.Contains(policies, p => p.KeyPath == Edge + @"\URLBlocklist" && p.ValueName == "1" && p.StringValue == "edge://extensions");
        Assert.Contains(policies, p => p.KeyPath == Edge + @"\URLBlocklist" && p.ValueName == "2" && p.StringValue == "chrome://extensions");
        Assert.DoesNotContain(policies, p => p.KeyPath == Chrome + @"\URLBlocklist");
    }

    [Fact]
    public void Private_windows_guest_and_new_profiles_are_closed()
    {
        var policies = GuardExtension.Policies("", "");
        Assert.Contains(policies, p => p.KeyPath == Edge && p.ValueName == "InPrivateModeAvailability" && p.DwordValue == 1);
        Assert.Contains(policies, p => p.KeyPath == Chrome && p.ValueName == "IncognitoModeAvailability" && p.DwordValue == 1);
        Assert.Equal(2, policies.Count(p => p.ValueName == "BrowserGuestModeEnabled" && p.DwordValue == 0));
        Assert.Equal(2, policies.Count(p => p.ValueName == "BrowserAddPersonEnabled" && p.DwordValue == 0));
    }

    [Fact]
    public void Forcelist_is_written_only_for_valid_store_ids()
    {
        Assert.DoesNotContain(GuardExtension.Policies("", "abc"), p => p.KeyPath.EndsWith("ExtensionInstallForcelist", StringComparison.Ordinal));

        var both = GuardExtension.Policies(new string('a', 32), new string('b', 32));
        Assert.Contains(both, p => p.KeyPath == Edge + @"\ExtensionInstallForcelist"
            && p.StringValue == new string('a', 32) + ";" + GuardExtension.EdgeUpdateUrl);
        Assert.Contains(both, p => p.KeyPath == Chrome + @"\ExtensionInstallForcelist"
            && p.StringValue == new string('b', 32) + ";" + GuardExtension.ChromeUpdateUrl);
        Assert.False(GuardExtension.IsValidId(new string('z', 32)));
    }

    [Fact]
    public void Desired_policies_include_the_guard_policies()
    {
        Assert.Contains(BrowserPolicies.Desired, p => p.KeyPath == Edge + @"\URLBlocklist" && p.StringValue == "edge://extensions");
        Assert.Contains(BrowserPolicies.Desired, p => p.ValueName == "DnsOverHttpsMode");
    }
}
