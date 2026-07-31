<!-- Explain *why* the change is needed, not just what it does. -->

## Why

## What changed

## Checks

- [ ] `dotnet build` and `dotnet test` pass locally (CI runs both)
- [ ] New engine logic has tests in `ChessMas.Engine.Tests`
- [ ] No test requires an API key or network access
- [ ] If the chess library's API was touched: the change is confined to
      `ChessMas.Engine/ChessGame.cs`, which is the only file allowed to know about it
- [ ] If the legal-move list or move-application path changed: promotions, castling and
      en passant are still covered — they are where notation bugs hide
- [ ] If pricing changed: entries in `appsettings.json` are dated and sourced in their
      `Note` field, and unpriced models still report `null` rather than `$0.00`
