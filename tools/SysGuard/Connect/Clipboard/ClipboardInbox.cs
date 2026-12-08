using System.Threading.Channels;

namespace SysGuard.Connect;

/// <summary>Um trabalho ativo e somente a notificação mais recente aguardando aplicação.</summary>
internal sealed class ClipboardInbox : IDisposable
{
    private readonly object _gate = new();
    private readonly Channel<Request> _pending = Channel.CreateBounded<Request>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly bool _cancelSuperseded;
    private CancellationTokenSource? _active;
    private Task? _cancellation;
    private Task? _worker;
    private bool _closed;

    private sealed record Request(Func<CancellationToken, Task> Run, CancellationToken Session);

    public ClipboardInbox(bool cancelSuperseded = true) => _cancelSuperseded = cancelSuperseded;

    public void Post(Func<CancellationToken, Task> run, CancellationToken session)
    {
        lock (_gate)
        {
            if (_closed || session.IsCancellationRequested) return;
            if (_cancelSuperseded) CancelActive();
            if (!_pending.Writer.TryWrite(new Request(run, session))) return;
            _worker ??= Task.Run(DrainAsync);
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            CancelActive();
            while (_pending.Reader.TryRead(out _)) { }
        }
    }

    private void CancelActive()
    {
        if (_active is { IsCancellationRequested: false } active) _cancellation = active.CancelAsync();
    }

    private async Task DrainAsync()
    {
        while (await _pending.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            Request? request;
            CancellationTokenSource lifetime;
            lock (_gate)
            {
                if (_closed || !_pending.Reader.TryRead(out request)) continue;
                _active = lifetime = CancellationTokenSource.CreateLinkedTokenSource(request.Session);
            }
            try
            {
                if (!lifetime.IsCancellationRequested) await request.Run(lifetime.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
            {
                // O link ou a oferta anterior pode terminar enquanto a caixa de entrada avança.
            }
            catch (Exception ex)
            {
                ConnectLog.Error("Connect: aplicação do clipboard falhou.", ex);
            }
            finally
            {
                Task? cancellation;
                lock (_gate)
                {
                    _active = null;
                    cancellation = _cancellation;
                    _cancellation = null;
                }
                try { if (cancellation is not null) await cancellation.ConfigureAwait(false); }
                catch (AggregateException ex) { ConnectLog.Error("Connect: cancelamento do clipboard falhou.", ex); }
                finally { lifetime.Dispose(); }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            Clear();
            _pending.Writer.TryComplete();
        }
    }
}
