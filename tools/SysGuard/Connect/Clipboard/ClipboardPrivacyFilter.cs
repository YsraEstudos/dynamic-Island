namespace SysGuard.Connect;

/// <summary>Configuração do clipboard. Desligado, nada é lido nem transmitido.</summary>
internal sealed record ClipboardPolicy
{
    public bool Enabled { get; init; } = true;

    /// <summary>Mesmo teto da captura: acima disso o texto chegaria truncado no outro lado.</summary>
    public int MaxTextChars { get; init; } = ClipboardProtocol.MaxInlineChars;

    /// <summary>Teto de imagem (PNG) por item.</summary>
    public int MaxImageBytes { get; init; } = ClipboardProtocol.MaxOfferedImageBytes;

    /// <summary>Teto de conteúdo rico (HTML/RTF) por item.</summary>
    public int MaxRichChars { get; init; } = ClipboardProtocol.MaxInlineRichChars;

    /// <summary>Aplicativos que o usuário pediu para nunca transmitir.</summary>
    public IReadOnlySet<string> PausedApps { get; init; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    public static ClipboardPolicy Disabled { get; } = new() { Enabled = false };
}

/// <summary>O que a captura viu no clipboard, já sem conteúdo sensível desnecessário.</summary>
internal sealed record ClipboardCandidate(
    string? Text,
    int ImageBytes,
    bool HasExclusionMarker,
    string? SourceProcess,
    bool HasSecretMarker = false,
    byte[]? ImagePng = null,
    string? Html = null,
    string? Rtf = null);

internal enum ClipboardFilterResult
{
    Allowed,
    Disabled,
    PrivateMarker,
    SecretMarker,
    PausedApp,
    Empty,
    TooLarge,
    UnsupportedFormat,
}

/// <summary>
/// Filtro de privacidade do clipboard (§7). Os marcadores do Windows
/// (<c>ExcludeClipboardContentFromMonitorProcessing</c>, gerenciadores de senha) bloqueiam o envio;
/// recurso desligado bloqueia; aplicativo pausado bloqueia; e nada acima do teto é transmitido —
/// truncar em silêncio seria pior que não enviar.
/// </summary>
internal static class ClipboardPrivacyFilter
{
    public static ClipboardFilterResult Evaluate(ClipboardCandidate candidate, ClipboardPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(policy);

        if (!policy.Enabled) return ClipboardFilterResult.Disabled;
        if (candidate.HasExclusionMarker) return ClipboardFilterResult.PrivateMarker;
        if (candidate.HasSecretMarker) return ClipboardFilterResult.SecretMarker;

        if (candidate.SourceProcess is { Length: > 0 } process && policy.PausedApps.Contains(process))
            return ClipboardFilterResult.PausedApp;

        bool hasText = !string.IsNullOrEmpty(candidate.Text);
        int imageBytes = candidate.ImagePng?.Length ?? candidate.ImageBytes;
        bool hasImage = imageBytes > 0;
        bool hasHtml = !string.IsNullOrEmpty(candidate.Html);
        bool hasRtf = !string.IsNullOrEmpty(candidate.Rtf);

        if (!hasText && !hasImage && !hasHtml && !hasRtf) return ClipboardFilterResult.Empty;

        if (hasHtml && candidate.Html!.Length > policy.MaxRichChars) return ClipboardFilterResult.TooLarge;
        if (hasRtf && candidate.Rtf!.Length > policy.MaxRichChars) return ClipboardFilterResult.TooLarge;

        if (hasText && candidate.Text!.Length > policy.MaxTextChars) return ClipboardFilterResult.TooLarge;
        if (hasImage && imageBytes > policy.MaxImageBytes) return ClipboardFilterResult.TooLarge;

        // Imagem (PNG) vai embutida até o teto; texto vence quando os dois estão presentes.

        return ClipboardFilterResult.Allowed;
    }

    public static bool IsAllowed(ClipboardFilterResult result) => result == ClipboardFilterResult.Allowed;

    public static string Describe(ClipboardFilterResult result) => result switch
    {
        ClipboardFilterResult.Allowed => "permitido",
        ClipboardFilterResult.Disabled => "clipboard do Connect desligado",
        ClipboardFilterResult.PrivateMarker => "conteúdo marcado como privado",
        ClipboardFilterResult.SecretMarker => "conteúdo marcado como secreto pelo aplicativo",
        ClipboardFilterResult.PausedApp => "aplicativo pausado pelo usuário",
        ClipboardFilterResult.Empty => "clipboard vazio",
        ClipboardFilterResult.TooLarge => "acima do limite de tamanho",
        ClipboardFilterResult.UnsupportedFormat => "formato ainda não suportado",
        _ => "desconhecido",
    };
}

internal enum ClipboardLocalDecision
{
    /// <summary>Item novo e permitido: vai para o par.</summary>
    Transmit,

    /// <summary>É o eco da escrita que fizemos ao aplicar um item remoto.</summary>
    SuppressEcho,

    /// <summary>O mesmo item já foi transmitido (evento repetido do watcher).</summary>
    SuppressDuplicate,
}

internal enum ClipboardRemoteDecision
{
    /// <summary>Item novo: aplicar no clipboard local.</summary>
    Apply,

    /// <summary>O mesmo item já foi aplicado.</summary>
    IgnoreDuplicate,

    /// <summary>Contador lógico atrás do que já aplicamos para essa origem.</summary>
    IgnoreOutOfOrder,

    /// <summary>O usuário acabou de copiar algo local: o clipboard local vale mais que o pacote atrasado.</summary>
    KeepLocalCopy,
}

/// <summary>
/// Decide o que transmitir e o que aplicar, guardando origem e contador lógico (§7). Evita o eco da
/// própria escrita, não retransmite o que já foi, ignora pacote atrasado e protege uma cópia local
/// recém-feita. Não guarda histórico de conteúdo: só hashes.
/// </summary>
internal sealed class ClipboardSyncState
{
    /// <summary>Janela em que uma cópia local recente vence um item remoto que chegue atrasado.</summary>
    public static TimeSpan LocalCopyGrace { get; } = TimeSpan.FromSeconds(2);

    private string _lastTransmitted = string.Empty;
    private string _lastApplied = string.Empty;
    private string _lastLocalCopy = string.Empty;
    private long _lastLocalCopyMs;
    private bool _hasLocalCopy;
    private string? _lastOrigin;
    private long _lastCounter = -1;

    public string LastAppliedHash => _lastApplied;

    public string? LastOrigin => _lastOrigin;

    public long LastCounter => _lastCounter;

    /// <summary>Decide o que fazer com um item que acabou de aparecer no clipboard local.</summary>
    public ClipboardLocalDecision EvaluateLocal(string sha256, long nowMs)
    {
        if (string.IsNullOrEmpty(sha256)) return ClipboardLocalDecision.SuppressDuplicate;

        if (string.Equals(sha256, _lastApplied, StringComparison.Ordinal))
            return ClipboardLocalDecision.SuppressEcho;

        if (string.Equals(sha256, _lastTransmitted, StringComparison.Ordinal))
            return ClipboardLocalDecision.SuppressDuplicate;

        _lastTransmitted = sha256;
        _lastLocalCopy = sha256;
        _lastLocalCopyMs = nowMs;
        _hasLocalCopy = true;
        return ClipboardLocalDecision.Transmit;
    }

    /// <summary>Decide o que fazer com um item recebido do par.</summary>
    public ClipboardRemoteDecision EvaluateRemote(string originId, long counter, string sha256, long nowMs)
    {
        if (string.IsNullOrEmpty(originId) || string.IsNullOrEmpty(sha256) || counter < 0)
            return ClipboardRemoteDecision.IgnoreOutOfOrder;

        if (string.Equals(sha256, _lastApplied, StringComparison.Ordinal))
            return ClipboardRemoteDecision.IgnoreDuplicate;

        if (_lastOrigin is not null
            && string.Equals(originId, _lastOrigin, StringComparison.Ordinal)
            && counter <= _lastCounter)
        {
            return ClipboardRemoteDecision.IgnoreOutOfOrder;
        }

        if (_hasLocalCopy && nowMs - _lastLocalCopyMs < LocalCopyGrace.TotalMilliseconds)
        {
            // Cópia local recente: não deixa um pacote atrasado sobrescrever o que o usuário copiou.
            return ClipboardRemoteDecision.KeepLocalCopy;
        }

        return ClipboardRemoteDecision.Apply;
    }

    /// <summary>Registra que aplicamos um item remoto (o próximo evento igual é eco).</summary>
    public void MarkApplied(string originId, long counter, string sha256)
    {
        _lastApplied = sha256;
        _lastOrigin = originId;
        _lastCounter = counter;
    }

    /// <summary>Registra uma cópia local (o item passou a valer para o dedupe e para a janela de graça).</summary>
    public void MarkLocalCopy(string sha256, long nowMs)
    {
        _lastLocalCopy = sha256;
        _lastLocalCopyMs = nowMs;
        _hasLocalCopy = true;
        _lastTransmitted = sha256;
    }

    public void Reset()
    {
        _lastTransmitted = string.Empty;
        _lastApplied = string.Empty;
        _lastLocalCopy = string.Empty;
        _lastLocalCopyMs = 0;
        _hasLocalCopy = false;
        _lastOrigin = null;
        _lastCounter = -1;
    }
}
