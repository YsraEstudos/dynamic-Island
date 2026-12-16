using System.Collections.Concurrent;
using System.Diagnostics;

namespace Island.Windows.Focus;

/// <summary>
/// Reads and caches the executable version strings used to tell a renamed Chromium browser (Chrome/Edge/Brave/...)
/// from an Electron/WebView2 app that shares <c>Chrome_WidgetWin_1</c>. Reading the version resource touches disk,
/// so it is cached by image path; failures degrade to no metadata and the guard fails closed.
/// </summary>
internal static class BrowserExecutableMetadata
{
    private static readonly ConcurrentDictionary<string, BrowserExecutableInfo> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static BrowserExecutableInfo Read(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath)) return BrowserExecutableInfo.Empty;

        return Cache.GetOrAdd(imagePath, static path =>
        {
            try
            {
                FileVersionInfo info = FileVersionInfo.GetVersionInfo(path);
                return new BrowserExecutableInfo(info.FileDescription, info.ProductName, info.CompanyName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                           or System.ComponentModel.Win32Exception)
            {
                return BrowserExecutableInfo.Empty;
            }
        });
    }
}

internal readonly record struct BrowserExecutableInfo(string? FileDescription, string? ProductName, string? CompanyName)
{
    public static BrowserExecutableInfo Empty => new(null, null, null);
}
