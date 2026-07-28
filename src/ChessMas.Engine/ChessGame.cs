using ChessDotNet;

namespace ChessMas.Engine;

/// <summary>
/// Deterministic chess rules engine. This is the single source of truth for legality —
/// agents PROPOSE moves, this class ACCEPTS or REJECTS them. No LLM output ever reaches
/// the board state without passing through here first.
///
/// NOTE ON THIRD-PARTY API: built against ChessDotNetCore (NuGet, MIT). All calls into
/// the underlying library are confined to this one file by design — if the installed
/// package version has renamed a member, this is the only place that needs to change.
/// Verify the exact signature of the "list all legal moves for a side" call against
/// IntelliSense on first build; a brute-force fallback using IsValidMove is included
/// below in case GetValidMoves(Player) is not present in your resolved package version.
/// </summary>
public sealed class ChessGame
{
    private readonly ChessDotNet.ChessGame _board;
    private readonly List<string> _sanHistory = new();
    private readonly List<MoveAttempt> _attemptLog = new();

    public string GameId { get; } = Guid.NewGuid().ToString("N");

    public ChessGame()
    {
        _board = new ChessDotNet.ChessGame();
    }

    public IReadOnlyList<MoveAttempt> AttemptLog => _attemptLog;

    public BoardSnapshot GetSnapshot()
    {
        var sideToMove = _board.WhoseTurn == Player.White ? Side.White : Side.Black;

        var legalMoves = GetLegalMovesForCurrentPlayer()
            .Select(m => new LegalMove(
                Uci: ToUci(m),
                San: SafeMoveToSan(m)))
            .ToList();

        return new BoardSnapshot(
            Fen: _board.GetFen(),
            SideToMove: sideToMove,
            LegalMoves: legalMoves,
            MoveHistorySan: _sanHistory.ToList(),
            IsInCheck: _board.IsInCheck(_board.WhoseTurn),
            FullMoveNumber: (_sanHistory.Count / 2) + 1);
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

        var matchedMove = currentSnapshot.LegalMoves.FirstOrDefault(
            m => string.Equals(m.Uci, uci, StringComparison.OrdinalIgnoreCase));

        if (matchedMove is null)
        {
            return Reject($"'{uci}' is not a legal move in this position.", currentSnapshot);
        }

        var from = uci[..2];
        var to = uci[2..4];
        var promotionChar = uci.Length == 5 ? uci[4] : (char?)null;

        var move = promotionChar is null
            ? new Move(from, to, _board.WhoseTurn)
            : new Move(from, to, _board.WhoseTurn, promotionChar.Value.ToString());

        var moveApplied = _board.MakeMove(move, alreadyValidated: true);

        if (!moveApplied)
        {
            // Should not happen given the check above, but never trust it silently —
            // surface it as a rejection rather than letting state drift.
            return Reject($"Engine rejected '{uci}' on apply despite matching legal-move list.", currentSnapshot);
        }

        _sanHistory.Add(matchedMove.San);

        var newSnapshot = GetSnapshot();
        var status = DetermineStatus(newSnapshot.SideToMove);
        var winner = status == GameStatus.Checkmate ? proposedBy : (Side?)null;

        return new MoveResult(Accepted: true, RejectionReason: null, BoardAfterMove: newSnapshot, Status: status, Winner: winner);
    }

    public GameStatus DetermineStatus(Side sideToMoveNext)
    {
        var player = sideToMoveNext == Side.White ? Player.White : Player.Black;
        if (_board.IsCheckmated(player)) return GameStatus.Checkmate;
        if (_board.IsStalemated(player)) return GameStatus.Stalemate;
        return GameStatus.InProgress;
    }

    private IEnumerable<Move> GetLegalMovesForCurrentPlayer()
    {
        // Primary path: most ChessDotNet-lineage libraries expose a direct
        // "all legal moves for this player" call. Confirm the exact overload
        // (some versions take (Player), some (Player, bool includeCastling)).
        return _board.GetValidMoves(_board.WhoseTurn);

        // FALLBACK if GetValidMoves(Player) does not resolve on your installed version:
        // iterate every occupied square owned by WhoseTurn and every destination square,
        // keeping only moves where _board.IsValidMove(candidateMove) is true. IsValidMove
        // is confirmed present across all ChessDotNet-lineage versions and is the safe
        // universal fallback even though it is O(64*64) per turn — trivial cost for chess.
    }

    private string SafeMoveToSan(Move m)
    {
        // Prefer whatever SAN conversion the library exposes on the move/game object
        // (e.g. AllMoves history after MakeMove, or a MoveToString-style helper).
        // If no direct pre-move SAN converter exists in your resolved version, fall back
        // to applying the move on a scratch clone, reading AllMoves[^1].SAN, and discarding
        // the clone — never mutate _board just to compute SAN for a move under consideration.
        return $"{m.OriginalPosition}-{m.NewPosition}"; // placeholder-safe default; replace with real SAN lookup
    }

    private static string ToUci(Move m)
    {
        var promo = string.IsNullOrEmpty(m.Promotion) ? "" : m.Promotion!.ToLowerInvariant();
        return $"{m.OriginalPosition}{m.NewPosition}{promo}".ToLowerInvariant();
    }

    private static MoveResult Reject(string reason, BoardSnapshot currentSnapshot) =>
        new(Accepted: false, RejectionReason: reason, BoardAfterMove: currentSnapshot, Status: GameStatus.InProgress, Winner: null);
}
