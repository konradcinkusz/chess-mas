# ChessMas — Multi-Agent Chess in C#, orchestrated by Aspire, built on Microsoft Agent Framework

[![CI](https://github.com/konradcinkusz/chess-mas/actions/workflows/ci.yml/badge.svg)](https://github.com/konradcinkusz/chess-mas/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-e0a458.svg)](LICENSE.txt)
[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)
[![Aspire 13](https://img.shields.io/badge/Aspire-13.4-8A2BE2)](https://learn.microsoft.com/dotnet/aspire/)

A C#/.NET port of the original Python/Streamlit LLM chess prototype
([`llm-multi-agent-chess`](https://github.com/konradcinkusz/llm-multi-agent-chess)),
rebuilt with the architectural discipline of [`CopilotScope`](https://github.com/konradcinkusz/CopilotScope):
Aspire-orchestrated services, OpenTelemetry from day one, and a hard deterministic
boundary between "what the LLM proposes" and "what the game actually accepts."

```bash
git clone https://github.com/konradcinkusz/chess-mas.git
cd chess-mas
dotnet run --project src/ChessMas.AppHost
```

No API key required to start. Pick **You** for both sides and you have a working game on
a fresh clone; add a key when you want a model to play.

## Why this shape

The original prototype's main failure mode was the LLM losing track of board state —
moving the same piece repeatedly because the model had to reconstruct the position from
prose each turn. This rewrite fixes that at the architecture level:

- **The chess engine (`ChessMas.Engine`) is the only source of truth for legality.**
  Agents call a tool to get the current position and legal moves, propose a move, and
  the engine accepts or rejects it. An LLM can never make an illegal move stick.
- **Each side is an independent [Microsoft Agent Framework](https://github.com/microsoft/agent-framework)
  `AIAgent`**, backed by whatever `IChatClient` you configure — Claude, GPT-4o via Azure,
  or a local Ollama model. Swapping the model behind White or Black is a config change,
  not a code change, preserving the original prototype's "different LLM core per agent"
  requirement.
- **Aspire (`ChessMas.AppHost`) composes the whole system**: the game-orchestration API,
  the Blazor UI, and OpenTelemetry export, with service discovery between them — the
  same composition pattern used in CopilotScope.

## Project layout

```
src/
  ChessMas.AppHost/          Aspire orchestrator — composes Orchestrator + Web, injects secrets
  ChessMas.ServiceDefaults/  Shared OTel, health checks, resilience (standard Aspire template)
  ChessMas.Engine/           Deterministic chess rules — legality, FEN, SAN, game status. No LLM code.
  ChessMas.Agents/           MAF AIAgent factory + tool boundary (ChessTools) over the Engine
  ChessMas.Orchestrator/     Turn-taking game loop, minimal API, per-side chat client config
  ChessMas.Web/              Blazor Server UI — board, move history, cost panel, start-game controls
tests/
  ChessMas.Engine.Tests/        Legality boundary: SAN, promotion, castling, mate, stalemate, draws
  ChessMas.Orchestrator.Tests/  Cost arithmetic and the human-move gate
```

## Requirements

| Tool | Version | Notes |
|---|---|---|
| [.NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | 10.0 | pinned in `global.json` |
| A model API key | optional | only for a side backed by an LLM |
| `az login` | optional | only for Azure AI Foundry-backed sides |

No Aspire workload to install — Aspire 13 ships as ordinary NuGet packages. No Docker
either: ChessMas has no container resources.

## Running it with a real model

```bash
cd src/ChessMas.AppHost
dotnet user-secrets set "Parameters:anthropic-api-key" "sk-ant-..."

# Only if you want Azure AI Foundry-backed sides:
dotnet user-secrets set "Parameters:foundry-project-endpoint" "https://<your-foundry-resource>.services.ai.azure.com/api/projects/<your-project>"
az login   # Foundry agents authenticate via DefaultAzureCredential, not an API key

dotnet run
```

Open the Aspire dashboard link printed to the console to see both services, traces, and
metrics. Open the Web UI link, pick a backend for each side — including "GPT-4o (Azure AI
Foundry)" or "Claude (Azure AI Foundry)" — and start a game.

## Playing against an agent yourself

Pick "You" in either the White or Black dropdown (or both, for a two-human game) and
start a game — legal moves render as clickable chips whenever it's your turn, taken
directly from the engine's own legal-move list, so there's nothing to misclick into an
illegal move.

Mechanically, a human seat is `null` where an `AIAgent` would normally go.
`GameOrchestrator` picks between `RunAgentTurnWithRetriesAsync` and
`RunHumanTurnWithRetriesAsync` per turn based on which one is present for the side to
move; a `HumanMoveGate` (`ChessMas.Orchestrator/HumanMoveGate.cs`) bridges the
orchestrator's background-Task await with the `POST /games/{id}/move` endpoint your
click hits — a `TaskCompletionSource` per turn, so the orchestrator suspends until your
move arrives rather than polling. A human move goes through the exact same
`ChessGame.TryApplyMove` legality check an agent's proposal does; there's no separate
"trust the human" code path.

One deliberate asymmetry: an agent gets `MaxRejectedProposalsPerTurn` (default 5) tries
before the game forfeits that side, to stop a malfunctioning model looping forever. A
human gets unlimited tries — misclicking an illegal square isn't the same failure mode
and shouldn't end your game.

A human seat always shows as $0 in the cost panel — `GameCostTracker` treats a `null`
model key as "no model, no cost" rather than routing it through the pricing catalog,
so it never gets flagged as an unpriced/unknown model either.

## What the agent receives each turn

Every turn, in full, from the engine — never from the model's own memory of earlier turns.
This is the whole point of the rewrite, so it is worth being concrete about:

| Field | Why it is there |
|---|---|
| `fen` | The position, unambiguously. No prose reconstruction. |
| `legalMoves` | Every legal move in both UCI and SAN, so the model can reason in either notation. Choosing outside this list is the one thing it cannot do. |
| `isInCheck` | Stated explicitly rather than left to be inferred from the FEN. |
| `moveHistorySan` | The game so far, annotated — `O-O`, `a8=Q+`, `Qh4#`. |
| `fullMoveNumber` | Where the game is, for openings and time management. |

### Notation notes worth knowing

Two things about the move list are deliberate, and both were found by testing the
underlying library rather than by reading its docs:

- **Castling is advertised once, accepted twice.** `ChessDotNetCore` emits castling under
  two encodings: the standard two-square king move (`e1g1`) and the Chess960
  king-takes-own-rook form (`e1h1`). Only the standard form appears in `legalMoves` —
  `e1h1` reads as an illegal king move to a model trained on ordinary UCI, and offering
  two entries for one move invites an agent to "try the other one" after a rejection.
  Both are still accepted on input: the engine's job is legality, not notation policing.
- **Under-promotion is a distinct move, not a flag.** A pawn on the seventh rank produces
  four entries — `a7a8q`, `a7a8r`, `a7a8b`, `a7a8n` — and the engine applies the piece
  actually named.

## Running agents from Azure AI Foundry

Foundry-backed agents use a different construction path than the other providers:
`AIProjectClient.AsAIAgent(model:, instructions:, tools:)` builds the `AIAgent` directly,
with no `IChatClient` step in between — so `ChessMas.Agents.ChessAgentFactory` exposes a
separate `CreateFromFoundry(...)` alongside the regular `Create(...)`, and
`ChessMas.Orchestrator`'s `AgentBuilder` picks whichever path a provider's `Kind` config
value calls for. Both paths share the same instructions template and the same
`ChessTools` boundary, so gameplay behavior doesn't depend on which path built the agent.

Configure a Foundry-backed side in `appsettings.json`:

```json
"foundry-gpt4o": {
  "Kind": "Foundry",
  "ProjectEndpoint": "https://<resource>.services.ai.azure.com/api/projects/<project>",
  "Deployment": "gpt-4o",
  "PricingKey": "gpt-4o"
}
```

Foundry also hosts Anthropic's Claude models through its partner model catalog (billed
differently — see the cost section below) — same config shape, different `Deployment`.

Auth goes through `DefaultAzureCredential` (picks up `az login` locally; use a specific
credential like `ManagedIdentityCredential` in production per Microsoft's own guidance).

`Microsoft.Agents.AI.Foundry` still ships as a `-preview` package even though core MAF
does not, so expect breaking changes on upgrade. It pulls `Azure.AI.Projects` 2.1.0-beta
transitively, which is why the direct reference is pinned to a matching beta rather than
the 2.0.1 stable — NuGet rejects the downgrade otherwise.

## Live cost tracking

Every game shows a running USD cost estimate in the Web UI sidebar, updated on the same
poll cycle as the board. The mechanism:

1. `AgentRunResponse.Usage` (from `Microsoft.Agents.AI`) exposes `InputTokenCount` /
   `OutputTokenCount` per `agent.RunAsync(...)` call. `GameOrchestrator` reads this after
   every turn, including retried proposals (a rejected move still burned real tokens).
2. `ModelPricingCatalog` (`ChessMas.Orchestrator/ModelPricingCatalog.cs`) is a config-driven
   USD-per-million-tokens table, read from `appsettings.json`'s `ModelPricing` section —
   **not** a hardcoded switch statement, because prices genuinely change over time and
   differ by provider and billing model.
3. `GameCostTracker` multiplies tokens × price per ply and aggregates per side and per
   game, exposed via `GET /games/{id}/cost`.

**Important limitation, stated plainly rather than buried:** this is a **token-count
estimate against list price**, not your real invoice. Specifically:

- **Claude via Azure AI Foundry bills in Claude Consumption Units (CCU)**, not flat
  USD/token — Anthropic computes a standard-rate USD cost, applies any negotiated
  discount, then converts to CCU through the Azure Marketplace. The
  `claude-*-foundry-ccu` price-table entries estimate the pre-discount, pre-conversion
  figure — your actual Azure Marketplace line item can differ.
- Azure OpenAI's realized cost commonly runs over list price once support plans, data
  egress and similar are factored in — this tracker only ever covers per-call token cost.
- Prompt caching, batch pricing, and negotiated enterprise rates are not modeled at all.
- If a model has no entry in `ModelPricing`, the tracker reports the game's total cost as
  `null` ("unknown"), never as `$0.00` — the UI shows this explicitly rather than
  implying the game was free. Add an entry to `appsettings.json` to fix it.

Treat the number as "which backend is burning more tokens per game," not as a budgeting
tool. **Every price in `appsettings.json` is a starting point that needs checking against
current published rates before you rely on it** — each entry carries a dated `Note` field
saying where it came from, and rates move.

## Design decisions worth knowing about

- **Orchestration is a hand-rolled loop, not a MAF `Workflow` graph.** MAF's
  `WorkflowBuilder`/`AddEdge` model fits fixed or branching pipelines well, but chess needs
  an open-ended White↔Black cycle gated by a runtime predicate (checkmate/stalemate/draw)
  evaluated by the engine. The explicit loop in `GameOrchestrator` makes that termination
  condition testable. See the design note in that file for the upgrade path if you want
  distributed execution or visual workflow tracing later.
- **All third-party chess API calls live in one file.** `ChessMas.Engine/ChessGame.cs` is
  the only place that knows `ChessDotNetCore` exists. That library is small and
  single-maintainer and its surface has moved between versions — confining it to one file
  is what makes a version bump a one-file change rather than a hunt.
- **SAN is computed on a scratch board, never on the live one.** Standard algebraic
  notation is only well-defined once a move has been played (it carries disambiguation and
  check/mate marks), so building the legal-move list replays each candidate on a throwaway
  board built from the current FEN. The live board is never mutated to answer a question
  about a move nobody has made.
- **Draws are adjudicated, not offered.** FIDE treats threefold repetition and the
  fifty-move rule as *claimable* by a player, and the underlying library follows that. In
  an agent-vs-agent game there is nobody to lodge a claim, so the engine calls them
  automatically — otherwise two models shuffling pieces would run to the 200-ply cap.
- **Observability reuses CopilotScope's philosophy**: `ChessMetrics` emits the same kind of
  composite-scoring inputs CopilotScope uses for Copilot session quality — illegal-move
  rate, decision latency per ply — as OTel counters/histograms. A natural next step is an
  Elo-style leaderboard per LLM backend, logged from real games, tying this back into the
  IEEE/ACM multi-agent research line.
- **The board UI is a from-scratch FEN-driven component**, not a wrapped JS chess library,
  to keep the dependency surface small. Swap in `chessboard.js` or similar later if you
  want drag-and-drop.

## What this does not measure

Worth saying before someone quotes a result from it:

- **It is not a chess-strength benchmark.** One prompt, one tool boundary, no opening
  book, no search, no time control. It measures whether a model can play legally and
  coherently *through a tool interface* — not how well it plays chess.
- **A single game proves nothing.** LLM play is high-variance. Any claim about one
  backend versus another needs a lot of games and an error bar.
- **The cost figure compares token appetite, not value.** A model that spends more tokens
  and wins is not thereby "worse value" — this tracker has no notion of move quality.

## Next steps

- Wire persistence (Aspire + Postgres, same as CopilotScope's ingestion store) so games
  survive a restart and can feed the leaderboard. Games currently live in an in-memory
  dictionary that is never evicted.
- Add authentication to the orchestrator API before running it anywhere but localhost —
  today anyone who can reach it can start games and spend your tokens. See [SECURITY.md](SECURITY.md).
- Add SignalR push from Orchestrator → Web instead of the current 400 ms polling.
- Add a `ChessMas.Tools` MCP server if you want agents callable from outside this solution
  (e.g. from another MAF host) rather than through in-process tool functions.

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for the dev loop, the test rules, and the four
invariants a PR is expected to respect. Bug reports and feature proposals go through the
[issue templates](.github/ISSUE_TEMPLATE); please raise anything architectural as an issue
before writing a large PR.

## License

MIT — see [LICENSE.txt](LICENSE.txt).
