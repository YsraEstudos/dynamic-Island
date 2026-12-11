using System.Text;

namespace SysGuard.Connect;

internal sealed record ClipboardOutput(
    Func<string, bool> WriteText,
    Func<byte[], bool> WriteImage,
    Func<string, string, bool> WriteRich);

/// <summary>
/// Liga o clipboard local ao par: decide o que sai (filtro de privacidade + dedupe/eco) e o que entra
/// (autorização por par + ordem + não sobrescrever cópia local recente). É pura em relação ao Windows:
/// recebe o "capturar", o "enviar" e o "escrever" por delegate, então o teste cobre cada regra sem tocar
/// na área de transferência.
/// </summary>
internal sealed class ClipboardBridge : IDisposable
{
    // Reserve espaço para o envelope e o número de sequência.
    private const int MaxClipboardPayloadBytes = ConnectFrameCodec.MaxControlBytes - 256;
    private readonly Func<ClipboardPolicy> _policy;
    private readonly Func<long> _nowMs;
    private readonly Action<string, string?> _broadcast;
    private readonly Func<string, bool> _isAuthorized;
    private readonly Func<string, bool>? _writeClipboard;
    private readonly Func<byte[], bool>? _writeImage;
    private readonly Func<string, string, bool>? _writeRich;
    private readonly Action<byte[], string>? _offerImage;
    private readonly ClipboardWriter _windowsWriter = new();
    private bool _disposed;

    public ClipboardBridge(
        Func<ClipboardPolicy> policy,
        Func<long> nowMs,
        Action<string, string?> broadcast,
        Func<string, bool> isAuthorized,
        Func<string, bool>? writeClipboard,
        ClipboardSyncState? state = null,
        Func<byte[], bool>? writeImage = null,
        Func<string, string, bool>? writeRich = null,
        Action<byte[], string>? offerImage = null)
    {
        _policy = policy ?? throw new ArgumentNullException(nameof(policy));
        _nowMs = nowMs ?? throw new ArgumentNullException(nameof(nowMs));
        _broadcast = broadcast ?? throw new ArgumentNullException(nameof(broadcast));
        _isAuthorized = isAuthorized ?? throw new ArgumentNullException(nameof(isAuthorized));
        _writeClipboard = writeClipboard;
        _writeImage = writeImage;
        _writeRich = writeRich;
        _offerImage = offerImage;
        State = state ?? new ClipboardSyncState();
    }

    public ClipboardSyncState State { get; }

    /// <summary>Última decisão de envio (diagnóstico da UI).</summary>
    public ClipboardFilterResult LastLocalResult { get; private set; } = ClipboardFilterResult.Empty;

    /// <summary>Último item aplicado (origem/contador), para a UI mostrar de onde veio.</summary>
    public string? LastRemoteOrigin => State.LastOrigin;

    public long LastRemoteCounter => State.LastCounter;

    /// <summary>
    /// Um item apareceu no clipboard local. Envia só se o filtro permitir, se não for eco/duplicado e se
    /// houver ao menos um par autorizado — caso contrário, o texto nunca sai da máquina.
    /// </summary>
    public bool OnLocalCapture(ClipboardCapture? capture)
    {
        if (_disposed || capture is null) return false;

        var policy = _policy();
        var candidate = new ClipboardCandidate(
            capture.Text,
            ImageBytes: capture.ImageLength,
            HasExclusionMarker: capture.HasExclusionMarker,
            SourceProcess: null,
            HasSecretMarker: capture.HasSecretMarker,
            ImagePng: capture.ImagePng,
            Html: capture.Html,
            Rtf: capture.Rtf);

        var result = ClipboardPrivacyFilter.Evaluate(candidate, policy);
        LastLocalResult = result;
        if (!ClipboardPrivacyFilter.IsAllowed(result)) return false;

        string sha;
        string payload;

        var rich = capture.HasHtml ? new ClipboardRichText("html", capture.Html!)
            : capture.HasRtf ? new ClipboardRichText("rtf", capture.Rtf!)
            : null;
        if (!string.IsNullOrEmpty(capture.Text))
        {
            string text = capture.Text;
            sha = ClipboardProtocol.HashText(text);
            var inline = new ClipboardText(NewId(), text, sha, rich);
            payload = ClipboardProtocol.BuildInline(inline);
            if (rich is not null && Encoding.UTF8.GetByteCount(payload) > MaxClipboardPayloadBytes)
                payload = ClipboardProtocol.BuildInline(inline with { Rich = null });
        }
        else if (rich is not null)
        {
            sha = ClipboardProtocol.HashText(rich.Text);
            payload = ClipboardProtocol.BuildRich(NewId(), rich.Format, rich.Text);
        }
        else if (capture.ImagePng is { Length: > 0 } bigPng && bigPng.Length > ClipboardProtocol.MaxInlineImageBytes)
        {
            // Grande demais para embutir: oferece e manda em blocos crus quando o par pedir.
            if (_offerImage is null) return false;

            string imageSha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bigPng)).ToLowerInvariant();
            if (State.EvaluateLocal(imageSha, _nowMs()) != ClipboardLocalDecision.Transmit) return false;

            _offerImage(bigPng, imageSha);
            return true;
        }
        else if (capture.ImagePng is { Length: > 0 } png)
        {
            payload = ClipboardProtocol.BuildInlineImage(NewId(), png, out string? imageHash);
            sha = imageHash ?? string.Empty;
        }
        else
        {
            return false;
        }

        if (Encoding.UTF8.GetByteCount(payload) > MaxClipboardPayloadBytes)
        {
            LastLocalResult = ClipboardFilterResult.TooLarge;
            return false;
        }
        if (State.EvaluateLocal(sha, _nowMs()) != ClipboardLocalDecision.Transmit) return false;

        _broadcast(ConnectKinds.ClipInline, payload);
        return true;
    }

    /// <summary>
    /// Item recebido de um par. Aplica no clipboard local só com autorização do par, item novo e sem
    /// cópia local recente. Devolve false (e o motivo) quando não aplica.
    /// </summary>
    public bool OnRemoteInline(string peerId, string? payload, out string? error, Func<bool>? isCurrent = null)
    {
        error = null;
        bool CanWrite() => CanApply(peerId, isCurrent);
        if (_disposed)
        {
            error = "ponte desligada";
            return false;
        }

        if (!ClipboardProtocol.TryParseInline(payload, out var inline, out string? parseError) || inline is null)
        {
            // Texto rico (HTML/RTF).
            if (ClipboardProtocol.TryParseInlineRich(payload, out _, out var richFormat, out var richContent, out var richHash, out _)
                && richFormat is not null && richContent is not null)
            {
                if (string.IsNullOrWhiteSpace(peerId) || !_isAuthorized(peerId))
                {
                    error = "par sem autorização de clipboard";
                    return false;
                }

                if (!_policy().Enabled)
                {
                    error = "clipboard do Connect desligado";
                    return false;
                }

                var richDecision = State.EvaluateRemote(peerId, _nowMs(), richHash ?? string.Empty, _nowMs());
                if (richDecision != ClipboardRemoteDecision.Apply)
                {
                    error = richDecision == ClipboardRemoteDecision.IgnoreDuplicate ? "item repetido"
                        : richDecision == ClipboardRemoteDecision.IgnoreOutOfOrder ? "item fora de ordem"
                        : "cópia local recente mantida";
                    return false;
                }

                if (!CanWrite() || !(_writeRich?.Invoke(richFormat, richContent)
                        ?? _windowsWriter.TrySetRich(richFormat, richContent, CanWrite)))
                {
                    error = "não foi possível escrever o texto rico no clipboard";
                    return false;
                }

                State.MarkApplied(peerId, _nowMs(), richHash ?? string.Empty);
                return true;
            }

            // Não é texto nem rico: pode ser imagem.
            if (!ClipboardProtocol.TryParseInlineImage(payload, out _, out var png, out string? imageHash, out string? imageError) || png is null)
            {
                error = "clipboard inválido: " + (parseError ?? imageError);
                return false;
            }

            return OnRemoteImage(peerId, png, imageHash ?? string.Empty, out error, isCurrent);
        }

        if (string.IsNullOrWhiteSpace(peerId) || !_isAuthorized(peerId))
        {
            error = "par sem autorização de clipboard";
            return false;
        }

        if (!_policy().Enabled)
        {
            error = "clipboard do Connect desligado";
            return false;
        }

        var decision = State.EvaluateRemote(peerId, _nowMs(), inline.Sha256, _nowMs());
        switch (decision)
        {
            case ClipboardRemoteDecision.IgnoreDuplicate:
                error = "item repetido";
                return false;

            case ClipboardRemoteDecision.IgnoreOutOfOrder:
                error = "item fora de ordem";
                return false;

            case ClipboardRemoteDecision.KeepLocalCopy:
                error = "cópia local recente mantida";
                return false;
        }

        if (!CanWrite() || !(_writeClipboard?.Invoke(inline.Text) ?? _windowsWriter.TrySetText(inline.Text, CanWrite, inline.Rich)))
        {
            error = "não foi possível escrever no clipboard";
            return false;
        }

        State.MarkApplied(peerId, _nowMs(), inline.Sha256);
        return true;
    }

    public bool OnRemoteImage(string peerId, byte[] png, string imageHash, out string? error, Func<bool>? isCurrent = null)
    {
        error = null;
        bool CanWrite() => CanApply(peerId, isCurrent);
        if (_disposed)
        {
            error = "ponte desligada";
            return false;
        }

        if (string.IsNullOrWhiteSpace(peerId) || !_isAuthorized(peerId))
        {
            error = "par sem autorização de clipboard";
            return false;
        }

        if (!_policy().Enabled)
        {
            error = "clipboard do Connect desligado";
            return false;
        }

        var imageDecision = State.EvaluateRemote(peerId, _nowMs(), imageHash, _nowMs());
        if (imageDecision != ClipboardRemoteDecision.Apply)
        {
            error = imageDecision switch
            {
                ClipboardRemoteDecision.IgnoreDuplicate => "item repetido",
                ClipboardRemoteDecision.IgnoreOutOfOrder => "item fora de ordem",
                _ => "cópia local recente mantida",
            };
            return false;
        }

        if (!CanWrite() || !(_writeImage?.Invoke(png) ?? _windowsWriter.TrySetImage(png, CanWrite)))
        {
            error = "não foi possível escrever a imagem no clipboard";
            return false;
        }

        State.MarkApplied(peerId, _nowMs(), imageHash);
        return true;
    }

    private bool CanApply(string peerId, Func<bool>? isCurrent) =>
        !_disposed && (isCurrent?.Invoke() ?? true) && _isAuthorized(peerId) && _policy().Enabled;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _windowsWriter.Dispose();
        State.Reset();
    }

    private static string NewId() => "c" + Guid.NewGuid().ToString("N")[..20];
}
