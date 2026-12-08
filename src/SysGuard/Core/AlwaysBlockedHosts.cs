namespace SysGuard;

/// <summary>
/// Sites bloqueados o tempo todo, além do filtro adulto. Hoje é o X/Twitter, que o dono da máquina
/// pediu para manter fora do ar também fora das sessões do Pomodoro Angry. Fica num bloco próprio
/// dentro do bloco gerenciado do SysGuard (marcadores só para diagnóstico): sai junto com a proteção
/// ao desativar/desinstalar, como as outras camadas.
/// <para>
/// Para liberar o X sem mexer na proteção adulta, use o menu da bandeja → "Desativar proteção…"
/// (com senha) — vale até o próximo reinício.
/// </para>
/// </summary>
internal static class AlwaysBlockedHosts
{
    public const string BeginMarker = "# >>> SysGuard distraction block (always on) >>>";
    public const string EndMarker = "# <<< SysGuard distraction block <<<";

    /// <summary>X/Twitter com as variantes usadas por redirecionamento e pelo site móvel.</summary>
    public static IReadOnlyList<string> Domains { get; } =
    [
        "x.com", "www.x.com", "mobile.x.com",
        "twitter.com", "www.twitter.com", "mobile.twitter.com",
    ];

    /// <summary>Linhas completas do bloco (marcadores + IPv4/IPv6 por domínio).</summary>
    public static IReadOnlyList<string> BuildHostsSection()
    {
        var lines = new List<string>(Domains.Count * 2 + 2) { BeginMarker };
        foreach (var domain in Domains)
        {
            lines.Add("0.0.0.0 " + domain);
            lines.Add(":: " + domain);
        }

        lines.Add(EndMarker);
        return lines;
    }
}
