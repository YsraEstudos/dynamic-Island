namespace SysGuard.Connect;

/// <summary>
/// Empresta o canal de um <see cref="PersistentPeerLink"/> para uma operação exclusiva (envio de arquivo).
/// Descartar a instância devolve o canal ao heartbeat — o transporte interno continua vivo.
/// </summary>
internal sealed class LeasedTransport : IPeerTransport
{
    private readonly IPeerTransport _inner;
    private readonly IDisposable _lease;

    public LeasedTransport(IPeerTransport inner, IDisposable lease)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _lease = lease ?? throw new ArgumentNullException(nameof(lease));
    }

    public string RemoteId => _inner.RemoteId;

    public Task SendAsync(string kind, string? payloadJson, CancellationToken token) =>
        _inner.SendAsync(kind, payloadJson, token);

    public Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token) =>
        _inner.ReceiveAsync(token);

    public void Dispose()
    {
        // Só o empréstimo: fechar o transporte interno derrubaria o link do heartbeat.
        try
        {
            _lease.Dispose();
        }
        catch (ObjectDisposedException)
        {
            // Já devolvido.
        }
    }
}
