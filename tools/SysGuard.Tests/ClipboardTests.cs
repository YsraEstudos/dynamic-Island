namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class ClipboardProtocolTests
{
    private static string Hex(char value = 'a') => new(value, 64);

    [Fact]
    public void Inline_text_round_trips_with_newlines_and_accents()
    {
        const string text = "linha 1\nlinha 2\ttabulação — ação";
        var item = new ClipboardText("abc123", text, ClipboardProtocol.HashText(text));

        Assert.True(ClipboardProtocol.TryParseInline(ClipboardProtocol.BuildInline(item), out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal(text, parsed!.Text);
        Assert.Equal(item.Sha256, parsed.Sha256);
    }

    [Fact]
    public void Inline_respects_the_capture_limit()
    {
        string atLimit = new('a', ClipboardProtocol.MaxInlineChars);
        Assert.True(ClipboardProtocol.TryParseInline(
            ClipboardProtocol.BuildInline(new ClipboardText("abc", atLimit, ClipboardProtocol.HashText(atLimit))), out _, out _));

        string overLimit = new('a', ClipboardProtocol.MaxInlineChars + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ClipboardProtocol.BuildInline(new ClipboardText("abc", overLimit, ClipboardProtocol.HashText(overLimit))));
    }

    [Theory]
    [InlineData("a-b")]                       // id com hífen
    [InlineData("")]
    [InlineData("com espaço")]
    public void Invalid_ids_are_refused(string id)
    {
        Assert.Throws<ArgumentException>(() => ClipboardProtocol.BuildInline(new ClipboardText(id, "x", Hex())));
    }

    [Fact]
    public void Inline_with_a_bad_hash_is_refused()
    {
        Assert.Throws<ArgumentException>(() => ClipboardProtocol.BuildInline(new ClipboardText("abc", "x", "curto")));
    }

    [Fact]
    public void Offer_round_trips_and_limits_are_enforced()
    {
        var offer = new ClipboardOffer("abc123", "text", 1234, Hex(), "prévia do texto");

        Assert.True(ClipboardProtocol.TryParseOffer(ClipboardProtocol.BuildOffer(offer), out var parsed, out var error), error);
        Assert.Equal("text", parsed!.Format);
        Assert.Equal(1234, parsed.Bytes);
        Assert.Equal("prévia do texto", parsed.Preview);

        Assert.Throws<ArgumentException>(() => ClipboardProtocol.BuildOffer(offer with { Format = "tiff" }));
        Assert.Throws<ArgumentOutOfRangeException>(() => ClipboardProtocol.BuildOffer(offer with { Bytes = ClipboardProtocol.MaxOfferedImageBytes + 1 }));
    }

    [Fact]
    public void Preview_is_truncated_to_the_limit()
    {
        var offer = new ClipboardOffer("abc123", "text", 10, Hex(), new string('x', 200));

        Assert.True(ClipboardProtocol.TryParseOffer(ClipboardProtocol.BuildOffer(offer), out var parsed, out _));
        Assert.True(parsed!.Preview!.Length <= ClipboardProtocol.MaxPreviewChars);
    }

    [Theory]
    [InlineData("{\"id\":\"abc\",\"format\":\"exe\",\"bytes\":1,\"sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\"}")]
    [InlineData("{\"id\":\"abc\",\"format\":\"text\",\"bytes\":-1,\"sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\"}")]
    [InlineData("{\"id\":\"abc\",\"format\":\"text\",\"bytes\":1,\"sha256\":\"curto\"}")]
    [InlineData("{\"format\":\"text\",\"bytes\":1,\"sha256\":\"" + "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa" + "\"}")]
    [InlineData("lixo")]
    public void Invalid_offers_are_refused(string payload)
    {
        Assert.False(ClipboardProtocol.TryParseOffer(payload, out var offer, out var error));
        Assert.Null(offer);
        Assert.NotNull(error);
    }

    [Fact]
    public void Request_ack_and_clear_round_trip()
    {
        Assert.True(ClipboardProtocol.TryParseId(ClipboardProtocol.BuildRequest("abc"), out var id, out _));
        Assert.Equal("abc", id);

        Assert.True(ClipboardProtocol.TryParseAck(ClipboardProtocol.BuildAck("abc", true), out id, out bool accepted, out _));
        Assert.Equal("abc", id);
        Assert.True(accepted);

        Assert.True(ClipboardProtocol.TryParseId(ClipboardProtocol.BuildClear("abc", "motivo"), out id, out _));
        Assert.Equal("abc", id);
    }

    [Fact]
    public void Inline_of_another_format_is_refused()
    {
        string payload = "{\"id\":\"abc\",\"format\":\"png\",\"sha256\":\"" + Hex() + "\",\"text\":\"x\"}";

        Assert.False(ClipboardProtocol.TryParseInline(payload, out _, out var error));
        Assert.Contains("não embutido", error!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Hash_is_stable_and_matches_the_text()
    {
        Assert.Equal(ClipboardProtocol.HashText("abc"), ClipboardProtocol.HashText("abc"));
        Assert.NotEqual(ClipboardProtocol.HashText("abc"), ClipboardProtocol.HashText("abd"));
        Assert.Equal(64, ClipboardProtocol.HashText("abc").Length);
    }

    [Fact]
    public void Clipboard_kinds_never_pass_before_pairing()
    {
        foreach (var kind in new[]
                 {
                     ConnectKinds.ClipOffer, ConnectKinds.ClipInline, ConnectKinds.ClipGet,
                     ConnectKinds.ClipData, ConnectKinds.ClipAck, ConnectKinds.ClipClear,
                 })
        {
            Assert.True(ConnectKinds.IsClipboardKind(kind));
            Assert.False(ConnectKinds.IsAllowedBeforePairing(kind));
            Assert.Contains(kind, ConnectFrameCodec.KnownKinds);
        }
    }
}

public sealed class ClipboardPrivacyFilterTests
{
    [Fact]
    public void Normal_text_is_allowed()
    {
        var result = ClipboardPrivacyFilter.Evaluate(
            new ClipboardCandidate("texto normal", 0, false, "chrome"),
            new ClipboardPolicy());

        Assert.Equal(ClipboardFilterResult.Allowed, result);
        Assert.True(ClipboardPrivacyFilter.IsAllowed(result));
    }

    [Fact]
    public void Disabled_policy_blocks_everything()
    {
        Assert.Equal(
            ClipboardFilterResult.Disabled,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("x", 0, false, null), ClipboardPolicy.Disabled));
    }

    [Fact]
    public void Exclusion_marker_blocks_the_content()
    {
        Assert.Equal(
            ClipboardFilterResult.PrivateMarker,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("segredo", 0, true, "keepass"), new ClipboardPolicy()));
    }

    [Fact]
    public void Secret_marker_blocks_the_content()
    {
        Assert.Equal(
            ClipboardFilterResult.SecretMarker,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("senha", 0, false, "1password", HasSecretMarker: true), new ClipboardPolicy()));
    }

    [Fact]
    public void Paused_application_is_ignored()
    {
        var policy = new ClipboardPolicy { PausedApps = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "KeePass" } };

        Assert.Equal(
            ClipboardFilterResult.PausedApp,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate("x", 0, false, "keepass"), policy));
    }

    [Fact]
    public void Empty_clipboard_is_ignored()
    {
        Assert.Equal(
            ClipboardFilterResult.Empty,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate(null, 0, false, "chrome"), new ClipboardPolicy()));
    }

    [Fact]
    public void Text_above_the_limit_is_refused_instead_of_truncated()
    {
        string huge = new('a', ClipboardProtocol.MaxInlineChars + 1);

        Assert.Equal(
            ClipboardFilterResult.TooLarge,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate(huge, 0, false, "chrome"), new ClipboardPolicy()));
    }

    [Fact]
    public void Image_without_text_is_allowed_up_to_the_limit()
    {
        // A Fase 6 embutiu imagem (PNG): sem texto, a imagem é o item.
        Assert.Equal(
            ClipboardFilterResult.Allowed,
            ClipboardPrivacyFilter.Evaluate(new ClipboardCandidate(null, 1024, false, "chrome"), new ClipboardPolicy()));

        Assert.Equal(
            ClipboardFilterResult.Allowed,
            ClipboardPrivacyFilter.Evaluate(
                new ClipboardCandidate(null, ClipboardProtocol.MaxInlineImageBytes + 1, false, "chrome"),
                new ClipboardPolicy()));

        Assert.Equal(
            ClipboardFilterResult.TooLarge,
            ClipboardPrivacyFilter.Evaluate(
                new ClipboardCandidate(null, ClipboardProtocol.MaxOfferedImageBytes + 1, false, "chrome"),
                new ClipboardPolicy()));
    }

    [Fact]
    public void Image_above_the_limit_is_refused()
    {
        Assert.Equal(
            ClipboardFilterResult.TooLarge,
            ClipboardPrivacyFilter.Evaluate(
                new ClipboardCandidate("texto", ClipboardProtocol.MaxOfferedImageBytes + 1, false, "chrome"),
                new ClipboardPolicy()));
    }

    [Fact]
    public void Every_result_has_a_description()
    {
        foreach (var result in Enum.GetValues<ClipboardFilterResult>())
        {
            Assert.False(string.IsNullOrWhiteSpace(ClipboardPrivacyFilter.Describe(result)));
        }
    }
}

public sealed class ClipboardSyncStateTests
{
    private static string Hash(char value) => new(value, 64);

    [Fact]
    public void The_same_local_item_is_not_transmitted_twice()
    {
        var state = new ClipboardSyncState();

        Assert.Equal(ClipboardLocalDecision.Transmit, state.EvaluateLocal(Hash('a'), 1000));
        Assert.Equal(ClipboardLocalDecision.SuppressDuplicate, state.EvaluateLocal(Hash('a'), 1100));
        Assert.Equal(ClipboardLocalDecision.Transmit, state.EvaluateLocal(Hash('b'), 1200));
    }

    [Fact]
    public void The_echo_of_a_remote_item_is_suppressed()
    {
        var state = new ClipboardSyncState();
        state.MarkApplied("peer1", 3, Hash('c'));

        Assert.Equal(ClipboardLocalDecision.SuppressEcho, state.EvaluateLocal(Hash('c'), 5000));
    }

    [Fact]
    public void New_remote_item_is_applied()
    {
        var state = new ClipboardSyncState();

        Assert.Equal(ClipboardRemoteDecision.Apply, state.EvaluateRemote("peer1", 1, Hash('a'), 5000));
        state.MarkApplied("peer1", 1, Hash('a'));

        Assert.Equal(ClipboardRemoteDecision.IgnoreDuplicate, state.EvaluateRemote("peer1", 1, Hash('a'), 5100));
        Assert.Equal(ClipboardRemoteDecision.Apply, state.EvaluateRemote("peer1", 2, Hash('b'), 5200));
    }

    [Fact]
    public void Out_of_order_counters_are_ignored_per_origin()
    {
        var state = new ClipboardSyncState();
        state.MarkApplied("peer1", 5, Hash('a'));

        Assert.Equal(ClipboardRemoteDecision.IgnoreOutOfOrder, state.EvaluateRemote("peer1", 4, Hash('b'), 5000));
        Assert.Equal(ClipboardRemoteDecision.IgnoreOutOfOrder, state.EvaluateRemote("peer1", 5, Hash('b'), 5000));
        Assert.Equal(ClipboardRemoteDecision.Apply, state.EvaluateRemote("peer2", 1, Hash('b'), 5000));
    }

    [Fact]
    public void A_recent_local_copy_wins_over_a_late_remote_item()
    {
        var state = new ClipboardSyncState();
        state.MarkLocalCopy(Hash('a'), 1000);

        Assert.Equal(ClipboardRemoteDecision.KeepLocalCopy, state.EvaluateRemote("peer1", 10, Hash('b'), 1500));
        Assert.Equal(ClipboardRemoteDecision.Apply, state.EvaluateRemote("peer1", 10, Hash('b'), 5000));
    }

    [Fact]
    public void Invalid_remote_inputs_are_ignored()
    {
        var state = new ClipboardSyncState();

        Assert.Equal(ClipboardRemoteDecision.IgnoreOutOfOrder, state.EvaluateRemote("", 1, Hash('a'), 1000));
        Assert.Equal(ClipboardRemoteDecision.IgnoreOutOfOrder, state.EvaluateRemote("peer1", -1, Hash('a'), 1000));
        Assert.Equal(ClipboardRemoteDecision.IgnoreOutOfOrder, state.EvaluateRemote("peer1", 1, "", 1000));
    }

    [Fact]
    public void Reset_clears_the_state()
    {
        var state = new ClipboardSyncState();
        state.MarkApplied("peer1", 3, Hash('a'));
        state.MarkLocalCopy(Hash('b'), 1000);

        state.Reset();

        Assert.Equal(string.Empty, state.LastAppliedHash);
        Assert.Null(state.LastOrigin);
        Assert.Equal(-1, state.LastCounter);
        Assert.Equal(ClipboardRemoteDecision.Apply, state.EvaluateRemote("peer1", 1, Hash('a'), 9000));
    }

    [Fact]
    public void After_applying_a_remote_item_only_new_content_is_transmitted()
    {
        var state = new ClipboardSyncState();
        state.MarkApplied("peer1", 1, Hash('a'));

        // Conteúdo diferente é do usuário: volta para o par.
        Assert.Equal(ClipboardLocalDecision.Transmit, state.EvaluateLocal(Hash('b'), 1000));

        // O mesmo conteúdo que acabou de vir do par é eco, não notícia.
        Assert.Equal(ClipboardLocalDecision.SuppressEcho, state.EvaluateLocal(Hash('a'), 2000));
    }
}
