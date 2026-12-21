namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class InputSessionTests
{
    [Fact]
    public async Task An_unanswered_capture_marks_the_channel_for_reconnection()
    {
        var (outgoing, incoming) = MemoryTransportPair.Create();
        using var client = outgoing;
        using var server = incoming;
        using var sender = new InputSender(client);

        Assert.False(await sender.TryEnterAsync(0.1, 0.5, TimeSpan.FromMilliseconds(100), CancellationToken.None));
        Assert.False(sender.IsActive);
        Assert.True(sender.ChannelFailed);
    }
    private static (InputSender Sender, InputReceiver Receiver, RecordingInputSink Sink, Task<InputSessionResult> Run, IPeerTransport RemoteEnd)
        CreateSession(Func<int, bool>? epochAllowed = null)
    {
        var (sendSide, receiveSide) = MemoryTransportPair.Create();
        var sink = new RecordingInputSink();
        var receiver = new InputReceiver(receiveSide, sink, epochAllowed);
        var run = receiver.RunAsync(CancellationToken.None);
        var sender = new InputSender(sendSide);
        // Para injetar frames no receptor, usa-se o lado que envia PARA ele (o mesmo do InputSender).
        return (sender, receiver, sink, run, sendSide);
    }

    [Fact]
    public async Task Enter_activates_only_after_the_ack()
    {
        var (sender, receiver, _, run, remote) = CreateSession();

        Assert.True(await sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.True(sender.IsActive);
        Assert.True(receiver.IsControlling);

        remote.Dispose();
        await TestWait.WhenAll(TimeSpan.FromSeconds(5), null, run);
    }

    [Fact]
    public async Task A_refused_enter_keeps_the_control_local()
    {
        var (sender, receiver, sink, run, remote) = CreateSession(_ => false);

        Assert.False(await sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None));
        Assert.False(sender.IsActive);
        Assert.False(receiver.IsControlling);

        // Nada é injetado quando o epoch é recusado.
        Assert.Empty(sink.Events);

        remote.Dispose();
        await TestWait.WhenAll(TimeSpan.FromSeconds(5), null, run);
    }

    [Fact]
    public async Task Moves_keys_buttons_and_wheel_are_injected_in_order()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(await sender.TryEnterAsync(0.1, 0.2, TimeSpan.FromSeconds(5), CancellationToken.None));

        await sender.SendMoveBatchAsync([new MovePoint(0.2, 0.3), new MovePoint(0.25, 0.35)], CancellationToken.None);
        await sender.SendButtonAsync(InjectButton.Left, down: true, 0.25, 0.35, CancellationToken.None);
        await sender.SendKeyAsync(0x1E, down: true, extended: false, CancellationToken.None);
        await sender.SendKeyAsync(0x1E, down: false, extended: false, CancellationToken.None);
        await sender.SendWheelAsync(-120, horizontal: false, CancellationToken.None);
        await sender.SendButtonAsync(InjectButton.Left, down: false, 0.25, 0.35, CancellationToken.None);

        Assert.True(SpinWait.SpinUntil(() => sink.Events.Count >= 8, TimeSpan.FromSeconds(5)), "eventos: " + string.Join(" | ", sink.Events));

        Assert.Equal("move 0.1,0.2", sink.Events[0]);
        Assert.Contains("move 0.2,0.3", sink.Events);
        Assert.Contains("move 0.25,0.35", sink.Events);
        Assert.Contains("button Left down", sink.Events);
        Assert.Contains("key 30 down", sink.Events);
        Assert.Contains("key 30 up", sink.Events);
        Assert.Contains("wheel -120", sink.Events);
        Assert.Contains("button Left up", sink.Events);

        remote.Dispose();
        await TestWait.WhenAll(TimeSpan.FromSeconds(5), null, run);
    }

    [Fact]
    public async Task Leaving_releases_what_was_injected()
    {
        var (sender, _, sink, run, remote) = CreateSession();
        Assert.True(await sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None));

        await sender.SendKeyAsync(0x2A, down: true, extended: false, CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => sink.Events.Any(e => e.StartsWith("key 42")), TimeSpan.FromSeconds(5)));

        await sender.LeaveAsync("voltou pela borda", CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => sink.ReleaseAllCount == 1, TimeSpan.FromSeconds(5)));
        Assert.False(sender.IsActive);

        remote.Dispose();
        await TestWait.WhenAll(TimeSpan.FromSeconds(5), null, run);
    }

    [Fact]
    public async Task Emergency_release_lets_the_other_side_free_everything()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(await sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None));

        await sender.SendKeyAsync(0x1D, down: true, extended: false, CancellationToken.None);
        Assert.True(SpinWait.SpinUntil(() => sink.Events.Any(e => e.StartsWith("key 29")), TimeSpan.FromSeconds(5)));

        await sender.EmergencyReleaseAsync(CancellationToken.None);

        Assert.True(SpinWait.SpinUntil(() => sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5)));
        Assert.False(sender.IsActive);

        remote.Dispose();
        await TestWait.WhenAll(TimeSpan.FromSeconds(5), null, run);
    }

    [Fact]
    public async Task A_stale_epoch_is_not_injected()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(await sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None));
        int epoch = sender.Epoch;

        // Bloco com epoch antigo: descartado sem mexer no cursor.
        await remote.SendAsync(ConnectKinds.MoveBatch,
            InputProtocol.BuildMoveBatch(epoch - 1, 1, [new MovePoint(0.9, 0.9)]), CancellationToken.None);

        // Bloco válido, para provar que o canal continua funcionando.
        await remote.SendAsync(ConnectKinds.MoveBatch,
            InputProtocol.BuildMoveBatch(epoch, 2, [new MovePoint(0.7, 0.7)]), CancellationToken.None);

        Assert.True(SpinWait.SpinUntil(() => sink.Events.Contains("move 0.7,0.7"), TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain("move 0.9,0.9", sink.Events);

        remote.Dispose();
        await TestWait.WhenAll(TimeSpan.FromSeconds(5), null, run);
    }

    [Fact]
    public async Task A_malformed_key_ends_the_session_and_releases()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(await sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None));

        await remote.SendAsync(ConnectKinds.Key, "{\"scanCode\":0,\"down\":true,\"extended\":false}", CancellationToken.None);

        Assert.True(await TestWait.Completes(run, TimeSpan.FromSeconds(5)), "a sessão não terminou");
        var result = await run;
        Assert.False(result.Ok, "erro esperado: " + result.Error);
        Assert.True(sink.ReleaseAllCount >= 1, "o receptor não soltou o que injetou");
        Assert.False(receiver.IsControlling);
    }

    [Fact]
    public async Task Without_enter_nothing_is_sent()
    {
        var (sender, _, sink, run, remote) = CreateSession();

        await sender.SendKeyAsync(0x1E, down: true, extended: false, CancellationToken.None);
        await sender.SendMoveAsync(0.5, 0.5, CancellationToken.None);

        Thread.Sleep(200);
        Assert.Empty(sink.Events);

        remote.Dispose();
        await TestWait.WhenAll(TimeSpan.FromSeconds(5), null, run);
    }
}
