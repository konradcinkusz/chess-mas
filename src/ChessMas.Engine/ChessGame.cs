using ChessDotNetCore;

namespace ChessMas.Engine;

/// <summary>
/// Deterministic chess rules engine. This is the single source of truth for legality —
/// agents PROPOSE moves, this class ACCEPTS or REJECTS them. No LLM output ever reaches
/// the board state without passing through here first.
///
/// NOTE ON THIRD-PARTY API: built against ChessDotNetCore (NuGet, MIT). All calls into
/// the underlying library are confined to this one file by design — if the installed
/// package version renames a member, this is the only place that needs to change.
/// </summary>
public sealed class ChessGame
{
    private readonly ChessDotNetCore.ChessGame _board;
    private readonly List<string> _sanHistory = new();
    private readonly List<MoveAttempt> _attemptLog = new();

    public string GameId { get; } = Guid.NewGuid().ToString("N");

    public ChessGame()
    {
        _board = new ChessDotNetCore.ChessGame();
    }

    /// <summary>
    /// Starts from an arbitrary position. Used by tests to reach endgames, promotions and
    /// draw conditions without playing forty plies to get there, and by any future
    /// resume-a-saved-game path. The SAN history starts empty — a FEN carries the position,
    /// not the moves that produced it.
    /// </summary>
    public ChessGame(string fen)
    {
        _board = new ChessDotNetCore.ChessGame(fen);
    }

    public IReadOnlyList<MoveAttempt> AttemptLog => _attemptLog;

    public BoardSnapshot GetSnapshot()
    {
        return new BoardSnapshot(
            Fen: _board.GetFen(),
            SideToMove: ToSide(_board.CurrentPlayer),
            LegalMoves: BuildLegalMoves(),
            MoveHistorySan: _sanHistory.ToList(),
            IsInCheck: _board.IsInCheck(_board.CurrentPlayer),
            FullMoveNumber: _board.FullMoveNumber);
    }

    /// <summary>
    /// Attempts to apply a move proposed by an agent. Rejects anything not present
    /// in the current legal move list — this is the hard boundary that prevents
    /// hallucinated or illegal moves from ever touching game state.
    /// </summary>
    public MoveResult TryApplyMove(Side proposedBy, string uci, string rawAgentText)
    {
        _attemptLog.Add(new MoveAttempt(proposedBy.ToString(), uci, rawAgentText, DateTimeOffset.UtcNow));

        var currentSnapshot = GetSnapshot();
        if (currentSnapshot.SideToMove != proposedBy)
        {
            return Reject($"It is not {proposedBy}'s turn.", currentSnapshot);
        }

        // Match against the library's own Move objects rather than reconstructing one from
        // the UCI string: promotions differ only by a Promotion char, so replaying the exact
        // object the generator produced removes any parsing or casing ambiguity.
        var matched = _board.GetValidMoves(_board.CurrentPlayer)
            .FirstOrDefault(m => string.Equals(ToUci(m), uci, StringComparison.OrdinalIgnoreCase));

        if (matched is null)
        {
            return Reject($"'{uci}' is not a legal move in this position.", currentSnapshot);
        }

        var moveType = _board.MakeMove(matched, alreadyValidated: true);

        if (moveType == MoveType.Invalid)
        {
            // Should not happen given the check above, but never trust it silently —
            // surface it as a rejection rather than letting state drift.
            return Reject($"Engine rejected '{uci}' on apply despite matching legal-move list.", currentSnapshot);
        }

        // SAN is only well-defined once a move has actually been played — LastMove carries
        // the disambiguated, check/mate-annotated form (e.g. "Qh4#", "a8=Q+").
        _sanHistory.Add(_board.LastMove?.SAN ?? ToUci(matched));

        var newSnapshot = GetSnapshot();
        var status = DetermineStatus(newSnapshot.SideToMove);
        var winner = status == GameStatus.Checkmate ? proposedBy : (Side?)null;

        return new MoveResult(Accepted: true, RejectionReason: null, BoardAfterMove: newSnapshot, Status: status, Winner: winner);
    }

    /// <summary>
    /// Classifies the position after a move. <paramref name="sideToMoveNext"/> is the side
    /// that would move next — it is that side which is checkmated or stalemated.
    /// </summary>
    public GameStatus DetermineStatus(Side sideToMoveNext)
    {
        var player = ToPlayer(sideToMoveNext);

        if (_board.IsCheckmated(player)) return GameStatus.Checkmate;
        if (_board.IsStalemated(player)) return GameStatus.Stalemate;
        if (_board.IsInsufficientMaterial()) return GameStatus.DrawByInsufficientMaterial;

        // The library reports repetition and the fifty-move rule as *claimable*, matching
        // FIDE — neither ends the game on its own. ChessMas adjudicates them anyway: there
        // is nobody to lodge a claim in an agent-vs-agent game, and without this two models
        // shuffling pieces would loop until the move cap.
        if (_board.ThreeFoldRepeatAndThisCanResultInDraw) return GameStatus.DrawByRepetition;
        if (_board.FiftyMovesAndThisCanResultInDraw) return GameStatus.DrawByFiftyMoveRule;

        return _board.GameResult switch
        {
            GameResult.Mate => GameStatus.Checkmate,
            GameResult.Stalemated => GameStatus.Stalemate,
            GameResult.ThreeFoldRepeat => GameStatus.DrawByRepetition,
            GameResult.FiftyRuleRepeat => GameStatus.DrawByFiftyMoveRule,
            GameResult.InsufficientMaterial => GameStatus.DrawByInsufficientMaterial,
            GameResult.WhiteResign or GameResult.BlackResign => GameStatus.Resigned,
            _ => GameStatus.InProgress
        };
    }

    /// <summary>
    /// Builds the legal-move list handed to agents, in both UCI and SAN.
    ///
    /// SAN can only be read back off a move that has actually been played, so each
    /// candidate is played on a throwaway board built from the current FEN and then undone.
    /// The live board is never mutated to answer a question about a move nobody has made.
    /// </summary>
    private List<LegalMove> BuildLegalMoves()
    {
        var moves = _board.GetValidMoves(_board.CurrentPlayer);
        var scratch = new ChessDotNetCore.ChessGame(_board.GetFen());
        var result = new List<LegalMove>(moves.Count);

        foreach (var move in moves)
        {
            var uci = ToUci(move);
            var san = uci;

            if (scratch.MakeMove(move, alreadyValidated: true) != MoveType.Invalid)
            {
                var played = scratch.LastMove;
                san = played?.SAN ?? uci;
                var isCastling = played?.Castling is not null and not CastlingType.None;
                scratch.Undo();

                // The library emits castling twice: once as the standard two-square king
                // move (e1g1) and once as king-takes-own-rook (e1h1), which is the Chess960
                // encoding. Both are legal and both are accepted on input, but only the
                // standard form is advertised — "e1h1" reads as an illegal king move to a
                // model trained on ordinary UCI, and offering two entries for one move
                // invites the agent to "pick the other one" after a rejection.
                if (isCastling && !IsStandardCastlingEncoding(move))
                {
                    continue;
                }
            }

            result.Add(new LegalMove(uci, san));
        }

        return result;
    }

    /// <summary>Standard UCI castling moves the king two files, onto the g- or c-file.</summary>
    private static bool IsStandardCastlingEncoding(Move m) => m.NewPosition.Line is Line.g or Line.c;

    private static string ToUci(Move m)
    {
        var promo = m.Promotion.HasValue ? char.ToLowerInvariant(m.Promotion.Value).ToString() : string.Empty;
        return $"{m.OriginalPosition}{m.NewPosition}".ToLowerInvariant() + promo;
    }

    private static Side ToSide(Player p) => p == Player.Black ? Side.Black : Side.White;

    private static Player ToPlayer(Side s) => s == Side.Black ? Player.Black : Player.White;

    private static MoveResult Reject(string reason, BoardSnapshot currentSnapshot) =>
        new(Accepted: false, RejectionReason: reason, BoardAfterMove: currentSnapshot, Status: GameStatus.InProgress, Winner: null);
}
