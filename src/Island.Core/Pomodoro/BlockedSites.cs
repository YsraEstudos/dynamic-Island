using System.Text.RegularExpressions;

namespace Island.Core.Pomodoro;

/// <summary>
/// A site the angry focus guard blocks, recognised by the window titles a browser shows for it. Adult sites
/// (<see cref="IsAdult"/>) stay blocked through the breaks. Sites flagged <see cref="IsReleasedOnBreak"/> are
/// released only in the final minute of a running break.
/// </summary>
public sealed record BlockedSite(string Name, IReadOnlyList<Regex> TitlePatterns, bool IsAdult = false,
    bool IsReleasedOnBreak = false);

/// <summary>Sites and adult content blocked during angry focus, matched by window title, and the browser processes that can show them.</summary>
public static class BlockedSites
{
    // Window titles can be arbitrary text; a timeout turns a pathological title into "no match" instead of a stall.
    private const int MatchTimeoutMs = 100;
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled;

    /// <summary>Internal name of the adult category. Never shown: <see cref="DisplayName"/> replaces it in the UI.</summary>
    private const string AdultSiteName = "Conteúdo adulto";

    private static readonly BlockedSite[] Sites =
    {
        new BlockedSite("YouTube", new[]
        {
            Pattern(@"\bYouTube\b"),
        }),
        new BlockedSite("Twitter/X", new[]
        {
            Pattern(@"\bTwitter\b"),
            // Every X page title ends with "/ X", and tweet titles use "Name on X: ...". The browser decoration
            // after "/ X" varies by browser and language (" - Google Chrome", " and 10 more pages - Edge", ...),
            // so only the token boundary after "/ X" is checked.
            Pattern(@"(?:^|\s)/ X(?=\s|$)"),
            Pattern(@"\bon X:"),
        }, IsReleasedOnBreak: true),
        new BlockedSite("Instagram", new[]
        {
            Pattern(@"\bInstagram\b"),
        }, IsReleasedOnBreak: true),
        new BlockedSite("Reddit", new[]
        {
            Pattern(@"\bReddit\b"),
            Pattern(@"(?:^|[\s(])r/[A-Za-z0-9_]+"),
        }),
        // Adult sites and searches, matched by page-title keywords and site names. Heuristic: it misses pages with
        // neutral titles and can flag unrelated text that uses one of these words.
        new BlockedSite(AdultSiteName, new[]
        {
            Pattern(@"\bporn\w*"),
            Pattern(@"\b(?:xxx|hentai|nsfw|nudes|onlyfans|putaria|safad[ao]s?)\b"),
            Pattern(@"\bsex ?cams?\b"),
            Pattern(@"\bcam ?girls?\b"),
            Pattern(@"\bsex videos?\b"),
            Pattern(@"\bv[íi]deos? (?:de )?sexo\b"),
            Pattern(@"\bsexo (?:explícito|amador|grátis|gratis)\b"),
            Pattern(@"\badult ?friend ?finder\b"),
            Pattern(@"\b(?:xvideos|xnxx|xhamster|redtube|youporn|tube8|spankbang|eporner|chaturbate|stripchat|bongacams|camsoda|livejasmine|brazzers|bangbros|realitykings|naughtyamerica|motherless|tnaflix|thumbzilla|beeg|rule34|e-hentai|nhentai|hanime|fapello|erome|redgifs|tubegalore|sunporno|hqporner|fansly|manyvids)\b"),
        }, IsAdult: true),
    };

    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "chromium",
        "iexplore", "zen", "librewolf", "waterfox", "thorium",
        // Embedded browsers (PC-05): WebView2 and Steam's CEF. They are tagged for review, never blocked as a whole:
        // a title match on a blocked site is still required.
        "msedgewebview2", "steamwebhelper", "electron",
    };

    /// <summary>
    /// Native window classes of browsers, checked in addition to the process name so a portable/renamed browser is still
    /// recognized (PC-04). Chromium-based browsers, Electron apps and WebView2 share <c>Chrome_WidgetWin_1</c>, which is
    /// why the match alone never blocks: the window title must still name a blocked site.
    /// </summary>
    private static readonly HashSet<string> BrowserWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Chrome_WidgetWin_1",
        "Chrome_WidgetWin_0",
        "MozillaWindowClass",
        "IEFrame",
        "MozillaUIWindowClass",
    };

    public static IReadOnlyList<BlockedSite> Default { get; } = Sites;

    /// <summary>
    /// Label shown to the user for a matched site. The adult category gets a neutral label, so the island never
    /// names that content in a notice, tooltip or settings text. Read as a subject: the notice appends "bloqueado".
    /// </summary>
    public static string DisplayName(string? siteName) =>
        string.IsNullOrEmpty(siteName) ? string.Empty : siteName == AdultSiteName ? "Site" : siteName;

    /// <summary>The first site with a title pattern matching <paramref name="windowTitle"/>, or null.</summary>
    public static BlockedSite? Find(string? windowTitle) => Find(windowTitle, filter: null);

    /// <summary>
    /// The first site accepted by <paramref name="filter"/> whose title pattern matches
    /// <paramref name="windowTitle"/>, or null. A null filter considers every site.
    /// </summary>
    public static BlockedSite? Find(string? windowTitle, Func<BlockedSite, bool>? filter)
    {
        if (string.IsNullOrWhiteSpace(windowTitle)) return null;

        foreach (var site in Sites)
        {
            if (filter is not null && !filter(site)) continue;
            foreach (var pattern in site.TitlePatterns)
            {
                if (IsMatch(pattern, windowTitle)) return site;
            }
        }

        return null;
    }

    /// <summary>
    /// The first site with a title pattern matching <paramref name="windowTitle"/>, or null. With
    /// <paramref name="adultOnly"/> only adult sites are considered.
    /// </summary>
    public static BlockedSite? Find(string? windowTitle, bool adultOnly) =>
        Find(windowTitle, adultOnly ? site => site.IsAdult : null);

    /// <summary>Name of the first site with a title pattern matching <paramref name="windowTitle"/>, or null.</summary>
    public static string? Match(string? windowTitle) => Find(windowTitle)?.Name;

    /// <summary>
    /// Name of the first site with a title pattern matching <paramref name="windowTitle"/>, or null. With
    /// <paramref name="adultOnly"/> only adult sites are considered.
    /// </summary>
    public static string? Match(string? windowTitle, bool adultOnly) => Find(windowTitle, adultOnly)?.Name;

    /// <summary>True for a browser's process name, with or without a ".exe" suffix, in any letter case.</summary>
    public static bool IsBrowserProcess(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;

        var name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return BrowserProcesses.Contains(name);
    }

    /// <summary>
    /// True for a window class used by browsers (Chromium/Electron/WebView2, Gecko, IE). The class survives renaming a
    /// portable browser's executable, which is the cheap bypass of a process-name allowlist. A class match alone is
    /// weak (many apps embed Chromium), so callers always require the title to name a blocked site too.
    /// </summary>
    public static bool IsBrowserWindowClass(string? className)
    {
        if (string.IsNullOrWhiteSpace(className)) return false;
        return BrowserWindowClasses.Contains(className.Trim());
    }

    /// <summary>True when either the process name or the window class identifies a browser window.</summary>
    public static bool IsBrowserWindow(string? processName, string? windowClass) =>
        IsBrowserProcess(processName) || IsBrowserWindowClass(windowClass);

    private static Regex Pattern(string pattern) =>
        new(pattern, Options, TimeSpan.FromMilliseconds(MatchTimeoutMs));

    private static bool IsMatch(Regex pattern, string text)
    {
        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }
}
