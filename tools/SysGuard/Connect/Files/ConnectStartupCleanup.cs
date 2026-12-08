namespace SysGuard.Connect;

/// <summary>
/// Limpeza de início: staging velho não pode virar lixo permanente em Downloads. Remove
/// <c>.part</c> órfão (sem sidecar de retomada), pastas de staging temporárias vencidas e parciais
/// além do TTL — sempre só dentro de <c>.guardion-staging</c>.
/// </summary>
internal static class ConnectStartupCleanup
{
    public static TimeSpan DefaultMaxAge { get; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Limpa o staging de Downloads (e de <paramref name="extraStagingDirectories"/>). Devolve quantos
    /// arquivos/pastas saíram. Nunca toca em arquivo publicado.
    /// </summary>
    public static int Run(
        DateTimeOffset? now = null,
        TimeSpan? maxAge = null,
        IEnumerable<string>? extraStagingDirectories = null,
        bool includeDownloads = true)
    {
        var reference = now ?? DateTimeOffset.UtcNow;
        var age = maxAge ?? DefaultMaxAge;
        int removed = 0;

        var directories = new List<string>();
        try
        {
            if (includeDownloads) directories.Add(StagingFile.StagingDirectory(KnownDownloads.Resolve()));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            ConnectLog.Warn("Connect: não foi possível resolver Downloads para a limpeza: " + ex.Message);
        }

        if (extraStagingDirectories is not null) directories.AddRange(extraStagingDirectories);

        foreach (var directory in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            removed += CleanDirectory(directory, reference, age);
        }

        if (removed > 0) ConnectLog.Info("Connect: limpeza de início removeu " + removed + " item(ns) de staging.");
        return removed;
    }

    public static int CleanOutgoing(string root, DateTimeOffset? now = null)
    {
        var cutoff = (now ?? DateTimeOffset.UtcNow) - DefaultMaxAge;
        var scratch = new DirectoryInfo(root);
        if (!scratch.Exists || (scratch.Attributes & FileAttributes.ReparsePoint) != 0) return 0;

        int removed = 0;
        foreach (var directory in scratch.EnumerateDirectories())
        {
            if (!Guid.TryParseExact(directory.Name, "N", out _) || directory.LastWriteTimeUtc > cutoff.UtcDateTime
                || (directory.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            try
            {
                string leasePath = Path.Combine(directory.FullName, FolderSendArchive.LeaseName);
                var leaseFile = new FileInfo(leasePath);
                if (!leaseFile.Exists || (leaseFile.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                using (var lease = new FileStream(leasePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                    var entries = directory.EnumerateFileSystemInfos().Where(item => item.FullName != leasePath).Take(2).ToList();
                    if (entries.Count > 1 || entries.Any(item => item is not FileInfo
                        || (item.Attributes & FileAttributes.ReparsePoint) != 0
                        || !item.Extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))) continue;
                    if (entries.Count == 1) File.Delete(entries[0].FullName);
                }
                File.Delete(leasePath);
                directory.Delete();
                removed++;
            }
            catch (IOException)
            {
                // Um remetente ativo mantém a lease aberta. Outra instância pode estar limpando a mesma pasta.
            }
            catch (UnauthorizedAccessException ex)
            {
                ConnectLog.Warn("Connect: limpeza de ZIP temporário sem acesso: " + ex.Message);
            }
        }
        return removed;
    }

    private static int CleanDirectory(string directory, DateTimeOffset now, TimeSpan maxAge)
    {
        int removed = 0;

        try
        {
            if (!Directory.Exists(directory)) return 0;

            // Parciais vencidos primeiro (sidecar manda): o store apaga o .part junto.
            var store = new PartialTransferStore(directory, maxAge);
            removed += store.CleanupExpired();

            foreach (var file in Directory.EnumerateFiles(directory))
            {
                string name = Path.GetFileName(file);
                if (!name.EndsWith(".part", StringComparison.OrdinalIgnoreCase)) continue;
                if (File.Exists(file[..^5] + PartialTransferStore.SidecarSuffix)) continue;

                if (now - File.GetLastWriteTimeUtc(file) <= maxAge) continue;

                if (TryDeleteFile(file)) removed++;
            }

            // Pastas de staging temporárias de transferências antigas.
            foreach (var subdirectory in Directory.EnumerateDirectories(directory))
            {
                if (now - Directory.GetLastWriteTimeUtc(subdirectory) <= maxAge) continue;
                if (TryDeleteDirectory(subdirectory)) removed++;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: limpeza de staging falhou: " + ex.Message);
        }

        return removed;
    }

    private static bool TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível apagar " + path + ": " + ex.Message);
            return false;
        }
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ConnectLog.Warn("Connect: não foi possível apagar a pasta " + path + ": " + ex.Message);
            return false;
        }
    }
}
