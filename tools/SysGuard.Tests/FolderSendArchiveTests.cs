using System.IO.Compression;
using SysGuard.Connect;

namespace SysGuard.Tests;

public sealed class FolderSendArchiveTests
{
    [Fact]
    public async Task Startup_cleanup_only_collects_managed_unlocked_archives()
    {
        var temp = TestPaths.NewDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "Projeto")).FullName;
            var scratch = Path.Combine(temp, "scratch");
            using var active = await FolderSendArchive.CreateAsync(source, scratch, CancellationToken.None);
            var orphan = Directory.CreateDirectory(Path.Combine(scratch, Guid.NewGuid().ToString("N")));
            File.WriteAllText(Path.Combine(orphan.FullName, FolderSendArchive.LeaseName), "");
            File.WriteAllText(Path.Combine(orphan.FullName, "file.zip"), "parcial");
            var unrelated = Directory.CreateDirectory(Path.Combine(scratch, Guid.NewGuid().ToString("N")));
            File.WriteAllText(Path.Combine(unrelated.FullName, "file.zip"), "dados");

            int removed = ConnectStartupCleanup.CleanOutgoing(scratch, DateTimeOffset.UtcNow.AddDays(2));
            Assert.Equal(1, removed);
            Assert.False(Directory.Exists(orphan.FullName));
            Assert.True(File.Exists(active.FilePath));
            Assert.True(unrelated.Exists);
            Assert.True(Directory.Exists(source));
        }
        finally
        {
            TestPaths.TryDelete(temp);
        }
    }

    [Fact]
    public async Task The_folder_name_contents_and_empty_subfolder_survive_packaging()
    {
        var temp = TestPaths.NewDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "Fotos")).FullName;
            var nested = Directory.CreateDirectory(Path.Combine(source, "Janeiro")).FullName;
            Directory.CreateDirectory(Path.Combine(source, "Vazia"));
            await File.WriteAllTextAsync(Path.Combine(nested, "notas.txt"), "amostra");
            var scratch = Path.Combine(temp, "scratch");

            string archivePath;
            using (var folder = await FolderSendArchive.CreateAsync(source, scratch, CancellationToken.None))
            {
                archivePath = folder.FilePath;
                Assert.Equal("Fotos.zip", Path.GetFileName(archivePath));
                using var outgoing = folder.CreateSender();
                Assert.Equal("Fotos.zip", outgoing.FileName);
                Assert.Equal(new FileInfo(archivePath).Length, outgoing.Size);
                Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    await File.ReadAllBytesAsync(archivePath))).ToLowerInvariant(), outgoing.Sha256);

                using var zip = ZipFile.OpenRead(archivePath);
                Assert.NotNull(zip.GetEntry("Fotos/Vazia/"));
                using var contents = new StreamReader(zip.GetEntry("Fotos/Janeiro/notas.txt")!.Open());
                Assert.Equal("amostra", await contents.ReadToEndAsync());
            }
            Assert.False(File.Exists(archivePath));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            TestPaths.TryDelete(temp);
        }
    }

    [Fact]
    public async Task Cancellation_leaves_the_original_folder_and_no_temporary_archive()
    {
        var temp = TestPaths.NewDirectory();
        try
        {
            var source = Directory.CreateDirectory(Path.Combine(temp, "Projeto")).FullName;
            var scratch = Directory.CreateDirectory(Path.Combine(temp, "scratch")).FullName;
            using var cancel = new CancellationTokenSource();
            cancel.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                FolderSendArchive.CreateAsync(source, scratch, cancel.Token));

            Assert.True(Directory.Exists(source));
            Assert.Empty(Directory.EnumerateFileSystemEntries(scratch));
        }
        finally
        {
            TestPaths.TryDelete(temp);
        }
    }
}
