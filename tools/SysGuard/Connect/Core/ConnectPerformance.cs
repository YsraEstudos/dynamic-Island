using System.Diagnostics.Metrics;

namespace SysGuard.Connect;

internal static class ConnectPerformance
{
    private static readonly Meter Meter = new("Guardion.Connect");
    private static readonly Histogram<int> QueueDepth = Meter.CreateHistogram<int>("input.queue.depth", "{event}");
    private static readonly Histogram<long> MoveAge = Meter.CreateHistogram<long>("input.move.age", "ms");
    private static readonly Histogram<double> AckTime = Meter.CreateHistogram<double>("input.ack.time", "ms");
    private static readonly Counter<long> DiscardedMoves = Meter.CreateCounter<long>("input.moves.discarded");
    private static readonly Counter<long> SuppressedInput = Meter.CreateCounter<long>("input.events.suppressed");
    private static readonly Counter<long> Reconnects = Meter.CreateCounter<long>("link.reconnects");
    private static readonly Counter<long> UiUpdates = Meter.CreateCounter<long>("ui.peer.updates");
    private static readonly Counter<long> SentBytes = Meter.CreateCounter<long>("transport.sent", "By");
    private static readonly Counter<long> SessionRoles = Meter.CreateCounter<long>("transport.session.roles");
    private static long _imageCacheBytes;

    static ConnectPerformance() =>
        Meter.CreateObservableGauge("clipboard.cache.size", () => Interlocked.Read(ref _imageCacheBytes), "By");

    public static void InputQueueDepth(int count) => QueueDepth.Record(count);
    public static void InputMoveAge(long milliseconds) => MoveAge.Record(milliseconds);
    public static void InputAck(double milliseconds) => AckTime.Record(milliseconds);
    public static void MoveDiscarded() => DiscardedMoves.Add(1);
    public static void InputSuppressed() => SuppressedInput.Add(1);
    public static void LinkReconnect() => Reconnects.Add(1);
    public static void PeerUiUpdated() => UiUpdates.Add(1);
    public static void BytesSent(int count) => SentBytes.Add(count);
    public static void CacheBytesChanged(long delta) => Interlocked.Add(ref _imageCacheBytes, delta);
    public static void SessionRole(string role) => SessionRoles.Add(1, new KeyValuePair<string, object?>("role", role));
}
