namespace SysGuard.Connect;

/// <summary>
/// Preferências do Connect no HKCU, nunca no HKLM: a chave Run do bloqueador e o <c>config.dat</c>
/// pertencem ao instalador/serviço (elevados) e o agente do Connect roda como <c>asInvoker</c>. Aqui
/// ficam só a feature flag da prévia e o consentimento para anunciar na rede local. Toda leitura é
/// tolerante a falha (hive ausente, sandbox, acesso negado) e devolve o padrão desligado.
/// </summary>
internal sealed class ConnectSettings
{
    /// <summary>Chave padrão. O Connect tem chave própria: nunca compartilha valor com a bandeja.</summary>
    public const string DefaultKeyPath = @"Software\SysGuard\Connect";

    /// <summary>Versão corrente do texto de consentimento (mudar o texto exige consentir de novo).</summary>
    public const int CurrentConsentVersion = 1;

    private const string PreviewEnabledValue = "PreviewEnabled";
    private const string ConsentVersionValue = "ConsentVersion";
    private const string UseDnsSdValue = "UseDnsSd";
    private const string AutoReceiveFilesValue = "AutoReceiveFiles";
    private const string ClipboardEnabledValue = "ClipboardEnabled";
    private const string InputEnabledValue = "InputEnabled";
    private const string RemoteCaptureEdgeValue = "RemoteCaptureEdge";

    private readonly IConnectSettingsStore _store;

    public ConnectSettings() : this(new RegistryConnectSettingsStore(DefaultKeyPath))
    {
    }

    /// <summary>Chave alternativa (testes/selftest). Vazio cai na chave padrão.</summary>
    public ConnectSettings(string? keyPath)
        : this(new RegistryConnectSettingsStore(string.IsNullOrWhiteSpace(keyPath) ? DefaultKeyPath : keyPath))
    {
    }

    internal ConnectSettings(IConnectSettingsStore store) =>
        _store = store ?? throw new ArgumentNullException(nameof(store));

    /// <summary>Destino das preferências, para log e diagnóstico.</summary>
    public string Target => _store.Target;

    /// <summary>False quando o ambiente não deixa gravar (sandbox com HKCU somente leitura).</summary>
    public bool CanWrite => _store.CanWrite;

    /// <summary>True quando o usuário ligou a prévia de descoberta.</summary>
    public bool PreviewEnabled => _store.ReadInt(PreviewEnabledValue) == 1;

    /// <summary>Versão do consentimento aceito (0 = nunca aceitou).</summary>
    public int ConsentVersion => _store.ReadInt(ConsentVersionValue);

    public bool HasConsent => ConsentVersion >= CurrentConsentVersion;

    /// <summary>True quando a descoberta usa DNS-SD (mDNS) em vez do broadcast da prévia.</summary>
    public bool UseDnsSd => _store.ReadInt(UseDnsSdValue) == 1;

    /// <summary>True quando pares pinados podem enviar arquivos sem confirmação a cada oferta.</summary>
    public bool AutoReceiveFiles => _store.ReadInt(AutoReceiveFilesValue) == 1;

    /// <summary>True quando o clipboard do Connect está ligado (padrão: desligado, por privacidade).</summary>
    public bool ClipboardEnabled => _store.ReadInt(ClipboardEnabledValue) == 1;

    /// <summary>True quando esta máquina aceita controle remoto do par (padrão: desligado).</summary>
    public bool InputEnabled => _store.ReadInt(InputEnabledValue) == 1;

    public ScreenEdge RemoteCaptureEdge => _store.ReadInt(RemoteCaptureEdgeValue) == (int)ScreenEdge.Left
        ? ScreenEdge.Left : ScreenEdge.Right;

    /// <summary>
    /// Liga/desliga a prévia. Ligar sem consentimento falha (devolve false) em vez de anunciar na
    /// rede sem o usuário ter lido o aviso.
    /// </summary>
    public bool SetPreviewEnabled(bool enabled)
    {
        if (enabled && !HasConsent) return false;
        return _store.WriteInt(PreviewEnabledValue, enabled ? 1 : 0);
    }

    public bool SetConsent(int version = CurrentConsentVersion) =>
        _store.WriteInt(ConsentVersionValue, Math.Max(0, version));

    /// <summary>Grava o consentimento e liga a prévia (usado por <c>--connect-preview --enable</c>).</summary>
    public bool GrantConsentAndEnable() => SetConsent() && _store.WriteInt(PreviewEnabledValue, 1);

    /// <summary>Desliga a prévia sem apagar o consentimento já dado.</summary>
    public bool Disable() => _store.WriteInt(PreviewEnabledValue, 0);

    /// <summary>Escolhe a descoberta de produção (DNS-SD) em vez do broadcast da prévia.</summary>
    public bool SetUseDnsSd(bool enabled) => _store.WriteInt(UseDnsSdValue, enabled ? 1 : 0);

    /// <summary>Liga/desliga o recebimento automático de arquivos dos pares pinados.</summary>
    public bool SetAutoReceiveFiles(bool enabled) => _store.WriteInt(AutoReceiveFilesValue, enabled ? 1 : 0);

    /// <summary>Liga/desliga o clipboard do Connect (desligado por padrão).</summary>
    public bool SetClipboardEnabled(bool enabled) => _store.WriteInt(ClipboardEnabledValue, enabled ? 1 : 0);

    /// <summary>Liga/desliga o controle remoto desta máquina (desligado por padrão).</summary>
    public bool SetInputEnabled(bool enabled) => _store.WriteInt(InputEnabledValue, enabled ? 1 : 0);

    public bool SetRemoteCaptureEdge(ScreenEdge edge) =>
        (edge is ScreenEdge.Left or ScreenEdge.Right) && _store.WriteInt(RemoteCaptureEdgeValue, (int)edge);

    /// <summary>Resumo legível para log/diagnóstico.</summary>
    public string Describe() =>
        $"prévia {(PreviewEnabled ? "ligada" : "desligada")}, consentimento v{ConsentVersion}"
        + $" (corrente v{CurrentConsentVersion}), descoberta {(UseDnsSd ? "DNS-SD" : "broadcast")} em {Target}";

    /// <summary>Apaga a chave inteira (testes e "esqueça este dispositivo").</summary>
    public bool Reset() => _store.DeleteKey();
}
