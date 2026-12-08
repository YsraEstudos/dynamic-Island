namespace SysGuard.Tests;

using SysGuard.Connect;

/// <summary>
/// Maratona de desconexões: o pior resultado possível do controle remoto é tecla presa. Cada ciclo
/// pressiona teclas e botões sem soltar e então derruba o canal (ou devolve o controle); o receptor tem
/// que soltar tudo e parar de controlar em **todos** os casos.
/// </summary>
public sealed class InputSoakTests
{
    private static (InputSender Sender, InputReceiver Receiver, RecordingInputSink Sink, Task<InputSessionResult> Run, IPeerTransport Wire)
        Rig()
    {
        var (sendSide, receiveSide) = MemoryTransportPair.Create();
        var sink = new RecordingInputSink();
        var receiver = new InputReceiver(receiveSide, sink);
        var run = receiver.RunAsync(CancellationToken.None);
        var sender = new InputSender(sendSide);
        return (sender, receiver, sink, run, sendSide);
    }

    private static void Press(InputSender sender)
    {
        sender.SendKeyAsync(0x1E, down: true, extended: false, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendKeyAsync(0x1D, down: true, extended: true, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendButtonAsync(InjectButton.Left, down: true, 0.5, 0.5, CancellationToken.None).GetAwaiter().GetResult();
        sender.SendButtonAsync(InjectButton.Right, down: true, 0.5, 0.5, CancellationToken.None).GetAwaiter().GetResult();
    }

    [Fact]
    public void A_hundred_dropped_sessions_never_leave_anything_pressed()
    {
        const int iterations = 100;
        int released = 0;

        for (int index = 0; index < iterations; index++)
        {
            var (sender, receiver, sink, run, wire) = Rig();

            Assert.True(sender.TryEnterAsync(0.5, 0.5, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult(),
                "ENTER falhou na iteração " + index);

            Press(sender);
            Assert.True(SpinWait.SpinUntil(() => sink.HeldKeys >= 2 && sink.HeldButtons >= 2, TimeSpan.FromSeconds(5)),
                "as teclas não chegaram na iteração " + index);

            // Derruba o canal sem LEAVE/RELEASE_ALL: o receptor tem que soltar sozinho.
            wire.Dispose();

            Assert.True(run.Wait(TimeSpan.FromSeconds(5)), "a sessão não terminou na iteração " + index);
            Assert.False(receiver.IsControlling, "continuou controlando na iteração " + index);
            Assert.True(sink.ReleaseAllCount >= 1, "não soltou na iteração " + index);
            Assert.Equal(0, sink.HeldKeys);
            Assert.Equal(0, sink.HeldButtons);

            released++;
            sender.Dispose();
            receiver.Dispose();
        }

        Assert.Equal(iterations, released);
    }

    [Fact]
    public void A_hundred_clean_returns_never_leave_anything_pressed()
    {
        const int iterations = 100;

        for (int index = 0; index < iterations; index++)
        {
            var (sender, receiver, sink, run, wire) = Rig();

            Assert.True(sender.TryEnterAsync(0.3, 0.7, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult(),
                "ENTER falhou na iteração " + index);

            Press(sender);
            Assert.True(SpinWait.SpinUntil(() => sink.HeldKeys >= 2, TimeSpan.FromSeconds(5)), "teclas não chegaram na iteração " + index);

            sender.LeaveAsync("voltou", CancellationToken.None).GetAwaiter().GetResult();
            Assert.True(SpinWait.SpinUntil(() => sink.ReleaseAllCount >= 1 && sink.HeldKeys == 0, TimeSpan.FromSeconds(5)),
                "não soltou no LEAVE da iteração " + index);

            wire.Dispose();
            run.Wait(TimeSpan.FromSeconds(5));

            Assert.False(sender.IsActive);
            Assert.False(receiver.IsControlling);

            sender.Dispose();
            receiver.Dispose();
        }
    }

    [Fact]
    public void A_hundred_emergencies_never_leave_anything_pressed()
    {
        const int iterations = 100;

        for (int index = 0; index < iterations; index++)
        {
            var (sender, receiver, sink, run, wire) = Rig();

            Assert.True(sender.TryEnterAsync(0.1, 0.9, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult(),
                "ENTER falhou na iteração " + index);

            Press(sender);
            Assert.True(SpinWait.SpinUntil(() => sink.HeldButtons >= 2, TimeSpan.FromSeconds(5)), "botões não chegaram na iteração " + index);

            sender.EmergencyReleaseAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert.True(SpinWait.SpinUntil(() => sink.ReleaseAllCount >= 1 && sink.HeldKeys == 0, TimeSpan.FromSeconds(5)),
                "não soltou na emergência da iteração " + index);

            wire.Dispose();
            run.Wait(TimeSpan.FromSeconds(5));

            sender.Dispose();
            receiver.Dispose();
        }
    }
}
