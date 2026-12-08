namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class DisplayLayoutTests
{
    private static DisplayInfo Monitor(int left, int top, int right, int bottom, bool primary = false, int dpi = 96) =>
        new("\\\\.\\DISPLAY" + Math.Abs(left), new PixelRect(left, top, right, bottom), new PixelRect(left, top, right, bottom), primary, dpi);

    [Fact]
    public void Virtual_bounds_include_negative_coordinates()
    {
        var layout = DisplayLayout.Create([
            Monitor(-1920, 0, 0, 1080),
            Monitor(0, 0, 1920, 1080, primary: true),
        ]);

        Assert.Equal(2, layout.Monitors.Count);
        Assert.Equal(new PixelRect(-1920, 0, 1920, 1080), layout.VirtualBounds);
        Assert.Equal(-1920, layout.VirtualBounds.Left);
        Assert.Equal(3840, layout.VirtualBounds.Width);
    }

    [Fact]
    public void Neighbor_detection_requires_a_shared_edge()
    {
        var layout = DisplayLayout.Create([
            Monitor(-1920, 0, 0, 1080),
            Monitor(0, 0, 1920, 1080, primary: true),
        ]);

        var left = layout.Monitors[0];
        var right = layout.Monitors[1];

        Assert.True(layout.HasNeighborOn(right, ScreenEdge.Left));
        Assert.True(layout.HasNeighborOn(left, ScreenEdge.Right));
        Assert.False(layout.HasNeighborOn(right, ScreenEdge.Right));
        Assert.False(layout.HasNeighborOn(right, ScreenEdge.Top));
    }

    [Fact]
    public void A_gap_means_no_neighbor()
    {
        var layout = DisplayLayout.Create([
            Monitor(0, 0, 1920, 1080, primary: true),
            Monitor(2000, 0, 3920, 1080),
        ]);

        Assert.False(layout.HasNeighborOn(layout.Monitors[0], ScreenEdge.Right));
        Assert.Null(layout.NeighborOn(layout.Monitors[0], ScreenEdge.Right));
    }

    [Fact]
    public void Monitors_stacked_vertically_are_neighbors()
    {
        var layout = DisplayLayout.Create([
            Monitor(0, 0, 1920, 1080, primary: true),
            Monitor(0, 1080, 1920, 2160),
        ]);

        Assert.True(layout.HasNeighborOn(layout.Monitors[0], ScreenEdge.Bottom));
        Assert.True(layout.HasNeighborOn(layout.Monitors[1], ScreenEdge.Top));
        Assert.False(layout.HasNeighborOn(layout.Monitors[0], ScreenEdge.Right));
    }

    [Fact]
    public void Containing_and_nearest_work_with_offsets()
    {
        var layout = DisplayLayout.Create([
            Monitor(-1920, 0, 0, 1080),
            Monitor(0, 0, 1920, 1080, primary: true),
        ]);

        Assert.Equal(-1920, layout.Containing(-10, 500)!.Bounds.Left);
        Assert.Equal(0, layout.Containing(10, 500)!.Bounds.Left);
        Assert.Null(layout.Containing(5000, 5000));
        Assert.Equal(0, layout.Nearest(2100, 500)!.Bounds.Left);
    }

    [Fact]
    public void Enumerating_the_machine_finds_at_least_one_monitor()
    {
        var layout = DisplayLayout.Enumerate();

        if (layout.Monitors.Count == 0)
        {
            Console.WriteLine("SKIP monitores: o ambiente não expõe EnumDisplayMonitors.");
            return;
        }

        Assert.All(layout.Monitors, monitor =>
        {
            Assert.False(monitor.Bounds.IsEmpty);
            Assert.True(monitor.Dpi >= 48);
        });

        Assert.False(layout.VirtualBounds.IsEmpty);
        Assert.Equal(layout.Monitors.Max(monitor => monitor.Bounds.Bottom), layout.VirtualBounds.Bottom);
    }
}

public sealed class EdgeGeometryTests
{
    private static (DisplayLayout Layout, DisplayInfo Left, DisplayInfo Right) Horizontal()
    {
        var left = new DisplayInfo("A", new PixelRect(-1920, 0, 0, 1080), new PixelRect(-1920, 0, 0, 1080), false, 96);
        var right = new DisplayInfo("B", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080), true, 96);
        return (DisplayLayout.Create([left, right]), left, right);
    }

    [Fact]
    public void Right_edge_crossing_is_detected()
    {
        var (layout, left, _) = Horizontal();

        // A borda direita de A (x = -1) encosta na esquerda de B.
        Assert.True(EdgeGeometry.TryDetectCrossing(layout, left, -1, 540, 2, out var crossing));
        Assert.Equal(ScreenEdge.Right, crossing.Edge);

        // 20 px para dentro não dispara.
        Assert.False(EdgeGeometry.TryDetectCrossing(layout, left, -20, 540, 2, out _));
    }

    [Fact]
    public void Left_edge_crossing_is_detected()
    {
        var (layout, _, right) = Horizontal();

        // A borda esquerda de B (x = 0) encosta na direita de A.
        Assert.True(EdgeGeometry.TryDetectCrossing(layout, right, 0, 540, 2, out var crossing));
        Assert.Equal(ScreenEdge.Left, crossing.Edge);
    }

    [Fact]
    public void Crossing_needs_a_neighbor_on_that_edge()
    {
        var single = DisplayLayout.Create([new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080), true, 96)]);
        var monitor = single.Monitors[0];

        Assert.False(EdgeGeometry.TryDetectCrossing(single, monitor, 1919, 540, 4, out _));
        Assert.False(EdgeGeometry.TryDetectCrossing(single, monitor, 0, 540, 4, out _));
    }

    [Fact]
    public void Crossing_requires_the_pointer_inside_the_monitor()
    {
        var (layout, _, right) = Horizontal();

        Assert.False(EdgeGeometry.TryDetectCrossing(layout, right, 2000, 540, 2, out _));
        Assert.False(EdgeGeometry.TryDetectCrossing(layout, right, 5, -10, 2, out _));
    }

    [Fact]
    public void Fraction_is_clamped_away_from_the_corners()
    {
        var (layout, left, _) = Horizontal();

        EdgeGeometry.TryDetectCrossing(layout, left, -1, 0, 2, out var top);
        EdgeGeometry.TryDetectCrossing(layout, left, -1, 1079, 2, out var bottom);
        EdgeGeometry.TryDetectCrossing(layout, left, -1, 540, 2, out var middle);

        Assert.Equal(EdgeGeometry.CornerMargin, top.Fraction, 3);
        Assert.Equal(1 - EdgeGeometry.CornerMargin, bottom.Fraction, 3);
        Assert.Equal(0.5, middle.Fraction, 2);
    }

    [Fact]
    public void Different_heights_use_only_the_shared_segment()
    {
        var a = new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080), true, 96);
        var b = new DisplayInfo("B", new PixelRect(1920, 200, 3840, 1280), new PixelRect(1920, 200, 3840, 1280), false, 96);
        var layout = DisplayLayout.Create([a, b]);

        Assert.True(EdgeGeometry.TryDetectCrossing(layout, a, 1919, 640, 2, out var crossing));

        // O trecho compartilhado é 200..1080 (altura 880); 640 está no meio dele.
        Assert.Equal(0.5, crossing.Fraction, 2);
    }

    [Fact]
    public void Mapping_enters_on_the_opposite_side()
    {
        var (_, left, right) = Horizontal();

        var fromRight = EdgeGeometry.MapToTarget(left, ScreenEdge.Right, 0.5);
        Assert.Equal(left.Bounds.Left + 2, fromRight.X);
        Assert.Equal(540, fromRight.Y);

        var fromLeft = EdgeGeometry.MapToTarget(right, ScreenEdge.Left, 0.5);
        Assert.Equal(right.Bounds.Right - 3, fromLeft.X);

        var fromBottom = EdgeGeometry.MapToTarget(right, ScreenEdge.Bottom, 0.25);
        Assert.Equal(right.Bounds.Top + 2, fromBottom.Y);
        Assert.True(fromBottom.X > right.Bounds.Left && fromBottom.X < right.Bounds.Right);
    }

    [Fact]
    public void Coordinates_stay_inside_the_target()
    {
        var (_, _, right) = Horizontal();

        for (int index = 0; index <= 100; index++)
        {
            var point = EdgeGeometry.MapToTarget(right, ScreenEdge.Right, index / 100d);
            Assert.True(right.Bounds.Contains(point.X, point.Y));
        }
    }

    [Fact]
    public void Relative_position_round_trips()
    {
        var (_, _, right) = Horizontal();

        var (x, y) = EdgeGeometry.ToRelative(right, 1919, 1079);

        Assert.Equal(1, x, 3);
        Assert.Equal(1, y, 3);
        Assert.Equal(0, EdgeGeometry.ToRelative(right, 0, 0).X, 3);
    }
}

public sealed class CaptureControllerTests
{
    private const int Now = 1000;

    private static DisplayLayout Layout() =>
        DisplayLayout.Create([
            new DisplayInfo("A", new PixelRect(0, 0, 1920, 1080), new PixelRect(0, 0, 1920, 1080), true, 96),
            new DisplayInfo("B", new PixelRect(1920, 0, 3840, 1080), new PixelRect(1920, 0, 3840, 1080), false, 96),
        ]);

    [Fact]
    public void Nothing_is_suppressed_before_the_ack()
    {
        var layout = Layout();
        var controller = new CaptureController();

        var action = controller.OnPointerMoved(layout, 1919, 540, Now);

        Assert.Equal(CaptureAction.SendEnter, action);
        Assert.Equal(CaptureState.EnterPending, controller.State);
        Assert.False(controller.IsSuppressing);
        Assert.Equal(0, controller.SourceMonitor!.Bounds.Left);
    }

    [Fact]
    public void Ack_turns_suppression_on()
    {
        var layout = Layout();
        var controller = new CaptureController();
        controller.OnPointerMoved(layout, 1919, 540, Now);

        Assert.Equal(CaptureAction.None, controller.OnEnterAck(accepted: true, Now + 20));

        Assert.Equal(CaptureState.Remote, controller.State);
        Assert.True(controller.IsSuppressing);
        Assert.Equal(1920, controller.TargetMonitor!.Bounds.Left);
    }

    [Fact]
    public void A_refused_enter_keeps_the_pointer_local()
    {
        var layout = Layout();
        var controller = new CaptureController();
        controller.OnPointerMoved(layout, 1919, 540, Now);

        controller.OnEnterAck(accepted: false, Now + 20);

        Assert.Equal(CaptureState.Local, controller.State);
        Assert.False(controller.IsSuppressing);
        Assert.NotNull(controller.LastReleaseReason);
    }

    [Fact]
    public void A_refused_capture_requires_moving_off_the_edge_even_after_waiting()
    {
        var layout = Layout();
        var controller = new CaptureController(new CaptureOptions { RemoteEdge = ScreenEdge.Left });
        Assert.Equal(CaptureAction.SendEnter, controller.OnPointerMoved(layout, 0, 540, Now));
        controller.OnEnterAck(false, Now + 10);

        Assert.Equal(CaptureAction.None, controller.OnPointerMoved(layout, 0, 541, Now + 20));
        Assert.Equal(CaptureAction.None, controller.OnPointerMoved(layout, 0, 542, Now + 10_000));
        Assert.Equal(CaptureAction.None, controller.OnPointerMoved(layout, 24, 3, Now + 10_020));
        Assert.Equal(CaptureAction.SendEnter, controller.OnPointerMoved(layout, 0, 3, Now + 10_040));
    }

    [Fact]
    public void Without_ack_the_capture_is_abandoned()
    {
        var layout = Layout();
        var controller = new CaptureController();
        controller.OnPointerMoved(layout, 1919, 540, Now);

        controller.Tick(Now + 500);

        Assert.Equal(CaptureState.Local, controller.State);
        Assert.False(controller.IsSuppressing);
        Assert.Contains("ACK", controller.LastReleaseReason!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Losing_the_heartbeat_releases_everything()
    {
        var layout = Layout();
        var controller = new CaptureController();
        controller.OnPointerMoved(layout, 1919, 540, Now);
        controller.OnEnterAck(true, Now + 10);

        Assert.Equal(CaptureAction.None, controller.Tick(Now + 1000));
        Assert.Equal(CaptureAction.ReleaseAll, controller.Tick(Now + 8000));
        Assert.Equal(CaptureState.Local, controller.State);
        Assert.False(controller.IsSuppressing);
    }

    [Fact]
    public void Returning_by_the_edge_sends_leave()
    {
        var layout = Layout();
        var controller = new CaptureController();
        controller.OnPointerMoved(layout, 1919, 540, Now);
        controller.OnEnterAck(true, Now + 10);

        Assert.Equal(CaptureAction.SendLeave, controller.OnRemotePosition(0, 0.5, Now + 100));
        Assert.Equal(CaptureState.ReturnPending, controller.State);
        Assert.True(controller.IsSuppressing);

        Assert.Equal(CaptureAction.None, controller.OnLeave(Now + 150));
        Assert.Equal(CaptureState.Local, controller.State);
    }

    [Fact]
    public void Moving_away_from_the_return_edge_does_nothing()
    {
        var layout = Layout();
        var controller = new CaptureController();
        controller.OnPointerMoved(layout, 1919, 540, Now);
        controller.OnEnterAck(true, Now + 10);

        Assert.Equal(CaptureAction.None, controller.OnRemotePosition(0.5, 0.5, Now + 100));
        Assert.Equal(CaptureState.Remote, controller.State);
    }

    [Fact]
    public void Hysteresis_blocks_immediate_reentry()
    {
        var layout = Layout();
        var controller = new CaptureController(new CaptureOptions { Hysteresis = TimeSpan.FromMilliseconds(500), HysteresisPx = 12 });
        controller.OnPointerMoved(layout, 1919, 540, Now);
        controller.OnEnterAck(true, Now + 10);
        controller.EmergencyRelease("teste", Now + 100);

        Assert.Equal(CaptureAction.None, controller.OnPointerMoved(layout, 1919, 540, Now + 200));
        Assert.Equal(CaptureAction.SendEnter, controller.OnPointerMoved(layout, 1919, 540, Now + 700));
    }

    [Fact]
    public void Moving_away_ends_the_hysteresis_early()
    {
        var layout = Layout();
        var controller = new CaptureController(new CaptureOptions { Hysteresis = TimeSpan.FromSeconds(5), HysteresisPx = 12 });
        controller.EmergencyRelease("teste", Now);

        // 40 px para dentro: passou a histerese por distância.
        Assert.Equal(CaptureAction.None, controller.OnPointerMoved(layout, 1880, 540, Now + 50));
        Assert.Equal(CaptureAction.SendEnter, controller.OnPointerMoved(layout, 1919, 540, Now + 100));
    }

    [Fact]
    public void Emergency_release_works_from_any_state()
    {
        var layout = Layout();
        var controller = new CaptureController();

        Assert.Equal(CaptureAction.None, controller.EmergencyRelease("local", Now));

        controller.OnPointerMoved(layout, 1919, 540, Now + 700);
        Assert.Equal(CaptureAction.ReleaseAll, controller.EmergencyRelease("suspensão", Now + 710));
        Assert.Equal(CaptureState.Local, controller.State);
        Assert.Contains("suspensão", controller.LastReleaseReason!);
    }

    [Fact]
    public void Invalid_options_are_refused()
    {
        Assert.Throws<ArgumentException>(() => new CaptureController(new CaptureOptions { EdgeInsetPx = 999 }));
        Assert.Throws<ArgumentException>(() => new CaptureController(new CaptureOptions { EnterTimeout = TimeSpan.FromSeconds(30) }));
    }
}

public sealed class InjectedInputStateTests
{
    [Fact]
    public void Release_covers_only_what_was_injected()
    {
        var state = new InjectedInputState();
        state.KeyDown(0x1E, false);          // A
        state.KeyDown(0x2A, false);          // Shift
        state.ButtonDown(InjectButton.Left);

        var releases = state.BuildReleaseAll();

        Assert.Equal(3, releases.Count);
        Assert.Contains(releases, release => release.IsKey && release.ScanCode == 0x1E && !release.Extended);
        Assert.Contains(releases, release => release.IsKey && release.ScanCode == 0x2A);
        Assert.Contains(releases, release => !release.IsKey && release.Button == InjectButton.Left);
    }

    [Fact]
    public void Key_released_is_forgotten()
    {
        var state = new InjectedInputState();
        state.KeyDown(0x1E, false);
        state.KeyUp(0x1E, false);

        Assert.True(state.IsEmpty);
        Assert.Empty(state.BuildReleaseAll());
    }

    [Fact]
    public void Extended_keys_are_distinct()
    {
        var state = new InjectedInputState();
        state.KeyDown(0x1D, extended: false);   // Ctrl esquerdo
        state.KeyDown(0x1D, extended: true);    // Ctrl direito

        Assert.Equal(2, state.KeyCount);
        var releases = state.BuildReleaseAll();
        Assert.Contains(releases, release => release.Extended);
        Assert.Contains(releases, release => !release.Extended);
    }

    [Fact]
    public void Take_release_all_clears_the_state()
    {
        var state = new InjectedInputState();
        state.ButtonDown(InjectButton.Right);

        Assert.Single(state.TakeReleaseAll());
        Assert.True(state.IsEmpty);
        Assert.Equal(0, state.ButtonCount);
    }

    [Fact]
    public void Duplicate_keydown_counts_once()
    {
        var state = new InjectedInputState();
        state.KeyDown(0x10, false);
        state.KeyDown(0x10, false);

        Assert.Equal(1, state.KeyCount);
    }
}

public sealed class InputProtocolTests
{
    [Fact]
    public void Move_batch_round_trips()
    {
        var points = new List<MovePoint>
        {
            new(0.25, 0.5),
            new(1, 0),
            new(0, 1),
        };

        Assert.True(InputProtocol.TryParseMoveBatch(InputProtocol.BuildMoveBatch(7, 42, points), out var message, out var error), error);
        Assert.NotNull(message);
        Assert.Equal(7, message!.Epoch);
        Assert.Equal(42, message.Seq);
        Assert.Equal(3, message.Points.Count);
        Assert.Equal(0.25, message.Points[0].X, 3);
    }

    [Fact]
    public void Move_batch_limits_are_enforced()
    {
        var tooMany = Enumerable.Range(0, InputProtocol.MaxMovePoints + 1).Select(_ => new MovePoint(0.5, 0.5)).ToList();
        Assert.Throws<ArgumentOutOfRangeException>(() => InputProtocol.BuildMoveBatch(0, 0, tooMany));
        Assert.Throws<ArgumentOutOfRangeException>(() => InputProtocol.BuildMoveBatch(0, 0, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => InputProtocol.BuildMoveBatch(-1, 0, [new MovePoint(0.5, 0.5)]));
    }

    [Theory]
    [InlineData("{\"epoch\":0,\"seq\":0,\"points\":[]}")]
    [InlineData("{\"epoch\":0,\"seq\":0,\"points\":[{\"x\":2,\"y\":0}]}")]
    [InlineData("{\"epoch\":0,\"seq\":0,\"points\":[{\"x\":0,\"y\":-1}]}")]
    [InlineData("{\"epoch\":-1,\"seq\":0,\"points\":[{\"x\":0,\"y\":0}]}")]
    [InlineData("{\"epoch\":0,\"seq\":-5,\"points\":[{\"x\":0,\"y\":0}]}")]
    [InlineData("{\"epoch\":0,\"seq\":0}")]
    [InlineData("{\"epoch\":0,\"seq\":0,\"points\":[{\"y\":0}]}")]
    [InlineData("lixo")]
    [InlineData("[]")]
    public void Invalid_move_batches_are_refused(string payload)
    {
        Assert.False(InputProtocol.TryParseMoveBatch(payload, out var message, out var error));
        Assert.Null(message);
        Assert.NotNull(error);
    }

    [Fact]
    public void Button_round_trips()
    {
        Assert.True(InputProtocol.TryParseButton(InputProtocol.BuildButton(InjectButton.Middle, true, 0.1, 0.9), out var message, out _));
        Assert.Equal(InjectButton.Middle, message!.Button);
        Assert.True(message.Down);
        Assert.Equal(0.1, message.X, 3);
    }

    [Fact]
    public void Button_with_invalid_index_is_refused()
    {
        Assert.False(InputProtocol.TryParseButton("{\"button\":9,\"down\":true,\"x\":0.5,\"y\":0.5}", out _, out var error));
        Assert.NotNull(error);
    }

    [Fact]
    public void Key_round_trips_and_rejects_bad_scancodes()
    {
        Assert.True(InputProtocol.TryParseKey(InputProtocol.BuildKey(0x48, true, true), out var message, out _));
        Assert.Equal(0x48, message!.ScanCode);
        Assert.True(message.Extended);

        Assert.False(InputProtocol.TryParseKey("{\"scanCode\":0,\"down\":true,\"extended\":false}", out _, out _));
        Assert.False(InputProtocol.TryParseKey("{\"scanCode\":999,\"down\":true,\"extended\":false}", out _, out _));
    }

    [Fact]
    public void Wheel_is_clamped_and_round_trips()
    {
        Assert.True(InputProtocol.TryParseWheel(InputProtocol.BuildWheel(9999, false), out var message, out _));
        Assert.Equal(InputProtocol.MaxWheelDelta, message!.Delta);
        Assert.False(message.Horizontal);
    }

    [Fact]
    public void Enter_round_trips_with_and_without_force()
    {
        Assert.True(InputProtocol.TryParseEnter(InputProtocol.BuildEnter(3, 0.25, 0.75), out int epoch, out double x,
            out double y, out bool force, out var error), error);
        Assert.Equal(3, epoch);
        Assert.Equal(0.25, x, 3);
        Assert.Equal(0.75, y, 3);
        Assert.False(force);

        Assert.True(InputProtocol.TryParseEnter(InputProtocol.BuildEnter(4, 1, 0, force: true), out epoch, out x,
            out y, out force, out error), error);
        Assert.Equal(4, epoch);
        Assert.True(force);

        // O parser antigo continua lendo o payload novo: o campo extra é ignorado por quem não o pede.
        Assert.True(InputProtocol.TryParseEnter(InputProtocol.BuildEnter(4, 1, 0, force: true), out _, out _, out _,
            out error));
    }

    [Theory]
    [InlineData("{\"epoch\":0,\"x\":0.5,\"y\":0.5,\"force\":\"sim\"}")]
    [InlineData("{\"epoch\":0,\"x\":0.5,\"y\":0.5,\"force\":1}")]
    [InlineData("{\"epoch\":0,\"x\":0.5,\"y\":0.5,\"force\":null}")]
    public void Enter_force_must_be_boolean_when_present(string payload)
    {
        Assert.False(InputProtocol.TryParseEnter(payload, out _, out _, out _, out bool force, out var error));
        Assert.False(force);
        Assert.NotNull(error);
    }

    [Fact]
    public void Release_all_and_heartbeat_are_small_valid_payloads()
    {
        Assert.Equal("{}", InputProtocol.BuildReleaseAll());
        Assert.True(InputProtocol.BuildHeartbeat(3, 99).Contains("\"epoch\":3", StringComparison.Ordinal));
    }

    [Fact]
    public void Input_kinds_never_pass_before_pairing()
    {
        foreach (var kind in new[]
                 {
                     ConnectKinds.Enter, ConnectKinds.EnterAck, ConnectKinds.Leave, ConnectKinds.MoveBatch,
                     ConnectKinds.Button, ConnectKinds.Key, ConnectKinds.Wheel, ConnectKinds.ReleaseAll,
                     ConnectKinds.InputHeartbeat,
                 })
        {
            Assert.True(ConnectKinds.IsInputKind(kind));
            Assert.False(ConnectKinds.IsAllowedBeforePairing(kind));
            Assert.Contains(kind, ConnectFrameCodec.KnownKinds);
        }
    }
}
