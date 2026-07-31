using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Azure.AI.Projects;
using ChessMas.Agents;
using ChessMas.Engine;
using ChessMas.Orchestrator;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

const string HumanProviderKey = "human";

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
builder.Services.AddSingleton<ChessMetrics>();
builder.Services.AddSingleton<ModelPricingCatalog>();
builder.Services.AddSingleton(new ConcurrentDictionary<string, ChessGame>());
builder.Services.AddSingleton(new ConcurrentDictionary<string, GameCostTracker>());
builder.Services.AddSingleton<HumanMoveGateRegistry>();

// In-memory outcome store for the demo. Swap for a real store (Postgres via Aspire,
// as CopilotScope does for its OTLP ingest) once you need persistence across restarts.
builder.Services.AddSingleton(new ConcurrentDictionary<string, GameOutcome>());

// Every enum in this API (Side, GameStatus) must serialize as its string name, not its
// underlying int — ChessMas.Web reads "sideToMove": "White" as a string. Without this,
// minimal API's default System.Text.Json config serializes enums as numbers and the
// Blazor client's GetString() calls against those fields would return null/throw.
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
});

var app = builder.Build();
app.MapDefaultEndpoints();

app.MapPost("/games", (
    GameRequest request,
    ConcurrentDictionary<string, ChessGame> games,
    ConcurrentDictionary<string, GameOutcome> outcomes,
    ConcurrentDictionary<string, GameCostTracker> costTrackers,
    HumanMoveGateRegistry humanGates,
    ChessMetrics metrics,
    ModelPricingCatalog pricingCatalog,
    ILoggerFactory loggerFactory,
    IConfiguration config) =>
{
    var game = new ChessGame();
    games[game.GameId] = game;

    var whiteProviderKey = request.WhiteProvider ?? "default";
    var blackProviderKey = request.BlackProvider ?? "default";

    var whiteIsHuman = string.Equals(whiteProviderKey, HumanProviderKey, StringComparison.OrdinalIgnoreCase);
    var blackIsHuman = string.Equals(blackProviderKey, HumanProviderKey, StringComparison.OrdinalIgnoreCase);

    var whiteAgent = whiteIsHuman
        ? null
        : AgentBuilder.Build(config, whiteProviderKey, request.WhitePersona ?? "Play solid, principled chess.", game, Side.White);
    var blackAgent = blackIsHuman
        ? null
        : AgentBuilder.Build(config, blackProviderKey, request.BlackPersona ?? "Play solid, principled chess.", game, Side.Black);

    var whiteGate = whiteIsHuman ? humanGates.GetOrCreate(game.GameId + ":white") : null;
    var blackGate = blackIsHuman ? humanGates.GetOrCreate(game.GameId + ":black") : null;

    // Pricing lookups are skipped entirely for a human seat rather than resolved to a
    // model key — there's no model, so there's nothing to warn about not finding a price
    // for. GameCostTracker treats a null model key as "always $0, never unpriced."
    var whiteModelKey = whiteIsHuman ? null : AgentBuilder.ResolveModelKey(config, whiteProviderKey);
    var blackModelKey = blackIsHuman ? null : AgentBuilder.ResolveModelKey(config, blackProviderKey);
    var costTracker = new GameCostTracker(game.GameId, whiteModelKey, blackModelKey, pricingCatalog);
    costTrackers[game.GameId] = costTracker;

    var orchestrator = new GameOrchestrator(
        game, whiteAgent, blackAgent,
        new GameOrchestratorOptions(),
        metrics,
        loggerFactory.CreateLogger<GameOrchestrator>(),
        costTracker,
        whiteHumanGate: whiteGate,
        blackHumanGate: blackGate);

    // Fire-and-forget on purpose for this sketch: the demo UI polls /games/{id}.
    // For production, replace with a background job (Aspire + a queue, or SignalR
    // push from ChessMas.Web) rather than an unobserved Task.
    _ = Task.Run(async () =>
    {
        var outcome = await orchestrator.RunAsync();
        outcomes[game.GameId] = outcome;
        humanGates.Remove(game.GameId + ":white");
        humanGates.Remove(game.GameId + ":black");
    });

    return Results.Accepted($"/games/{game.GameId}", new
    {
        gameId = game.GameId,
        whiteIsHuman,
        blackIsHuman
    });
});

app.MapGet("/games/{id}/state", (string id, ConcurrentDictionary<string, ChessGame> games) =>
{
    if (!games.TryGetValue(id, out var game))
    {
        return Results.NotFound();
    }

    return Results.Ok(game.GetSnapshot());
});

app.MapGet("/games/{id}/outcome", (string id, ConcurrentDictionary<string, GameOutcome> outcomes) =>
    outcomes.TryGetValue(id, out var outcome) ? Results.Ok(outcome) : Results.NoContent());

// Live cost readout — pollable at any point during the game, not just after it ends.
app.MapGet("/games/{id}/cost", (string id, ConcurrentDictionary<string, GameCostTracker> costTrackers) =>
    costTrackers.TryGetValue(id, out var tracker) ? Results.Ok(tracker.GetSummary()) : Results.NotFound());

// Human move submission. "side" tells us which gate to submit against — a game can have
// a human on one or both sides, each with its own independently-keyed gate.
app.MapPost("/games/{id}/move", (
    string id,
    HumanMoveRequest request,
    ConcurrentDictionary<string, ChessGame> games,
    HumanMoveGateRegistry humanGates) =>
{
    if (!games.TryGetValue(id, out var game))
    {
        return Results.NotFound();
    }

    var sideKey = request.Side.Equals("white", StringComparison.OrdinalIgnoreCase) ? "white" : "black";
    if (!humanGates.TryGet($"{id}:{sideKey}", out var gate))
    {
        return Results.BadRequest(new { error = $"No human seat registered for {sideKey} in this game." });
    }

    if (!gate.IsWaitingForMove)
    {
        // Either it's not this side's turn right now, or the game already ended.
        // 409 rather than silently dropping the move so the UI can tell the person why
        // their click didn't do anything.
        return Results.Conflict(new { error = "It is not currently this side's turn to move." });
    }

    var accepted = gate.SubmitMove(request.Uci);
    if (!accepted)
    {
        return Results.Conflict(new { error = "Move submission missed the turn window — try again." });
    }

    // The orchestrator processes the move asynchronously in its background Task; the
    // caller should poll /games/{id}/state afterward the same way it already does for
    // agent turns, rather than expecting the result inline here.
    return Results.Accepted($"/games/{id}/state");
});

app.Run();

internal sealed record GameRequest(
    string? WhiteProvider,
    string? BlackProvider,
    string? WhitePersona,
    string? BlackPersona);

internal sealed record HumanMoveRequest(string Side, string Uci);

/// <summary>
/// Builds an AIAgent for one side from config, dispatching to whichever construction
/// path the configured "Kind" needs: IChatClient-backed (Anthropic direct, plain Azure
/// OpenAI, Ollama) or Azure AI Foundry project-backed. This is the one place that knows
/// both paths exist — ChessMas.Agents exposes both Create() and CreateFromFoundry()
/// but doesn't itself decide which to call. Not consulted at all for a human seat —
/// Program.cs checks for the "human" provider key before ever calling into this class.
/// </summary>
internal static class AgentBuilder
{
    public static AIAgent Build(IConfiguration config, string providerKey, string persona, ChessGame game, Side side)
    {
        var section = config.GetSection($"ChessAgents:{providerKey}");
        var kind = section["Kind"] ?? "AzureOpenAI";

        if (kind == "Foundry")
        {
            return BuildFoundryAgent(section, persona, game, side);
        }

        var chatClient = ChatClientFactory.Create(section, kind);
        return ChessAgentFactory.Create(
            new ChessAgentConfig(providerKey, persona, chatClient), game, side);
    }

    /// <summary>
    /// Extracts the model key used for pricing lookups from whichever provider config a
    /// side is using. Separate from Build() because pricing needs the model identifier
    /// regardless of which construction path was taken.
    /// </summary>
    public static string ResolveModelKey(IConfiguration config, string providerKey)
    {
        var section = config.GetSection($"ChessAgents:{providerKey}");
        // PricingKey lets you point two different provider entries at the same price-table
        // row (e.g. "claude" and "claude-via-foundry" both billed at Anthropic's list rate,
        // even though one goes through Foundry's CCU conversion) — falls back to Model/Deployment.
        return section["PricingKey"] ?? section["Model"] ?? section["Deployment"] ?? providerKey;
    }

    private static AIAgent BuildFoundryAgent(IConfigurationSection section, string persona, ChessGame game, Side side)
    {
        // Project endpoint shape: https://<resource>.services.ai.azure.com/api/projects/<project>
        // "resource" is the Foundry resource name; "project" is the Foundry project within it.
        // Confirmed against Microsoft Learn's Foundry Agent Framework docs, mid-2026.
        var endpoint = section["ProjectEndpoint"]
            ?? throw new InvalidOperationException("Missing ProjectEndpoint config for Foundry provider.");
        var deployment = section["Deployment"]
            ?? throw new InvalidOperationException("Missing Deployment config for Foundry provider.");

        // DefaultAzureCredential picks up `az login` locally, or managed identity in
        // production. Swap for ManagedIdentityCredential explicitly once deployed —
        // see the warning Microsoft's own docs attach to DefaultAzureCredential in prod.
        var projectClient = new AIProjectClient(new Uri(endpoint), new Azure.Identity.DefaultAzureCredential());

        return ChessAgentFactory.CreateFromFoundry(
            new ChessFoundryAgentConfig("Foundry", persona, projectClient, deployment), game, side);
    }
}

/// <summary>
/// Resolves an IChatClient from config per named provider. This is the config-driven
/// equivalent of the original Python prototype's per-agent model selection: appsettings
/// (or Aspire-injected env vars) decide which backend plays which side, no code change
/// needed to run e.g. Claude vs GPT-4o, or Claude vs a local Ollama model.
/// </summary>
internal static class ChatClientFactory
{
    public static IChatClient Create(IConfigurationSection section, string kind)
    {
        return kind switch
        {
            "AzureOpenAI" => CreateAzureOpenAiClient(section),
            "Anthropic" => CreateAnthropicClient(section),
            "Ollama" => CreateOllamaClient(section),
            _ => throw new NotSupportedException($"Unknown chat client kind '{kind}'.")
        };
    }

    private static IChatClient CreateAzureOpenAiClient(IConfigurationSection section)
    {
        var endpoint = section["Endpoint"] ?? throw new InvalidOperationException("Missing Endpoint config.");
        var deployment = section["Deployment"] ?? throw new InvalidOperationException("Missing Deployment config.");

        var azureClient = new Azure.AI.OpenAI.AzureOpenAIClient(
            new Uri(endpoint),
            new Azure.Identity.DefaultAzureCredential());

        return azureClient.GetChatClient(deployment).AsIChatClient();
    }

    private static IChatClient CreateAnthropicClient(IConfigurationSection section)
    {
        var apiKey = section["ApiKey"];
        var model = section["Model"] ?? "claude-sonnet-5";

        // The parameterless ctor reads ANTHROPIC_API_KEY from the environment, which is how
        // the AppHost injects the key; an explicit ApiKey in config wins when present.
        var client = string.IsNullOrWhiteSpace(apiKey)
            ? new Anthropic.AnthropicClient()
            : new Anthropic.AnthropicClient(new Anthropic.Core.ClientOptions { ApiKey = apiKey });

        // Anthropic's API requires max_tokens on every request — unlike the OpenAI-shaped
        // APIs it has no server-side default, so a value has to be supplied here or every
        // call fails. 1024 is ample for "one sentence of reasoning plus a tool call".
        return client.AsIChatClient(model, defaultMaxOutputTokens: 1024);
    }

    private static IChatClient CreateOllamaClient(IConfigurationSection section)
    {
        var endpoint = section["Endpoint"] ?? "http://localhost:11434";
        var model = section["Model"] ?? "llama3.1";
        var ollamaApiClient = new OllamaSharp.OllamaApiClient(new Uri(endpoint), model);
        return ollamaApiClient; // OllamaApiClient : IChatClient
    }
}
