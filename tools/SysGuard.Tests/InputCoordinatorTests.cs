namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class InputCoordinatorTests
{
    private sealed class Rig : IDisposable
    {
        public DisplayLayout Layout { get; }
        public RecordingInputSink Sink { get; } = new();
        public InputReceiver Receiver { get; }
        public InputCoordinator Coordinator { get; }
        public IPeerTransport Remote { get; }
        public Task<InputSessionResult> ReceiverRun { get; }
        public long Now { get; set; } = 1_000;

        public Rig(Func<int, bool>? epochAllowed = null, bool dryRun = false,
            Func<IPeerTransport, IPeerTransport>? wrap = null, Func<bool>? paused = null,
            CaptureOptions? options = null, Func<int, int, bool>? anchor = null, bool singleMonitor = false)
        {
            var primary = new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1040), true, 96);
            var secondary = new DisplayInfo("B", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1040), false, 96);
            Layout = DisplayLayout.Create(singleMonitor ? [primary] : [primary, secondary]);

            var (sendSide, receiveSide) = MemoryTransportPair.Create();
            Remote = sendSide;

            Receiver = new InputReceiver(receiveSide, Sink, epochAllowed);
            ReceiverRun = Receiver.RunAsync(CancellationToken.None);

            Coordinator = new InputCoordinator(wrap?.Invoke(sendSide) ?? sendSide, Layout, options, nowMs: () => Now, dryRun: dryRun, anchorPointer: anchor, isPaused: paused);
            Coordinator.Start();
        }

        public void Dispose()
        {
            Coordinator.Dispose();
            Remote.Dispose();
            try { ReceiverRun.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
        }
    }

    private static HookMouseEvent Move(int x, int y) => new(x, y, HookMouseMessage.Move, 0, false);

    [Theory]
    [InlineData(1, "X1")]
    [InlineData(2, "X2")]
    public void Native_side_buttons_keep_their_identity_and_are_released(int nativeButton, string expected)
    {
        using var rig = new Rig();
        rig.Coordinator.OnMouse(Move(1919, 540));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
        var down = HookMouseEvent.FromNative(1919, 540, HookMouseMessage.XDown, (uint)nativeButton << 16, false);
        var up = HookMouseEvent.FromNative(1919, 540, HookMouseMessage.XUp, (uint)nativeButton << 16, false);
        Assert.True(rig.Coordinator.OnMouse(down));
        Assert.True(rig.Coordinator.OnMouse(up));
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.Events.Contains("button " + expected + " up"), TimeSpan.FromSeconds(5)));
        Assert.Contains("button " + expected + " down", rig.Sink.Events);
        Assert.DoesNotContain("button Middle down", rig.Sink.Events);
    }

    [Theory]
    [InlineData(120)]
    [InlineData(-120)]
    public void Native_scroll_preserves_the_signed_delta(int delta)
    {
        uint mouseData = (uint)unchecked((ushort)delta) << 16;
        Assert.Equal(delta, HookMouseEvent.FromNative(0, 0, HookMouseMessage.Wheel, mouseData, false).WheelDelta);
        Assert.Equal(delta, HookMouseEvent.FromNative(0, 0, HookMouseMessage.HWheel, mouseData, false).WheelDelta);
    }

    private sealed class SlowMoves(IPeerTransport link) : IPeerTransport
    {
        public TaskCompletionSource MoveStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Resume { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string RemoteId => link.RemoteId;

        public async Task SendAsync(string kind, string? payloadJson, CancellationToken token)
        {
            if (kind == ConnectKinds.MoveBatch)
            {
                MoveStarted.TrySetResult();
                await Resume.Task.WaitAsync(token);
            }
            await link.SendAsync(kind, payloadJson, token);
        }

        public Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token) =>
            link.ReceiveAsync(token);

        public void Dispose() => link.Dispose();
    }

    [Fact]
    public async Task Movement_burst_coalesces_before_click_when_network_stalls()
    {
        SlowMoves slow = null!;
        using var rig = new Rig(wrap: link => slow = new SlowMoves(link));
        rig.Coordinator.OnMouse(Move(1919, 540));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
        rig.Coordinator.OnMouse(Move(1920, 540));
        await slow.MoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 1000; i++) rig.Coordinator.OnMouse(Move(1920 + i, 540));
        rig.Coordinator.OnMouse(new HookMouseEvent(2919, 540, HookMouseMessage.LeftDown, 0, false));
        rig.Coordinator.OnKey(new HookKeyEvent(0x41, 0x1E, true, false, false));
        slow.Resume.TrySetResult();
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.Events.Any(e => e.StartsWith("key 30")), TimeSpan.FromSeconds(5)));
        // ENTER e o botão também posicionam o cursor, além dos dois movimentos.
        Assert.Equal(4, rig.Sink.Events.Count(e => e.StartsWith("move ")));
    }

    [Fact]
    public async Task Excess_ordered_commands_release_local_and_remote_input()
    {
        SlowMoves slow = null!;
        using var rig = new Rig(wrap: link => slow = new SlowMoves(link));
        rig.Coordinator.OnMouse(Move(1919, 540));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
        rig.Coordinator.OnMouse(Move(1920, 540));
        await slow.MoveStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (int i = 0; i < 256; i++)
            rig.Coordinator.OnKey(new HookKeyEvent(0x41, 0x1E, i % 2 == 0, false, false));
        slow.Resume.TrySetResult();
        Assert.False(rig.Coordinator.IsSuppressing);
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5)));
        Assert.DoesNotContain(rig.Sink.Events, e => e.StartsWith("key 30"));
    }

    [Fact]
    public void Crossing_the_edge_asks_for_capture_and_suppresses_after_the_ack()
    {
        using var rig = new Rig();

        // 1919 está a 1 px da borda direita do monitor A.
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.State == CaptureState.Remote, TimeSpan.FromSeconds(5)),
            "não entrou em Remote: " + rig.Coordinator.State);

        Assert.True(rig.Coordinator.IsSuppressing);
        Assert.True(rig.Coordinator.OnMouse(Move(1935, 545)));
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.Events.Any(e => e.StartsWith("move ")), TimeSpan.FromSeconds(5)));
    }

    private sealed class CaptureEnter(IPeerTransport link) : IPeerTransport
    {
        public string? EnterPayload { get; private set; }
        public string RemoteId => link.RemoteId;

        public Task SendAsync(string kind, string? payloadJson, CancellationToken token)
        {
            if (kind == ConnectKinds.Enter) EnterPayload = payloadJson;
            return link.SendAsync(kind, payloadJson, token);
        }

        public Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token) =>
            link.ReceiveAsync(token);

        public void Dispose() => link.Dispose();
    }

    [Fact]
    public void Holding_shift_at_the_crossing_asks_for_a_forced_capture()
    {
        CaptureEnter capture = null!;
        using var rig = new Rig(wrap: link => capture = new CaptureEnter(link));

        rig.Coordinator.OnKey(new HookKeyEvent(0x10, 0x2A, true, false, false));   // Shift
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        Assert.NotNull(capture.EnterPayload);
        Assert.True(InputProtocol.TryParseEnter(capture.EnterPayload, out _, out _, out _, out bool force, out var error), error);
        Assert.True(force);
    }

    [Fact]
    public void Without_shift_the_capture_is_not_forced()
    {
        CaptureEnter capture = null!;
        using var rig = new Rig(wrap: link => capture = new CaptureEnter(link));

        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        Assert.True(InputProtocol.TryParseEnter(capture.EnterPayload, out _, out _, out _, out bool force, out _));
        Assert.False(force);
    }

    [Fact]
    public void Releasing_shift_before_the_crossing_does_not_force()
    {
        CaptureEnter capture = null!;
        using var rig = new Rig(wrap: link => capture = new CaptureEnter(link));

        rig.Coordinator.OnKey(new HookKeyEvent(0x10, 0x2A, true, false, false));   // Shift down
        rig.Coordinator.OnKey(new HookKeyEvent(0x10, 0x2A, false, false, false));  // Shift up
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        Assert.True(InputProtocol.TryParseEnter(capture.EnterPayload, out _, out _, out _, out bool force, out _));
        Assert.False(force);
    }

    [Fact]
    public void A_refused_capture_keeps_everything_local()
    {
        using var rig = new Rig(_ => false);

        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Thread.Sleep(300);

        Assert.False(rig.Coordinator.IsSuppressing);
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 545)));
        Assert.Empty(rig.Sink.Events);
    }

    [Fact]
    public void Keys_are_only_swallowed_while_controlling()
    {
        using var rig = new Rig();

        Assert.False(rig.Coordinator.OnKey(new HookKeyEvent(0x41, 0x1E, true, false, false)));
        Assert.Empty(rig.Sink.Events);

        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        Assert.True(rig.Coordinator.OnKey(new HookKeyEvent(0x41, 0x1E, true, false, false)));
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.Events.Any(e => e.StartsWith("key 30")), TimeSpan.FromSeconds(5)));
    }

    [Theory]
    [InlineData(0x13)]
    [InlineData(0x03)]
    [InlineData(0x1B)]
    public void The_escape_hotkey_releases_the_remote_side(int escapeKey)
    {
        using var rig = new Rig();
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        rig.Coordinator.OnKey(new HookKeyEvent(0x11, 0x1D, true, false, false));   // Ctrl
        rig.Coordinator.OnKey(new HookKeyEvent(0x12, 0x38, true, false, false));   // Alt
        rig.Coordinator.OnKey(new HookKeyEvent(escapeKey, 0x45, true, false, false));

        Assert.True(SpinWait.SpinUntil(() => !rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5)));
        Assert.Equal("tecla de escape", rig.Coordinator.LastReleaseReason);
    }

    [Fact]
    public void Movement_is_a_clamped_delta_on_the_target_monitor()
    {
        using var rig = new Rig();
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        // 96 px para a direita em um monitor de 1920 px = 5% da largura.
        rig.Coordinator.OnMouse(Move(2015, 540));
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.Events.Any(e => e.StartsWith("move ")), TimeSpan.FromSeconds(5)));

        var moves = rig.Sink.Events.Where(e => e.StartsWith("move ")).ToList();
        Assert.NotEmpty(moves);

        // Muitos pixels para a direita: a coordenada relativa satura em 1.
        int x = 2015;
        for (int index = 0; index < 200; index++)
        {
            x += 200;
            rig.Coordinator.OnMouse(Move(x, 540));
        }

        Assert.True(SpinWait.SpinUntil(() => rig.Sink.Events.Any(e => e.Contains("move 1")), TimeSpan.FromSeconds(5)),
            "a coordenada não saturou: " + string.Join(" | ", rig.Sink.Events.Take(5)));
    }

    [Fact]
    public void A_lost_heartbeat_releases_everything()
    {
        using var rig = new Rig();
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        rig.Now += 10_000;   // além do HeartbeatTimeout (6 s)
        rig.Coordinator.TickAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.False(rig.Coordinator.IsSuppressing);
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Injected_events_are_ignored()
    {
        using var rig = new Rig();

        Assert.False(rig.Coordinator.OnMouse(new HookMouseEvent(1919, 540, HookMouseMessage.Move, 0, Injected: true)));
        Assert.False(rig.Coordinator.OnKey(new HookKeyEvent(0x41, 0x1E, true, false, Injected: true)));

        Thread.Sleep(100);
        Assert.Equal(CaptureState.Local, rig.Coordinator.State);
        Assert.Empty(rig.Sink.Events);
    }

    [Fact]
    public void Fullscreen_pause_on_this_side_releases_local_control()
    {
        bool paused = false;
        using var rig = new Rig(paused: () => paused);
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        paused = true;   // tela cheia neste PC no meio da sessão (vídeo/jogo): devolve o mouse local
        rig.Coordinator.TickAsync(CancellationToken.None).GetAwaiter().GetResult();

        Assert.False(rig.Coordinator.IsSuppressing);
        Assert.True(SpinWait.SpinUntil(() => rig.Sink.ReleaseAllCount >= 1, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Suppressed_moves_reanchor_the_pointer_in_external_edge_mode()
    {
        var anchors = new List<(int X, int Y)>();
        using var rig = new Rig(
            options: new CaptureOptions { RemoteEdge = ScreenEdge.Right },
            anchor: (x, y) => { lock (anchors) anchors.Add((x, y)); return true; },
            singleMonitor: true);
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
        lock (anchors) anchors.Clear();

        // Depois da âncora inicial do ACK, cada movimento suprimido recoloca o ponteiro nela:
        // é o que faz o próximo delta ser o delta DESTE evento, não um deslocamento acumulado.
        rig.Coordinator.OnMouse(Move(1010, 540));

        lock (anchors) Assert.Contains((960, 540), anchors);
    }

    [Fact]
    public void Pushing_back_out_without_entering_still_returns_control()
    {
        using var rig = new Rig(
            options: new CaptureOptions { RemoteEdge = ScreenEdge.Right },
            anchor: (_, _) => true,
            singleMonitor: true);
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        // Nunca penetra no monitor remoto (o estimador continua em 0): são só empurrões para a
        // esquerda além da borda — somados passam de 10% da largura e disparam o retorno.
        for (int i = 0; i < 6; i++)
            rig.Coordinator.OnMouse(Move(900, 540));

        Assert.True(SpinWait.SpinUntil(() => !rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Typing_with_a_stationary_mouse_keeps_remote_control()
    {
        using var rig = new Rig(
            options: new CaptureOptions { RemoteEdge = ScreenEdge.Right, HeartbeatTimeout = TimeSpan.FromMinutes(1) },
            anchor: (_, _) => true,
            singleMonitor: true);
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
        Assert.True(rig.Coordinator.OnMouse(Move(1120, 540)));

        for (int i = 0; i < 25; i++)
        {
            rig.Now += 1000;
            Assert.True(rig.Coordinator.OnKey(new HookKeyEvent(0x41, 0x1E, true, false, false)));
            Assert.True(rig.Coordinator.OnKey(new HookKeyEvent(0x41, 0x1E, false, false, false)));
            await rig.Coordinator.TickAsync(CancellationToken.None);
            Assert.True(rig.Coordinator.IsSuppressing, $"Remote control stopped after {i + 1}s of typing.");
        }

        // A single fresh mouse event after typing is not 20 seconds of stalled movement.
        Assert.True(rig.Coordinator.OnMouse(Move(960, 540)));
        await rig.Coordinator.TickAsync(CancellationToken.None);
        Assert.True(rig.Coordinator.IsSuppressing);
    }

    [Fact]
    public void Stuck_pointer_with_hook_events_but_no_progress_is_released()
    {
        using var rig = new Rig(
            options: new CaptureOptions { RemoteEdge = ScreenEdge.Right },
            anchor: (_, _) => true,
            singleMonitor: true);
        Assert.False(rig.Coordinator.OnMouse(Move(1919, 540)));
        Assert.True(SpinWait.SpinUntil(() => rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));

        // Usuário lutando: eventos do gancho continuam chegando (delta zero), mas o estimador
        // remoto não sai do lugar. O dead-man devolve o controle mesmo com o heartbeat saudável.
        for (int i = 0; i < 25; i++)
        {
            rig.Now += 1000;
            rig.Coordinator.OnMouse(Move(960, 540));
            rig.Coordinator.TickAsync(CancellationToken.None).GetAwaiter().GetResult();
            Thread.Sleep(20);
        }

        Assert.True(SpinWait.SpinUntil(() => !rig.Coordinator.IsSuppressing, TimeSpan.FromSeconds(5)));
        Assert.Contains("sem progresso", rig.Coordinator.LastReleaseReason);
    }
}
