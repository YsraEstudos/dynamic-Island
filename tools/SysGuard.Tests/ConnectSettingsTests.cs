namespace SysGuard.Tests;

using System.Text;
using System.Text.Json;
using SysGuard.Connect;

public sealed class ConnectSettingsTests
{
    private static ConnectSettings InMemory(out MemoryConnectSettingsStore store)
    {
        store = new MemoryConnectSettingsStore();
        return new ConnectSettings(store);
    }

    [Fact]
    public void Defaults_are_off_and_without_consent()
    {
        var settings = InMemory(out _);

        Assert.False(settings.PreviewEnabled);
        Assert.False(settings.HasConsent);
        Assert.Equal(0, settings.ConsentVersion);
    }

    [Fact]
    public void The_capture_edge_defaults_to_right_and_remembers_left_after_reopening()
    {
        var settings = InMemory(out var store);
        Assert.Equal(ScreenEdge.Right, settings.RemoteCaptureEdge);

        Assert.True(settings.SetRemoteCaptureEdge(ScreenEdge.Left));
        Assert.Equal(ScreenEdge.Left, new ConnectSettings(store).RemoteCaptureEdge);
        Assert.False(settings.SetRemoteCaptureEdge(ScreenEdge.None));
        Assert.Equal(ScreenEdge.Left, settings.RemoteCaptureEdge);
    }

    [Fact]
    public void Preview_cannot_be_enabled_without_consent()
    {
        var settings = InMemory(out var store);

        Assert.False(settings.SetPreviewEnabled(true));
        Assert.False(settings.PreviewEnabled);
        Assert.Empty(store.Values);
    }

    [Fact]
    public void Consent_allows_enable_and_disable_keeps_the_consent()
    {
        var settings = InMemory(out _);

        Assert.True(settings.GrantConsentAndEnable());
        Assert.True(settings.PreviewEnabled);
        Assert.True(settings.HasConsent);

        Assert.True(settings.Disable());
        Assert.False(settings.PreviewEnabled);
        Assert.True(settings.HasConsent);

        Assert.True(settings.SetPreviewEnabled(true));
        Assert.True(settings.PreviewEnabled);
    }

    [Fact]
    public void Old_consent_version_does_not_count()
    {
        var settings = InMemory(out _);
        Assert.True(settings.SetConsent(0));

        Assert.False(settings.HasConsent);
        Assert.False(settings.SetPreviewEnabled(true));
    }

    [Fact]
    public void Reset_clears_values_and_state()
    {
        var settings = InMemory(out var store);

        Assert.True(settings.GrantConsentAndEnable());
        Assert.True(settings.Reset());

        Assert.False(settings.PreviewEnabled);
        Assert.False(settings.HasConsent);
        Assert.Empty(store.Values);
    }

    [Fact]
    public void Describe_mentions_the_state_and_the_target()
    {
        var settings = InMemory(out _);

        string text = settings.Describe();

        Assert.Contains("desligada", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(settings.Target, text, StringComparison.Ordinal);
    }

    [Fact]
    public void Default_target_is_hkcu_and_never_the_blocker_run_key()
    {
        var settings = new ConnectSettings();

        Assert.Equal(@"HKCU\Software\SysGuard\Connect", settings.Target);
        Assert.DoesNotContain("CurrentVersion\\Run", settings.Target, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"HKEY_LOCAL_MACHINE", settings.Target, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Registry_round_trip_when_the_environment_allows_writing()
    {
        var settings = new ConnectSettings(@"Software\SysGuard\Connect-tests-" + Guid.NewGuid().ToString("N"));
        try
        {
            if (!settings.CanWrite)
            {
                Console.WriteLine("SKIP Registry_round_trip: HKCU somente leitura neste ambiente.");
                return;
            }

            Assert.True(settings.GrantConsentAndEnable());
            Assert.True(settings.PreviewEnabled);
            Assert.True(settings.HasConsent);
            Assert.True(settings.Disable());
            Assert.False(settings.PreviewEnabled);
            Assert.True(settings.HasConsent);
        }
        finally
        {
            settings.Reset();
        }
    }
}

public sealed class ConnectJsonTests
{
    [Fact]
    public void Diagnostics_is_valid_json_with_the_expected_sections()
    {
        var settings = new ConnectSettings(new MemoryConnectSettingsStore());

        string json = ConnectJson.Diagnostics(
            "1.1.3",
            new DiscoveryOptions { DeviceName = "PC-TESTE", Port = 47653 },
            running: true,
            DiscoveryNet.EnumerateInterfaces(),
            [SamplePeer()],
            new DiscoveryStats { Sent = 7, Received = 3, Peers = 1 },
            settings,
            DateTimeOffset.UnixEpoch);

        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        Assert.Equal(ConnectJson.SchemaVersion, root.GetProperty("schema").GetInt32());
        Assert.Equal("1.1.3", root.GetProperty("appVersion").GetString());
        Assert.Equal("PC-TESTE", root.GetProperty("device").GetProperty("name").GetString());
        Assert.Equal(47653, root.GetProperty("device").GetProperty("port").GetInt32());
        Assert.True(root.GetProperty("device").GetProperty("running").GetBoolean());
        Assert.Equal(JsonValueKind.Array, root.GetProperty("interfaces").ValueKind);
        Assert.Equal(JsonValueKind.Array, root.GetProperty("peers").ValueKind);
        Assert.Equal(7, root.GetProperty("stats").GetProperty("sent").GetInt64());
        Assert.Equal(1, root.GetProperty("stats").GetProperty("peers").GetInt32());
        Assert.Equal(settings.Target, root.GetProperty("settings").GetProperty("keyPath").GetString());
    }

    [Fact]
    public void Peer_fields_are_exported()
    {
        var settings = new ConnectSettings(new MemoryConnectSettingsStore());

        string json = ConnectJson.Diagnostics(
            "1.1.3",
            new DiscoveryOptions { DeviceName = "PC" },
            running: false,
            [],
            [SamplePeer()],
            new DiscoveryStats(),
            settings,
            DateTimeOffset.UnixEpoch);

        using var document = JsonDocument.Parse(json);
        var peer = document.RootElement.GetProperty("peers")[0];

        Assert.Equal("NOTEBOOK", peer.GetProperty("name").GetString());
        Assert.Equal("192.168.0.20", peer.GetProperty("address").GetString());
        Assert.Equal("1.1", peer.GetProperty("appVersion").GetString());
        Assert.Equal("prévia", peer.GetProperty("capabilities").GetString());
        Assert.Equal((int)ConnectCapability.Preview, peer.GetProperty("capabilitiesMask").GetInt32());
    }

    [Fact]
    public void Strings_are_escaped_and_round_trip()
    {
        var settings = new ConnectSettings(new MemoryConnectSettingsStore());
        const string tricky = "nome \"com\" aspas\\ e\nlinha";

        string json = ConnectJson.Diagnostics(
            "1.1.3",
            new DiscoveryOptions { DeviceName = tricky },
            running: false,
            [],
            [],
            new DiscoveryStats(),
            settings,
            DateTimeOffset.UnixEpoch);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(tricky, document.RootElement.GetProperty("device").GetProperty("name").GetString());
    }

    [Fact]
    public void Timestamps_use_utc_invariant_format()
    {
        var settings = new ConnectSettings(new MemoryConnectSettingsStore());
        var instant = new DateTimeOffset(2026, 12, 1, 13, 45, 30, TimeSpan.FromHours(-3));

        string json = ConnectJson.Diagnostics(
            "1.1.3",
            new DiscoveryOptions { DeviceName = "PC" },
            running: false,
            [],
            [],
            new DiscoveryStats(),
            settings,
            instant);

        using var document = JsonDocument.Parse(json);
        Assert.Equal("2026-12-01T16:45:30Z", document.RootElement.GetProperty("generatedAtUtc").GetString());
    }

    [Fact]
    public void Effective_targets_are_exported_in_the_diagnostic()
    {
        var settings = new ConnectSettings(new MemoryConnectSettingsStore());

        string json = ConnectJson.Diagnostics(
            "1.1.3",
            new DiscoveryOptions { DeviceName = "PC" },
            running: false,
            [],
            [],
            new DiscoveryStats(),
            settings,
            DateTimeOffset.UnixEpoch,
            [new System.Net.IPEndPoint(System.Net.IPAddress.Parse("192.168.0.255"), 47653)]);

        using var document = JsonDocument.Parse(json);
        var targets = document.RootElement.GetProperty("device").GetProperty("targets");

        Assert.Equal("192.168.0.255:47653", targets[0].GetString());
    }

    [Fact]
    public void TryWriteFile_writes_utf8_without_bom()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string path = Path.Combine(directory, "sub", "diagnostico.json");

            Assert.Null(ConnectJson.TryWriteFile(path, "{\"ok\":true}"));
            var bytes = File.ReadAllBytes(path);

            Assert.NotEqual(0xEF, bytes[0]);
            Assert.Equal("{\"ok\":true}", Encoding.UTF8.GetString(bytes));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void TryWriteFile_reports_an_unusable_path()
    {
        string path = Path.Combine(TestPaths.NewDirectory(), "\0invalido.json");
        Assert.NotNull(ConnectJson.TryWriteFile(path, "{}"));
    }

    private static PeerSnapshot SamplePeer() => new()
    {
        InstanceId = Guid.NewGuid(),
        Name = "NOTEBOOK",
        Address = System.Net.IPAddress.Parse("192.168.0.20"),
        Port = 47653,
        AppVersion = "1.1",
        Capabilities = ConnectCapability.Preview,
        Os = DiscoveryOs.Windows,
        FirstSeenUtc = DateTimeOffset.UnixEpoch,
        LastSeenUtc = DateTimeOffset.UnixEpoch.AddSeconds(3),
        AnnounceCount = 2,
    };
}
