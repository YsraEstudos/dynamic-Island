namespace SysGuard.Connect;

/// <summary>
/// Canal de mensagens de uma sessão já autenticada. Existe para o link persistente e os testes não
/// dependerem do TLS: <see cref="SecureChannel"/> (produção) e <see cref="ConnectSession"/> (protocolo
/// puro) implementam a mesma superfície.
/// </summary>
internal interface IPeerTransport : IDisposable
{
    string RemoteId { get; }

    Task SendAsync(string kind, string? payloadJson, CancellationToken token);

    Task<(ConnectFrameStatus Status, ConnectFrame? Frame, string? Error)> ReceiveAsync(CancellationToken token);
}
