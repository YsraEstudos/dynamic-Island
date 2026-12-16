using System.Text.RegularExpressions;

namespace Island.Core.Pomodoro;

/// <summary>
/// A site the angry focus guard blocks, recognised by the window titles a browser shows for it. Adult sites
/// (<see cref="IsAdult"/>) stay blocked through the breaks. Sites flagged <see cref="IsReleasedOnBreak"/> are
/// released only in the final minute of a running break.
/// </summary>
public sealed record BlockedSite(string Name, IReadOnlyList<Regex> TitlePatterns, bool IsAdult = false,
    bool IsReleasedOnBreak = false);

/// <summary>
/// What the guards know about a window before matching its title: process, native class and (when readable)
/// the executable metadata that tells a renamed Chromium browser from an Electron/WebView2 app sharing its class.
/// </summary>
public sealed record BrowserWindowIdentity(string? ProcessName, string? WindowClass,
    string? FileDescription = null, string? ProductName = null, string? CompanyName = null);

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

    // Standalone browsers are recognized by process name. Embedded Chromium hosts (msedgewebview2, steamwebhelper,
    // Electron apps such as VS Code/Discord/OpenCode) are never browsers: a title that mentions Reddit or YouTube
    // inside them must not minimize the whole app. This is not a network block.
    private static readonly HashSet<string> BrowserProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "chrome", "msedge", "firefox", "brave", "opera", "opera_gx", "vivaldi", "arc", "chromium",
        "iexplore", "zen", "librewolf", "waterfox", "thorium",
    };

    private static readonly HashSet<string> EmbeddedProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedgewebview2", "steamwebhelper", "electron",
    };

    // Gecko/IE classes are not shared with Electron/WebView2, so they still identify a renamed portable browser.
    private static readonly HashSet<string> GeckoAndIeWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "MozillaWindowClass", "MozillaUIWindowClass", "IEFrame",
    };

    // Non-browser apps that use a Gecko class (mail client) must not be mistaken for a browser.
    private static readonly HashSet<string> NonBrowserGeckoProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "thunderbird",
    };

    // Chromium/Electron/WebView2 all share these classes; the process metadata decides who is a browser.
    private static readonly HashSet<string> ChromiumWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Chrome_WidgetWin_1", "Chrome_WidgetWin_0",
    };

    // Installed browser brands as they appear in FileDescription/ProductName/CompanyName (also on renamed copies).
    private static readonly Regex BrowserExecutablePattern = new(
        @"\b(?:chrome|chromium|microsoft edge|msedge|brave|opera|vivaldi|firefox|librewolf|waterfox|zen browser|thorium|internet explorer)\b",
        Options, TimeSpan.FromMilliseconds(MatchTimeoutMs));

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
        string? name = NormalizeProcessName(processName);
        return name is not null && BrowserProcesses.Contains(name);
    }

    /// <summary>
    /// True when the window belongs to a standalone browser. A process allowlist catches the common browsers; a
    /// renamed Gecko/IE portable browser is still caught by its native class. Chromium's classes are shared with
    /// Electron/WebView2, so for an unknown process name those require browser brand metadata (FileDescription,
    /// ProductName or CompanyName); Electron/WebView2/Steam processes are always rejected. If the process lookup
    /// failed, the class alone keeps the old fallback so an elevated browser is still caught.
    /// </summary>
    public static bool IsBrowserWindow(BrowserWindowIdentity window)
    {
        if (IsBrowserProcess(window.ProcessName)) return true;

        string? windowClass = window.WindowClass?.Trim();
        if (string.IsNullOrEmpty(windowClass)) return false;

        string? process = NormalizeProcessName(window.ProcessName);
        if (process is not null && EmbeddedProcesses.Contains(process)) return false;

        if (GeckoAndIeWindowClasses.Contains(windowClass))
            return process is null || !NonBrowserGeckoProcesses.Contains(process);

        if (!ChromiumWindowClasses.Contains(windowClass)) return false;
        // Process lookup failed (e.g. an elevated browser): keep the class fallback.
        if (process is null) return true;
        return LooksLikeBrowserExecutable(window);
    }

    /// <summary>Convenience overload for a window described only by its process name and native class.</summary>
    public static bool IsBrowserWindow(string? processName, string? windowClass) =>
        IsBrowserWindow(new BrowserWindowIdentity(processName, windowClass));

    private static bool LooksLikeBrowserExecutable(BrowserWindowIdentity window)
    {
        string metadata = string.Join(' ', window.FileDescription, window.ProductName, window.CompanyName).Trim();
        if (metadata.Length == 0) return false;
        return IsMatch(BrowserExecutablePattern, metadata);
    }

    private static string? NormalizeProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        string name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        return name;
    }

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
