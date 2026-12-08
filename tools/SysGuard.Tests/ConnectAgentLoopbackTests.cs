using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using SysGuard.Connect;

namespace SysGuard.Tests;

public sealed class ConnectAgentLoopbackTests
{
    [Fact]
    public async Task An_occupied_clipboard_does_not_block_the_session_reader()
    {
        using var pair = await PairedLoopback.OpenAsync();
        using var finishWrite = new ManualResetEventSlim();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var bob = new ConnectAgent(pair.Bob, pair.PeersB, clipboardPolicy: () => new(),
            clipboardOutput: new ClipboardOutput(_ =>
            {
                started.TrySetResult();
                finishWrite.Wait(stop.Token);
                return true;
            }, _ => true, (_, _) => true));
        var running = bob.ServeSessionAsync(pair.Server, heartbeat: null, stop.Token);
        try
        {
            const string text = "conteúdo sintético";
            string payload = ClipboardProtocol.BuildInline(new ClipboardText("c1", text, ClipboardProtocol.HashText(text)));
            await pair.Client.SendAsync(ConnectKinds.ClipInline, payload, stop.Token);
            await started.Task.WaitAsync(stop.Token);
            await pair.Client.SendAsync(ConnectKinds.Ping, null, stop.Token);
            var (_, response, _) = await pair.Client.ReceiveAsync(stop.Token);
            Assert.Equal(ConnectKinds.Pong, response?.Kind);
        }
        finally
        {
            finishWrite.Set();
            await stop.CancelAsync();
            await running;
        }
    }

    [Theory]
    [InlineData("texto")]
    [InlineData("html")]
    [InlineData("png")]
    public async Task One_dial_carries_clipboard_in_both_directions(string format)
    {
        using var pair = await PairedLoopback.OpenAsync();
        var receivedA = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedB = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var alice = new ConnectAgent(pair.Alice, pair.PeersA, clipboardPolicy: () => new(),
            clipboardOutput: CaptureOutput(receivedA));
        using var bob = new ConnectAgent(pair.Bob, pair.PeersB, clipboardPolicy: () => new(),
            clipboardOutput: CaptureOutput(receivedB));
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));

        var runB = bob.ServeSessionAsync(pair.Server, heartbeat: null, stop.Token);
        var runA = alice.ServeSessionAsync(pair.Client, new PeerLinkOptions(), stop.Token);
        try
        {
            var (captureA, expectedA) = ClipboardItem(format, "Alice", Color.SteelBlue);
            var (captureB, expectedB) = ClipboardItem(format, "Bob", Color.Tomato);

            alice.PublishClipboard(captureA);
            Assert.Equal(expectedA, await receivedB.Task.WaitAsync(stop.Token));
            await Task.Delay(ClipboardSyncState.LocalCopyGrace + TimeSpan.FromMilliseconds(60), stop.Token);
            bob.PublishClipboard(captureB);
            Assert.Equal(expectedB, await receivedA.Task.WaitAsync(stop.Token));

            Assert.Equal(1, alice.SessionCount);
            Assert.Equal(1, bob.SessionCount);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(runA, runB).WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task File_offer_requires_permission_and_commits_the_original_bytes(bool sendFolder)
    {
        using var pair = await PairedLoopback.OpenAsync();
        var received = new TaskCompletionSource<TransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        string downloads = Path.Combine(pair.Directory, "downloads");
        System.IO.Directory.CreateDirectory(downloads);
        using var agent = new ConnectAgent(pair.Bob, pair.PeersB, downloadFolder: downloads, acceptOffer: _ => true);
        agent.TransferCompleted += result => received.TrySetResult(result);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var running = agent.ServeSessionAsync(pair.Server, heartbeat: null, stop.Token);
        string sourceFolder = System.IO.Directory.CreateDirectory(Path.Combine(pair.Directory, "Amostra")).FullName;
        string fixture = Path.Combine(sourceFolder, "fixture.txt");
        await File.WriteAllBytesAsync(fixture, "Guardion loopback"u8.ToArray(), stop.Token);
        using var folder = sendFolder
            ? await FolderSendArchive.CreateAsync(sourceFolder, Path.Combine(pair.Directory, "scratch"), stop.Token)
            : null;
        string source = folder?.FilePath ?? fixture;
        byte[] bytes = await File.ReadAllBytesAsync(source, stop.Token);
        Assert.True(FileSender.TryCreate(source, out var sender, out var error), error);
        using var file = sender!;

        try
        {
            Assert.True(pair.PeersB.TryGet(pair.Alice.Id, out var alice));
            Assert.True(pair.PeersB.Upsert(alice! with { Authorizations = PeerAuthorizations.None }, out error), error);
            var denied = await FileTransferDriver.SendAsync(pair.Client, file, pair.Bob.Id, token: stop.Token);
            Assert.Equal(TransferOutcome.Rejected, denied.Outcome);
            Assert.Contains("autorização", denied.Error!);
            Assert.Empty(System.IO.Directory.EnumerateFiles(downloads));

            Assert.True(pair.PeersB.Upsert(alice! with { Authorizations = new PeerAuthorizations(FileReceive: true) }, out error), error);
            var sent = await FileTransferDriver.SendAsync(pair.Client, file, pair.Bob.Id, token: stop.Token);
            Assert.True(sent.Ok, sent.Error);
            var result = await received.Task.WaitAsync(stop.Token);
            Assert.True(result.Ok, result.Error);
            Assert.Equal(bytes, await File.ReadAllBytesAsync(result.LocalPath!, stop.Token));
        }
        finally
        {
            await stop.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task External_edge_control_keeps_its_anchor_across_heartbeats_and_releases_held_keys(bool left)
    {
        using var pair = await PairedLoopback.OpenAsync();
        var sink = new RecordingInputSink();
        using var agent = new ConnectAgent(pair.Bob, pair.PeersB, inputEnabled: () => true, createInputSink: () => sink);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var running = agent.ServeSessionAsync(pair.Server, heartbeat: null, stop.Token);
        var bounds = new PixelRect(0, 0, 1000, 1000);
        var second = new PixelRect(1000, 0, 2000, 1000);
        var layout = DisplayLayout.Create([
            new DisplayInfo("A", bounds, bounds, true, 96),
            new DisplayInfo("B", second, second, false, 96),
        ]);
        var anchored = new TaskCompletionSource<(int X, int Y)>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var control = new InputCoordinator(pair.Client, layout,
            new CaptureOptions { RemoteEdge = left ? ScreenEdge.Left : ScreenEdge.Right, EnterTimeout = TimeSpan.FromSeconds(2) },
            anchorPointer: (x, y) => { anchored.TrySetResult((x, y)); return true; });
        control.Start();

        try
        {
            Assert.False(control.OnMouse(Move(999, 500)));
            Assert.False(control.OnMouse(Move(1000, 500)));
            Assert.Equal(CaptureState.Local, control.State);
            int edgeX = left ? 0 : 1999;
            int anchorX = left ? 500 : 1500;
            int direction = left ? -1 : 1;
            Assert.False(control.OnMouse(Move(edgeX, 500)));
            Assert.Equal((anchorX, 500), await anchored.Task.WaitAsync(stop.Token));
            await UntilAsync(() => control.State == CaptureState.Remote, stop.Token);

            Assert.True(control.OnMouse(Move(anchorX + direction * 100, 500)));
            string firstX = (left ? 0.9 : 0.1).ToString("0.####", CultureInfo.CurrentCulture);
            await UntilAsync(() => sink.Events.Any(e => e.StartsWith("move " + firstX + ",")), stop.Token);
            Assert.True(control.OnMouse(Move(anchorX + direction * 100, 500)));
            Assert.True(control.OnKey(new HookKeyEvent(0x41, 0x1E, true, false, false)));

            var time = Stopwatch.StartNew();
            while (time.Elapsed < TimeSpan.FromMilliseconds(7300))
            {
                await control.TickAsync(stop.Token);
                Assert.True(control.IsSuppressing, control.LastReleaseReason);
                await Task.Delay(100, stop.Token);
            }
            Assert.True(control.OnMouse(Move(anchorX - direction * 195, 500)));
            await UntilAsync(() => control.State == CaptureState.Local, stop.Token);

            // Um segundo ENTER confirma que o primeiro LEAVE devolveu a leitura ao agente.
            await Task.Delay(550, stop.Token);
            Assert.False(control.OnMouse(Move(edgeX, 500)));
            await UntilAsync(() => control.State == CaptureState.Remote, stop.Token);
        }
        finally
        {
            await stop.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }

        string y = (500d / 999).ToString("0.####", CultureInfo.CurrentCulture);
        Assert.Contains("move " + (left ? 0.9 : 0.1).ToString("0.####", CultureInfo.CurrentCulture) + "," + y, sink.Events);
        Assert.Contains("move " + (left ? 0.8 : 0.2).ToString("0.####", CultureInfo.CurrentCulture) + "," + y, sink.Events);
        Assert.Contains("key 30 down", sink.Events);
        Assert.Contains("release-all 1", sink.Events);
        Assert.Equal(0, sink.HeldKeys);
    }

    private static HookMouseEvent Move(int x, int y) => new(x, y, HookMouseMessage.Move, 0, false);

    [Fact]
    public async Task A_blocked_destination_cursor_refuses_capture_and_can_be_retried()
    {
        using var pair = await PairedLoopback.OpenAsync();
        var sink = new RejectFirstMove();
        using var agent = new ConnectAgent(pair.Bob, pair.PeersB, inputEnabled: () => true, createInputSink: () => sink);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var running = agent.ServeSessionAsync(pair.Server, heartbeat: null, stop.Token);
        using var sender = new InputSender(pair.Client);
        try
        {
            Assert.False(await sender.TryEnterAsync(0.02, 0.5, TimeSpan.FromSeconds(2), stop.Token));
            Assert.False(sender.IsActive);
            Assert.True(await sender.TryEnterAsync(0.02, 0.5, TimeSpan.FromSeconds(2), stop.Token));
            Assert.True(sender.IsActive);
            await sender.LeaveAsync("teste", stop.Token);
        }
        finally
        {
            await stop.CancelAsync();
            await running.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private sealed class RejectFirstMove : IInputSink
    {
        private bool _rejected;

        public void Move(double x, double y)
        {
            if (_rejected) return;
            _rejected = true;
            throw new IOException("cursor indisponível");
        }

        public void Button(InjectButton button, bool down) { }
        public void Key(int scanCode, bool down, bool extended) { }
        public void Wheel(int delta, bool horizontal) { }
        public void ReleaseAll() { }
    }

    private static async Task UntilAsync(Func<bool> condition, CancellationToken token)
    {
        while (!condition()) await Task.Delay(20, token);
    }

    private static ClipboardOutput CaptureOutput(TaskCompletionSource<string> received) => new(
        text => received.TrySetResult(text),
        png => received.TrySetResult(Convert.ToBase64String(png)),
        (format, html) => received.TrySetResult(format + ":" + html));

    private static (ClipboardCapture Capture, string Value) ClipboardItem(string format, string name, Color color)
    {
        if (format == "texto") return (new(1, name, false, false, null), name);
        if (format == "html")
        {
            string html = "<strong>" + name + "</strong>";
            return (new(1, null, false, false, null, Html: html), "html:" + html);
        }

        using var image = new Bitmap(1, 1);
        image.SetPixel(0, 0, color);
        using var bytes = new MemoryStream();
        image.Save(bytes, ImageFormat.Png);
        byte[] png = bytes.ToArray();
        return (new(1, null, false, false, null, ImagePng: png), Convert.ToBase64String(png));
    }

    private sealed class PairedLoopback : IDisposable
    {
        private readonly TcpClient _client = new();
        private TcpClient? _server;
        public string Directory { get; } = TestPaths.NewDirectory();
        public ConnectIdentity Alice { get; } = ConnectIdentity.CreateNew();
        public ConnectIdentity Bob { get; } = ConnectIdentity.CreateNew();
        public PeerStore PeersA { get; }
        public PeerStore PeersB { get; }
        public ConnectSession Client { get; private set; } = null!;
        public ConnectSession Server { get; private set; } = null!;

        private PairedLoopback()
        {
            PeersA = new PeerStore(Path.Combine(Directory, "a"));
            PeersB = new PeerStore(Path.Combine(Directory, "b"));
        }

        public static async Task<PairedLoopback> OpenAsync()
        {
            var pair = new PairedLoopback();
            try
            {
                using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                using var listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
                var pending = listener.AcceptTcpClientAsync(stop.Token);
                await pair._client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port, stop.Token);
                pair._server = await pending;
                pair._client.NoDelay = pair._server.NoDelay = true;
                pair.Client = new ConnectSession(pair._client.GetStream(), pair.Alice, pair.PeersA, true, true, "127.0.0.1");
                pair.Server = new ConnectSession(pair._server.GetStream(), pair.Bob, pair.PeersB, false, true, "127.0.0.1");
                var handshakes = await Task.WhenAll(pair.Client.HandshakeAsync(stop.Token), pair.Server.HandshakeAsync(stop.Token));
                Assert.All(handshakes, result => Assert.True(result.Ok, result.Error));
                Assert.Equal(pair.Client.PairingSas, pair.Server.PairingSas);
                var paired = await Task.WhenAll(pair.Client.PairAsync(true, stop.Token), pair.Server.PairAsync(true, stop.Token));
                Assert.All(paired, result => Assert.True(result.Paired, result.Error));
                Authorize(pair.PeersA, pair.Bob.Id);
                Authorize(pair.PeersB, pair.Alice.Id);
                return pair;
            }
            catch
            {
                pair.Dispose();
                throw;
            }
        }

        private static void Authorize(PeerStore store, string id)
        {
            Assert.True(store.TryGet(id, out var peer));
            Assert.True(store.Upsert(peer! with { Authorizations = new PeerAuthorizations(Input: true, Clipboard: true) },
                out var error), error);
        }

        public void Dispose()
        {
            Client?.Dispose();
            Server?.Dispose();
            _client.Dispose();
            _server?.Dispose();
            Alice.Dispose();
            Bob.Dispose();
            TestPaths.TryDelete(Directory);
        }
    }
}

