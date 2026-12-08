namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class TransferHistoryRemovalTests
{
    private static TransferRecord Sample(string id) => new()
    {
        TransferId = id,
        PeerId = new string('a', 64),
        Direction = TransferRecord.DirectionIncoming,
        FileName = "nota.txt",
        Size = 10,
        VerifiedBytes = 10,
        State = "completed",
        StartedAtUtc = DateTimeOffset.UtcNow,
    };

    [Fact]
    public void Remove_deletes_only_the_requested_record()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);
            for (int index = 1; index <= 3; index++) store.Append(Sample("t" + index), out _);

            Assert.True(store.Remove("t2", out bool removed));
            Assert.True(removed);

            var recent = store.ReadRecent();
            Assert.Equal(2, recent.Count);
            Assert.DoesNotContain(recent, record => record.TransferId == "t2");
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Remove_of_an_unknown_record_keeps_everything()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);
            store.Append(Sample("t1"), out _);

            Assert.True(store.Remove("nao-existe", out bool removed));
            Assert.False(removed);
            Assert.Single(store.ReadRecent());
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Remove_on_an_empty_history_is_a_no_op()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            var store = new TransferHistoryStore(directory);

            Assert.True(store.Remove("t1", out bool removed));
            Assert.False(removed);
            Assert.Empty(store.ReadRecent());
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }

    [Fact]
    public void Removing_a_record_keeps_the_file_on_disk()
    {
        var directory = TestPaths.NewDirectory();
        try
        {
            string file = Path.Combine(directory, "arquivo.bin");
            File.WriteAllText(file, "conteudo");

            var store = new TransferHistoryStore(directory);
            store.Append(Sample("t1") with { LocalPath = file }, out _);

            Assert.True(store.Remove("t1", out _));

            Assert.True(File.Exists(file), "o arquivo não pode ser apagado ao remover o registro");
        }
        finally
        {
            TestPaths.TryDelete(directory);
        }
    }
}
