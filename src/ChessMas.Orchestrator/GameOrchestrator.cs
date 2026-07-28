using System.Diagnostics;
using ChessMas.Engine;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace ChessMas.Orchestrator;

public sealed record GameOrchestratorOptions
{
    public int MaxPlies { get; init; } = 200; // ~100 full moves; prevents runaway games
    public int MaxRejectedProposalsPerTurn { get; init; } = 5; // agent gets this many tries per turn before forfeiting
}

public sealed record PlyRecord(
    int PlyNumber,
    Side Side,
    string AgentResponseText,
    MoveResult Result,
    TimeSpan Duration);

public sealed record GameOutcome(
    GameStatus Status,
    Side? Winner,
    IReadOnlyList<PlyRecord> Plies,
    string FinalFen);

/// <summary>
/// Drives the turn-taking loop between the two agents.
///
/// DESIGN NOTE: this is an explicit while-loop rather than a Microsoft.Agents.AI.Workflows
/// graph. MAF's WorkflowBuilder/AddEdge model is a strong fit for fixed or branching
/// pipelines (writer -> reviewer -> publisher), but chess needs an open-ended
/// White <-> Black cycle gated by a runtime predicate (checkmate/stalemate/draw/ply cap)
/// evaluated by the deterministic engine, not by the agents. A hand-rolled loop makes that
/// termination condition explicit and testable. If/when this needs distributed execution,
/// durability, or visual workflow tracing, the natural upgrade is wrapping each agent turn
/// as an Executor and using AddEdge with a loop-back edge plus a condition-checked exit —
/// verify WorkflowBuilder's cyclic-edge support against your installed MAF version first.
/// </summary>
public sealed class GameOrchestrator
{
    private static readonly ActivitySource ActivitySource = new("ChessMas.Orchestrator");

    private readonly ChessGame _game;
    private readonly AIAgent? _whiteAgent;
    private readonly AIAgent? _blackAgent;
    private readonly HumanMoveGate? _whiteHumanGate;
    private readonly HumanMoveGate? _blackHumanGate;
    private readonly GameOrchestratorOptions _options;
    private readonly ChessMetrics _metrics;
    private readonly GameCostTracker? _costTracker;
    private readonly ILogger<GameOrchestrator> _logger;

    /// <summary>
    /// Exactly one of (agent, humanGate) must be non-null per side. A null agent with a
    /// non-null gate means that side is a human player, whose moves arrive through the
    /// /games/{id}/move endpoint rather than an AIAgent.RunAsync call. Both seats can be
    /// human, both can be agents, or one of each — the loop doesn't care which side is
    /// "the human," only whether a given seat has an agent or a gate to wait on.
    /// </summary>
    public GameOrchestrator(
        ChessGame game,
        AIAgent? whiteAgent,
        AIAgent? blackAgent,
        GameOrchestratorOptions options,
        ChessMetrics metrics,
        ILogger<GameOrchestrator> logger,
        GameCostTracker? costTracker = null,
        HumanMoveGate? whiteHumanGate = null,
        HumanMoveGate? blackHumanGate = null)
    {
        if (whiteAgent is null && whiteHumanGate is null)
        {
            throw new ArgumentException("White must be either an AIAgent or a HumanMoveGate.");
        }
        if (blackAgent is null && blackHumanGate is null)
        {
            throw new ArgumentException("Black must be either an AIAgent or a HumanMoveGate.");
        }

        _game = game;
        _whiteAgent = whiteAgent;
        _blackAgent = blackAgent;
        _whiteHumanGate = whiteHumanGate;
        _blackHumanGate = blackHumanGate;
        _options = options;
        _metrics = metrics;
        _logger = logger;
        _costTracker = costTracker;
    }

    public async Task<GameOutcome> RunAsync(CancellationToken cancellationToken = default)
    {
        using var gameActivity = ActivitySource.StartActivity("chess.game", ActivityKind.Internal);
        gameActivity?.SetTag("chess.game_id", _game.GameId);

        var plies = new List<PlyRecord>();
        var ply = 0;

        while (ply < _options.MaxPlies)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var snapshot = _game.GetSnapshot();
            var currentSide = snapshot.SideToMove;
            var agent = currentSide == Side.White ? _whiteAgent : _blackAgent;
            var humanGate = currentSide == Side.White ? _whiteHumanGate : _blackHumanGate;

            using var plyActivity = ActivitySource.StartActivity("chess.ply", ActivityKind.Internal);
            plyActivity?.SetTag("chess.side", currentSide.ToString());
            plyActivity?.SetTag("chess.ply_number", ply);
            plyActivity?.SetTag("chess.player_kind", agent is not null ? "agent" : "human");

            var stopwatch = Stopwatch.StartNew();
            var (responseText, moveResult, inputTokens, outputTokens) = agent is not null
                ? await RunAgentTurnWithRetriesAsync(agent, currentSide, cancellationToken)
                : await RunHumanTurnWithRetriesAsync(humanGate!, currentSide, cancellationToken);
            stopwatch.Stop();

            plies.Add(new PlyRecord(ply, currentSide, responseText, moveResult, stopwatch.Elapsed));
            _metrics.RecordProposal(currentSide.ToString(), moveResult.Accepted, stopwatch.Elapsed.TotalMilliseconds);
            // Human moves cost nothing in tokens — recording 0/0 here means the cost
            // tracker's per-side totals correctly show $0 for a human seat rather than
            // silently omitting that side's plies from the aggregate entirely.
            _costTracker?.RecordPly(ply, currentSide, inputTokens, outputTokens);

            _logger.LogInformation(
                "Ply {Ply} ({Side}, {Kind}): accepted={Accepted} status={Status} duration={DurationMs}ms",
                ply, currentSide, agent is not null ? "agent" : "human",
                moveResult.Accepted, moveResult.Status, stopwatch.ElapsedMilliseconds);

            if (!moveResult.Accepted)
            {
                // Agent exhausted its retries, or the human's connection was cancelled —
                // either way, forfeit rather than hang the game forever.
                var winner = currentSide == Side.White ? Side.Black : Side.White;
                _metrics.RecordGameCompleted(GameStatus.Resigned.ToString(), winner.ToString());
                return new GameOutcome(GameStatus.Resigned, winner, plies, _game.GetSnapshot().Fen);
            }

            if (moveResult.Status != GameStatus.InProgress)
            {
                _metrics.RecordGameCompleted(moveResult.Status.ToString(), moveResult.Winner?.ToString());
                return new GameOutcome(moveResult.Status, moveResult.Winner, plies, moveResult.BoardAfterMove.Fen);
            }

            ply++;
        }

        _metrics.RecordGameCompleted(GameStatus.DrawByFiftyMoveRule.ToString(), null);
        return new GameOutcome(GameStatus.DrawByFiftyMoveRule, null, plies, _game.GetSnapshot().Fen);
    }

    private async Task<(string ResponseText, MoveResult Result, long InputTokens, long OutputTokens)> RunAgentTurnWithRetriesAsync(
        AIAgent agent, Side side, CancellationToken cancellationToken)
    {
        string lastResponseText = string.Empty;
        MoveResult? lastResult = null;
        long totalInputTokens = 0;
        long totalOutputTokens = 0;

        for (var attempt = 0; attempt < _options.MaxRejectedProposalsPerTurn; attempt++)
        {
            var prompt = attempt == 0
                ? "It is your turn. Check the board state and propose your move."
                : $"Your previous proposal was rejected: '{lastResult?.RejectionReason}'. Check the board state again and propose a different legal move.";

            var response = await agent.RunAsync(prompt, cancellationToken: cancellationToken);
            lastResponseText = response.Text ?? string.Empty;

            // AgentRunResponse.Usage aggregates token counts for this RunAsync call,
            // including any tool-calling round trips inside it (confirmed via
            // Microsoft.Agents.AI docs: Usage.InputTokenCount / OutputTokenCount /
            // TotalTokenCount on UsageDetails). Costs accumulate across retry attempts
            // within a turn too — a rejected proposal still burned real tokens.
            if (response.Usage is not null)
            {
                totalInputTokens += response.Usage.InputTokenCount ?? 0;
                totalOutputTokens += response.Usage.OutputTokenCount ?? 0;
            }

            // The agent's tool call (ProposeMove) has already mutated _game by this point,
            // since MAF resolves tool calls inside RunAsync before returning the final text.
            // We re-read the snapshot to see whether the side-to-move actually advanced.
            var snapshotAfter = _game.GetSnapshot();
            var turnAdvanced = snapshotAfter.SideToMove != side;

            if (turnAdvanced)
            {
                return (
                    lastResponseText,
                    new MoveResult(
                        Accepted: true,
                        RejectionReason: null,
                        BoardAfterMove: snapshotAfter,
                        Status: DetermineTerminalStatus(snapshotAfter),
                        Winner: null),
                    totalInputTokens,
                    totalOutputTokens);
            }

            lastResult = new MoveResult(
                Accepted: false,
                RejectionReason: "Agent did not produce an accepted move this attempt.",
                BoardAfterMove: snapshotAfter,
                Status: GameStatus.InProgress,
                Winner: null);
        }

        return (
            lastResponseText,
            lastResult ?? new MoveResult(
                Accepted: false,
                RejectionReason: "No move proposal attempted.",
                BoardAfterMove: _game.GetSnapshot(),
                Status: GameStatus.InProgress,
                Winner: null),
            totalInputTokens,
            totalOutputTokens);
    }

    /// <summary>
    /// Mirrors RunAgentTurnWithRetriesAsync's shape exactly (same return tuple) so the
    /// main loop can treat a human turn and an agent turn identically. Token counts are
    /// always (0, 0) for a human — there's no LLM call to meter — which is what makes a
    /// human seat show as $0 in the cost tracker rather than needing special-casing there.
    ///
    /// UNLIKE the agent path, this does NOT cap retries at MaxRejectedProposalsPerTurn.
    /// That cap exists to stop a malfunctioning model from burning tokens in an infinite
    /// rejection loop; a person clicking an illegal square isn't the same failure mode
    /// and shouldn't be auto-forfeited for it. The only way this turn ends without a move
    /// is cancellation (the person's connection/session actually ending).
    /// </summary>
    private async Task<(string ResponseText, MoveResult Result, long InputTokens, long OutputTokens)> RunHumanTurnWithRetriesAsync(
        HumanMoveGate gate, Side side, CancellationToken cancellationToken)
    {
        while (true)
        {
            string uci;
            try
            {
                uci = await gate.WaitForMoveAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                // The human's session ended (browser closed, request cancelled) before
                // submitting a move — forfeit this side rather than hang RunAsync forever.
                var snapshotOnCancel = _game.GetSnapshot();
                return (
                    "(human did not submit a move — connection ended)",
                    new MoveResult(
                        Accepted: false,
                        RejectionReason: "Human player's connection ended before a move was submitted.",
                        BoardAfterMove: snapshotOnCancel,
                        Status: GameStatus.InProgress,
                        Winner: null),
                    0, 0);
            }

            var moveResult = _game.TryApplyMove(side, uci, rawAgentText: uci);

            if (moveResult.Accepted)
            {
                return ($"Human played {uci}.", moveResult, 0, 0);
            }

            // Rejected (illegal move, wrong turn, etc.) — loop re-arms the gate and waits
            // again. The /move endpoint surfaces moveResult.RejectionReason back to the
            // person so they can pick a different move without the game stalling or the
            // human being penalized the way a misbehaving agent would be.
        }
    }

    private GameStatus DetermineTerminalStatus(BoardSnapshot snapshot) =>
        _game.DetermineStatus(snapshot.SideToMove);
}
