namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class ClipboardImageOfferTests
{
    [Fact]
    public void Image_cache_has_a_total_byte_budget_and_expires_without_another_transfer()
    {
        using var cache = new ClipboardImageCache(TimeSpan.FromMilliseconds(300), maxBytes: 12);
        var now = DateTimeOffset.UtcNow;
        var first = cache.Add(new byte[8], now, ["peer-a", "peer-b"]);
        Assert.True(cache.TryTake(first, "peer-a", now, out _));
        Assert.False(cache.TryTake(first, "peer-a", now, out _));
        Assert.False(cache.TryTake(first, "other", now, out _));
        Assert.True(cache.TryTake(first, "peer-b", now, out _));
        first = cache.Add(new byte[8], now, ["peer-a"]);
        cache.Add(new byte[8], now, ["peer-a"]);
        Assert.False(cache.TryTake(first, "peer-a", now, out _));
        Assert.Equal(8, cache.Bytes);
        Assert.True(SpinWait.SpinUntil(() => cache.Bytes == 0, TimeSpan.FromSeconds(3)));
    }

    private static byte[] Bytes(int size)
    {
        var data = new byte[size];
        Random.Shared.NextBytes(data);
        return data;
    }

    [Fact]
    public void A_large_image_is_offered_instead_of_inlined()
    {
        var offered = new List<byte[]>();
        var sent = new List<(string Kind, string? Payload)>();
        var big = Bytes(ClipboardProtocol.MaxInlineImageBytes + 1024);

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 1000,
            (kind, payload) => sent.Add((kind, payload)),
            _ => true,
            _ => true,
            writeImage: _ => true,
            offerImage: (png, _) => offered.Add(png));

        Assert.True(bridge.OnLocalCapture(new ClipboardCapture(1, null, false, false, null, big)));

        Assert.Single(offered);
        Assert.Equal(big.Length, offered[0].Length);
        Assert.Empty(sent);   // nada foi embutido no canal de mensagens
    }

    [Fact]
    public void A_small_image_still_goes_inline()
    {
        var offered = new List<byte[]>();
        var sent = new List<(string Kind, string? Payload)>();

        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 1000,
            (kind, payload) => sent.Add((kind, payload)),
            _ => true,
            _ => true,
            offerImage: (png, _) => offered.Add(png));

        Assert.True(bridge.OnLocalCapture(new ClipboardCapture(1, null, false, false, null, Bytes(4096))));

        Assert.Empty(offered);
        Assert.Single(sent);
        Assert.True(ClipboardProtocol.TryParseInlineImage(sent[0].Payload, out _, out _, out _, out _));
    }

    [Fact]
    public void Without_an_offer_path_a_large_image_is_dropped()
    {
        using var bridge = new ClipboardBridge(
            () => new ClipboardPolicy(),
            () => 1000,
            (_, _) => { },
            _ => true,
            _ => true);

        Assert.False(bridge.OnLocalCapture(new ClipboardCapture(1, null, false, false, null, Bytes(ClipboardProtocol.MaxInlineImageBytes + 1))));
    }

    [Fact]
    public void The_cache_keeps_the_last_items_and_expires()
    {
        using var cache = new ClipboardImageCache(TimeSpan.FromSeconds(30));
        var now = DateTimeOffset.UtcNow;

        string? id = cache.Add(Bytes(10), now, ["peer"]);
        Assert.True(cache.TryTake(id, "peer", now, out var png));
        Assert.NotNull(png);
        Assert.False(cache.TryTake(id, "peer", now, out _));   // já foi consumida

        for (int index = 0; index < ClipboardImageCache.MaxItems + 2; index++)
        {
            cache.Add(Bytes(10), now.AddMilliseconds(index), ["peer"]);
        }

        Assert.True(cache.Count <= ClipboardImageCache.MaxItems);

        string? old = cache.Add(Bytes(10), now, ["peer"]);
        Assert.False(cache.TryTake(old, "peer", now.AddMinutes(5), out _));
    }

    [Fact]
    public void An_offer_accepts_up_to_thirty_two_megabytes()
    {
        var offer = new ClipboardOffer("i1", "png", ClipboardProtocol.MaxOfferedImageBytes, new string('a', 64), null);

        Assert.True(ClipboardProtocol.TryParseOffer(ClipboardProtocol.BuildOffer(offer), out var parsed, out var error), error);
        Assert.Equal(ClipboardProtocol.MaxOfferedImageBytes, parsed!.Bytes);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClipboardProtocol.BuildOffer(offer with { Bytes = ClipboardProtocol.MaxOfferedImageBytes + 1 }));
    }
}
