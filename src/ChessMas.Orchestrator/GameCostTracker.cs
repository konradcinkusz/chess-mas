using System.Collections.Concurrent;
using ChessMas.Engine;

namespace ChessMas.Orchestrator;

public sealed record PlyCost(
    int PlyNumber,
    Side Side,
    long InputTokens,
    long OutputTokens,
    decimal? EstimatedCostUsd);

public sealed record GameCostSummary(
    string GameId,
    decimal? TotalEstimatedCostUsd,
    decimal? WhiteEstimatedCostUsd,
    decimal? BlackEstimatedCostUsd,
    long TotalInputTokens,
    long TotalOutputTokens,
    IReadOnlyList<PlyCost> ByPly,
    bool AnyUnpriced);

/// <summary>
/// Accumulates token usage and estimated USD cost as a game progresses, so the UI can
/// show a running total ("this game has cost ~$0.043 so far") rather than only a
/// post-mortem number. One instance per game; thread-safe for the fire-and-forget
/// orchestration loop that updates it from a background Task.
/// </summary>
public sealed class GameCostTracker
{
    private readonly string? _whiteModelKey;
    private readonly string? _blackModelKey;
    private readonly ModelPricingCatalog _pricingCatalog;
    private readonly ConcurrentQueue<PlyCost> _plyCosts = new();

    public string GameId { get; }

    /// <summary>
    /// A null model key for either side means that side is a human player rather than
    /// an unpriced model — RecordPly short-circuits to a fixed $0 cost for that side
    /// without ever calling into ModelPricingCatalog, so a human seat never triggers
    /// the "no pricing entry" warning log or marks the game as AnyUnpriced.
    /// </summary>
    public GameCostTracker(string gameId, string? whiteModelKey, string? blackModelKey, ModelPricingCatalog pricingCatalog)
    {
        GameId = gameId;
        _whiteModelKey = whiteModelKey;
        _blackModelKey = blackModelKey;
        _pricingCatalog = pricingCatalog;
    }

    /// <summary>
    /// Records usage for one completed ply. Call this right after agent.RunAsync(...)
    /// returns, using response.Usage — see GameOrchestrator's integration. For a human
    /// seat, GameOrchestrator always passes (0, 0) for tokens, and this method reports a
    /// fixed $0m cost rather than consulting the pricing catalog at all.
    /// </summary>
    public void RecordPly(int plyNumber, Side side, long inputTokens, long outputTokens)
    {
        var modelKey = side == Side.White ? _whiteModelKey : _blackModelKey;

        decimal? cost = modelKey is null
            ? 0m // human seat — no model, no cost, and definitely not "unpriced"
            : _pricingCatalog.EstimateCostUsd(modelKey, inputTokens, outputTokens);

        _plyCosts.Enqueue(new PlyCost(plyNumber, side, inputTokens, outputTokens, cost));
    }

    public GameCostSummary GetSummary()
    {
        var plies = _plyCosts.OrderBy(p => p.PlyNumber).ToList();
        var anyUnpriced = plies.Any(p => p.EstimatedCostUsd is null);

        decimal? Sum(IEnumerable<PlyCost> source)
        {
            var list = source.ToList();
            if (list.Count == 0) return 0m;
            if (list.Any(p => p.EstimatedCostUsd is null)) return null;
            return list.Sum(p => p.EstimatedCostUsd!.Value);
        }

        return new GameCostSummary(
            GameId: GameId,
            TotalEstimatedCostUsd: Sum(plies),
            WhiteEstimatedCostUsd: Sum(plies.Where(p => p.Side == Side.White)),
            BlackEstimatedCostUsd: Sum(plies.Where(p => p.Side == Side.Black)),
            TotalInputTokens: plies.Sum(p => p.InputTokens),
            TotalOutputTokens: plies.Sum(p => p.OutputTokens),
            ByPly: plies,
            AnyUnpriced: anyUnpriced);
    }
}
