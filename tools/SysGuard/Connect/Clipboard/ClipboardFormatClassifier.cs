namespace SysGuard.Connect;

/// <summary>Um evento de clipboard lido do Windows. Nunca guarda o conteúdo além do texto permitido.</summary>
internal sealed record ClipboardCapture(
    int Sequence,
    string? Text,
    bool HasExclusionMarker,
    bool HasSecretMarker,
    string? Error,
    byte[]? ImagePng = null,
    string? Html = null,
    string? Rtf = null)
{
    public bool HasText => !string.IsNullOrEmpty(Text);

    public int TextLength => Text?.Length ?? 0;

    public bool HasImage => ImagePng is { Length: > 0 };

    public int ImageLength => ImagePng?.Length ?? 0;

    public bool HasHtml => !string.IsNullOrEmpty(Html);

    public bool HasRtf => !string.IsNullOrEmpty(Rtf);
}

/// <summary>Marcadores de privacidade que o clipboard do Windows carrega junto do conteúdo.</summary>
internal sealed record ClipboardMarks(bool HasExclusionMarker, bool HasSecretMarker)
{
    public static ClipboardMarks None { get; } = new(false, false);
}

/// <summary>
/// Classifica os formatos presentes no clipboard. Puro de propósito: o watcher só entrega a lista de
/// formatos e o valor dos dois formatos que carregam DWORD, e a regra fica testável.
///
/// Regras do plano (§7): <c>ExcludeClipboardContentFromMonitorProcessing</c> e
/// <c>Clipboard Viewer Ignore</c> bloqueiam sempre; <c>CanIncludeInClipboardHistory=0</c> e
/// <c>CanUploadToCloudClipboard=0</c> bloqueiam o envio também.
/// </summary>
internal static class ClipboardFormatClassifier
{
    public const string ExclusionFormat = "ExcludeClipboardContentFromMonitorProcessing";
    public const string SecretFormat = "Clipboard Viewer Ignore";
    public const string HistoryFormat = "CanIncludeInClipboardHistory";
    public const string CloudFormat = "CanUploadToCloudClipboard";

    /// <summary>Formatos que carregam um DWORD e cujo valor zero bloqueia o envio.</summary>
    public static IReadOnlyList<string> ValueFormats { get; } = [HistoryFormat, CloudFormat];

    public static ClipboardMarks Classify(
        IReadOnlySet<string>? formats,
        Func<string, int?>? dwordValue)
    {
        if (formats is null || formats.Count == 0) return ClipboardMarks.None;

        bool exclusion = formats.Contains(ExclusionFormat);
        bool secret = formats.Contains(SecretFormat);

        if (!secret && dwordValue is not null)
        {
            foreach (var name in ValueFormats)
            {
                if (!formats.Contains(name)) continue;
                if (dwordValue(name) == 0)
                {
                    secret = true;
                    break;
                }
            }
        }

        return new ClipboardMarks(exclusion, secret);
    }
}
