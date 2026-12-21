using System.IO.Compression;
using System.Text.Json;
using Island.Core.Models;

namespace Island.Windows.Updates;

/// <summary>Pure rules for the update check: tag and version parsing, asset choice, and which download addresses are trusted.</summary>
internal static class UpdateRules
{
    /// <summary>"v0.2.0" or "0.2.0" becomes a four-part version. Pre-release tags and anything else are rejected.</summary>
    public static bool TryParseTag(string? tag, out Version version)
    {
        version = new Version(0, 0, 0, 0);
        if (string.IsNullOrWhiteSpace(tag)) return false;

        string text = tag.Trim();
        if (text[0] is 'v' or 'V') text = text[1..];
        if (!Version.TryParse(text, out Version? parsed)) return false;

        version = Normalize(parsed);
        return true;
    }

    /// <summary>Missing parts count as zero, so "0.2" and "0.2.0.0" compare equal.</summary>
    public static Version Normalize(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0), Math.Max(v.Revision, 0));

    /// <summary>"owner/name" made of GitHub's characters only, so it can go into the API path unchanged.</summary>
    public static bool IsValidRepository(string? repository)
    {
        if (string.IsNullOrEmpty(repository)) return false;

        string[] parts = repository.Split('/');
        return parts.Length == 2 && parts.All(IsRepositorySegment);
    }

    private static bool IsRepositorySegment(string part) =>
        part is not ("." or "..") && part.Length is >= 1 and <= 100 &&
        part.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    /// <summary>HTTPS on github.com or its download host only. Anything else is refused before a byte is fetched.</summary>
    public static bool IsTrustedDownload(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps && uri.IsDefaultPort &&
        (uri.Host == "github.com" || uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase));

    public static bool IsTrustedDownload(Uri uri, string repository) =>
        IsValidRepository(repository) && IsTrustedDownload(uri) && string.IsNullOrEmpty(uri.UserInfo) &&
        uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
        uri.AbsolutePath.StartsWith("/" + repository + "/releases/download/", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reads a GitHub "latest release" payload. Returns the update when the release is newer than <paramref name="current"/>
    /// and its .zip asset has a trusted address; otherwise null. Throws <see cref="JsonException"/> on invalid JSON.
    /// </summary>
    public static UpdateInfo? Evaluate(string json, Version current, string? repository = null)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;

        string? tag = ReadString(root, "tag_name");
        if (!TryParseTag(tag, out Version version)) return null;
        if (version.CompareTo(Normalize(current)) <= 0) return null;

        Uri? download = FindPackageAsset(root);
        if (download is null || (repository is not null && !IsTrustedDownload(download, repository))) return null;
        string? digest = null;
        foreach (JsonElement asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object || ReadString(asset, "browser_download_url") != download.OriginalString) continue;
            string? raw = ReadString(asset, "digest");
            // Fail closed: an update without a GitHub SHA-256 digest is not offered for install.
            if (raw is null || !raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) || raw.Length != 71 ||
                !raw[7..].All(Uri.IsHexDigit)) return null;
            digest = raw[7..];
            break;
        }
        if (digest is null) return null;
        return new UpdateInfo(version, tag!.Trim(), download, digest);
    }

    /// <summary>True for a 64-character hexadecimal SHA-256 digest.</summary>
    public static bool IsValidSha256(string? value) =>
        value is { Length: 64 } && value.All(Uri.IsHexDigit);

    /// <summary>The first asset whose name ends in .zip. Null when there is none, or when its address is not trusted.</summary>
    public static Uri? FindPackageAsset(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out JsonElement assets) || assets.ValueKind != JsonValueKind.Array) return null;

        foreach (JsonElement asset in assets.EnumerateArray())
        {
            if (asset.ValueKind != JsonValueKind.Object) continue;

            string? name = ReadString(asset, "name");
            if (name is null || !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) continue;

            string? url = ReadString(asset, "browser_download_url");
            return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && IsTrustedDownload(uri) ? uri : null;
        }

        return null;
    }

    /// <summary>The package is a ZIP file, so it must start with the local file header signature "PK\x03\x04".</summary>
    public static bool LooksLikeZip(string path)
    {
        using FileStream stream = File.OpenRead(path);
        Span<byte> head = stackalloc byte[4];
        return stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == 4 &&
               head[0] == 'P' && head[1] == 'K' && head[2] == 3 && head[3] == 4;
    }

    /// <summary>A PowerShell single-quoted literal: the only character needing an escape is the quote itself, doubled.</summary>
    public static string Quote(string value) => "'" + value.Replace("'", "''") + "'";

    /// <summary>Maximum number of entries accepted in an update package (zip-bomb guard).</summary>
    internal const int MaxZipEntries = 4096;

    /// <summary>Maximum total uncompressed bytes accepted when extracting an update package (zip-bomb guard).</summary>
    internal const long MaxExtractedBytes = 1L * 1024 * 1024 * 1024;

    /// <summary>
    /// Unpacks an update package into <paramref name="folder"/> with bounds: at most <paramref name="maxEntries"/>
    /// entries and <paramref name="maxUncompressedBytes"/> total uncompressed bytes. Entries with absolute paths,
    /// drive/stream separators, ".." segments or any path crossing an existing reparse point (junction/symlink) are
    /// rejected before anything is written; the uncompressed byte count is enforced while copying, not just from the
    /// archive's declared sizes.
    /// </summary>
    public static void ExtractPackage(string package, string folder, int maxEntries = MaxZipEntries,
        long maxUncompressedBytes = MaxExtractedBytes)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEntries, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxUncompressedBytes, 1L);

        string root = Path.GetFullPath(folder);
        if (IsReparsePoint(root)) throw new InvalidDataException("The update folder is a reparse point.");
        Directory.CreateDirectory(root);

        using ZipArchive archive = ZipFile.OpenRead(package);
        IReadOnlyList<ZipArchiveEntry> entries = archive.Entries;
        if (entries.Count > maxEntries)
            throw new InvalidDataException($"The update package has more than {maxEntries} entries.");

        // Validate every entry before writing the first file, so a malicious entry cannot leave a partial install.
        long declaredBytes = 0;
        foreach (ZipArchiveEntry entry in entries)
        {
            if (!TryGetSafeTarget(root, entry.FullName, out string target))
                throw new InvalidDataException($"The update package contains an unsafe path: '{entry.FullName}'.");
            if (TraversesReparsePoint(root, target))
                throw new InvalidDataException($"The update package path crosses a reparse point: '{entry.FullName}'.");
            if (entry.Length < 0 || entry.Length > maxUncompressedBytes - declaredBytes)
                throw new InvalidDataException($"The update package expands past {maxUncompressedBytes} bytes.");
            declaredBytes += entry.Length;
        }

        long totalBytes = 0;
        byte[] buffer = new byte[81920];
        foreach (ZipArchiveEntry entry in entries)
        {
            TryGetSafeTarget(root, entry.FullName, out string target);
            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            string? parent = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            using Stream input = entry.Open();
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            int read;
            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalBytes += read;
                if (totalBytes > maxUncompressedBytes)
                    throw new InvalidDataException($"The update package expands past {maxUncompressedBytes} bytes.");
                output.Write(buffer, 0, read);
            }
        }
    }

    /// <summary>Maps an entry name to a path strictly inside <paramref name="root"/>, rejecting traversal and absolute names.</summary>
    internal static bool TryGetSafeTarget(string root, string entryName, out string target)
    {
        target = string.Empty;
        if (string.IsNullOrEmpty(entryName) || entryName.Contains('\0')) return false;

        string normalized = entryName.Replace('\\', '/');
        if (normalized.StartsWith('/') || Path.IsPathRooted(entryName) || normalized.Contains(':')) return false;

        string[] segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return false;
        foreach (string segment in segments)
        {
            if (segment is "." or "..") return false;
        }

        string fullRoot = Path.GetFullPath(root);
        string full = fullRoot;
        foreach (string segment in segments) full = Path.Combine(full, segment);
        full = Path.GetFullPath(full);

        string prefix = Path.TrimEndingDirectorySeparator(fullRoot) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        target = full;
        return true;
    }

    private static bool TraversesReparsePoint(string root, string target)
    {
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string relative = Path.GetRelativePath(fullRoot, Path.GetFullPath(target));
        if (relative is "." or "") return IsReparsePoint(fullRoot);
        if (relative.StartsWith("..", StringComparison.Ordinal)) return true;
        if (IsReparsePoint(fullRoot)) return true;

        string current = fullRoot;
        foreach (string segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (IsReparsePoint(current)) return true;
        }
        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;   // The path does not exist yet: nothing to traverse.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;    // Cannot prove it is safe.
        }
    }

    /// <summary>Seconds the script waits for the new version to confirm its startup before restoring the previous one.</summary>
    public const int ConfirmTimeoutSeconds = 120;

    /// <summary>Robocopy flags shared by the backup, install and rollback mirror operations.</summary>
    internal const string RobocopyFlags = "/R:10 /W:1 /NFL /NDL /NJH /NJS /NP";

    /// <summary>Mirror the release while keeping the user's <c>tools</c> folder (ffmpeg.exe lives there).</summary>
    internal const string InstallMirrorOptions = "/MIR /XD tools";

    /// <summary>
    /// The script that finishes an update after the app exited, as a recoverable transaction:
    /// <list type="number">
    /// <item>Waits for the old process. An instance that hung while closing (a WPF shutdown deadlock) would keep its files
    /// locked forever, so every instance still running from the install folder is stopped.</item>
    /// <item>Mirrors the install folder to <paramref name="backupDir"/>. If that fails nothing is touched.</item>
    /// <item>Mirrors the new files onto the install folder, so files a release dropped are removed (except the user's
    /// <c>tools</c> folder). If that fails the backup is restored.</item>
    /// <item>Starts the new version and waits up to <see cref="ConfirmTimeoutSeconds"/> for it to confirm its startup through
    /// <see cref="UpdateHandshake"/>. If it closes or stays silent, it is stopped, the backup restored and the previous
    /// version started.</item>
    /// </list>
    /// The app is reopened in every path, so an update never leaves it closed. A rollback or a skipped install is written
    /// to the handshake's result file for the next start to report.
    /// </summary>
    public static string BuildUpdateScript(int processId, string sourceDir, string installDir, string exePath, string logPath,
        string backupDir, UpdateHandshake handshake, Version version, string tag, int confirmTimeoutSeconds = ConfirmTimeoutSeconds)
    {
        string exe = Quote(exePath);
        string install = Quote(installDir);
        string backup = Quote(backupDir);
        string expected = Quote(Normalize(version).ToString());
        string stopInstances =
            $"Get-Process -Name {Quote(Path.GetFileNameWithoutExtension(exePath))} -ErrorAction SilentlyContinue | Where-Object {{ $_.Path -eq {exe} }} | Stop-Process -Force -ErrorAction SilentlyContinue";
        const string robocopyFlags = RobocopyFlags + " | Out-Null";

        return string.Join("\r\n",
            "$ErrorActionPreference = 'Stop'",
            $"function Log($m) {{ Add-Content -LiteralPath {Quote(logPath)} -Value ((Get-Date -Format o) + ' ' + $m) }}",
            $"function Result($kind, $why) {{ New-Item -ItemType Directory -Force -Path {Quote(handshake.Directory)} | Out-Null; Set-Content -LiteralPath {Quote(handshake.ResultPath)} -Value ($kind + '|' + {Quote(tag)} + '|' + $why) }}",
            "function Restore($why) {",
            $"  {stopInstances}",
            "  Start-Sleep -Milliseconds 500",
            $"  robocopy {backup} {install} /MIR {robocopyFlags}",
            "  if ($LASTEXITCODE -ge 8) { Log ('rollback failed with code ' + $LASTEXITCODE) } else { Log 'rolled back' }",
            $"  Result '{UpdateHandshake.RolledBack}' $why",
            "}",
            "$backedUp = $false",
            "$installed = $false",
            "$reason = ''",
            "try {",
            $"  Wait-Process -Id {processId} -Timeout 20 -ErrorAction SilentlyContinue",
            $"  {stopInstances}",
            "  Start-Sleep -Milliseconds 500",
            $"  robocopy {install} {backup} /MIR {robocopyFlags}",
            "  if ($LASTEXITCODE -ge 8) { throw ('backup failed with code ' + $LASTEXITCODE) }",
            "  $backedUp = $true",
            // /MIR so a DLL dropped from a release does not linger (the app folder is searched first for DLLs). The
            // "tools" folder is where the user drops ffmpeg.exe (FileTools.Find); /XD keeps it from being purged.
            $"  robocopy {Quote(sourceDir)} {install} {InstallMirrorOptions} {robocopyFlags}",
            "  if ($LASTEXITCODE -ge 8) { throw ('robocopy failed with code ' + $LASTEXITCODE) }",
            "  $installed = $true",
            "  Log 'installed'",
            "} catch { $reason = $_.Exception.Message; Log $reason }",
            "if (-not $installed) {",
            $"  try {{ if ($backedUp) {{ Restore $reason }} else {{ Result '{UpdateHandshake.Failed}' $reason }} }} catch {{ Log ('restore: ' + $_.Exception.Message) }}",
            "}",
            // Refresh único do serviço SysGuard em instalação LEGADA (sem component.dat), antes do relaunch e em
            // try/catch próprio: falha aqui jamais pode impedir o relaunch. Installs novos já nascem com
            // component.dat; bumps futuros do componente são aplicados silenciosamente pelo host na subida
            // seguinte (uma vez, via marcador) — este bloco existe só para carimbar o legado uma vez.
            "if ($installed) {",
            "try {",
            "  if (Get-Service -Name 'SysGuardSvc' -ErrorAction SilentlyContinue) {",
            "    $comp = Join-Path $env:ProgramData 'SysGuard\\component.dat'",
            "    if (-not (Test-Path -LiteralPath $comp)) {",
            $"      $sg = Start-Process -FilePath {exe} -ArgumentList '--setup','--silent' -Verb RunAs -Wait -PassThru",
            "      Log ('sysguard refresh exit ' + $sg.ExitCode)",
            "    }",
            "  }",
            "} catch { Log ('sysguard refresh: ' + $_.Exception.Message) }",
            "}",
            "try {",
            $"  Remove-Item -LiteralPath {Quote(handshake.PendingPath)},{Quote(handshake.ConfirmedPath)} -Force -ErrorAction SilentlyContinue",
            "  if ($installed) {",
            $"    New-Item -ItemType Directory -Force -Path {Quote(handshake.Directory)} | Out-Null",
            $"    Set-Content -LiteralPath {Quote(handshake.PendingPath)} -Value {expected}",
            "  }",
            $"  $app = Start-Process -FilePath {exe} -PassThru",
            "  Log 'relaunched'",
            "  if ($installed) {",
            $"    $deadline = (Get-Date).AddSeconds({confirmTimeoutSeconds})",
            "    $confirmed = $false",
            "    while ((Get-Date) -lt $deadline) {",
            $"      if ((Test-Path -LiteralPath {Quote(handshake.ConfirmedPath)}) -and ((Get-Content -LiteralPath {Quote(handshake.ConfirmedPath)} -Raw).Trim() -eq {expected})) {{ $confirmed = $true; break }}",
            "      if ($app.HasExited) { break }",
            "      Start-Sleep -Milliseconds 500",
            "    }",
            "    if ($confirmed) {",
            "      Log 'confirmed'",
            $"      Remove-Item -LiteralPath {Quote(handshake.ConfirmedPath)} -Force -ErrorAction SilentlyContinue",
            $"      Remove-Item -LiteralPath {backup} -Recurse -Force -ErrorAction SilentlyContinue",
            "    } else {",
            $"      if ($app.HasExited) {{ $why = 'the new version closed during startup (exit ' + $app.ExitCode + ')' }} else {{ $why = 'the new version did not confirm its startup in {confirmTimeoutSeconds} s' }}",
            "      Log $why",
            $"      Remove-Item -LiteralPath {Quote(handshake.PendingPath)} -Force -ErrorAction SilentlyContinue",
            "      Restore $why",
            $"      Start-Process -FilePath {exe}",
            "      Log 'relaunched previous version'",
            "    }",
            "  }",
            "} catch { Log $_.Exception.Message }",
            "");
    }

    private static string? ReadString(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
