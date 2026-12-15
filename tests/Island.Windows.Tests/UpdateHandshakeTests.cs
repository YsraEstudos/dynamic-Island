using Island.Windows.Updates;

namespace Island.Windows.Tests;

public sealed class UpdateHandshakeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "island-update-state-" + Guid.NewGuid().ToString("N"));
    private readonly UpdateHandshake _handshake;

    public UpdateHandshakeTests()
    {
        Directory.CreateDirectory(_dir);
        _handshake = new UpdateHandshake(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void The_expected_version_confirms_its_startup_once()
    {
        File.WriteAllText(_handshake.PendingPath, "0.5.1.0\r\n");

        Assert.True(_handshake.ConfirmStartup(new Version(0, 5, 1)));
        Assert.Equal("0.5.1.0", File.ReadAllText(_handshake.ConfirmedPath));
        Assert.False(File.Exists(_handshake.PendingPath));
        Assert.False(_handshake.ConfirmStartup(new Version(0, 5, 1)));
    }

    [Fact]
    public void Another_version_does_not_confirm_for_the_one_being_installed()
    {
        File.WriteAllText(_handshake.PendingPath, "0.5.1.0");

        Assert.False(_handshake.ConfirmStartup(new Version(0, 5, 0)));
        Assert.False(File.Exists(_handshake.ConfirmedPath));
        Assert.True(File.Exists(_handshake.PendingPath));
    }

    [Fact]
    public void Nothing_pending_confirms_nothing()
    {
        Assert.False(_handshake.ConfirmStartup(new Version(0, 5, 1)));
        Assert.False(File.Exists(_handshake.ConfirmedPath));
    }

    [Fact]
    public void The_outcome_is_read_once()
    {
        File.WriteAllText(_handshake.ResultPath, "rolled-back|v0.5.1|the new version closed during startup (exit 1)\r\n");

        UpdateOutcome? outcome = _handshake.TakeOutcome();

        Assert.NotNull(outcome);
        Assert.True(outcome.RolledBack);
        Assert.Equal("v0.5.1", outcome.Tag);
        Assert.Equal("the new version closed during startup (exit 1)", outcome.Reason);
        Assert.Null(_handshake.TakeOutcome());
    }

    [Theory]
    [InlineData("failed|v0.5.1|backup failed with code 16", "failed", "backup failed with code 16")]
    [InlineData("rolled-back|v0.5.1|reason | with a bar", "rolled-back", "reason | with a bar")]
    public void Outcomes_are_parsed(string text, string kind, string reason)
    {
        UpdateOutcome? outcome = UpdateHandshake.Parse(text);
        Assert.Equal(kind, outcome?.Kind);
        Assert.Equal(reason, outcome?.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("installed|v0.5.1|ok")]
    [InlineData("garbage")]
    public void Unknown_outcomes_are_ignored(string text) => Assert.Null(UpdateHandshake.Parse(text));
}
