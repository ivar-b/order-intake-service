# AGENTS.md: context for AI coding agents

## Project
Store order intake service (take-home assessment). Spec: the business rules in `README.md`.
.NET 10 / C#. SDK pinned by `global.json` (10.0.404, latestFeature). This machine also has SDK 11,
so **never remove global.json**, and pin NuGet packages to **10.0.x** (`dotnet add package` without
`-v` picks 11.x packages that don't support net10.0).

## Layout
- `src/OrderIntake.Domain`: pure rules, no I/O. All business-rule changes start here, with unit tests.
- `src/OrderIntake.Infrastructure`: SQLite (EF Core), `IntakeProcessor`, outbox, `CapacityQueryService`.
- `src/OrderIntake.Worker`: consumes `data/order-messages.json`. `src/OrderIntake.Api`: read API and the Blazor `/board` page (static SSR, `Components/`).
- `src/OrderIntake.AppHost` (Aspire 13.6.x, CLI bundle) is the local entry point: `dotnet run --project src/OrderIntake.AppHost`.
  `src/OrderIntake.ServiceDefaults`: OpenTelemetry and health checks, referenced by the Worker and the Api. Keep Aspire on 13.x
  (newer major versions are not verified with net10 here). 13.5.3 had a high-severity advisory, so stay on at least 13.6.5.
- `tests/OrderIntake.Tests`: xUnit. `data/` holds the provided inputs: **do not edit**.

## Invariants (do not break)
1. Decisions use the message's `sentAt` as "now". Never use the wall clock for a rule.
2. Cutoff and staging deadline are store-local wall clock on the ship date; convert via the store's IANA zone.
3. Rejections list **every** failing dimension (reason codes in `ReasonCodes`).
4. Everything a message changes (processed-id, order, committed load, outbox row) happens in **one**
   transaction in `IntakeProcessor`. Don't publish events directly; write to the outbox.
5. Processing must stay idempotent (messageId) and version-ordered per order.
6. Committed load = sum of accepted orders per store/date; only `IntakeProcessor` mutates it.

## Workflow
- `dotnet build` then `dotnet test` must pass before every commit. Small commits with meaningful messages.
- The golden test (`Sample_messages_in_arrival_order_produce_the_documented_outcomes`) must match the
  outcomes table in README.md; update both together.
- Record new assumptions in the README's assumptions table.
- Windows PowerShell 5.1: `Get-Content`/`Set-Content` round-trips corrupt UTF-8 (e.g. em dashes). Edit files with the editor
  tools, or pass `-Encoding utf8` on both read and write.
