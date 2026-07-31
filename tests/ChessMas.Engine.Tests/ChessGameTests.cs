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

    [Fact]
    public void LegalMoves_CarryRealSan_NotCoordinatePairs()
    {
        var game = new ChessGame();
        var snapshot = game.GetSnapshot();

        // The move list handed to an agent must be real SAN — "e4", "Nf3" — because the
        // instructions tell the model it may reason in either notation. A coordinate pair
        // like "e2-e4" would silently degrade that half of the contract.
        Assert.Contains(snapshot.LegalMoves, m => m.Uci == "e2e4" && m.San == "e4");
        Assert.Contains(snapshot.LegalMoves, m => m.Uci == "g1f3" && m.San == "Nf3");
    }

    [Fact]
    public void MoveHistory_RecordsAnnotatedSan_ThroughCheckmate()
    {
        var game = new ChessGame();

        game.TryApplyMove(Side.White, "f2f3", "");
        game.TryApplyMove(Side.Black, "e7e5", "");
        game.TryApplyMove(Side.White, "g2g4", "");
        var final = game.TryApplyMove(Side.Black, "d8h4", "");

        Assert.Equal(new[] { "f3", "e5", "g4", "Qh4#" }, final.BoardAfterMove.MoveHistorySan);
    }

    [Fact]
    public void Promotion_OffersAllFourPieces_AsDistinctUciMoves()
    {
        // White pawn on a7, bare kings — the only pawn move is the promotion.
        var game = new ChessGame("4k3/P7/8/8/8/8/8/4K3 w - - 0 1");
        var promotions = game.GetSnapshot().LegalMoves
            .Where(m => m.Uci.StartsWith("a7a8", StringComparison.Ordinal))
            .Select(m => m.Uci)
            .OrderBy(u => u)
            .ToArray();

        Assert.Equal(new[] { "a7a8b", "a7a8n", "a7a8q", "a7a8r" }, promotions);
    }

    [Fact]
    public void Promotion_AppliesTheRequestedPiece_NotJustTheDestination()
    {
        var game = new ChessGame("4k3/P7/8/8/8/8/8/4K3 w - - 0 1");

        var result = game.TryApplyMove(Side.White, "a7a8r", "underpromote to rook");

        Assert.True(result.Accepted);
        Assert.Equal("R3k3/8/8/8/8/8/8/4K3 b - - 0 1", result.BoardAfterMove.Fen);
        Assert.Equal("a8=R+", Assert.Single(result.BoardAfterMove.MoveHistorySan));
    }

    [Fact]
    public void Stalemate_IsReportedAsStalemate_NotCheckmate()
    {
        // Black king on h8 has no legal move and is not in check after Qg6.
        var game = new ChessGame("7k/8/5K2/8/8/8/8/6Q1 w - - 0 1");

        var result = game.TryApplyMove(Side.White, "g1g6", "stalemating move");

        Assert.True(result.Accepted);
        Assert.Equal(GameStatus.Stalemate, result.Status);
        Assert.Null(result.Winner);
    }

    [Fact]
    public void InsufficientMaterial_IsReportedAsADraw()
    {
        // King takes the last rook, leaving bare kings.
        var game = new ChessGame("4k3/8/8/8/8/8/4r3/4K3 w - - 0 1");

        var result = game.TryApplyMove(Side.White, "e1e2", "capture the last piece");

        Assert.True(result.Accepted);
        Assert.Equal(GameStatus.DrawByInsufficientMaterial, result.Status);
        Assert.Null(result.Winner);
    }

    [Fact]
    public void FullMoveNumber_AdvancesOncePerBlackMove()
    {
        var game = new ChessGame();
        Assert.Equal(1, game.GetSnapshot().FullMoveNumber);

        game.TryApplyMove(Side.White, "e2e4", "");
        Assert.Equal(1, game.GetSnapshot().FullMoveNumber);

        game.TryApplyMove(Side.Black, "e7e5", "");
        Assert.Equal(2, game.GetSnapshot().FullMoveNumber);
    }

    [Fact]
    public void Castling_IsOfferedAsAKingTwoSquareMove_WithCastlingSan()
    {
        var game = new ChessGame("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1");

        var castles = game.GetSnapshot().LegalMoves.Where(m => m.San is "O-O" or "O-O-O").ToArray();

        // Exactly two: the underlying library also emits the Chess960 king-takes-rook
        // encodings (e1h1 / e1a1), which are filtered out of the advertised list.
        Assert.Equal(2, castles.Length);
        Assert.Contains(castles, m => m.Uci == "e1g1" && m.San == "O-O");
        Assert.Contains(castles, m => m.Uci == "e1c1" && m.San == "O-O-O");
    }

    [Fact]
    public void Castling_StillAcceptsTheChess960Encoding_EvenThoughItIsNotAdvertised()
    {
        var game = new ChessGame("r3k2r/8/8/8/8/8/8/R3K2R w KQkq - 0 1");

        // Strict about what it advertises, lenient about what it accepts: e1h1 is a
        // genuinely legal way to express kingside castling, so refusing it would be the
        // engine policing notation rather than legality.
        var result = game.TryApplyMove(Side.White, "e1h1", "castle, rook-square notation");

        Assert.True(result.Accepted);
        Assert.Equal("O-O", Assert.Single(result.BoardAfterMove.MoveHistorySan));
        Assert.StartsWith("r3k2r/8/8/8/8/8/8/R4RK1", result.BoardAfterMove.Fen);
    }
}
