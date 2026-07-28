using System.ComponentModel;
using System.Text.Json;
using ChessMas.Engine;
using Microsoft.Extensions.AI;

namespace ChessMas.Agents;

/// <summary>
/// Exposes the deterministic chess engine to an agent as callable tools.
/// This is the tool boundary: the agent never writes to the board directly,
/// it calls "propose_move" and receives an accept/reject result back.
/// Mirrors the "MCP/tool boundary before any write action" pattern used in
/// AureliusPromptus's agent-provisioning flow.
/// </summary>
public sealed class ChessTools
{
    private readonly ChessGame _game;
    private readonly Side _side;

    public ChessTools(ChessGame game, Side side)
    {
        _game = game;
        _side = side;
    }

    [Description("Returns the current board position as FEN, the list of legal moves in UCI and SAN notation, whether the side to move is in check, and the move history so far. Call this before proposing a move.")]
    public string GetBoardState()
    {
        var snapshot = _game.GetSnapshot();
        return JsonSerializer.Serialize(new
        {
            fen = snapshot.Fen,
            sideToMove = snapshot.SideToMove.ToString(),
            isInCheck = snapshot.IsInCheck,
            fullMoveNumber = snapshot.FullMoveNumber,
            legalMoves = snapshot.LegalMoves.Select(m => new { uci = m.Uci, san = m.San }),
            moveHistorySan = snapshot.MoveHistorySan
        });
    }

    [Description("Proposes a move in UCI notation (e.g. 'e2e4', or 'e7e8q' for promotion to queen). The engine validates it against the current legal move list and either applies it or rejects it with a reason. You MUST use a UCI string that appeared in the legalMoves list from get_board_state.")]
    public string ProposeMove(
        [Description("The move in UCI notation, e.g. 'e2e4' or 'g1f3'.")] string uci)
    {
        var result = _game.TryApplyMove(_side, uci, rawAgentText: uci);

        return JsonSerializer.Serialize(new
        {
            accepted = result.Accepted,
            rejectionReason = result.RejectionReason,
            gameStatus = result.Status.ToString(),
            winner = result.Winner?.ToString(),
            newFen = result.BoardAfterMove.Fen
        });
    }

    /// <summary>
    /// Builds the AIFunction list to hand to AsAIAgent(tools: ...). Kept as a factory
    /// method rather than static discovery so each side's tool instance is bound to
    /// its own Side — this is what stops White's agent from ever calling ProposeMove
    /// on Black's behalf, even if the LLM tries.
    /// </summary>
    public IList<AIFunction> AsAIFunctions() =>
    [
        AIFunctionFactory.Create(GetBoardState),
        AIFunctionFactory.Create(ProposeMove)
    ];
}
