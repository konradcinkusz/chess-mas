# Security Policy

## Reporting a vulnerability

Report privately through GitHub's
[security advisory form](https://github.com/konradcinkusz/chess-mas/security/advisories/new).
Please do not open a public issue for a vulnerability.

Expect an acknowledgement within a week. This is a single-maintainer project — if a fix
will take longer, you will be told so rather than left waiting.

## Supported versions

The latest commit on `master`. There are no maintained back-branches.

## What ChessMas handles

- **Model API keys.** Supplied through user-secrets or environment variables and
  injected by the AppHost. They are never written to `appsettings.json`, and
  `appsettings.Development.json` is gitignored. If you add a provider, keep it that way.
- **Prompts and model responses.** Every agent turn sends the position, the legal-move
  list and the move history to whichever provider that side is configured for. The raw
  response text is retained in the game outcome and in `ChessGame.AttemptLog`. There is
  nothing sensitive in a chess position, but be aware the transcript exists if you extend
  the prompt to carry anything else.
- **Azure AI Foundry auth** goes through `DefaultAzureCredential`, which picks up
  `az login` locally. Microsoft's own guidance is to use a specific credential type
  (e.g. `ManagedIdentityCredential`) in production rather than the chaining default.

## Deployment notes

This is a demo/research application, and the defaults are local-development defaults:

- **The orchestrator API has no authentication.** `POST /games` will happily start a
  game — and therefore spend tokens against your API key — for anyone who can reach it.
  Do not expose it beyond localhost without putting your own authentication in front.
- **`POST /games/{id}/move` has no notion of who you are.** Anyone who can reach the API
  and knows a game ID can submit a move for a human seat in it. Game IDs are 128-bit
  GUIDs, so they are not guessable, but they are not an authorization mechanism either.
- **Games are held in memory** in a process-wide dictionary and are never evicted. A
  long-running public instance will grow without bound; this is a demo store, not a
  production one. See the note in `Program.cs` about swapping in real persistence.
- **There is no spend cap.** `MaxRejectedProposalsPerTurn` bounds retries within a turn
  and the orchestrator has a move cap per game, but nothing limits how many games can be
  started concurrently. Treat an exposed instance as an open tab against your account.
