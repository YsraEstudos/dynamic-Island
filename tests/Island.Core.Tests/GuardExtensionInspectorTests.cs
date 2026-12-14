using Island.Core.Focus;

namespace Island.Core.Tests;

public class GuardExtensionInspectorTests
{
    private const string GuardPath = @"C:\Users\me\AppData\Local\DynamicIsland\guard-extension";
    private const string UnpackedId = "mpkdmogfcfmmgdnlcpokpifapanjnahg";
    private const string StoreId = "abcdefghijklmnopabcdefghijklmnop";

    private static bool IsGuardPath(string path) => string.Equals(path, GuardPath, StringComparison.OrdinalIgnoreCase);

    private static string Prefs(string extensionsJson) => "{\"extensions\":{\"settings\":{" + extensionsJson + "}}}";

    private static string Entry(string id, string path, string extra = "") =>
        $$"""
        "{{id}}":{"location":4,"path":{{System.Text.Json.JsonSerializer.Serialize(path)}}{{extra}}}
        """;

    private static GuardExtensionState? Inspect(string? secure, string? regular = null, params string[] ids) =>
        GuardExtensionInspector.Inspect(new BrowserProfile("Edge", "Default", "Pessoal", secure, regular), IsGuardPath, ids);

    [Fact]
    public void Enabled_unpacked_copy_is_active()
    {
        string other = Entry("dhdgffkkebhmkfjojejmpbldmpobfkfo", @"dhdgffkkebhmkfjojejmpbldmpobfkfo\5.3_0");
        Assert.Equal(GuardExtensionState.Active, Inspect(Prefs(other + "," + Entry(UnpackedId, GuardPath))));
    }

    [Fact]
    public void Path_matching_ignores_case_as_windows_does()
    {
        Assert.Equal(GuardExtensionState.Active, Inspect(Prefs(Entry(UnpackedId, GuardPath.ToUpperInvariant()))));
    }

    [Theory]
    [InlineData(",\"disable_reasons\":1")]
    [InlineData(",\"disable_reasons\":[1]")]
    [InlineData(",\"disable_reasons\":[1,2]")]
    [InlineData(",\"state\":0")]
    public void Any_disable_reason_counts_as_disabled(string extra)
    {
        Assert.Equal(GuardExtensionState.Disabled, Inspect(Prefs(Entry(UnpackedId, GuardPath, extra))));
    }

    [Theory]
    [InlineData(",\"disable_reasons\":0")]
    [InlineData(",\"disable_reasons\":[]")]
    [InlineData(",\"state\":1")]
    public void Empty_disable_reasons_is_still_active(string extra)
    {
        Assert.Equal(GuardExtensionState.Active, Inspect(Prefs(Entry(UnpackedId, GuardPath, extra))));
    }

    [Fact]
    public void Removed_extension_is_missing()
    {
        string other = Entry("dhdgffkkebhmkfjojejmpbldmpobfkfo", @"dhdgffkkebhmkfjojejmpbldmpobfkfo\5.3_0");
        Assert.Equal(GuardExtensionState.Missing, Inspect(Prefs(other)));
        Assert.Equal(GuardExtensionState.Missing, Inspect("""{"extensions":{}}"""));
        Assert.Equal(GuardExtensionState.Missing, Inspect("{}"));
    }

    [Fact]
    public void Copy_loaded_from_another_folder_does_not_count()
    {
        Assert.Equal(GuardExtensionState.Missing, Inspect(Prefs(Entry(UnpackedId, @"C:\somewhere\else\extension"))));
    }

    [Fact]
    public void Disable_reason_kept_in_the_regular_preferences_file_also_counts()
    {
        string secure = Prefs(Entry(UnpackedId, GuardPath));
        string regular = Prefs($$"""
            "{{UnpackedId}}":{"disable_reasons":[1]}
            """);
        Assert.Equal(GuardExtensionState.Disabled, Inspect(secure, regular));
    }

    [Fact]
    public void Store_build_is_recognised_by_id_and_one_enabled_copy_is_enough()
    {
        string disabledUnpacked = Entry(UnpackedId, GuardPath, ",\"disable_reasons\":[1]");
        string store = Entry(StoreId, $@"{StoreId}\2.0.0_0");
        Assert.Equal(GuardExtensionState.Active, Inspect(Prefs(disabledUnpacked + "," + store), null, StoreId));
        Assert.Equal(GuardExtensionState.Disabled, Inspect(Prefs(Entry(StoreId, "x", ",\"disable_reasons\":1")), null, StoreId));
    }

    [Fact]
    public void Unreadable_profile_is_unknown_not_missing()
    {
        Assert.Null(Inspect(null, null));
        Assert.Null(Inspect("{ half written", null));
        Assert.Equal(GuardExtensionState.Active, Inspect("{ half written", Prefs(Entry(UnpackedId, GuardPath))));
    }
}
