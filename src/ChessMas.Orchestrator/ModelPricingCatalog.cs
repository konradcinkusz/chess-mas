using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace ChessMas.Orchestrator;

/// <summary>
/// USD price per token for one model/deployment, plus which billing model it represents.
/// Deliberately a plain config record, not a hardcoded switch statement: prices change
/// often (Anthropic's own pricing page shows a scheduled Aug 31, 2026 rate change; Azure
/// OpenAI rates move independently), and some providers don't bill in flat USD/token at
/// all — Claude via Azure AI Foundry bills in Claude Consumption Units (CCU) through the
/// Azure Marketplace, converted from a USD-equivalent token calculation. Treat every
/// number here as "best effort, verify against your actual invoice," never as fact baked
/// into logic.
/// </summary>
public sealed record ModelPrice(
    string ModelKey,
    decimal InputPricePerMillionTokensUsd,
    decimal OutputPricePerMillionTokensUsd,
    string BillingNote = "");

/// <summary>
/// Looks up per-model pricing from config (appsettings section "ModelPricing") and turns
/// token usage into an estimated USD cost. This is an ESTIMATE:
///  - It ignores prompt caching discounts, batch pricing, and negotiated enterprise rates.
///  - For Claude-in-Foundry specifically, actual billing goes through Claude Consumption
///    Units (100 CCU = $1 USD, converted from standard per-model rates by Anthropic/Azure,
///    with any negotiated discount applied before conversion) — the number shown here is
///    the pre-CCU-conversion estimate, not your literal Azure Marketplace line item.
///  - Azure OpenAI's own "list price" also commonly differs from realized cost by 15-40%
///    once support plans, PTU idle time, etc. are factored in — this tracker only ever
///    covers per-call token cost, nothing else on the bill.
/// Good enough for "which backend is burning more per game" comparisons; not a substitute
/// for reading your actual invoice.
/// </summary>
public sealed class ModelPricingCatalog
{
    private readonly Dictionary<string, ModelPrice> _prices;
    private readonly ILogger<ModelPricingCatalog> _logger;

    public ModelPricingCatalog(IConfiguration config, ILogger<ModelPricingCatalog> logger)
    {
        _logger = logger;
        _prices = config.GetSection("ModelPricing")
            .GetChildren()
            .ToDictionary(
                section => section.Key,
                section => new ModelPrice(
                    ModelKey: section.Key,
                    InputPricePerMillionTokensUsd: section.GetValue<decimal>("InputPerMillion"),
                    OutputPricePerMillionTokensUsd: section.GetValue<decimal>("OutputPerMillion"),
                    BillingNote: section["Note"] ?? ""),
                StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Returns an estimated USD cost for the given token counts under the given model key.
    /// Returns null (rather than 0) when the model isn't in the price table, so callers can
    /// distinguish "genuinely free" from "we don't know the price" and show that honestly
    /// in the UI instead of silently reporting $0.00.
    /// </summary>
    public decimal? EstimateCostUsd(string modelKey, long inputTokens, long outputTokens)
    {
        if (!_prices.TryGetValue(modelKey, out var price))
        {
            _logger.LogWarning(
                "No pricing entry for model '{ModelKey}' — cost for this call will show as unknown, not zero.",
                modelKey);
            return null;
        }

        var inputCost = inputTokens / 1_000_000m * price.InputPricePerMillionTokensUsd;
        var outputCost = outputTokens / 1_000_000m * price.OutputPricePerMillionTokensUsd;
        return inputCost + outputCost;
    }
}
