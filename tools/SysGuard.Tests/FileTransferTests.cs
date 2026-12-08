namespace SysGuard.Tests;

using System.Security.Cryptography;
using System.Text;
using SysGuard.Connect;

public sealed class RemoteFileNameTests
{
    [Theory]
    [InlineData("nota.txt", "nota.txt")]
    [InlineData("relatório final.pdf", "relatório final.pdf")]
    [InlineData("C:\\Users\\alguem\\nota.txt", "nota.txt")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("pasta/sub/arquivo.bin", "arquivo.bin")]
    [InlineData("a<b>c?.txt", "abc.txt")]
    [InlineData("nota.txt. ", "nota.txt")]
    public void Names_are_cleaned_and_keep_only_the_last_segment(string raw, string expected)
    {
        Assert.True(RemoteFileName.TryNormalize(raw, out var safe, out var error), error);
        Assert.Equal(expected, safe);
    }

    [Theory]
    [InlineData("file.txt:stream")]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("   ")]
    [InlineData("\u0001\u0002")]
    [InlineData("")]
    public void Dangerous_names_are_refused(string raw)
    {
        Assert.False(RemoteFileName.TryNormalize(raw, out var safe, out var error));
        Assert.Null(safe);
        Assert.NotNull(error);
    }

    [Fact]
    public void Control_characters_are_removed()
    {
        Assert.True(RemoteFileName.TryNormalize("no\u0000me\u0007.txt", out var safe, out _));
        Assert.Equal("nome.txt", safe);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("con.txt")]
    [InlineData("NUL")]
    [InlineData("COM1.log")]
    [InlineData("LPT9.tar.gz")]
    public void Reserved_device_names_are_prefixed(string raw)
    {
        Assert.True(RemoteFileName.TryNormalize(raw, out var safe, out _));
        Assert.StartsWith("_", safe, StringComparison.Ordinal);
    }

    [Fact]
    public void Long_names_are_truncated_keeping_the_extension()
    {
        string raw = new string('a', 300) + ".txt";

        Assert.True(RemoteFileName.TryNormalize(raw, out var safe, out _));
        Assert.True(safe!.Length <= RemoteFileName.MaxLength);
        Assert.EndsWith(".txt", safe, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("nota.txt", 1, "nota (1).txt")]
    [InlineData("nota", 2, "nota (2)")]
    [InlineData("a.tar.gz", 3, "a.tar (3).gz")]
    public void Collision_suffix_preserves_the_extension(string name, int suffix, string expected)
    {
        Assert.Equal(expected, RemoteFileName.WithSuffix(name, suffix));
    }

    [Fact]
    public void Suffix_zero_keeps_the_name()
    {
        Assert.Equal("nota.txt", RemoteFileName.WithSuffix("nota.txt", 0));
    }
}

public sealed class KnownDownloadsTests
{
    [Fact]
    public void Downloads_folder_resolves_to_an_existing_directory()
    {
        Assert.True(KnownDownloads.TryResolve(out var path, out _));
        Assert.NotNull(path);
        Assert.True(Directory.Exists(path), "a pasta de Downloads não existe: " + path);
    }

    [Fact]
    public void Resolve_never_returns_null_or_empty()
    {
        Assert.False(string.IsNullOrWhiteSpace(KnownDownloads.Resolve()));
    }
}

public sealed class StagingFileTests
{
    [Fact]
    public void Write_and_commit_publishes_the_file_and_cleans_the_part()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(StagingFile.TryCreate(directory, "nota.txt", out var file, out var error), error);
            string? finalPath;
            using (file)
            {
                Assert.True(file!.TryWrite(Encoding.UTF8.GetBytes("conteúdo"), out _));
                Assert.True(file.TryCommit(out finalPath, out var commitError), commitError);
                Assert.False(File.Exists(file.PartPath));
            }

            Assert.Equal(Path.Combine(directory, "nota.txt"), finalPath);
            Assert.Equal("conteúdo", File.ReadAllText(finalPath!));
            Assert.False(Directory.Exists(StagingFile.StagingDirectory(directory)));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Collision_gets_a_suffix_and_never_overwrites()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "nota.txt"), "original");

            Assert.True(StagingFile.TryCreate(directory, "nota.txt", out var file, out _));
            using (file)
            {
                file!.TryWrite(Encoding.UTF8.GetBytes("novo"), out _);
                Assert.True(file.TryCommit(out var finalPath, out var error), error);
                Assert.Equal(Path.Combine(directory, "nota (1).txt"), finalPath);
            }

            Assert.Equal("original", File.ReadAllText(Path.Combine(directory, "nota.txt")));
            Assert.Equal("novo", File.ReadAllText(Path.Combine(directory, "nota (1).txt")));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Two_collisions_walk_up_the_suffixes()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            File.WriteAllText(Path.Combine(directory, "a.bin"), "x");
            File.WriteAllText(Path.Combine(directory, "a (1).bin"), "y");

            Assert.True(StagingFile.TryCreate(directory, "a.bin", out var file, out _));
            using (file)
            {
                file!.TryWrite([1, 2, 3], out _);
                Assert.True(file.TryCommit(out var finalPath, out var error), error);
                Assert.Equal(Path.Combine(directory, "a (2).bin"), finalPath);
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Disposing_without_commit_leaves_nothing_behind()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(StagingFile.TryCreate(directory, "parcial.bin", out var file, out _));
            string part = file!.PartPath;
            file.TryWrite([1, 2, 3, 4], out _);
            file.Dispose();

            Assert.False(File.Exists(part));
            Assert.False(File.Exists(Path.Combine(directory, "parcial.bin")));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Committing_twice_is_refused()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(StagingFile.TryCreate(directory, "dup.bin", out var file, out _));
            using (file)
            {
                file!.TryWrite([1], out _);
                Assert.True(file.TryCommit(out _, out _));
                Assert.False(file.TryCommit(out _, out var error));
                Assert.NotNull(error);
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Containment_check_refuses_escapes()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(StagingFile.IsInside(directory, Path.Combine(directory, "a.txt")));
            Assert.False(StagingFile.IsInside(directory, Path.Combine(directory, "..", "a.txt")));
            Assert.False(StagingFile.IsInside(directory, Path.Combine(directory, "sub", "..", "..", "a.txt")));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Traversal_names_are_reduced_to_the_last_segment_or_refused()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            // "..\escape.txt" perde o caminho e vira um nome simples dentro da pasta.
            Assert.True(StagingFile.TryCreate(directory, "..\\escape.txt", out var file, out var error), error);
            using (file)
            {
                Assert.Equal("escape.txt", file!.SafeName);
                file.TryWrite([1], out _);
                Assert.True(file.TryCommit(out var finalPath, out _));
                Assert.Equal(Path.Combine(directory, "escape.txt"), finalPath);
            }

            // ".." sozinho é recusado.
            Assert.False(StagingFile.TryCreate(directory, "..", out var refused, out _));
            Assert.Null(refused);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}

public sealed class IncomingTransferTests
{
    private static string Sha256(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    [Fact]
    public void Correct_hash_publishes_the_file()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            const string content = "arquivo de teste";
            Assert.True(IncomingTransfer.TryCreate("t1", "nota.txt", content.Length, Sha256(content), directory, out var transfer, out var error), error);

            using (transfer)
            {
                Assert.True(transfer!.TryAppend(Encoding.UTF8.GetBytes(content), out var appendError), appendError);
                Assert.True(transfer.TryComplete(out var finalPath, out var completeError), completeError);

                Assert.Equal(TransferState.Completed, transfer.State);
                Assert.Equal(content, File.ReadAllText(finalPath!));
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Wrong_hash_leaves_no_final_file()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(IncomingTransfer.TryCreate("t2", "nota.txt", 5, Sha256("outra coisa"), directory, out var transfer, out _));

            using (transfer)
            {
                transfer!.TryAppend(Encoding.UTF8.GetBytes("12345"), out _);
                Assert.False(transfer.TryComplete(out var finalPath, out var error));

                Assert.Null(finalPath);
                Assert.Contains("hash", error!, StringComparison.OrdinalIgnoreCase);
                Assert.Equal(TransferState.Failed, transfer.State);
                Assert.False(File.Exists(Path.Combine(directory, "nota.txt")));
            }

            Assert.False(Directory.Exists(StagingFile.StagingDirectory(directory)));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Short_file_is_refused_at_completion()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(IncomingTransfer.TryCreate("t3", "nota.bin", 10, null, directory, out var transfer, out _));

            using (transfer)
            {
                transfer!.TryAppend([1, 2, 3], out _);
                Assert.False(transfer.TryComplete(out var finalPath, out var error));

                Assert.Null(finalPath);
                Assert.Equal(TransferState.Failed, transfer.State);
                Assert.False(File.Exists(Path.Combine(directory, "nota.bin")));
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Writing_beyond_the_declared_size_fails()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(IncomingTransfer.TryCreate("t4", "nota.bin", 4, null, directory, out var transfer, out _));

            using (transfer)
            {
                Assert.True(transfer!.TryAppend([1, 2], out _));
                Assert.False(transfer.TryAppend([3, 4, 5], out var error));
                Assert.NotNull(error);
                Assert.Equal(TransferState.Failed, transfer.State);
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Cancel_keeps_the_destination_clean()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.True(IncomingTransfer.TryCreate("t5", "cancelado.bin", 0, null, directory, out var transfer, out _));

            using (transfer)
            {
                transfer!.TryAppend([1, 2, 3], out _);
                transfer.Cancel("teste");
                transfer.Dispose();

                Assert.Equal(TransferState.Canceled, transfer.State);
                Assert.False(File.Exists(Path.Combine(directory, "cancelado.bin")));
            }
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Files_above_the_limit_are_refused_up_front()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.False(IncomingTransfer.TryCreate("t6", "grande.bin", 5000, null, directory, out _, out var error, maxBytes: 1024));
            Assert.NotNull(error);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Invalid_manifest_fields_are_refused()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            Assert.False(IncomingTransfer.TryCreate("", "a.bin", 1, null, directory, out _, out _));
            Assert.False(IncomingTransfer.TryCreate("t7", "a.bin", -1, null, directory, out _, out _));
            Assert.False(IncomingTransfer.TryCreate("t8", "a.bin", 1, "nao-hex", directory, out _, out _));
            Assert.False(IncomingTransfer.TryCreate("t9", "..", 1, null, directory, out _, out _));
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}

public sealed class TransferHistoryStoreTests
{
    private static TransferRecord Sample(string id, string state = "completed") => new()
    {
        TransferId = id,
        PeerId = new string('a', 64),
        Direction = TransferRecord.DirectionIncoming,
        FileName = "nota.txt",
        Size = 1234,
        VerifiedBytes = 1234,
        State = state,
        StartedAtUtc = DateTimeOffset.UtcNow,
        FinishedAtUtc = DateTimeOffset.UtcNow.AddSeconds(2),
        LocalPath = @"C:\Downloads\nota.txt",
    };

    [Fact]
    public void Append_and_read_back()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);
            Assert.True(store.Append(Sample("t1"), out var error), error);
            Assert.True(store.Append(Sample("t2", "failed"), out _));

            var recent = store.ReadRecent();
            Assert.Equal(2, recent.Count);
            Assert.Equal("t1", recent[0].TransferId);
            Assert.Equal("failed", recent[1].State);
            Assert.Equal(1234, recent[0].Size);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Read_recent_keeps_the_last_entries()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);
            for (int index = 0; index < 10; index++) store.Append(Sample("t" + index), out _);

            var recent = store.ReadRecent(3);
            Assert.Equal(3, recent.Count);
            Assert.Equal("t7", recent[0].TransferId);
            Assert.Equal("t9", recent[2].TransferId);
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Corrupted_lines_are_ignored()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);
            store.Append(Sample("t1"), out _);
            File.AppendAllText(store.FilePath, "{ isto não é json" + Environment.NewLine);
            store.Append(Sample("t2"), out _);

            var recent = store.ReadRecent();
            Assert.Equal(2, recent.Count);
            Assert.Equal(["t1", "t2"], recent.Select(record => record.TransferId).ToArray());
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Clear_removes_the_file()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);
            store.Append(Sample("t1"), out _);

            Assert.True(store.Clear());
            Assert.Empty(store.ReadRecent());
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}

public sealed class FileTransferProtocolTests
{
    private static string Hex(char value = 'a') => new(value, 64);

    [Fact]
    public void Offer_round_trips()
    {
        var offer = new TransferOffer("abc123", "nota.txt", 1234, Hex());

        Assert.True(FileTransferProtocol.TryParseOffer(FileTransferProtocol.BuildOffer(offer), out var parsed, out var error), error);
        Assert.NotNull(parsed);
        Assert.Equal("nota.txt", parsed!.FileName);
        Assert.Equal(1234, parsed.Size);
        Assert.Equal(Hex(), parsed.Sha256);
    }

    [Theory]
    [InlineData("{\"transferId\":\"abc\",\"fileName\":\"a.txt\",\"size\":1,\"sha256\":\"curto\"}")]
    [InlineData("{\"transferId\":\"abc\",\"fileName\":\"a.txt\",\"size\":-1,\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")]
    [InlineData("{\"transferId\":\"a-b\",\"fileName\":\"a.txt\",\"size\":1,\"sha256\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\"}")]
    [InlineData("{\"transferId\":\"abc\",\"fileName\":\"a.txt\",\"size\":1}")]
    [InlineData("lixo")]
    public void Invalid_offers_are_refused(string payload)
    {
        Assert.False(FileTransferProtocol.TryParseOffer(payload, out var offer, out var error));
        Assert.Null(offer);
        Assert.NotNull(error);
    }

    [Fact]
    public void Chunk_header_round_trips_and_enforces_limits()
    {
        Assert.True(FileTransferProtocol.TryParseChunkHeader(
            FileTransferProtocol.BuildChunkHeader("abc", 3, 2048, 1024), out var header, out var error), error);

        Assert.Equal(3, header!.Index);
        Assert.Equal(2048, header.Offset);
        Assert.Equal(1024, header.Length);

        Assert.Throws<ArgumentOutOfRangeException>(() => FileTransferProtocol.BuildChunkHeader("abc", 0, 0, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => FileTransferProtocol.BuildChunkHeader("abc", 0, 0, FileTransferProtocol.MaxChunkBytes + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => FileTransferProtocol.BuildChunkHeader("abc", -1, 0, 10));
    }

    [Fact]
    public void File_end_round_trips()
    {
        Assert.True(FileTransferProtocol.TryParseFileEnd(
            FileTransferProtocol.BuildFileEnd("abc", 999, Hex('b')), out var message, out var error), error);

        Assert.Equal(999, message!.TotalBytes);
        Assert.Equal(Hex('b'), message.Sha256);
    }

    [Fact]
    public void Decisions_and_cancel_carry_the_transfer_id()
    {
        Assert.True(FileTransferProtocol.TryParseDecision(FileTransferProtocol.BuildAccept("abc"), out var id, out _, out _));
        Assert.Equal("abc", id);

        Assert.True(FileTransferProtocol.TryParseDecision(FileTransferProtocol.BuildReject("abc", "sem espaço"), out id, out var reason, out _));
        Assert.Equal("abc", id);
        Assert.Equal("sem espaço", reason);

        Assert.True(FileTransferProtocol.TryReadTransferId(FileTransferProtocol.BuildCancel("abc", "x"), out id, out _));
        Assert.Equal("abc", id);
    }

    [Fact]
    public void Oversized_offer_is_refused()
    {
        var offer = new TransferOffer("abc", "big.bin", FileTransferProtocol.MaxFileBytes + 1, Hex());

        Assert.Throws<ArgumentOutOfRangeException>(() => FileTransferProtocol.BuildOffer(offer));
    }

    [Fact]
    public void File_messages_never_pass_before_pairing()
    {
        foreach (var kind in new[]
                 {
                     ConnectKinds.TransferOffer, ConnectKinds.TransferAccept, ConnectKinds.TransferReject,
                     ConnectKinds.Chunk, ConnectKinds.FileEnd, ConnectKinds.FileCommit, ConnectKinds.FileCancel,
                 })
        {
            Assert.True(ConnectKinds.IsFileKind(kind));
            Assert.False(ConnectKinds.IsAllowedBeforePairing(kind));
            Assert.Contains(kind, ConnectFrameCodec.KnownKinds);
        }
    }
}
