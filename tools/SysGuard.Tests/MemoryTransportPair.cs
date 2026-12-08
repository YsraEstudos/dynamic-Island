namespace SysGuard.Tests;

using System.Threading.Channels;
using SysGuard.Connect;

/// <summary>Par de transportes em memória ligados um ao outro (canal de frames), para os testes do driver.</summary>
internal sealed class MemoryTransportPair : IPeerTransport, IBulkTransport
{
    private readonly Channel<ConnectFrame> _inbox = Channel.CreateUnbounded<ConnectFrame>();
    private readonly Channel<byte[]> _bulk;
    private MemoryTransportPair? _peer;

    private MemoryTransportPair(int? bulkCapacity) =>
        _bulk = bulkCapacity is { } capacity
            ? Channel.CreateBounded<byte[]>(capacity)
            : Channel.CreateUnbounded<byte[]>();

    public static (IPeerTransport Sender, IPeerTransport Receiver) Create(int? bulkCapacity = null)
    {
        var first = new MemoryTransportPair(bulkCapacity);
        var second = new MemoryTransportPair(bulkCapacity);
        first._peer = second;
        second._peer = first;
        return (first, second);
    }

    public string RemoteId => "memoria";

    public async Task SendAsync(string kind, string? payloadJson, CancellationToken token)
    {
        if (_peer is null) throw new ObjectDisposedException(nameof(MemoryTransportPair));

        try
        {
            await _peer._inbox.Writer.WriteAsync(new ConnectFrame(kind, null, null, 0, payloadJson), token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            // O outro lado sumiu: é falha de transporte, não de protocolo.
            throw new IOException("canal fechado pelo outro lado");
        }
    }

    public async Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token)
    {
        try
        {
            var frame = await _inbox.Reader.ReadAsync(token).ConfigureAwait(false);
            return (ConnectFrameStatus.Frame, frame, null);
        }
        catch (ChannelClosedException)
        {
            return (ConnectFrameStatus.EndOfStream, null, "canal fechado");
        }
    }

    /// <summary>Blocos crus enviados por este lado (para provar que o canal dedicado foi usado).</summary>
    public int BulkBlocksSent { get; private set; }

    public async ValueTask WriteBulkAsync(ReadOnlyMemory<byte> data, CancellationToken token)
    {
        if (_peer is null) throw new ObjectDisposedException(nameof(MemoryTransportPair));

        BulkBlocksSent++;
        try
        {
            await _peer._bulk.Writer.WriteAsync(data.ToArray(), token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new IOException("canal fechado pelo outro lado");
        }
    }

    public async ValueTask WriteBulkEndAsync(CancellationToken token)
    {
        if (_peer is null) throw new ObjectDisposedException(nameof(MemoryTransportPair));

        try
        {
            await _peer._bulk.Writer.WriteAsync([], token).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new IOException("canal fechado pelo outro lado");
        }
    }

    public async ValueTask<byte[]?> ReadBulkAsync(CancellationToken token)
    {
        try
        {
            byte[] block = await _bulk.Reader.ReadAsync(token).ConfigureAwait(false);
            return block.Length == 0 ? null : block;
        }
        catch (ChannelClosedException)
        {
            throw new IOException("canal fechado");
        }
    }

    /// <summary>Derrubar o transporte fecha os dois sentidos: o par enxerga o fim do canal.</summary>
    public void Dispose()
    {
        _inbox.Writer.TryComplete();
        _bulk.Writer.TryComplete();
        _peer?._inbox.Writer.TryComplete();
        _peer?._bulk.Writer.TryComplete();
    }
}
