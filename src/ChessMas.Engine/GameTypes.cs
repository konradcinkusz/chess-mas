namespace ChessMas.Engine;

public enum Side
{
    White,
    Black
}

public enum GameStatus
{
    InProgress,
    Checkmate,
    Stalemate,
    DrawByRepetition,
    DrawByFiftyMoveRule,
    DrawByInsufficientMaterial,
    Resigned,
    IllegalMoveAborted
}

/// <summary>
/// A single legal move offered to an agent, expressed in both machine (UCI) and
/// human-readable (SAN) form so the LLM can reason about it either way.
/// </summary>
public sealed record LegalMove(string Uci, string San);

/// <summary>
/// Snapshot of the game handed to an agent each turn. Deliberately flat and
/// self-contained: an agent should never need to remember prior turns itself —
/// this is the fix for the "agent forgets which piece it's moving" failure mode
/// from the original prompt-only prototype.
/// </summary>
public sealed record BoardSnapshot(
    string Fen,
    Side SideToMove,
    IReadOnlyList<LegalMove> LegalMoves,
    IReadOnlyList<string> MoveHistorySan,
    bool IsInCheck,
    int FullMoveNumber);

public sealed record MoveResult(
    bool Accepted,
    string? RejectionReason,
    BoardSnapshot BoardAfterMove,
    GameStatus Status,
    Side? Winner);

public sealed record MoveAttempt(string SideName, string Uci, string RawAgentText, DateTimeOffset TimestampUtc);
