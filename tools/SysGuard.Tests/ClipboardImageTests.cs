namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class ClipboardImageTests
{
    private static byte[] TinyPng()
    {
        // PNG 1x1 válido (não precisamos decodificar nos testes de protocolo).
        return Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
    }

    [Fact]
    public void An_image_round_trips_with_the_hash_of_the_png()
    {
        byte[] png = TinyPng();

        string payload = ClipboardProtocol.BuildInlineImage("img123", png, out string? hash);

        Assert.NotNull(hash);
        Assert.Equal(64, hash!.Length);

        Assert.True(ClipboardProtocol.TryParseInlineImage(payload, out var id, out var data, out var parsedHash, out var error), error);
        Assert.Equal("img123", id);
        Assert.Equal(png, data);
        Assert.Equal(hash, parsedHash);
    }

    [Fact]
    public void Text_parse_does_not_accept_an_image_payload()
    {
        string payload = ClipboardProtocol.BuildInlineImage("img123", TinyPng(), out _);

        Assert.False(ClipboardProtocol.TryParseInline(payload, out _, out _));
        Assert.True(ClipboardProtocol.TryParseInlineImage(payload, out _, out _, out _, out _));
    }

    [Fact]
    public void An_image_payload_is_not_accepted_as_text()
    {
        string payload = ClipboardProtocol.BuildInline(
            new ClipboardText("txt1", "oi", ClipboardProtocol.HashText("oi")));

        Assert.False(ClipboardProtocol.TryParseInlineImage(payload, out _, out _, out _, out _));
    }

    [Fact]
    public void Oversized_images_are_refused()
    {
        var huge = new byte[ClipboardProtocol.MaxInlineImageBytes + 1];

        Assert.Throws<ArgumentOutOfRangeException>(() => ClipboardProtocol.BuildInlineImage("img123", huge, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClipboardProtocol.BuildInlineImage("img123", [], out _));
    }

    [Fact]
    public void A_truncated_base64_is_refused()
    {
        string payload = "{\"id\":\"img123\",\"format\":\"png\",\"sha256\":\"" + new string('a', 64) + "\",\"data\":\"@@@\"}";

        Assert.False(ClipboardProtocol.TryParseInlineImage(payload, out _, out _, out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void The_filter_allows_a_small_image_and_refuses_a_huge_one()
    {
        byte[] png = TinyPng();

        var allowed = ClipboardPrivacyFilter.Evaluate(
            new ClipboardCandidate(null, 0, false, "chrome", false, png),
            new ClipboardPolicy());
        Assert.Equal(ClipboardFilterResult.Allowed, allowed);

        var refused = ClipboardPrivacyFilter.Evaluate(
            new ClipboardCandidate(null, 0, false, "chrome", false, new byte[ClipboardProtocol.MaxOfferedImageBytes + 1]),
            new ClipboardPolicy());
        Assert.Equal(ClipboardFilterResult.TooLarge, refused);
    }

    [Fact]
    public void A_private_marker_blocks_an_image_too()
    {
        var result = ClipboardPrivacyFilter.Evaluate(
            new ClipboardCandidate(null, 0, HasExclusionMarker: true, "chrome", false, TinyPng()),
            new ClipboardPolicy());

        Assert.Equal(ClipboardFilterResult.PrivateMarker, result);
    }
}

public sealed class ClipboardImageBridgeTests
{
    private static byte[] TinyPng() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public void A_local_image_is_broadcast_as_png()
    {
        var sent = new List<(string Kind, string? Payload)>();
        var written = new List<string>();
        var images = new List<byte[]>();

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 1000,
            (kind, payload) => sent.Add((kind, payload)),
            _ => true,
            text => { written.Add(text); return true; },
            writeImage: png => { images.Add(png); return true; });

        Assert.True(bridge.OnLocalCapture(new ClipboardCapture(1, null, false, false, null, TinyPng())));

        var item = Assert.Single(sent);
        Assert.Equal(ConnectKinds.ClipInline, item.Kind);
        Assert.True(ClipboardProtocol.TryParseInlineImage(item.Payload, out _, out var png, out _, out var error), error);
        Assert.Equal(TinyPng(), png);
        Assert.Empty(written);
    }

    [Fact]
    public void A_remote_image_is_written_to_the_clipboard()
    {
        var images = new List<byte[]>();
        var written = new List<string>();

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 5000,
            (_, _) => { },
            _ => true,
            text => { written.Add(text); return true; },
            writeImage: png => { images.Add(png); return true; });

        string payload = ClipboardProtocol.BuildInlineImage("img1", TinyPng(), out _);

        Assert.True(bridge.OnRemoteInline("par", payload, out var error), error);
        Assert.Equal(TinyPng(), Assert.Single(images));
        Assert.Empty(written);
        Assert.Equal("par", bridge.LastRemoteOrigin);
    }

    [Fact]
    public void A_remote_image_without_authorization_is_refused()
    {
        var images = new List<byte[]>();

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 5000,
            (_, _) => { },
            _ => false,
            text => true,
            writeImage: png => { images.Add(png); return true; });

        string payload = ClipboardProtocol.BuildInlineImage("img1", TinyPng(), out _);

        Assert.False(bridge.OnRemoteInline("par", payload, out var error));
        Assert.Contains("autoriza", error!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(images);
    }
}
