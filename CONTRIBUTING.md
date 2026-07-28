# Contributing to ChessMas

Thanks for looking. This document covers the dev environment, the test loop, and the
handful of design rules that a PR is expected to respect.

## Prerequisites

| Tool | Version | Notes |
|---|---|---|
| [.NET SDK](https://dotnet.microsoft.com/download/dotnet/10.0) | 10.0 | pinned in `global.json`; `dotnet --version` to verify |
| A model API key | optional | only needed to run a side backed by an LLM |
| `az login` | optional | only for Azure AI Foundry-backed sides |

There is no Aspire workload to install — Aspire 13 ships as ordinary NuGet packages.
No Docker either: ChessMas has no container resources, unlike CopilotScope.

## Quick dev loop

```bash
git clone https://github.com/konradcinkusz/chess-mas.git
cd chess-mas

dotnet build              # whole solution
dotnet test               # both test projects
dotnet run --project src/ChessMas.AppHost
```

The AppHost starts with no configuration at all. Pick **You** for both sides in the web
UI and you have a working game without a single API key — useful for working on the
engine, the UI or the orchestration loop without spending money on tokens.

To run a real agent, set the key first:

```bash
cd src/ChessMas.AppHost
dotnet user-secrets set "Parameters:anthropic-api-key" "sk-ant-..."
```

## Running tests

```bash
dotnet test
```

- `tests/ChessMas.Engine.Tests` — the legality boundary. Pure rules, no I/O.
- `tests/ChessMas.Orchestrator.Tests` — cost arithmetic and the human-move gate.

Neither suite talks to a model, so they are fast and free. **No test may require an API
key.** If a change can only be verified by calling a real model, the change is in the
wrong layer — push the logic down into something deterministic and test that.

## The rules that matter

These are the invariants the design exists to protect. A PR that breaks one needs to
argue for it explicitly.

1. **The engine is the only authority on legality.** `ChessGame.TryApplyMove` is the
   single place board state changes. Agents propose; the engine decides. There is no
   "trusted" caller — a human move goes through the same check an agent's does.
2. **All third-party chess API calls stay inside `ChessMas.Engine/ChessGame.cs`.** That
   file is the seam. `ChessDotNetCore` is a small single-maintainer library and its
   surface has moved between versions; confining it to one file is what makes a version
   bump a one-file change.
3. **Agents never see board state they did not ask the engine for.** The whole point of
   the rewrite is that the model reconstructs nothing from memory. Don't add a code path
   that passes a remembered position into a prompt.
4. **Cost is an estimate and must keep saying so.** `ModelPricingCatalog` is
   config-driven on purpose. Do not hardcode prices into a switch statement, and do not
   report an unpriced model as `$0.00` — `null` means "unknown" and the UI renders that
   distinctly.

## Project layout

```
src/
  ChessMas.AppHost/          Aspire orchestrator — composes Orchestrator + Web, injects secrets
  ChessMas.ServiceDefaults/  Shared OTel, health checks, resilience
  ChessMas.Engine/           Deterministic chess rules. No LLM code, no I/O.
  ChessMas.Agents/           Agent Framework AIAgent factory + the ChessTools tool boundary
  ChessMas.Orchestrator/     Turn-taking loop, minimal API, per-side chat client config
  ChessMas.Web/              Blazor Server UI — board, history, cost panel
tests/
  ChessMas.Engine.Tests/
  ChessMas.Orchestrator.Tests/
```

## Submitting changes

1. Fork, and branch from `master` (the default branch).
2. One logical change per PR.
3. New engine logic needs a test. Engine tests are cheap — there is no excuse.
4. `dotnet build` and `dotnet test` before pushing. CI runs both on every PR.
5. Explain *why* in the PR description. "What" is visible in the diff.

## Code style

- C# 13 / .NET 10 idioms — collection expressions, pattern switches, primary constructors.
- Records for DTOs and value objects; classes only where mutation is genuinely needed.
- XML doc comments on non-obvious public APIs only, not on everything.
- Comments explain *why*, not *what*. A comment restating the line below it is noise.

## Questions and proposals

Open an [issue](https://github.com/konradcinkusz/chess-mas/issues). For anything
architectural, raise it before writing a large PR so the approach can be agreed first.
