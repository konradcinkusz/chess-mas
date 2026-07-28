using ChessMas.Engine;
using ChessMas.Orchestrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ChessMas.Orchestrator.Tests;

public class GameCostTrackerTests
{
    private static ModelPricingCatalog BuildCatalog(Dictionary<string, string?> settings)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();

        return new ModelPricingCatalog(config, NullLogger<ModelPricingCatalog>.Instance);
    }

    [Fact]
    public void EstimateCostUsd_ComputesInputAndOutputSeparately()
    {
        var catalog = BuildCatalog(new()
        {
            ["ModelPricing:test-model:InputPerMillion"] = "2.50",
            ["ModelPricing:test-model:OutputPerMillion"] = "10.00"
        });

        // 1,000,000 input tokens @ $2.50/M + 500,000 output tokens @ $10/M = $2.50 + $5.00
        var cost = catalog.EstimateCostUsd("test-model", inputTokens: 1_000_000, outputTokens: 500_000);

        Assert.NotNull(cost);
        Assert.Equal(7.50m, cost);
    }

    [Fact]
    public void EstimateCostUsd_ReturnsNull_ForUnknownModel_NotZero()
    {
        var catalog = BuildCatalog(new());

        var cost = catalog.EstimateCostUsd("nonexistent-model", 1000, 1000);

        Assert.Null(cost); // must be null, not 0 — distinguishes "unpriced" from "free"
    }

    [Fact]
    public void GameCostTracker_AggregatesAcrossPliesAndSides()
    {
        var catalog = BuildCatalog(new()
        {
            ["ModelPricing:white-model:InputPerMillion"] = "1.00",
            ["ModelPricing:white-model:OutputPerMillion"] = "2.00",
            ["ModelPricing:black-model:InputPerMillion"] = "3.00",
            ["ModelPricing:black-model:OutputPerMillion"] = "4.00"
        });

        var tracker = new GameCostTracker("game-1", "white-model", "black-model", catalog);

        tracker.RecordPly(0, Side.White, inputTokens: 1_000_000, outputTokens: 1_000_000); // $1 + $2 = $3
        tracker.RecordPly(1, Side.Black, inputTokens: 1_000_000, outputTokens: 1_000_000); // $3 + $4 = $7

        var summary = tracker.GetSummary();

        Assert.Equal(3.00m, summary.WhiteEstimatedCostUsd);
        Assert.Equal(7.00m, summary.BlackEstimatedCostUsd);
        Assert.Equal(10.00m, summary.TotalEstimatedCostUsd);
        Assert.False(summary.AnyUnpriced);
        Assert.Equal(2, summary.ByPly.Count);
    }

    [Fact]
    public void GameCostTracker_MarksUnpriced_WhenAnyPlyHasNoPriceEntry()
    {
        var catalog = BuildCatalog(new()
        {
            ["ModelPricing:white-model:InputPerMillion"] = "1.00",
            ["ModelPricing:white-model:OutputPerMillion"] = "2.00"
            // "black-model" intentionally missing from the price table
        });

        var tracker = new GameCostTracker("game-2", "white-model", "black-model", catalog);

        tracker.RecordPly(0, Side.White, 1_000_000, 1_000_000);
        tracker.RecordPly(1, Side.Black, 1_000_000, 1_000_000);

        var summary = tracker.GetSummary();

        Assert.True(summary.AnyUnpriced);
        Assert.Null(summary.TotalEstimatedCostUsd); // whole-game total can't be trusted if any part is unknown
        Assert.Equal(3.00m, summary.WhiteEstimatedCostUsd); // but per-side totals still work where fully known
        Assert.Null(summary.BlackEstimatedCostUsd);
    }

    [Fact]
    public void GameCostTracker_HumanSeat_IsAlwaysZeroCost_NeverUnpriced()
    {
        var catalog = BuildCatalog(new()
        {
            ["ModelPricing:white-model:InputPerMillion"] = "5.00",
            ["ModelPricing:white-model:OutputPerMillion"] = "20.00"
        });

        // Black is a human seat: null model key, not an unpriced/missing model.
        var tracker = new GameCostTracker("game-3", "white-model", null, catalog);

        tracker.RecordPly(0, Side.White, 1_000_000, 1_000_000); // $5 + $20 = $25
        tracker.RecordPly(1, Side.Black, 0, 0); // human move — GameOrchestrator always passes 0,0

        var summary = tracker.GetSummary();

        Assert.False(summary.AnyUnpriced); // a human seat must never trip the "unpriced" flag
        Assert.Equal(25.00m, summary.WhiteEstimatedCostUsd);
        Assert.Equal(0m, summary.BlackEstimatedCostUsd);
        Assert.Equal(25.00m, summary.TotalEstimatedCostUsd);
    }
}
