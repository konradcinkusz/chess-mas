# Changelog

Notable changes. Format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/);
versions follow [semantic versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- Human seats — pick **You** for either or both sides. Legal moves render as clickable
  chips taken from the engine's own legal-move list, and human moves go through the same
  `TryApplyMove` legality check an agent's proposal does.
- Live per-game cost estimate in the UI sidebar, from real `AgentRunResponse.Usage`
  token counts against a config-driven price table (`ModelPricingCatalog`). Unpriced
  models report `null`, never `$0.00`.
- Azure AI Foundry as a backend, alongside direct Anthropic, Azure OpenAI and Ollama.
- OpenTelemetry from the start: `chess.moves.proposed`, `chess.moves.rejected`,
  `chess.ply.duration_ms`, `chess.games.completed`, exported through ServiceDefaults.
- `ChessGame(string fen)` constructor, so endgames, promotions and draw conditions are
  reachable in tests without playing forty plies to get there.
- Engine tests covering SAN generation, under-promotion, castling notation, stalemate,
  insufficient material and full-move numbering.
- GitHub Pages landing page (`docs/`), issue and PR templates, Dependabot config,
  `CONTRIBUTING.md`, `SECURITY.md` and `CODE_OF_CONDUCT.md`.

### Fixed
- **The project did not compile.** It was authored without an SDK or NuGet access and
  every third-party API call was an educated guess. Against the real
  `ChessDotNetCore` 1.6.0 surface: the namespace is `ChessDotNetCore` (not
  `ChessDotNet`), the side to move is `CurrentPlayer` (not `WhoseTurn`), `MakeMove`
  returns `MoveType` (not `bool`), and `Move.Promotion` is a `char?` (not a `string`).
- **SAN was a placeholder.** The legal-move list handed to agents contained coordinate
  pairs like `e2-e4` instead of real SAN, silently degrading half of the notation
  contract the agent instructions promise. Now derived from `LastMove.SAN` on a scratch
  board, so agents see `e4`, `Nf3`, `O-O`, `a8=Q+` and `Qh4#`.
- **Castling was offered twice.** The underlying library emits both the standard
  two-square king move (`e1g1`) and the Chess960 king-takes-rook encoding (`e1h1`).
  Only the standard form is advertised now — `e1h1` reads as an illegal king move to a
  model trained on ordinary UCI — while both are still accepted on input.
- **Promotion moves were unreachable.** `Move.Promotion` was treated as a string, so
  the four under-promotion options never resolved. All four now appear as distinct UCI
  moves (`a7a8q`, `a7a8r`, `a7a8b`, `a7a8n`) and apply the piece actually requested.
- Draws were declared in `GameStatus` but never returned. Insufficient material,
  stalemate, threefold repetition and the fifty-move rule are now adjudicated — the
  latter two automatically, since there is no human to lodge a FIDE claim in an
  agent-vs-agent game.
- **The Blazor UI could not have worked.** `_Imports.razor` was missing entirely and no
  component declared a render mode, so the router failed to compile and every
  `@onclick` would have been inert.
- The AppHost had no `OutputType`, so it could not build as an executable.
- The AppHost required two secrets to start. Both parameters now default to empty, so
  `dotnet run` works on a fresh clone and a human-vs-human game needs no configuration.
- The Anthropic client was constructed from a bare API-key string; the SDK takes a
  `ClientOptions`. A default `max_tokens` is now supplied, which the Anthropic API
  requires on every request and has no server-side default for.
- CI triggered on `main` while the default branch is `master`, so it had never run.

### Changed
- Retargeted from `net9.0` to `net10.0`. .NET 9 reached end of life in May 2026 and is
  no longer carried by Microsoft's package feeds.
- Aspire moved from 9.2.0 to 13.4.6, matching CopilotScope.
- Every NuGet pin refreshed against what actually resolves — the original versions were
  best-effort guesses made without a restore.
