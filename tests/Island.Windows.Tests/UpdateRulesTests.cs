using System.IO.Compression;
using System.Text.Json;
using Island.Core.Models;
using Island.Windows.Updates;

namespace Island.Windows.Tests;

public sealed class UpdateRulesTests
{
    private const string Package = "https://github.com/YsraEstudos/dynamic-Island/releases/download/v0.2.0/DynamicIsland-0.2.0-win-x64.zip";
    private const string DigestHex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private static string Release(string tag, params (string Name, string Url)[] assets) =>
        ReleaseWithDigest(tag, "sha256:" + DigestHex, assets);

    private static string ReleaseWithDigest(string tag, string? digest, params (string Name, string Url)[] assets) =>
        JsonSerializer.Serialize(new
        {
            tag_name = tag,
            assets = assets.Select(a => new { name = a.Name, browser_download_url = a.Url, digest }).ToArray(),
        });

    [Theory]
    [InlineData("v0.2.0", "0.2.0.0")]
    [InlineData("V1.4", "1.4.0.0")]
    [InlineData("0.2.0.7", "0.2.0.7")]
    [InlineData(" v0.2.0 ", "0.2.0.0")]
    public void Tags_parse_to_four_part_versions(string tag, string expected)
    {
        Assert.True(UpdateRules.TryParseTag(tag, out Version version));
        Assert.Equal(Version.Parse(expected), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("v")]
    [InlineData("latest")]
    [InlineData("v0.2.0-beta")]
    [InlineData("v1.2.3.4.5")]
    public void Garbage_and_prerelease_tags_do_not_parse(string? tag) =>
        Assert.False(UpdateRules.TryParseTag(tag, out _));

    [Fact]
    public void A_newer_release_with_a_zip_is_an_update()
    {
        UpdateInfo? update = UpdateRules.Evaluate(Release("v0.2.0", ("DynamicIsland-0.2.0-win-x64.zip", Package)), new Version(0, 1, 0));

        Assert.NotNull(update);
        Assert.Equal(new Version(0, 2, 0, 0), update.Version);
        Assert.Equal("v0.2.0", update.Tag);
        Assert.Equal(Package, update.DownloadUrl.ToString());
        Assert.Equal(DigestHex, update.Sha256);
    }

    [Fact]
    public void A_release_without_a_sha256_digest_is_not_an_update()
    {
        string json = ReleaseWithDigest("v0.2.0", null, ("DynamicIsland-0.2.0-win-x64.zip", Package));

        Assert.Null(UpdateRules.Evaluate(json, new Version(0, 1, 0)));
    }

    [Theory]
    [InlineData("md5:0123456789abcdef0123456789abcdef")]
    [InlineData("sha256:not-hex")]
    [InlineData("sha256:0123456789abcdef")]
    [InlineData("sha256:" + "z" + "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    public void A_release_with_an_invalid_digest_is_not_an_update(string digest)
    {
        string json = ReleaseWithDigest("v0.2.0", digest, ("DynamicIsland-0.2.0-win-x64.zip", Package));

        Assert.Null(UpdateRules.Evaluate(json, new Version(0, 1, 0)));
    }

    [Theory]
    [InlineData("v0.1.0")] // equal
    [InlineData("v0.1")] // equal once padded to four parts
    [InlineData("v0.0.9")] // older
    public void Equal_or_older_releases_are_not_updates(string tag) =>
        Assert.Null(UpdateRules.Evaluate(Release(tag, ("a.zip", Package)), new Version(0, 1, 0)));

    [Fact]
    public void A_fourth_part_bump_is_an_update()
    {
        Assert.NotNull(UpdateRules.Evaluate(Release("v0.1.0.1", ("a.zip", Package)), new Version(0, 1, 0)));
    }

    [Theory]
    [InlineData("nightly")]
    [InlineData("v0.2.0-beta")]
    public void Unparseable_tags_are_never_updates(string tag) =>
        Assert.Null(UpdateRules.Evaluate(Release(tag, ("a.zip", Package)), new Version(0, 1, 0)));

    [Fact]
    public void The_first_zip_asset_is_chosen_and_the_others_are_ignored()
    {
        const string first = "https://github.com/YsraEstudos/dynamic-Island/releases/download/v0.2.0/first.zip";
        const string second = "https://github.com/YsraEstudos/dynamic-Island/releases/download/v0.2.0/second.zip";

        UpdateInfo? update = UpdateRules.Evaluate(
            Release("v0.2.0", ("notes.txt", "https://github.com/YsraEstudos/dynamic-Island/notes.txt"), ("first.zip", first), ("second.zip", second)),
            new Version(0, 1, 0));

        Assert.NotNull(update);
        Assert.Equal(first, update.DownloadUrl.ToString());
    }

    [Fact]
    public void A_release_without_a_zip_is_not_an_update()
    {
        Assert.Null(UpdateRules.Evaluate(Release("v0.2.0", ("setup.exe", Package), ("notes.txt", Package)), new Version(0, 1, 0)));
    }

    [Theory]
    [InlineData("http://github.com/YsraEstudos/dynamic-Island/releases/download/v0.2.0/a.zip")] // not HTTPS
    [InlineData("https://evil.example.com/a.zip")] // other host
    [InlineData("https://github.com.evil.example/a.zip")] // look-alike host
    [InlineData("https://github.com@evil.example/a.zip")] // user-info trick: the host is evil.example
    [InlineData("https://github.com:8443/YsraEstudos/dynamic-Island/a.zip")] // not the default port
    [InlineData("file:///C:/Windows/System32/a.zip")]
    [InlineData("not a url")]
    public void Only_https_github_addresses_are_trusted(string url) =>
        Assert.Null(UpdateRules.Evaluate(Release("v0.2.0", ("a.zip", url)), new Version(0, 1, 0)));

    [Theory]
    [InlineData("https://github.com/YsraEstudos/dynamic-Island/releases/download/v0.2.0/a.zip")]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/1/a.zip")]
    public void GitHub_https_addresses_are_trusted(string url) =>
        Assert.NotNull(UpdateRules.Evaluate(Release("v0.2.0", ("a.zip", url)), new Version(0, 1, 0)));

    [Theory]
    [InlineData("YsraEstudos/dynamic-Island")]
    [InlineData("owner/repo.name_1")]
    public void Owner_and_name_are_accepted(string repository) =>
        Assert.True(UpdateRules.IsValidRepository(repository));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("owner")]
    [InlineData("a/b/c")]
    [InlineData("../etc")]
    [InlineData("owner/..")]
    [InlineData("owner/repo?x=1")]
    [InlineData("owner/repo#frag")]
    [InlineData("owner name/repo")]
    public void Anything_else_is_refused_as_a_repository(string? repository) =>
        Assert.False(UpdateRules.IsValidRepository(repository));

    [Fact]
    public void A_package_must_start_with_the_zip_signature()
    {
        string dir = Path.Combine(Path.GetTempPath(), "island-zip-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string zip = Path.Combine(dir, "good.zip");
            File.WriteAllBytes(zip, [0x50, 0x4B, 0x03, 0x04, 0x00, 0x00]);
            string html = Path.Combine(dir, "login.zip");
            File.WriteAllText(html, "<html>sign in</html>");
            string tiny = Path.Combine(dir, "tiny.zip");
            File.WriteAllBytes(tiny, [0x50]);

            Assert.True(UpdateRules.LooksLikeZip(zip));
            Assert.False(UpdateRules.LooksLikeZip(html));
            Assert.False(UpdateRules.LooksLikeZip(tiny));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void The_update_script_waits_copies_then_reopens_the_app()
    {
        string script = Script("C:/u/it's");

        int wait = script.IndexOf("Wait-Process -Id 4242", StringComparison.Ordinal);
        int kill = script.IndexOf("$_.Path -eq 'C:/app/DynamicIsland.exe' } | Stop-Process -Force", Math.Max(wait, 0), StringComparison.Ordinal);
        int copy = script.IndexOf("robocopy 'C:/u/it''s' 'C:/app' /MIR /XD tools", StringComparison.Ordinal);
        int start = script.IndexOf("Start-Process -FilePath 'C:/app/DynamicIsland.exe' -PassThru", StringComparison.Ordinal);
        Assert.True(wait >= 0, "must wait for the old process");
        Assert.True(kill > wait, "instances that hung while closing are stopped after the wait");
        Assert.True(copy > kill, "files are copied only after the old app exited, and paths are quoted");
        Assert.True(start > copy, "the app is reopened only after the copy");
        Assert.Contains("-ge 8", script);
    }

    [Fact]
    public void The_update_script_reopens_the_app_even_when_the_copy_fails()
    {
        string script = Script();

        int copyCatch = script.IndexOf("} catch", StringComparison.Ordinal);
        int start = script.IndexOf("Start-Process -FilePath", StringComparison.Ordinal);
        Assert.True(copyCatch >= 0 && start > copyCatch, "the relaunch is outside the copy's try block");
    }

    [Fact]
    public void The_update_script_refreshes_a_legacy_sysguard_once_before_relaunching()
    {
        string script = Script();

        int installed = script.IndexOf("Log 'installed'", StringComparison.Ordinal);
        int refresh = script.IndexOf("Start-Process -FilePath 'C:/app/DynamicIsland.exe' -ArgumentList '--setup','--silent' -Verb RunAs -Wait -PassThru", StringComparison.Ordinal);
        int relaunch = script.LastIndexOf("Start-Process -FilePath 'C:/app/DynamicIsland.exe'", StringComparison.Ordinal);

        Assert.Contains("Get-Service -Name 'SysGuardSvc' -ErrorAction SilentlyContinue", script);
        Assert.Contains("Join-Path $env:ProgramData 'SysGuard\\component.dat'", script);
        Assert.Contains("if (-not (Test-Path -LiteralPath $comp))", script);
        Assert.Contains("Log ('sysguard refresh: ' + $_.Exception.Message)", script);
        Assert.True(refresh > installed, "the legacy SysGuard refresh runs after the copy");
        Assert.True(relaunch > refresh, "the app is still relaunched after the SysGuard refresh");
    }
    private static readonly UpdateHandshake Handshake = new("C:/state");

    private static string Script(string source = "C:/u") =>
        UpdateRules.BuildUpdateScript(4242, source, "C:/app", "C:/app/DynamicIsland.exe", "C:/logs/update.log",
            "C:/app.previous", Handshake, new Version(0, 5, 1), "v0.5.1", confirmTimeoutSeconds: 90);

    [Fact]
    public void The_update_script_backs_up_the_install_before_copying_and_skips_the_copy_without_a_backup()
    {
        string script = Script();

        int kill = script.IndexOf("Stop-Process -Force", script.IndexOf("Wait-Process", StringComparison.Ordinal), StringComparison.Ordinal);
        int backup = script.IndexOf("robocopy 'C:/app' 'C:/app.previous' /MIR", StringComparison.Ordinal);
        int backupCheck = script.IndexOf("throw ('backup failed", StringComparison.Ordinal);
        int copy = script.IndexOf("robocopy 'C:/u' 'C:/app' /MIR /XD tools", StringComparison.Ordinal);
        Assert.True(backup > kill, "the backup is made after every old instance stopped");
        Assert.True(backupCheck > backup && copy > backupCheck, "a failed backup throws before the new files are copied");
        Assert.Contains("Result 'failed' $reason", script);
    }

    [Fact]
    public void The_update_script_restores_the_backup_when_the_copy_fails()
    {
        string script = Script();

        int restore = script.IndexOf("robocopy 'C:/app.previous' 'C:/app' /MIR", StringComparison.Ordinal);
        Assert.True(restore >= 0, "the backup is mirrored back over the install folder");
        Assert.Contains("if ($backedUp) { Restore $reason }", script);
        Assert.Contains("Result 'rolled-back' $why", script);
        Assert.Contains("($kind + '|' + 'v0.5.1' + '|' + $why)", script);
    }

    [Fact]
    public void The_update_script_waits_for_the_new_version_to_confirm_and_rolls_back_otherwise()
    {
        string script = Script();

        int pending = script.IndexOf("Set-Content -LiteralPath '" + Handshake.PendingPath + "' -Value '0.5.1.0'", StringComparison.Ordinal);
        int launch = script.IndexOf("$app = Start-Process -FilePath 'C:/app/DynamicIsland.exe' -PassThru", StringComparison.Ordinal);
        int wait = script.IndexOf("AddSeconds(90)", StringComparison.Ordinal);
        int confirmed = script.IndexOf("-eq '0.5.1.0')) { $confirmed = $true; break }", StringComparison.Ordinal);
        int exited = script.IndexOf("if ($app.HasExited) { break }", StringComparison.Ordinal);
        int dropBackup = script.IndexOf("Remove-Item -LiteralPath 'C:/app.previous' -Recurse", StringComparison.Ordinal);
        int rollback = script.IndexOf("Restore $why", StringComparison.Ordinal);
        int relaunchPrevious = script.LastIndexOf("Start-Process -FilePath 'C:/app/DynamicIsland.exe'", StringComparison.Ordinal);

        Assert.True(pending >= 0 && launch > pending, "the expected version is written before the new version starts");
        Assert.True(wait > launch && confirmed > wait && exited > confirmed, "the script polls for the confirmation and a crash");
        Assert.True(dropBackup > confirmed, "the backup is dropped only once the new version confirmed");
        Assert.True(rollback > dropBackup && relaunchPrevious > rollback, "without confirmation the previous version is restored and started");
    }

    [Fact]
    public void The_install_mirror_removes_stale_files_and_preserves_the_users_tools_folder()
    {
        string root = Path.Combine(Path.GetTempPath(), "island-mirror-" + Guid.NewGuid().ToString("N"));
        string source = Path.Combine(root, "new");
        string install = Path.Combine(root, "install");
        string tools = Path.Combine(install, "tools");
        Directory.CreateDirectory(source);
        Directory.CreateDirectory(tools);
        File.WriteAllText(Path.Combine(source, "app.dll"), "versao-2");
        File.WriteAllText(Path.Combine(install, "app.dll"), "v1");
        File.WriteAllText(Path.Combine(install, "removed-in-v2.dll"), "stale");
        File.WriteAllText(Path.Combine(tools, "ffmpeg.exe"), "user binary");
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("robocopy")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            start.ArgumentList.Add(source);
            start.ArgumentList.Add(install);
            foreach (string option in (UpdateRules.InstallMirrorOptions + " " + UpdateRules.RobocopyFlags)
                         .Split(' ', StringSplitOptions.RemoveEmptyEntries))
                start.ArgumentList.Add(option);
            using var process = System.Diagnostics.Process.Start(start) ?? throw new InvalidOperationException("robocopy did not start");
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            Assert.True(process.WaitForExit(30_000), "robocopy timed out");
            Assert.True(process.ExitCode < 8, $"robocopy failed with exit code {process.ExitCode}");

            Assert.Equal("versao-2", File.ReadAllText(Path.Combine(install, "app.dll")));
            Assert.False(File.Exists(Path.Combine(install, "removed-in-v2.dll")), "a DLL dropped from the release must not linger");
            Assert.True(File.Exists(Path.Combine(tools, "ffmpeg.exe")), "/XD tools must keep the user's tools folder");
            Assert.Equal("user binary", File.ReadAllText(Path.Combine(tools, "ffmpeg.exe")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void The_backup_folder_is_a_sibling_of_the_install_folder()
    {
        Assert.Equal(Path.Combine("C:", "Programs", "DynamicIsland.previous"),
            GitHubUpdateService.BackupDirectoryFor(Path.Combine("C:", "Programs", "DynamicIsland") + Path.DirectorySeparatorChar));
    }

    private static string MakeZip(string dir, params (string Name, byte[] Content)[] entries)
    {
        string path = Path.Combine(dir, "pkg-" + Guid.NewGuid().ToString("N") + ".zip");
        using var file = File.Create(path);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create);
        foreach ((string name, byte[] content) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name);
            using Stream stream = entry.Open();
            stream.Write(content, 0, content.Length);
        }
        return path;
    }

    [Theory]
    [InlineData("../evil.txt")]
    [InlineData("sub/../../evil.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("C:\\evil.txt")]
    [InlineData("C:/evil.txt")]
    [InlineData("\\\\server\\share\\evil.txt")]
    public void Extraction_rejects_traversal_absolute_and_drive_paths(string badName)
    {
        string dir = Path.Combine(Path.GetTempPath(), "island-safe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string zip = MakeZip(dir, (badName, new byte[] { 1, 2, 3 }));
            string root = Path.Combine(dir, "out");

            Assert.Throws<InvalidDataException>(() => UpdateRules.ExtractPackage(zip, root));
            Assert.False(File.Exists(Path.Combine(dir, "evil.txt")));
            Assert.False(File.Exists(Path.Combine(dir, "absolute.txt")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Extraction_rejects_entries_through_a_reparse_point()
    {
        string dir = Path.Combine(Path.GetTempPath(), "island-reparse-" + Guid.NewGuid().ToString("N"));
        string outside = Path.Combine(dir, "outside");
        string root = Path.Combine(dir, "out");
        string link = Path.Combine(root, "link");
        Directory.CreateDirectory(outside);
        Directory.CreateDirectory(root);
        try
        {
            if (!CreateJunction(link, outside)) return;

            string zip = MakeZip(dir, ("link/evil.txt", new byte[] { 1, 2, 3 }));
            Assert.Throws<InvalidDataException>(() => UpdateRules.ExtractPackage(zip, root));
            Assert.False(File.Exists(Path.Combine(outside, "evil.txt")));
        }
        finally
        {
            try
            {
                if (Directory.Exists(link)) Directory.Delete(link);
                if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    [Fact]
    public void Extraction_enforces_entry_count_and_uncompressed_size_limits()
    {
        string dir = Path.Combine(Path.GetTempPath(), "island-limits-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string zip = MakeZip(dir, ("a.txt", new byte[60]), ("b.txt", new byte[60]));

            Assert.Throws<InvalidDataException>(() =>
                UpdateRules.ExtractPackage(zip, Path.Combine(dir, "too-many"), maxEntries: 1));
            Assert.Throws<InvalidDataException>(() =>
                UpdateRules.ExtractPackage(zip, Path.Combine(dir, "too-big"), maxUncompressedBytes: 100));

            string good = Path.Combine(dir, "good");
            UpdateRules.ExtractPackage(zip, good, maxEntries: 2, maxUncompressedBytes: 120);
            Assert.Equal(60, new FileInfo(Path.Combine(good, "a.txt")).Length);
            Assert.Equal(60, new FileInfo(Path.Combine(good, "b.txt")).Length);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool CreateJunction(string link, string target)
    {
        try
        {
            var start = new System.Diagnostics.ProcessStartInfo("cmd.exe")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("/c");
            start.ArgumentList.Add("mklink");
            start.ArgumentList.Add("/J");
            start.ArgumentList.Add(link);
            start.ArgumentList.Add(target);
            using var process = System.Diagnostics.Process.Start(start);
            if (process is null) return false;
            process.StandardOutput.ReadToEnd();
            process.StandardError.ReadToEnd();
            return process.WaitForExit(10_000) && process.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
