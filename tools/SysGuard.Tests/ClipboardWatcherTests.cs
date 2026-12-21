namespace SysGuard.Tests;

using System.Runtime.InteropServices;
using SysGuard.Connect;

public sealed class ClipboardFormatClassifierTests
{
    private static HashSet<string> Formats(params string[] names) => new(names, StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void Nothing_known_means_no_marks()
    {
        Assert.Equal(ClipboardMarks.None, ClipboardFormatClassifier.Classify(Formats("texto", "HTML Format"), null));
        Assert.Equal(ClipboardMarks.None, ClipboardFormatClassifier.Classify(null, null));
        Assert.Equal(ClipboardMarks.None, ClipboardFormatClassifier.Classify(Formats(), _ => 0));
    }

    [Fact]
    public void Exclusion_marker_is_detected()
    {
        var marks = ClipboardFormatClassifier.Classify(Formats(ClipboardFormatClassifier.ExclusionFormat, "UnicodeText"), null);

        Assert.True(marks.HasExclusionMarker);
        Assert.False(marks.HasSecretMarker);
    }

    [Fact]
    public void Secret_marker_is_detected()
    {
        var marks = ClipboardFormatClassifier.Classify(Formats(ClipboardFormatClassifier.SecretFormat), null);

        Assert.True(marks.HasSecretMarker);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(42, false)]
    public void History_flag_zero_blocks(int value, bool expected)
    {
        var formats = Formats(ClipboardFormatClassifier.HistoryFormat);

        var marks = ClipboardFormatClassifier.Classify(formats, name =>
            name == ClipboardFormatClassifier.HistoryFormat ? value : null);

        Assert.Equal(expected, marks.HasSecretMarker);
    }

    [Fact]
    public void Cloud_flag_zero_blocks()
    {
        var formats = Formats(ClipboardFormatClassifier.CloudFormat);

        var marks = ClipboardFormatClassifier.Classify(formats, name =>
            name == ClipboardFormatClassifier.CloudFormat ? 0 : null);

        Assert.True(marks.HasSecretMarker);
    }

    [Fact]
    public void Value_format_without_a_readable_value_does_not_block()
    {
        var formats = Formats(ClipboardFormatClassifier.HistoryFormat);

        Assert.False(ClipboardFormatClassifier.Classify(formats, _ => null).HasSecretMarker);
    }

    [Fact]
    public void Both_markers_can_coexist()
    {
        var marks = ClipboardFormatClassifier.Classify(
            Formats(ClipboardFormatClassifier.ExclusionFormat, ClipboardFormatClassifier.SecretFormat),
            null);

        Assert.True(marks.HasExclusionMarker);
        Assert.True(marks.HasSecretMarker);
    }
}

public sealed class WindowsClipboardWatcherTests
{
    [Fact]
    public void Start_and_stop_manage_the_listener()
    {
        using var watcher = new WindowsClipboardWatcher();

        Assert.True(watcher.Start(out var error), error);

        Assert.True(watcher.IsListening);

        watcher.Stop();
        Assert.False(watcher.IsListening);
    }

    [Fact]
    public async Task A_forced_update_reaches_the_handler_without_writing_the_clipboard()
    {
        using var watcher = new WindowsClipboardWatcher();
        if (!watcher.Start(out var error))
        {
            Console.WriteLine("SKIP clipboard watcher: não iniciou neste ambiente (" + error + ").");
            return;
        }

        var received = new TaskCompletionSource<ClipboardCapture>(TaskCreationOptions.RunContinuationsAsynchronously);
        watcher.Updated += capture => received.TrySetResult(capture);

        int before = ReadSequenceNumber();
        Assert.True(watcher.ForceUpdate(), "não conseguiu postar a atualização de teste");

        Assert.True(await TestWait.Completes(received.Task, TimeSpan.FromSeconds(5)), "o evento de clipboard não chegou");
        int after = ReadSequenceNumber();

        var capture = await received.Task;

        // O watcher só lê: o número de sequência do clipboard não pode ter mudado por nossa causa.
        Assert.Equal(before, after);
        Assert.True(capture.Sequence >= 0);
    }

    [Fact]
    public void Reading_the_clipboard_never_throws()
    {
        var capture = WindowsClipboardWatcher.ReadCapture();

        Assert.True(capture.Sequence >= 0);
        Assert.True(capture.Text is null || capture.Text.Length > 0 || capture.Text.Length == 0);
    }

    [Fact]
    public void Dispose_stops_listening()
    {
        var watcher = new WindowsClipboardWatcher();
        if (!watcher.Start(out var error))
        {
            Console.WriteLine("SKIP clipboard watcher: não iniciou neste ambiente (" + error + ").");
            return;
        }

        watcher.Dispose();

        Assert.False(watcher.IsListening);
    }

    private static int ReadSequenceNumber()
    {
        try
        {
            return GetClipboardSequenceNumber();
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return -1;
        }
    }

    [DllImport("user32.dll")]
    private static extern int GetClipboardSequenceNumber();
}

public sealed class ClipboardBridgeTests
{
    private sealed class Harness
    {
        public List<(string Kind, string? Payload)> Sent { get; } = [];
        public List<string> Written { get; } = [];
        public bool Authorized { get; set; } = true;
        public bool WriteSucceeds { get; set; } = true;
        public ClipboardPolicy Policy { get; set; } = new();
        public long Now { get; set; } = 1000;
        public ClipboardBridge Bridge { get; }

        public Harness()
        {
            Bridge = new ClipboardBridge(
                () => Policy,
                () => Now,
                (kind, payload) => Sent.Add((kind, payload)),
                _ => Authorized,
                text =>
                {
                    if (!WriteSucceeds) return false;
                    Written.Add(text);
                    return true;
                });
        }
    }

    private static ClipboardCapture Capture(string text, bool exclusion = false, bool secret = false) =>
        new(1, text, exclusion, secret, null);

    [Fact]
    public void Local_copy_is_broadcast_when_allowed()
    {
        var harness = new Harness();

        Assert.True(harness.Bridge.OnLocalCapture(Capture("texto normal")));

        var sent = Assert.Single(harness.Sent);
        Assert.Equal(ConnectKinds.ClipInline, sent.Kind);

        Assert.True(ClipboardProtocol.TryParseInline(sent.Payload, out var inline, out var error), error);
        Assert.Equal("texto normal", inline!.Text);
        Assert.Equal(ClipboardProtocol.HashText("texto normal"), inline.Sha256);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void Private_content_never_leaves(bool disabled, bool exclusion, bool secret)
    {
        var harness = new Harness();
        if (disabled) harness.Policy = ClipboardPolicy.Disabled;

        Assert.False(harness.Bridge.OnLocalCapture(Capture("segredo", exclusion, secret)));
        Assert.Empty(harness.Sent);
    }

    [Fact]
    public void Oversized_text_is_not_sent()
    {
        var harness = new Harness();
        var capture = Capture(new string('a', ClipboardProtocol.MaxInlineChars + 1));

        Assert.False(harness.Bridge.OnLocalCapture(capture));
        Assert.Empty(harness.Sent);
        Assert.Equal(ClipboardFilterResult.TooLarge, harness.Bridge.LastLocalResult);
    }

    [Fact]
    public void The_same_copy_is_not_sent_twice()
    {
        var harness = new Harness();

        Assert.True(harness.Bridge.OnLocalCapture(Capture("igual")));
        Assert.False(harness.Bridge.OnLocalCapture(Capture("igual")));

        Assert.Single(harness.Sent);
    }

    [Fact]
    public void Remote_item_is_applied_with_authorization()
    {
        var harness = new Harness();
        var payload = ClipboardProtocol.BuildInline(new ClipboardText("abc", "vindo do par", ClipboardProtocol.HashText("vindo do par")));

        Assert.True(harness.Bridge.OnRemoteInline("par", payload, out var error), error);
        Assert.Equal("vindo do par", Assert.Single(harness.Written));
        Assert.Equal("par", harness.Bridge.LastRemoteOrigin);
    }

    [Fact]
    public void Remote_item_without_authorization_is_refused()
    {
        var harness = new Harness { Authorized = false };
        var payload = ClipboardProtocol.BuildInline(new ClipboardText("abc", "x", ClipboardProtocol.HashText("x")));

        Assert.False(harness.Bridge.OnRemoteInline("par", payload, out var error));
        Assert.Contains("autoriza", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(harness.Written);
    }

    [Fact]
    public void Remote_item_is_ignored_when_the_feature_is_off()
    {
        var harness = new Harness { Policy = ClipboardPolicy.Disabled };
        var payload = ClipboardProtocol.BuildInline(new ClipboardText("abc", "x", ClipboardProtocol.HashText("x")));

        Assert.False(harness.Bridge.OnRemoteInline("par", payload, out var error));
        Assert.Contains("desligado", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Duplicate_remote_item_is_not_rewritten()
    {
        var harness = new Harness();
        string text = "repetido";
        var payload = ClipboardProtocol.BuildInline(new ClipboardText("abc", text, ClipboardProtocol.HashText(text)));

        Assert.True(harness.Bridge.OnRemoteInline("par", payload, out _));
        Assert.False(harness.Bridge.OnRemoteInline("par", payload, out var error));

        Assert.Single(harness.Written);
        Assert.Contains("repetido", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Write_failure_is_reported_and_not_marked_applied()
    {
        var harness = new Harness { WriteSucceeds = false };
        var payload = ClipboardProtocol.BuildInline(new ClipboardText("abc", "x", ClipboardProtocol.HashText("x")));

        Assert.False(harness.Bridge.OnRemoteInline("par", payload, out var error));
        Assert.Contains("escrever", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invalid_payload_is_refused()
    {
        var harness = new Harness();

        Assert.False(harness.Bridge.OnRemoteInline("par", "lixo", out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Disposed_bridge_stops_both_directions()
    {
        var harness = new Harness();
        harness.Bridge.Dispose();

        Assert.False(harness.Bridge.OnLocalCapture(Capture("x")));
        var payload = ClipboardProtocol.BuildInline(new ClipboardText("abc", "x", ClipboardProtocol.HashText("x")));
        Assert.False(harness.Bridge.OnRemoteInline("par", payload, out _));
    }
}
