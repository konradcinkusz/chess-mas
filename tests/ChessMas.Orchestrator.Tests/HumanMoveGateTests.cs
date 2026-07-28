using ChessMas.Orchestrator;
using Xunit;

namespace ChessMas.Orchestrator.Tests;

public class HumanMoveGateTests
{
    [Fact]
    public async Task WaitForMoveAsync_CompletesWhenSubmitMoveIsCalled()
    {
        var gate = new HumanMoveGate();
        var waitTask = gate.WaitForMoveAsync(CancellationToken.None);

        var accepted = gate.SubmitMove("e2e4");

        Assert.True(accepted);
        var result = await waitTask.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("e2e4", result);
    }

    [Fact]
    public void SubmitMove_ReturnsFalse_WhenNoTurnIsWaiting()
    {
        var gate = new HumanMoveGate();

        // Nobody called WaitForMoveAsync yet — there's no pending turn to submit against.
        var accepted = gate.SubmitMove("e2e4");

        Assert.False(accepted);
    }

    [Fact]
    public async Task SubmitMove_ReturnsFalse_ForLateSubmitAfterTurnAlreadyResolved()
    {
        var gate = new HumanMoveGate();
        var firstWait = gate.WaitForMoveAsync(CancellationToken.None);

        Assert.True(gate.SubmitMove("e2e4"));
        await firstWait.WaitAsync(TimeSpan.FromSeconds(2));

        // A second submit against the same (now-completed) turn should not silently
        // succeed or throw — it should just report that it missed the window.
        var lateSubmitAccepted = gate.SubmitMove("d2d4");

        Assert.False(lateSubmitAccepted);
    }

    [Fact]
    public async Task WaitForMoveAsync_CanBeReArmed_ForARetryAfterRejection()
    {
        var gate = new HumanMoveGate();

        var firstWait = gate.WaitForMoveAsync(CancellationToken.None);
        gate.SubmitMove("e2e5"); // hypothetically rejected by the engine as illegal
        await firstWait.WaitAsync(TimeSpan.FromSeconds(2));

        // Orchestrator loops and calls WaitForMoveAsync again for the same turn.
        var secondWait = gate.WaitForMoveAsync(CancellationToken.None);
        var accepted = gate.SubmitMove("e2e4");

        Assert.True(accepted);
        var result = await secondWait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("e2e4", result);
    }

    [Fact]
    public async Task WaitForMoveAsync_ThrowsOperationCanceled_WhenTokenCancelled()
    {
        var gate = new HumanMoveGate();
        using var cts = new CancellationTokenSource();

        var waitTask = gate.WaitForMoveAsync(cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await waitTask.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public void IsWaitingForMove_ReflectsWhetherATurnIsCurrentlyPending()
    {
        var gate = new HumanMoveGate();
        Assert.False(gate.IsWaitingForMove);

        _ = gate.WaitForMoveAsync(CancellationToken.None);
        Assert.True(gate.IsWaitingForMove);

        gate.SubmitMove("e2e4");
        Assert.False(gate.IsWaitingForMove);
    }
}
