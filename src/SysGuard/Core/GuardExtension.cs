namespace SysGuard;

/// <summary>
/// Extensão "Dynamic Island Guard" (tools/browser-extension): troca a conta bloqueada no X e bloqueia
/// conteúdo adulto. Vai para <see cref="BrowserPolicies.Desired"/> como <c>ExtensionInstallForcelist</c>:
/// o navegador instala sozinho e não deixa desativar nem remover; o serviço reaplica se a chave sumir.
/// <para>
/// Em Windows fora de domínio, Edge e Chrome só instalam à força extensões publicadas nas lojas, por isso
/// os IDs são os da Edge Add-ons e da Chrome Web Store (publicação não listada). ID vazio = loja ainda
/// não publicada: nada é gravado para aquele navegador.
/// </para>
/// Junto vão as políticas que fecham as saídas por onde a extensão não roda: janela anônima/InPrivate,
/// modo convidado e criação de perfil novo; e o bloqueio da página de extensões do Edge.
/// </summary>
internal static class GuardExtension
{
    /// <summary>ID da extensão na Microsoft Edge Add-ons (32 letras a–p). Preencher após publicar.</summary>
    public const string EdgeId = "";

    /// <summary>ID da extensão na Chrome Web Store (32 letras a–p). Preencher após publicar.</summary>
    public const string ChromeId = "";

    public const string EdgeUpdateUrl = "https://edge.microsoft.com/extensionwebstorebase/v1/crx";
    public const string ChromeUpdateUrl = "https://clients2.google.com/service/update2/crx";

    /// <summary>Nome do valor na lista do forcelist. O Chromium lê a lista a partir de "1" sem buracos.</summary>
    public const string ForcelistSlot = "1";

    private const string Chrome = @"SOFTWARE\Policies\Google\Chrome";
    private const string Edge = @"SOFTWARE\Policies\Microsoft\Edge";

    public static IReadOnlyList<PolicyEntry> Policies(string edgeId, string chromeId)
    {
        var entries = new List<PolicyEntry>
        {
            // 1 = janela anônima/InPrivate indisponível (extensões não rodam nela por padrão).
            new(Chrome, "IncognitoModeAvailability", PolicyValueKind.Dword, DwordValue: 1),
            new(Edge, "InPrivateModeAvailability", PolicyValueKind.Dword, DwordValue: 1),
            // Convidado e perfil novo abririam o navegador sem a conta/extensões do perfil atual.
            new(Chrome, "BrowserGuestModeEnabled", PolicyValueKind.Dword, DwordValue: 0),
            new(Edge, "BrowserGuestModeEnabled", PolicyValueKind.Dword, DwordValue: 0),
            new(Chrome, "BrowserAddPersonEnabled", PolicyValueKind.Dword, DwordValue: 0),
            new(Edge, "BrowserAddPersonEnabled", PolicyValueKind.Dword, DwordValue: 0),
            // Página de extensões do Edge bloqueada: é por ela que a extensão é desativada ou removida (e onde o
            // modo de desenvolvedor, de que a cópia sem pacote depende, é desligado). O Edge aceita os dois nomes.
            new(Edge + @"\URLBlocklist", "1", PolicyValueKind.String, "edge://extensions"),
            new(Edge + @"\URLBlocklist", "2", PolicyValueKind.String, "chrome://extensions"),
        };

        if (IsValidId(edgeId))
            entries.Add(new(Edge + @"\ExtensionInstallForcelist", ForcelistSlot, PolicyValueKind.String, edgeId + ";" + EdgeUpdateUrl));
        if (IsValidId(chromeId))
            entries.Add(new(Chrome + @"\ExtensionInstallForcelist", ForcelistSlot, PolicyValueKind.String, chromeId + ";" + ChromeUpdateUrl));
        return entries;
    }

    /// <summary>IDs do Chromium: 32 caracteres de 'a' a 'p'.</summary>
    public static bool IsValidId(string? id) =>
        id is { Length: 32 } && id.All(c => c is >= 'a' and <= 'p');
}
