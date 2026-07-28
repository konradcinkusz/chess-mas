using ChessMas.Engine;
using Xunit;

namespace ChessMas.Engine.Tests;

public class ChessGameTests
{
    [Fact]
    public void NewGame_WhiteMovesFirst_And_HasTwentyLegalMoves()
    {
        var game = new ChessGame();
        var snapshot = game.GetSnapshot();

        Assert.Equal(Side.White, snapshot.SideToMove);
        Assert.Equal(20, snapshot.LegalMoves.Count); // 16 pawn advances + 4 knight moves
        Assert.False(snapshot.IsInCheck);
    }

    [Fact]
    public void TryApplyMove_RejectsMoveNotInLegalList()
    {
        var game = new ChessGame();

        // e2e5 is not a legal opening pawn move (pawns move at most two squares from start).
        var result = game.TryApplyMove(Side.White, "e2e5", rawAgentText: "I'll push to e5");

        Assert.False(result.Accepted);
        Assert.NotNull(result.RejectionReason);
        Assert.Equal(Side.White, result.BoardAfterMove.SideToMove); // state unchanged
    }

    [Fact]
    public void TryApplyMove_RejectsMoveFromWrongSide()
    {
        var game = new ChessGame();

        // It's White's turn; Black attempting a move should be rejected outright.
        var result = game.TryApplyMove(Side.Black, "e7e5", rawAgentText: "Black tries to move first");

        Assert.False(result.Accepted);
        Assert.Contains("not", result.RejectionReason, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void TryApplyMove_AcceptsLegalOpeningMove_AndAdvancesTurn()
    {
        var game = new ChessGame();

        var result = game.TryApplyMove(Side.White, "e2e4", rawAgentText: "Opening with e4");

        Assert.True(result.Accepted);
        Assert.Equal(Side.Black, result.BoardAfterMove.SideToMove);
        Assert.Single(result.BoardAfterMove.MoveHistorySan);
        Assert.Equal(GameStatus.InProgress, result.Status);
    }

    [Fact]
    public void TryApplyMove_LogsEveryAttempt_AcceptedOrNot()
    {
        var game = new ChessGame();

        game.TryApplyMove(Side.White, "e2e4", "legal");
        game.TryApplyMove(Side.White, "a2a5", "illegal - wrong side to move now, and illegal distance");

        Assert.Equal(2, game.AttemptLog.Count);
    }

    [Fact]
    public void FoolsMate_ReachesCheckmateInFourPlies()
    {
        var game = new ChessGame();

        // Fool's mate: fastest possible checkmate in chess (White loses).
        Assert.True(game.TryApplyMove(Side.White, "f2f3", "").Accepted);
        Assert.True(game.TryApplyMove(Side.Black, "e7e5", "").Accepted);
        Assert.True(game.TryApplyMove(Side.White, "g2g4", "").Accepted);
        var final = game.TryApplyMove(Side.Black, "d8h4", "");

        Assert.True(final.Accepted);
        Assert.Equal(GameStatus.Checkmate, final.Status);
        Assert.Equal(Side.Black, final.Winner);
    }
}
