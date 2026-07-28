using System.Diagnostics.Metrics;

namespace ChessMas.Orchestrator;

/// <summary>
/// Chess-specific quality signals emitted alongside standard OTel traces.
/// Deliberately named to slot into the same composite-scoring approach CopilotScope
/// already applies to Copilot session quality: this is the "moves per token, illegal-move
/// attempts, time-to-decision" leaderboard input mentioned as a stretch goal.
/// </summary>
public sealed class ChessMetrics
{
    private readonly Counter<long> _movesProposed;
    private readonly Counter<long> _movesRejected;
    private readonly Histogram<double> _plyDurationMs;
    private readonly Counter<long> _gamesCompleted;

    public ChessMetrics(IMeterFactory meterFactory)
    {
        var meter = meterFactory.Create("ChessMas.Orchestrator");
        _movesProposed = meter.CreateCounter<long>("chess.moves.proposed");
        _movesRejected = meter.CreateCounter<long>("chess.moves.rejected");
        _plyDurationMs = meter.CreateHistogram<double>("chess.ply.duration_ms");
        _gamesCompleted = meter.CreateCounter<long>("chess.games.completed");
    }

    public void RecordProposal(string side, bool accepted, double durationMs)
    {
        _movesProposed.Add(1, new KeyValuePair<string, object?>("side", side));
        if (!accepted)
        {
            _movesRejected.Add(1, new KeyValuePair<string, object?>("side", side));
        }
        _plyDurationMs.Record(durationMs, new KeyValuePair<string, object?>("side", side));
    }

    public void RecordGameCompleted(string status, string? winner)
    {
        _gamesCompleted.Add(1,
            new KeyValuePair<string, object?>("status", status),
            new KeyValuePair<string, object?>("winner", winner ?? "none"));
    }
}
