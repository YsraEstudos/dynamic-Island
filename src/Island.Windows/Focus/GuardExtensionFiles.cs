using System.Reflection;

namespace Island.Windows.Focus;

/// <summary>
/// The app's own copy of the blocking extension (tools/browser-extension/extension, embedded at build time), kept in
/// %LocalAppData%\DynamicIsland\guard-extension. The browsers load it from there ("Load unpacked"); every check
/// rewrites a file that was deleted or edited, so the folder always holds the shipped version.
/// </summary>
public sealed class GuardExtensionFiles
{
    private const string ResourcePrefix = "GuardExtension/";

    /// <summary>
    /// IDs of the store builds (Edge Add-ons / Chrome Web Store), once published. Keep in sync with
    /// src/SysGuard/Core/GuardExtension.cs. An installed store build counts like the unpacked copy.
    /// </summary>
    public static readonly IReadOnlyCollection<string> StoreIds = [];

    private readonly Assembly _source;

    public GuardExtensionFiles(string directory, Assembly? source = null)
    {
        Directory = Path.GetFullPath(directory);
        _source = source ?? typeof(GuardExtensionFiles).Assembly;
    }

    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "guard-extension");

    public string Directory { get; }

    /// <summary>Embedded file names, relative to the extension root, with forward slashes.</summary>
    public IReadOnlyList<string> Files =>
        _source.GetManifestResourceNames()
            .Where(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal))
            .Select(name => name[ResourcePrefix.Length..].Replace('\\', '/'))
            .ToArray();

    /// <summary>Writes every embedded file that is missing or different. Returns how many files were (re)written.</summary>
    public int Repair()
    {
        int written = 0;
        foreach (string name in _source.GetManifestResourceNames())
        {
            if (!name.StartsWith(ResourcePrefix, StringComparison.Ordinal)) continue;
            string relative = name[ResourcePrefix.Length..].Replace('\\', '/');
            string target = Path.GetFullPath(Path.Combine(Directory, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!target.StartsWith(Directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;

            byte[] expected = ReadResource(name);
            if (File.Exists(target) && File.ReadAllBytes(target).AsSpan().SequenceEqual(expected)) continue;

            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.WriteAllBytes(target, expected);
            written++;
        }

        return written;
    }

    /// <summary>True when a browser's recorded extension path is this folder.</summary>
    public bool IsGuardPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            string full = Path.GetFullPath(path.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            return string.Equals(full, Directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }

    private byte[] ReadResource(string name)
    {
        using Stream stream = _source.GetManifestResourceStream(name)!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }
}
