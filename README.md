# ChessMas — Multi-Agent Chess in C#, orchestrated by Aspire, built on Microsoft Agent Framework

A C#/.NET port of the original Python/Streamlit LLM chess prototype
([`llm-multi-agent-chess`](https://github.com/konradcinkusz/llm-multi-agent-chess)),
rebuilt with the architectural discipline of [`CopilotScope`](https://github.com/konradcinkusz/CopilotScope):
Aspire-orchestrated services, OpenTelemetry from day one, and a hard deterministic
boundary between "what the LLM proposes" and "what the game actually accepts."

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
  ChessMas.Engine/           Deterministic chess rules — legality, FEN, game status. No LLM code.
  ChessMas.Agents/           MAF AIAgent factory + tool boundary (ChessTools) over the Engine
  ChessMas.Orchestrator/     Turn-taking game loop, minimal API, per-side chat client config
  ChessMas.Web/              Blazor Server UI — board, move history, start-game controls
tests/
  ChessMas.Engine.Tests/     xUnit tests locking in the legality boundary (incl. Fool's Mate)
```

## Running it

```bash
cd src/ChessMas.AppHost
dotnet user-secrets set "anthropic-api-key" "sk-ant-..."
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

## Live cost tracking

Every game shows a running USD cost estimate in the Web UI sidebar, updated on the same
poll cycle as the board. The mechanism:

1. `AgentRunResponse.Usage` (from `Microsoft.Agents.AI`) exposes `InputTokenCount` /
   `OutputTokenCount` per `agent.RunAsync(...)` call — confirmed against Microsoft's own
   docs and samples. `GameOrchestrator` reads this after every turn, including retried
   proposals (a rejected move still burned real tokens).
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
  discount, then converts to CCU at $0.01/CCU through the Azure Marketplace. The
  `claude-*-foundry-ccu` price-table entries estimate the pre-discount, pre-conversion
  figure — your actual Azure Marketplace line item can differ.
- Azure OpenAI's realized cost commonly runs 15-40% over list price once support plans,
  data egress, and similar are factored in — this tracker only ever covers per-call
  token cost.
- Prompt caching, batch pricing, and negotiated enterprise rates are not modeled at all.
- If a model has no entry in `ModelPricing`, the tracker reports the game's total cost as
  `null` ("unknown"), never as `$0.00` — the UI shows this explicitly rather than
  implying the game was free. Add an entry to `appsettings.json` to fix it.

Treat the number as "which backend is burning more tokens per game," not as a budgeting
tool. Every price in `appsettings.json`'s `ModelPricing` section is dated and sourced in
its `Note` field — re-verify before trusting it for anything that touches real money.

## ⚠️ Before your first build — verification checklist

This was sketched without a local .NET SDK or NuGet access in the authoring environment,
so **treat it as a structurally-correct first draft, not a compiled artifact.** Specific
things to check on your machine before trusting it:

1. **`ChessMas.Engine/ChessGame.cs`** — built against `ChessDotNetCore` v1.6.0's confirmed
   surface (`GetFen()`, `MakeMove(Move, bool)`, `AllMoves[i].SAN`, `Player` enum). The one
   uncertain call is `GetValidMoves(Player)` for listing all legal moves — check this
   against IntelliSense first; a brute-force `IsValidMove` fallback is sketched in comments
   if it doesn't resolve. Also replace `SafeMoveToSan`'s placeholder with a real SAN lookup
   once you confirm how the library exposes it (likely via `AllMoves` after `MakeMove`).
2. **`Microsoft.Agents.AI` package version** — pinned to `1.10.0` based on the framework's
   April 2026 GA; the release-train versioning means core and extension packages can drift
   independently, so let `dotnet restore` resolve and re-pin if needed.
3. **Anthropic package** — uses the official `Anthropic` NuGet package's `AsIChatClient(model)`
   adapter, confirmed against the published SDK docs. Double check the model string
   (`claude-sonnet-4-6` used as a placeholder) against what's actually available on your account.
4. **NuGet package versions generally** — every version number in the `.csproj` files is a
   best-effort pin verified via web search at time of writing (July 2026), not a guarantee.
   Run `dotnet restore` and `dotnet list package --outdated` and adjust.
5. **`Microsoft.Agents.AI.Foundry`** is still shipping `--prerelease` per Microsoft's own
   docs even though core MAF is GA — expect possible breaking changes on upgrade.
   `Azure.AI.Projects` has a documented versioning gotcha noted inline in
   `ChessMas.Agents.csproj`: pin to `1.0.0-beta.8` or earlier if your Foundry resource
   predates the project-endpoint shape.
6. **Cost figures in `appsettings.json`'s `ModelPricing` section** are dated and sourced
   (see each entry's `Note` field) but will drift — this is explicitly an estimate, not
   an invoice. See the "Live cost tracking" section above for the CCU billing caveat
   specific to Claude-via-Foundry.
7. **Human-move polling interval** — `Home.razor` polls every 400ms while it's your turn
   to keep the UI responsive to your own clicks; this is a fixed interval, not
   push-based. If it feels laggy on a slow connection, that's the first thing to tune,
   and the natural fix (SignalR push from Orchestrator on move-accepted) is the same one
   already flagged in "Next steps" below for the agent-vs-agent case.

## Design decisions worth knowing about

- **Orchestration is a hand-rolled loop, not a MAF `Workflow` graph.** MAF's
  `WorkflowBuilder`/`AddEdge` model fits fixed or branching pipelines well, but chess needs
  an open-ended White↔Black cycle gated by a runtime predicate (checkmate/stalemate/draw)
  evaluated by the engine. The explicit loop in `GameOrchestrator` makes that termination
  condition testable. See the design note in that file for the upgrade path if you want
  distributed execution or visual workflow tracing later.
- **Observability reuses CopilotScope's philosophy**: `ChessMetrics` emits the same kind of
  composite-scoring inputs CopilotScope uses for Copilot session quality — illegal-move
  rate, decision latency per ply — as OTel counters/histograms. A natural next step is an
  Elo-style leaderboard per LLM backend, logged from real games, tying this back into the
  IEEE/ACM multi-agent research line.
- **The board UI is a from-scratch FEN-driven SVG-free component**, not a wrapped JS chess
  library, to avoid pulling in a UI package whose API this sketch couldn't verify. Swap in
  `chessboard.js` or similar later if you want drag-and-drop.

## Next steps

- Wire persistence (Aspire + Postgres, same as CopilotScope's ingestion store) so games
  survive a restart and can feed the leaderboard.
- Add a `ChessMas.Tools` MCP server if you want agents callable from outside this solution
  (e.g. from AureliusPromptus or another MAF host) rather than in-process tool functions.
- Add SignalR push from Orchestrator → Web instead of polling, once the loop is verified stable.
