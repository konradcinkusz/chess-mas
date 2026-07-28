using Azure.AI.Projects;
using ChessMas.Engine;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace ChessMas.Agents;

/// <summary>
/// Config for an IChatClient-backed agent (Anthropic direct, plain Azure OpenAI, Ollama).
/// </summary>
public sealed record ChessAgentConfig(
    string DisplayName,
    string PersonaInstructions,
    IChatClient ChatClient);

/// <summary>
/// Config for an agent backed by an Azure AI Foundry project. Distinct from
/// ChessAgentConfig because AIProjectClient.AsAIAgent(...) builds the AIAgent directly —
/// there's no IChatClient step to plug into ChessAgentFactory's other path. Foundry hosts
/// its own model catalog (including Anthropic models via the Foundry Models partner
/// program), so "Foundry" is a distribution channel, not a synonym for "Azure OpenAI."
/// </summary>
public sealed record ChessFoundryAgentConfig(
    string DisplayName,
    string PersonaInstructions,
    AIProjectClient ProjectClient,
    string DeploymentName);

/// <summary>
/// Builds a chess-playing AIAgent for one side. Two construction paths — IChatClient-backed
/// and Foundry-project-backed — share the same instructions template and the same
/// ChessTools tool boundary, so behavior is identical regardless of which Azure surface
/// is actually running the model. This is what makes "White is Claude direct, Black is
/// gpt-4o via Foundry" a config-time decision instead of a code change.
/// </summary>
public static class ChessAgentFactory
{
    public static AIAgent Create(ChessAgentConfig config, ChessGame game, Side side)
    {
        var tools = new ChessTools(game, side);

        return config.ChatClient.AsAIAgent(
            instructions: BuildInstructions(side, config.PersonaInstructions),
            name: $"{side}Agent",
            description: $"Plays chess as {side}, backed by {config.DisplayName}.",
            tools: tools.AsAIFunctions());
    }

    /// <summary>
    /// Builds an agent hosted through Azure AI Foundry. Requires the
    /// Microsoft.Agents.AI.Foundry package (currently shipped --prerelease alongside the
    /// GA core, per Microsoft's own docs) for the AsAIAgent extension on AIProjectClient.
    /// </summary>
    public static AIAgent CreateFromFoundry(ChessFoundryAgentConfig config, ChessGame game, Side side)
    {
        var tools = new ChessTools(game, side);

        return config.ProjectClient.AsAIAgent(
            model: config.DeploymentName,
            instructions: BuildInstructions(side, config.PersonaInstructions),
            name: $"{side}Agent",
            description: $"Plays chess as {side}, backed by {config.DisplayName} via Azure AI Foundry.",
            tools: tools.AsAIFunctions());
    }

    private static string BuildInstructions(Side side, string persona) => $"""
        You are a chess engine-assisted agent playing as {side}.
        {persona}

        Rules you must follow:
        1. Always call get_board_state first to see the current position, legal moves,
           and move history before deciding on a move. Never assume board state from memory.
        2. Choose your move ONLY from the legalMoves list returned by get_board_state.
        3. Call propose_move with the exact UCI string of your chosen move.
        4. If propose_move returns accepted=false, call get_board_state again and pick
           a different legal move — do not repeat the same rejected move.
        5. Briefly explain your reasoning in one sentence before proposing the move,
           but the actual move must go through propose_move, never just stated in text.
        """;
}
