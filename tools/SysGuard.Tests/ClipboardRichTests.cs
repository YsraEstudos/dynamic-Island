namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class ClipboardRichTests
{
    private const string Html = "<meta charset=\"utf-8\"><b>negrito</b> e <i>itálico</i>";
    private const string Rtf = "{\\rtf1\\ansi\\b negrito}";

    [Fact]
    public void Html_round_trips_with_the_hash_of_the_content()
    {
        string payload = ClipboardProtocol.BuildRich("rich1", "html", Html);

        Assert.True(ClipboardProtocol.TryParseInlineRich(payload, out var id, out var format, out var content, out var hash, out var error), error);
        Assert.Equal("rich1", id);
        Assert.Equal("html", format);
        Assert.Equal(Html, content);
        Assert.Equal(ClipboardProtocol.HashText(Html), hash);
    }

    [Fact]
    public void Rtf_round_trips()
    {
        string payload = ClipboardProtocol.BuildRich("rich2", "rtf", Rtf);

        Assert.True(ClipboardProtocol.TryParseInlineRich(payload, out _, out var format, out var content, out _, out _));
        Assert.Equal("rtf", format);
        Assert.Equal(Rtf, content);
    }

    [Fact]
    public void Plain_text_is_not_rich_and_rich_is_not_plain()
    {
        string plain = ClipboardProtocol.BuildInline(new ClipboardText("t1", "oi", ClipboardProtocol.HashText("oi")));
        string rich = ClipboardProtocol.BuildRich("r1", "html", "<b>oi</b>");

        Assert.False(ClipboardProtocol.TryParseInlineRich(plain, out _, out _, out _, out _, out _));
        Assert.False(ClipboardProtocol.TryParseInline(rich, out _, out _));
    }

    [Fact]
    public void Empty_and_oversized_content_are_refused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => ClipboardProtocol.BuildRich("r1", "html", string.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClipboardProtocol.BuildRich("r1", "html", new string('a', ClipboardProtocol.MaxInlineRichChars + 1)));
        Assert.Throws<ArgumentException>(() => ClipboardProtocol.BuildRich("r1", "png", "<b>x</b>"));
    }

    [Fact]
    public void The_filter_allows_rich_content_and_caps_it()
    {
        Assert.Equal(
            ClipboardFilterResult.Allowed,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate(null, 0, false, "chrome", false, null, Html), new ClipboardPolicy()));

        Assert.Equal(
            ClipboardFilterResult.TooLarge,
            ClipboardPrivacyFilter.Evaluate(
                new ClipboardCandidate(null, 0, false, "chrome", false, null, new string('a', ClipboardProtocol.MaxInlineRichChars + 1)),
                new ClipboardPolicy()));
    }

    [Fact]
    public void Copy_with_html_sends_plain_text_and_keeps_formatting()
    {
        var sent = new List<(string Kind, string? Payload)>();
        var written = new List<string>();

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 1000,
            (kind, payload) => sent.Add((kind, payload)),
            _ => true,
            text => { written.Add(text); return true; });

        Assert.True(bridge.OnLocalCapture(new ClipboardCapture(1, "texto puro", false, false, null, null, Html, null)));

        var item = Assert.Single(sent);
        Assert.True(ClipboardProtocol.TryParseInline(item.Payload, out var plain, out var error), error);
        Assert.Equal("texto puro", plain!.Text);
        Assert.Equal(new ClipboardRichText("html", Html), plain.Rich);
    }

    [Fact]
    public void Copy_sends_plain_text_when_browser_html_exceeds_the_frame_budget()
    {
        string? sent = null;
        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(), () => 1000, (_, payload) => sent = payload, _ => true, _ => true);

        string oversizedHtml = new('a', ConnectFrameCodec.MaxControlBytes);
        Assert.True(bridge.OnLocalCapture(new ClipboardCapture(1, "texto curto", false, false, null, Html: oversizedHtml)));
        Assert.True(ClipboardProtocol.TryParseInline(sent, out var plain, out var error), error);
        Assert.Equal("texto curto", plain!.Text);
        Assert.Null(plain.Rich);
    }

    [Fact]
    public void A_remote_rich_item_is_written_as_rich()
    {
        var rich = new List<(string Format, string Content)>();
        var written = new List<string>();

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 5000,
            (_, _) => { },
            _ => true,
            text => { written.Add(text); return true; },
            writeRich: (format, content) => { rich.Add((format, content)); return true; });

        string payload = ClipboardProtocol.BuildRich("r1", "html", Html);

        Assert.True(bridge.OnRemoteInline("par", payload, out var error), error);
        Assert.Equal(("html", Html), Assert.Single(rich));
        Assert.Empty(written);
    }

    [Fact]
    public void Rtf_is_used_when_there_is_no_html()
    {
        var sent = new List<(string Kind, string? Payload)>();

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 1000,
            (kind, payload) => sent.Add((kind, payload)),
            _ => true,
            text => true);

        Assert.True(bridge.OnLocalCapture(new ClipboardCapture(1, "texto", false, false, null, null, null, Rtf)));

        var item = Assert.Single(sent);
        Assert.True(ClipboardProtocol.TryParseInline(item.Payload, out var plain, out var error), error);
        Assert.Equal("texto", plain!.Text);
        Assert.Equal(new ClipboardRichText("rtf", Rtf), plain.Rich);
    }
}
