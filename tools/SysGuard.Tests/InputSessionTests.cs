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
    public void Enter_activates_only_after_the_ack()
    {
        var (sender, receiver, _, run, remote) = CreateSession();

        Assert.True(sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult());
        Assert.True(sender.IsActive);
        Assert.True(receiver.IsControlling);

        remote.Dispose();
        run.Wait(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_refused_enter_keeps_the_control_local()
    {
        var (sender, receiver, sink, run, remote) = CreateSession(_ => false);

        Assert.False(sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult());
        Assert.False(sender.IsActive);
        Assert.False(receiver.IsControlling);

        // Nada é injetado quando o epoch é recusado.
        Assert.Empty(sink.Events);

        remote.Dispose();
        run.Wait(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Moves_keys_buttons_and_wheel_are_injected_in_order()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(sender.TryEnterAsync(0.1, 0.2, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult());

        sender.SendMoveBatchAsync([new MovePoint(0.2, 0.3), new MovePoint(0.25, 0.35)], CancellationToken.None).GetAwaiter().GetResult();
        sender.SendButtonAsync(InjectButton.Left, down: true, 0.25, 0.35, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendKeyAsync(0x1E, down: true, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendKeyAsync(0x1E, down: false, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendWheelAsync(-120, horizontal: false, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendButtonAsync(InjectButton.Left, down: false, 0.25, 0.35, CancellationToken.None).GetAwaiter().GetResult();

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
        run.Wait(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Leaving_releases_what_was_injected()
    {
        var (sender, _, sink, run, remote) = CreateSession();
        Assert.True(sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult());

        sender.SendKeyAsync(0x2A, down: true, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(SpinWait.SpinUntil(() => sink.Events.Any(e => e.StartsWith("key 42")), TimeSpan.FromSeconds(5)));

        sender.LeaveAsync("voltou pela borda", CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(SpinWait.SpinUntil(() => sink.ReleaseAllCount == 1, TimeSpan.FromSeconds(5)));
        Assert.False(sender.IsActive);

        remote.Dispose();
        run.Wait(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Emergency_release_lets_the_other_side_free_everything()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult());

        sender.SendKeyAsync(0x1D, down: true, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        Assert.True(SpinWait.SpinUntil(() => sink.Events.Any(e => e.StartsWith("key 29")), TimeSpan.FromSeconds(5)));

        sender.EmergencyReleaseAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.True(SpinWait.SpinUntil(() => sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5)));
        Assert.False(sender.IsActive);

        remote.Dispose();
        run.Wait(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_stale_epoch_is_not_injected()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult());
        int epoch = sender.Epoch;

        // Bloco com epoch antigo: descartado sem mexer no cursor.
        remote.SendAsync(ConnectKinds.MoveBatch,
            InputProtocol.BuildMoveBatch(epoch - 1, 1, [new MovePoint(0.9, 0.9)]), CancellationToken.None).GetAwaiter().GetResult();

        // Bloco válido, para provar que o canal continua funcionando.
        remote.SendAsync(ConnectKinds.MoveBatch,
            InputProtocol.BuildMoveBatch(epoch, 2, [new MovePoint(0.7, 0.7)]), CancellationToken.None).GetAwaiter().GetResult();

        Assert.True(SpinWait.SpinUntil(() => sink.Events.Contains("move 0.7,0.7"), TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain("move 0.9,0.9", sink.Events);

        remote.Dispose();
        run.Wait(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_malformed_key_ends_the_session_and_releases()
    {
        var (sender, receiver, sink, run, remote) = CreateSession();
        Assert.True(sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult());

        remote.SendAsync(ConnectKinds.Key, "{\"scanCode\":0,\"down\":true,\"extended\":false}", CancellationToken.None).GetAwaiter().GetResult();

        Assert.True(run.Wait(TimeSpan.FromSeconds(5)), "a sessão não terminou");
        Assert.False(run.Result.Ok, "erro esperado: " + run.Result.Error);
        Assert.True(sink.ReleaseAllCount >= 1, "o receptor não soltou o que injetou");
        Assert.False(receiver.IsControlling);
    }

    [Fact]
    public void Without_enter_nothing_is_sent()
    {
        var (sender, _, sink, run, remote) = CreateSession();

        sender.SendKeyAsync(0x1E, down: true, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendMoveAsync(0.5, 0.5, CancellationToken.None).GetAwaiter().GetResult();

        Thread.Sleep(200);
        Assert.Empty(sink.Events);

        remote.Dispose();
        run.Wait(TimeSpan.FromSeconds(5));
    }
}
