using System.Collections.Concurrent;

namespace ChessMas.Orchestrator;

/// <summary>
/// Bridges a human player's move (arriving via an HTTP endpoint, on its own request
/// thread) with the orchestrator loop's turn-taking await (running in a background
/// Task). One instance per game. The orchestrator calls WaitForMoveAsync and suspends;
/// the /move endpoint calls SubmitMove and the orchestrator wakes up with the move
/// string, going through the exact same ChessGame.TryApplyMove path an agent's proposal
/// would — a human move and an agent move are indistinguishable once they're a UCI string.
///
/// Uses a fresh TaskCompletionSource per turn rather than a channel: the orchestrator
/// only ever wants "the next move for this side, right now," never a backlog, and a
/// stale click after a rejection needs to resolve against a *new* completion source
/// (see WaitForMoveAsync being called again after a rejected attempt) so an old
/// in-flight request can't resurrect a finished turn.
/// </summary>
public sealed class HumanMoveGate
{
    private volatile TaskCompletionSource<string>? _pending;
    private readonly object _lock = new();

    /// <summary>
    /// Called by the orchestrator when it's this gate's side to move. Arms the gate for
    /// one incoming move and suspends until SubmitMove delivers it (or cancellation fires).
    /// </summary>
    public Task<string> WaitForMoveAsync(CancellationToken cancellationToken)
    {
        TaskCompletionSource<string> tcs;
        lock (_lock)
        {
            tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = tcs;
        }

        var registration = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
        return AwaitAndCleanup(tcs.Task, registration);
    }

    private static async Task<string> AwaitAndCleanup(Task<string> task, CancellationTokenRegistration registration)
    {
        try
        {
            return await task;
        }
        finally
        {
            await registration.DisposeAsync();
        }
    }

    /// <summary>
    /// Called by the /move endpoint. Returns false if no turn is currently waiting for a
    /// human move (e.g. it isn't this side's turn yet, or the game already ended) — the
    /// endpoint should surface that as a 409 rather than silently dropping the move.
    /// </summary>
    public bool SubmitMove(string uci)
    {
        var tcs = _pending;
        if (tcs is null)
        {
            return false;
        }

        // TrySetResult, not SetResult: a rejected-and-retried move re-arms the gate with
        // a new TaskCompletionSource, so a duplicate/late submit against the old one
        // should no-op rather than throw.
        return tcs.TrySetResult(uci);
    }

    public bool IsWaitingForMove => _pending is { Task.IsCompleted: false };
}

/// <summary>
/// Registry of HumanMoveGate instances keyed by game ID, so the /move endpoint (which
/// only has a game ID from the request URL) can find the right gate to submit against.
/// Mirrors the existing ConcurrentDictionary&lt;string, ChessGame&gt; pattern already used
/// for game/outcome/cost lookup in Program.cs — same shape, same in-memory-for-the-demo
/// caveat (swap for a real store once this needs to survive a restart).
/// </summary>
public sealed class HumanMoveGateRegistry
{
    private readonly ConcurrentDictionary<string, HumanMoveGate> _gates = new();

    public HumanMoveGate GetOrCreate(string gameId) => _gates.GetOrAdd(gameId, _ => new HumanMoveGate());

    public bool TryGet(string gameId, out HumanMoveGate gate) => _gates.TryGetValue(gameId, out gate!);

    public void Remove(string gameId) => _gates.TryRemove(gameId, out _);
}
