using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Island.Core.Abstractions;
using Island.Core.Models;
using Microsoft.Extensions.Logging;

namespace Island.Windows.Updates;

/// <summary>
/// Looks for a newer release of the app on GitHub and installs its .zip. The check runs shortly after startup and then
/// every six hours; the result is cached in <see cref="Available"/> so the context menu reads it without I/O.
/// Install downloads the zip to %LocalAppData%\DynamicIsland\updates and unpacks it; the caller then exits the app and a
/// hidden PowerShell backs up the install folder, copies the new files over it and starts the app again, restoring the
/// backup if the copy fails or the new version does not confirm its startup (see <see cref="UpdateRules.BuildUpdateScript"/>
/// and <see cref="UpdateHandshake"/>). Only trusted GitHub addresses are downloaded from.
/// </summary>
public sealed class GitHubUpdateService : IUpdateService, IDisposable
{
    public static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);

    /// <summary>Largest update package accepted from the download; a larger asset is discarded before it fills the disk.</summary>
    public static readonly long MaxDownloadBytes = 400L * 1024 * 1024;

    private const string UserAgent = "DynamicIsland-Updater";
    private const int BufferSize = 81920;
    private static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(15);
    // A download that receives no bytes for this long is abandoned, so a dead connection cannot hold the install (and Quit) forever.
    private static readonly TimeSpan DefaultDownloadStallTimeout = TimeSpan.FromSeconds(30);

    private static readonly string InstallLogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "logs", "update-install.log");

    private readonly HttpClient _http;
    private readonly Func<string> _repository;
    private readonly Version _current;
    private readonly string _downloadDirectory;
    private readonly string _installDirectory;
    private readonly string _exePath;
    private readonly UpdateHandshake _handshake;
    private readonly ILogger? _log;
    private readonly Action<string> _launchInstaller;
    private readonly TimeSpan _downloadStallTimeout;
    private readonly long _maxDownloadBytes;
    private readonly CancellationTokenSource _stop = new();

    private volatile UpdateInfo? _available;
    private UpdateInfo? _pendingInstall;
    private int _started;
    private int _installing;

    /// <param name="http">Client for the API and downloads. Its timeout should be infinite, since each request sets its own.</param>
    /// <param name="repository">Read at each check, so a settings change applies without a restart.</param>
    /// <param name="currentVersion">The running version; see <see cref="RunningVersion"/>.</param>
    /// <param name="downloadDirectory">Defaults to %LocalAppData%\DynamicIsland\updates.</param>
    public GitHubUpdateService(HttpClient http, Func<string> repository, Version currentVersion,
        string? downloadDirectory = null, ILogger? log = null, Action<string>? launchInstaller = null,
        TimeSpan? downloadStallTimeout = null, UpdateHandshake? handshake = null, long? maxDownloadBytes = null)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _current = UpdateRules.Normalize(currentVersion);
        _downloadDirectory = downloadDirectory ?? DefaultDownloadDirectory;
        _exePath = Environment.ProcessPath ?? throw new InvalidOperationException("The app path is unknown.");
        _installDirectory = Path.GetDirectoryName(_exePath)!;
        _log = log;
        _launchInstaller = launchInstaller ?? LaunchInstaller;
        _downloadStallTimeout = downloadStallTimeout ?? DefaultDownloadStallTimeout;
        _handshake = handshake ?? new UpdateHandshake();
        long limit = maxDownloadBytes ?? MaxDownloadBytes;
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1L);
        _maxDownloadBytes = limit;
    }

    /// <summary>Where the script keeps the running version while it installs: a sibling of the install folder.</summary>
    public static string BackupDirectoryFor(string installDirectory) =>
        Path.TrimEndingDirectorySeparator(installDirectory) + ".previous";

    /// <summary>%LocalAppData%\DynamicIsland\updates</summary>
    public static string DefaultDownloadDirectory { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DynamicIsland", "updates");

    /// <summary>The single client for this service: short connect timeout, idle connections closed after 30 s.</summary>
    public static HttpClient CreateHttpClient() => new(new SocketsHttpHandler
    {
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
        ConnectTimeout = TimeSpan.FromSeconds(10),
    })
    { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>The app's informational version ("0.1.0", any "+metadata" dropped), normalised to four parts.</summary>
    public static Version RunningVersion(Assembly assembly)
    {
        string? info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (UpdateRules.TryParseTag(info?.Split('+')[0], out Version version)) return version;

        return UpdateRules.Normalize(assembly.GetName().Version ?? new Version(0, 0, 0, 0));
    }

    /// <inheritdoc />
    public UpdateInfo? Available => _available;

    /// <inheritdoc />
    public void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        _ = RunInBackgroundAsync(_stop.Token);
    }

    /// <summary>Deletes what earlier updates left in the updates folder (zips, unpacked files, the helper script). Best-effort.</summary>
    public void CleanUp()
    {
        if (!Directory.Exists(_downloadDirectory)) return;

        foreach (string entry in Directory.EnumerateFileSystemEntries(_downloadDirectory))
        {
            try
            {
                if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
                else File.Delete(entry);
            }
            catch (IOException) { /* Still in use: the next start tries again. */ }
            catch (UnauthorizedAccessException) { /* Same. */ }
        }
    }

    /// <summary>Stops the background checks. An install already under way is left alone.</summary>
    public void Dispose() => _stop.Cancel();

    /// <inheritdoc />
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct = default)
    {
        string repository = _repository().Trim();
        if (!UpdateRules.IsValidRepository(repository))
        {
            _log?.LogWarning("Update repository '{Repository}' is not owner/name; update check skipped", repository);
            return null;
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd(UserAgent);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(CheckTimeout);

        using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _available = null; // The repository has no published release yet.
            return null;
        }
        response.EnsureSuccessStatusCode();

        string json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
        UpdateInfo? update = UpdateRules.Evaluate(json, _current, repository);
        _available = update;
        if (update is not null) _log?.LogInformation("Update {Tag} is available", update.Tag);
        return update;
    }

    /// <inheritdoc />
    public async Task<bool> InstallAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default,
        Func<Task<bool>>? beforeLaunch = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (Interlocked.CompareExchange(ref _installing, 1, 0) != 0) return false;

        bool launched = false;
        try
        {
            string package = await DownloadAsync(update, progress, ct).ConfigureAwait(false);
            string source = Extract(package, update);
            ct.ThrowIfCancellationRequested();
            if (beforeLaunch is not null && !await beforeLaunch().ConfigureAwait(false)) return false;
            ct.ThrowIfCancellationRequested();
            _pendingInstall = update;
            _launchInstaller(source);
            launched = true; // Stays set until the caller exits.
            return true;
        }
        finally
        {
            if (!launched) Interlocked.Exchange(ref _installing, 0);
        }
    }

    /// <summary>Downloads the package into the updates folder and returns its path. Refuses untrusted addresses and files that are not ZIP containers.</summary>
    public async Task<string> DownloadAsync(UpdateInfo update, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(update);
        if (!UpdateRules.IsTrustedDownload(update.DownloadUrl, _repository().Trim()))
            throw new InvalidOperationException("The update address is not a GitHub download.");
        if (!UpdateRules.IsValidSha256(update.Sha256))
            throw new InvalidDataException("The update package has no valid SHA-256 digest to verify.");

        Directory.CreateDirectory(_downloadDirectory);
        string target = Path.Combine(_downloadDirectory, $"DynamicIsland-{update.Version}.zip");
        string partial = target + ".part";
        // Re-armed after every chunk: a slow download keeps going, one that stops receiving bytes times out.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        stall.CancelAfter(_downloadStallTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, update.DownloadUrl);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            long? total = response.Content.Headers.ContentLength;
            await using (Stream source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var sink = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                byte[] buffer = new byte[BufferSize];
                long done = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false)) > 0)
                {
                    stall.CancelAfter(_downloadStallTimeout);
                    if (done > _maxDownloadBytes - read)
                        throw new InvalidDataException($"The update package exceeds the {_maxDownloadBytes}-byte download limit.");
                    await sink.WriteAsync(buffer.AsMemory(0, read), stall.Token).ConfigureAwait(false);
                    done += read;
                    if (total is > 0) progress?.Report(Math.Min(1.0, (double)done / total.Value));
                }
            }

            if (!UpdateRules.LooksLikeZip(partial)) throw new InvalidDataException("The downloaded file is not a zip package.");

            if (update.Sha256 is not { } expected) throw new InvalidDataException("The update package has no SHA-256 digest to verify.");
            using (var downloaded = File.OpenRead(partial))
            {
                string actual = Convert.ToHexString(SHA256.HashData(downloaded));
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The update package SHA-256 does not match the release asset.");
            }
            File.Move(partial, target, overwrite: true);
            _log?.LogInformation("Downloaded update {Tag} to {Path}", update.Tag, target);
            return target;
        }
        catch (OperationCanceledException) when (stall.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"The update download received no data for {_downloadStallTimeout.TotalSeconds:0} seconds.");
        }
        finally
        {
            TryDelete(partial);
        }
    }

    private async Task RunInBackgroundAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(StartupDelay, ct).ConfigureAwait(false);
            CleanUp();
            using var timer = new PeriodicTimer(CheckInterval);
            do
            {
                await CheckQuietlyAsync(ct).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The app is shutting down.
        }
    }

    /// <summary>One background check. Failures are logged, never thrown: a missing network must not affect the island.</summary>
    private async Task CheckQuietlyAsync(CancellationToken ct)
    {
        try
        {
            await CheckAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log?.LogWarning(ex, "Update check failed");
        }
    }

    /// <summary>Unpacks the zip next to it and returns the folder. Bounded safe extraction; refuses a package without the app's executable.</summary>
    private string Extract(string package, UpdateInfo update)
    {
        string folder = Path.Combine(_downloadDirectory, $"DynamicIsland-{update.Version}");
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            UpdateRules.ExtractPackage(package, folder);
            if (!File.Exists(Path.Combine(folder, Path.GetFileName(_exePath))))
                throw new InvalidDataException("The update package does not contain the app.");
            return folder;
        }
        catch
        {
            try
            {
                if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>
    /// Writes the update script and starts it. It waits for this process to exit, so the caller must shut the app down
    /// right after <see cref="InstallAsync"/> returns.
    /// </summary>
    private void LaunchInstaller(string sourceDir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(InstallLogPath)!);
        string scriptPath = Path.Combine(_downloadDirectory, "install-update.ps1");
        UpdateInfo update = _pendingInstall ?? throw new InvalidOperationException("No update is being installed.");
        File.WriteAllText(scriptPath, UpdateRules.BuildUpdateScript(Environment.ProcessId, sourceDir, _installDirectory, _exePath,
            InstallLogPath, BackupDirectoryFor(_installDirectory), _handshake, update.Version, update.Tag));

        var start = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("-NoProfile");
        start.ArgumentList.Add("-ExecutionPolicy");
        start.ArgumentList.Add("Bypass");
        start.ArgumentList.Add("-WindowStyle");
        start.ArgumentList.Add("Hidden");
        start.ArgumentList.Add("-File");
        start.ArgumentList.Add(scriptPath);

        using Process process = Process.Start(start) ?? throw new InvalidOperationException("PowerShell did not start.");
        _log?.LogInformation("Update helper started for {Source}", sourceDir);
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup of a partial download.
        }
        catch (UnauthorizedAccessException)
        {
            // Same: a leftover .part file is harmless.
        }
    }
}
