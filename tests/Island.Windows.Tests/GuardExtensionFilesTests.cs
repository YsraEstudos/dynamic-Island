using Island.Core.Focus;
using Island.Windows.Focus;

namespace Island.Windows.Tests;

public sealed class GuardExtensionFilesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "island-guard-ext-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void The_shipped_extension_is_embedded()
    {
        var files = new GuardExtensionFiles(_root);
        Assert.Contains("manifest.json", files.Files);
        Assert.Contains("guard.js", files.Files);
        Assert.Contains("rules.json", files.Files);
        Assert.Contains("icons/128.png", files.Files);
    }

    [Fact]
    public void Repair_writes_the_folder_then_rewrites_only_what_was_deleted_or_edited()
    {
        var files = new GuardExtensionFiles(_root);
        int first = files.Repair();
        Assert.Equal(files.Files.Count, first);
        Assert.True(File.Exists(Path.Combine(_root, "icons", "128.png")));
        Assert.Equal(0, files.Repair());

        string guard = Path.Combine(_root, "guard.js");
        string original = File.ReadAllText(guard);
        File.WriteAllText(guard, "// disabled");
        File.Delete(Path.Combine(_root, "manifest.json"));

        Assert.Equal(2, files.Repair());
        Assert.Equal(original, File.ReadAllText(guard));
        Assert.True(File.Exists(Path.Combine(_root, "manifest.json")));
    }

    [Fact]
    public void Only_the_managed_folder_counts_as_the_guard_path()
    {
        var files = new GuardExtensionFiles(_root);
        Assert.True(files.IsGuardPath(_root));
        Assert.True(files.IsGuardPath(_root.ToUpperInvariant() + "\\"));
        Assert.False(files.IsGuardPath(Path.Combine(_root, "icons")));
        Assert.False(files.IsGuardPath(_root + "-copy"));
        Assert.False(files.IsGuardPath(null));
        Assert.False(files.IsGuardPath("::bad::"));
    }

    [Fact]
    public void Profiles_come_from_local_state_with_display_names_and_unsafe_names_are_skipped()
    {
        string localState = """
            {"profile":{"info_cache":{
              "Default":{"name":"Pessoal"},
              "Profile 2":{"name":""},
              "..\\..\\Windows":{"name":"x"},
              "a/b":{"name":"y"}
            }}}
            """;
        var profiles = BrowserProfileReader.ProfilesIn(localState).ToArray();
        Assert.Equal([("Default", "Pessoal"), ("Profile 2", "Profile 2")], profiles);
        Assert.Empty(BrowserProfileReader.ProfilesIn("not json"));
    }

    [Fact]
    public void Read_returns_each_existing_profile_with_its_preferences()
    {
        string userData = Path.Combine(_root, "User Data");
        Directory.CreateDirectory(Path.Combine(userData, "Default"));
        File.WriteAllText(Path.Combine(userData, "Local State"),
            """{"profile":{"info_cache":{"Default":{"name":"Pessoal"},"Profile 9":{"name":"Gone"}}}}""");
        File.WriteAllText(Path.Combine(userData, "Default", "Secure Preferences"), """{"extensions":{"settings":{}}}""");

        BrowserProfile profile = Assert.Single(BrowserProfileReader.Read("Edge", userData));
        Assert.Equal(("Edge", "Default", "Pessoal"), (profile.Browser, profile.Directory, profile.DisplayName));
        Assert.NotNull(profile.SecurePreferencesJson);
        Assert.Null(profile.PreferencesJson);
        Assert.Empty(BrowserProfileReader.Read("Chrome", Path.Combine(_root, "never-installed")));
    }
}
