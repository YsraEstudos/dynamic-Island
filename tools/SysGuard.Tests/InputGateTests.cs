namespace SysGuard.Tests;

using SysGuard.Connect;

public sealed class InputGateTests
{
    [Fact]
    public void Accepts_only_with_everything_on_and_a_new_epoch()
    {
        Assert.True(InputGate.CanAccept(enabled: true, paired: true, authorized: true, epoch: 1, lastAcceptedEpoch: 0, out var reason));
        Assert.Null(reason);
    }

    [Fact]
    public void Disabled_machine_refuses_first()
    {
        Assert.False(InputGate.CanAccept(false, true, true, 5, 0, out var reason));
        Assert.Equal(InputGate.DisabledReason, reason);
    }

    [Fact]
    public void An_unpaired_peer_is_refused()
    {
        Assert.False(InputGate.CanAccept(true, paired: false, authorized: false, epoch: 1, lastAcceptedEpoch: 0, out var reason));
        Assert.Equal(InputGate.NotPairedReason, reason);
    }

    [Fact]
    public void A_paired_peer_without_the_input_authorization_is_refused()
    {
        Assert.False(InputGate.CanAccept(true, paired: true, authorized: false, epoch: 1, lastAcceptedEpoch: 0, out var reason));
        Assert.Equal(InputGate.NotAuthorizedReason, reason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3)]
    public void A_replayed_or_old_epoch_is_refused(int epoch)
    {
        Assert.False(InputGate.CanAccept(true, true, true, epoch, lastAcceptedEpoch: 3, out var reason));
        Assert.Equal(InputGate.BadEpochReason, reason);
    }

    [Fact]
    public void The_first_epoch_zero_is_refused_because_nothing_was_accepted_before()
    {
        // lastAcceptedEpoch começa em -1: epoch 0 é o primeiro válido.
        Assert.True(InputGate.CanAccept(true, true, true, 0, -1, out _));
        Assert.False(InputGate.CanAccept(true, true, true, 0, 0, out _));
    }

    [Fact]
    public void A_paused_machine_refuses_unless_the_capture_is_forced()
    {
        Assert.False(InputGate.CanAccept(true, true, true, 1, 0, paused: true, out var reason));
        Assert.Equal(InputGate.PausedReason, reason);

        Assert.True(InputGate.CanAccept(true, true, true, 1, 0, paused: true, force: true, out reason));
        Assert.Null(reason);

        // Sem pausa, force não muda nada.
        Assert.True(InputGate.CanAccept(true, true, true, 1, 0, paused: false, force: true, out reason));
        Assert.Null(reason);
    }

    [Fact]
    public void Force_bypasses_only_the_pause_never_the_other_gates()
    {
        Assert.False(InputGate.CanAccept(true, paired: true, authorized: false, epoch: 1, lastAcceptedEpoch: 0,
            paused: true, force: true, out var reason));
        Assert.Equal(InputGate.NotAuthorizedReason, reason);

        Assert.False(InputGate.CanAccept(false, true, true, 1, 0, paused: true, force: true, out reason));
        Assert.Equal(InputGate.DisabledReason, reason);

        Assert.False(InputGate.CanAccept(true, paired: false, authorized: false, epoch: 1, lastAcceptedEpoch: 0,
            paused: true, force: true, out reason));
        Assert.Equal(InputGate.NotPairedReason, reason);

        Assert.False(InputGate.CanAccept(true, true, true, 2, lastAcceptedEpoch: 2, paused: true, force: true,
            out reason));
        Assert.Equal(InputGate.BadEpochReason, reason);
    }
}
