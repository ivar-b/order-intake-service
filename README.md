# Store Order Intake Service

The store's order intake service: it makes the final accept/reject decision for each order that OMS
routes to a store, keeps the committed load per store and ship date, publishes `OrderAccepted` /
`OrderRejected` events, and exposes a read API for capacity.

.NET 10 / C#, SQLite (EF Core), xUnit.

```
src/OrderIntake.Domain          Pure rules: capacity resolution, carrier deadlines, order evaluation
src/OrderIntake.Infrastructure  SQLite store, IntakeProcessor (idempotent, atomic), outbox + publisher, capacity query
src/OrderIntake.Worker          BackgroundService that consumes data/order-messages.json concurrently
src/OrderIntake.Api             ASP.NET Core read API + Blazor page (/board)
src/OrderIntake.AppHost         .NET Aspire AppHost: single entry point that starts worker + API with a dashboard
src/OrderIntake.ServiceDefaults Aspire service defaults: OpenTelemetry (logs, traces, metrics) and health checks
tests/OrderIntake.Tests         Unit, persistence/concurrency and HTTP integration tests
data/                           Provided capacity config and OMS messages (inputs, unchanged)
```

## Running it

Prerequisite: .NET 10 SDK. `global.json` pins SDK `10.0.404` (`rollForward: latestFeature`), so a machine
that also has a newer SDK still builds with .NET 10. SQLite needs no install (the native library ships
in the NuGet package).

### One command, with .NET Aspire (recommended)

Also needs the [Aspire CLI](https://aka.ms/aspire/cli) (13.x) and a trusted HTTPS dev certificate
(`dotnet dev-certs https --trust`).

```powershell
dotnet run --project src/OrderIntake.AppHost
```

The console prints the dashboard login link. The AppHost starts from a fresh database each time (pass
`--ResetOnStart=false` to keep the previous one), then starts both services against the same SQLite file:

- **intake-worker** processes `data/order-messages.json`. In **Traces** there is one span per message,
  tagged with messageId, orderId, outcome and reason codes. **Structured logs** has one line per decision.
- **capacity-api** is health-checked on `/health`. Its URLs in the dashboard open the Blazor board and a
  sample JSON request.

### Or run each service on its own

```powershell
# 1. Intake: process all messages, then keep publishing decisions (Ctrl+C to stop)
dotnet run --project src/OrderIntake.Worker -- --Intake:ResetDatabaseOnStart=true

# 2. Read API, in a second terminal
dotnet run --project src/OrderIntake.Api
# http://localhost:5118/stores/101/capacity/2026-11-23   (more examples in src/OrderIntake.Api/OrderIntake.Api.http)
# http://localhost:5118/board                             (Blazor page: committed vs capacity)
```

Outputs (all under `output/`, git-ignored):

| File | Contents |
|------|----------|
| `intake.db` | SQLite database: orders + decisions, committed load, processed message ids, outbox |
| `decisions.jsonl` | Published decision events, one JSON object per line (the "output channel") |
| `outcomes.json` | Per-message processing outcome of the last worker run |

Running the worker again **without** `ResetDatabaseOnStart` redelivers every message: all 16 come back
as `Duplicate` and no new events are published, which demonstrates idempotency across restarts.

### Tests

```powershell
dotnet test
```

33 tests. The ones that guard the highest-risk rules:

- **Concurrency:** 40 orders for one store/date, each delivered twice, all processed at once against a
  3-order limit: exactly 3 accepted, 40 duplicates, committed load equals the accepted orders.
- **Cutoffs across DST:** the PARCEL cutoff is 11:00 Detroit time = 15:00Z in EDT and 16:00Z in EST;
  exactly-at-cutoff is accepted, one second later is not.
- **Capacity precedence:** shut-off over override over the latest effective base schedule.
- **Every failing dimension reported** (blackout + past cutoff + both capacity limits at once).
- **Out-of-order and updated orders:** v2 before v1, load released and moved on update.
- **Golden test** over `data/order-messages.json`, and HTTP tests for the read API.

### Read API

`GET /stores/{storeId}/capacity/{date}` (date is `yyyy-MM-dd`) returns:

```jsonc
{
  "storeId": "101", "date": "2026-11-23", "timeZone": "America/Detroit",
  "capacity":  { "maxOrders": 3, "maxItems": 12, "source": "base", "reason": null, "baseEffectiveFrom": "2026-01-05" },
  "committed": { "orders": 3, "items": 10 },
  "remaining": { "orders": 0, "items": 2 },
  "carriers": [{
    "carrierCode": "PARCEL", "available": true, "blackout": false,
    "pickupWindowStart": { "local": "2026-11-23T12:00:00-05:00", "utc": "2026-11-23T17:00:00Z" },
    "pickupWindowEnd":   { "local": "2026-11-23T15:00:00-05:00", "utc": "2026-11-23T20:00:00Z" },
    "orderCutoff":       { "local": "2026-11-23T11:00:00-05:00", "utc": "2026-11-23T16:00:00Z" },
    "stagingDeadline":   { "local": "2026-11-23T11:30:00-05:00", "utc": "2026-11-23T16:30:00Z" }
  }, { "carrierCode": "LASTMILE", "...": "..." }]
}
```

`source` is `base`, `override`, `shutOff`, or `none` (no base schedule effective yet). Unknown store → 404,
malformed date → 400, both `application/problem+json`.

### Blazor page

`/board?store=101&from=2026-11-22&days=9` shows, for one store over a range of ship dates, committed versus
capacity for both orders and items (bars turn amber at 80% and red when full), the capacity source and its
reason (override, shut-off), and each carrier's cutoff and staging deadline in store-local time, or the
blackout. It is rendered on the server with Blazor static SSR in the API process, uses the same
`CapacityQueryService` as the JSON endpoint, and needs no JavaScript.

## Outcome of every message

Processed in arrival order (this is what `outcomes.json` and the golden test show).

| # | Message | Order | Outcome | Reason codes | Why |
|---|---------|-------|---------|--------------|-----|
| 1 | m-001 | O-1001 v1 | Accepted | | 101 Mon 11-23 (base 3 orders / 12 items): 1/3, 4/12 |
| 2 | m-001 | O-1001 v1 | Duplicate | | Same messageId redelivered: no change, no event |
| 3 | m-003 | O-1003 v2 | Accepted | | Update for an unseen order, evaluated as its current state: 2/3, 9/12 |
| 4 | m-004 | O-1003 v1 | Stale | | v1 arrives after v2 was applied: ignored, no event |
| 5 | m-005 | O-1004 v1 | Accepted | | 3/3, 10/12 |
| 6 | m-006 | O-1005 v1 | Rejected | `NO_ORDER_CAPACITY` | 4th order on a 3-order day (items 11/12 would fit) |
| 7 | m-007 | O-1006 v1 | Rejected | `PAST_CUTOFF` | Sent 11:30 EST, PARCEL cutoff 11:00 EST (16:00Z) |
| 8 | m-008 | O-2001 v1 | Rejected | `STORE_SHUT_OFF` | 245 shut off 11-24 (ice storm), overriding the promo override |
| 9 | m-009 | O-2002 v1 | Accepted | | 245 Wed 11-25: sent 10:30 CST, before the 11:00 cutoff |
| 10 | m-010 | O-1007 v1 | Rejected | `CARRIER_UNAVAILABLE` | PARCEL blackout on 11-26 (Thanksgiving) |
| 11 | m-011 | O-0901 v1 | Rejected | `PAST_CUTOFF` | 10-30 is still EDT: sent 11:30 local, cutoff 11:00 local = 15:00Z |
| 12 | m-012 | O-0902 v1 | Accepted | | 11-02 is EST: the same 15:30Z is 10:30 local, before the cutoff |
| 13 | m-013 | O-2003 v1 | Rejected | `NO_ITEM_CAPACITY` | 245's new base schedule from 11-30 allows 10 items; order has 12 |
| 14 | m-014 | O-1008 v1 | Accepted | | 101 Black Friday override (5 / 20) fits 15 items |
| 15 | m-015 | O-9999 v1 | Rejected | `INVALID_ORDER` | Unknown store 999 and qty 0 (see assumptions) |
| 16 | m-016 | O-1009 v1 | Rejected | `NO_ORDER_CAPACITY`, `NO_ITEM_CAPACITY` | LASTMILE is on time (12:00 vs 14:00 cutoff) but 11-23 is full: 4th order, 14/12 items |

Result: 6 accepted, 8 rejected, 1 duplicate, 1 stale; 14 decision events published.

## Design notes

### Assumptions and open questions for the product owner

| Situation | What I did | Question |
|-----------|-----------|----------|
| Partial acceptance | Never: an order is accepted or rejected as a whole. | Should a store ever accept part of an order? |
| Update for an unseen order (m-003 before m-004) | Evaluate it; the later lower-version create is stale. `version` per order is authoritative, not arrival order or message type. | Are versions guaranteed monotonic per order? |
| Update to an accepted order | Release its load, re-evaluate against everyone else. If it no longer fits it becomes rejected and frees its capacity. | Or should a failed update keep the original acceptance? |
| What "late" means | `sentAt` strictly after the cutoff is late; exactly at cutoff is on time. Cutoff is store-local wall clock on the ship date, so its UTC time moves with DST. | Is the boundary inclusive? Should no-change updates after cutoff be exempt? |
| Invalid orders (unknown store, qty ≤ 0, no items, missing fields) | Rejected with an extra code **`INVALID_ORDER`** plus details, so OMS can re-route. Broken envelopes (no messageId/orderId, unknown type, bad JSON) are dead-lettered with no event. | Can OMS handle the extra code? |
| Shut-off | `STORE_SHUT_OFF` only; the implied zero capacity is not repeated as capacity codes. Carrier and cutoff failures are still reported. | Does OMS want the capacity codes too? |
| Carrier unknown / not assigned / blackout | One `CARRIER_UNAVAILABLE`, with details. | |
| Date before any base schedule; missing weekday | Capacity 0. | |
| Duplicate messageId | No-op, no event (the original decision was already published via the outbox). | Should duplicates re-publish the original decision? |
| Capacity lowered after orders were accepted | Accepted orders stand; the API clamps `remaining` at 0. | Should a later shut-off revoke accepted orders? |

### Key design decisions and trade-offs

- **Pure domain, thin infrastructure.** `OrderEvaluator`, `CapacityResolver` and `CarrierSchedule` have no I/O
  and take "now" (`sentAt`) and the committed load as inputs, so the rules are unit-tested in isolation.
- **One transaction per message.** `IntakeProcessor` runs the idempotency check, version check, release
  of the order's previous load, evaluation, load update, order upsert and outbox insert in a single SQLite
  `BEGIN IMMEDIATE` transaction. That takes the write lock up front, so concurrent consumers (threads or
  processes) can't oversell, and a crash leaves either everything or nothing.
  *Trade-off:* SQLite serializes all writes globally, not per store/date. That is fine at this volume; in
  Azure the same unit becomes a per-partition transaction (below).
- **Idempotency** by a `ProcessedMessages` ledger keyed on messageId, plus per-order version checks for
  out-of-order delivery. Retrying any message is always safe.
- **Committed load is materialized** (one row per store/date) rather than summed on every read, so both
  the capacity check and the API are single-row reads. It changes only inside the same transaction as the
  order, so it can't drift.
- **Transactional outbox** for decision events: written in the decision's transaction, then dispatched to
  `output/decisions.jsonl` by a background service. This avoids the dual-write problem (decision saved but
  event lost). Delivery to OMS is at-least-once; consumers de-duplicate on `orderId` + `version`.
- **Concurrency model.** The worker partitions messages by `storeId` (like Service Bus sessions): stores are
  processed in parallel, each store in arrival order. Correctness doesn't depend on this, as the concurrency
  test shows, but it makes the race for a store's last slot resolve by arrival order, which is fair and
  reproducible. Transient lock errors are retried; anything else is dead-lettered.
- **SQLite** was chosen because it must run locally with zero setup, yet still gives real ACID
  transactions, so the concurrency guarantees are actually exercised by the tests rather than mocked.
  An in-memory store would hide exactly the bugs this service needs to avoid.
- **Worker and API are separate processes** sharing one database (WAL mode lets reads run during writes),
  mirroring how they would be deployed. The Aspire AppHost orchestrates them locally as one app and resets
  the database before either service starts. Both services create the schema if it is missing. They do it
  in one `BEGIN IMMEDIATE` transaction, so when both start at once, one creates the whole schema and the other
  waits for the lock and finds it there.

### Azure target architecture

```
OMS ──► Service Bus queue "order-intake" (sessions = storeId, duplicate detection, DLQ)
          │
          ▼
   Azure Functions (isolated, .NET 10) intake ──► Cosmos DB container "intake", partition key = storeId
                                                      (order docs, store/date load docs, outbox docs)
                                                         │ change feed
                                                         ▼
                                        Function "publish-decisions" ──► Service Bus topic "order-decisions" ──► OMS
   Read API on Azure Container Apps ──► Cosmos DB (point reads)         App Insights / Key Vault / managed identity
```

| Concern | Choice and why it fits | Alternative rejected |
|---------|------------------------|----------------------|
| Messaging | **Service Bus queue with sessions keyed by storeId**: ordered per store, parallel across stores, per-message retry and dead-lettering, and broker-side duplicate detection on messageId. | **Event Hubs**: partition ordering but no per-message settle or DLQ, so one poison message blocks its partition. |
| Data store | **Cosmos DB, partition key storeId**: an order, its store/date load document and its outbox document share a partition, so a **transactional batch** with ETag checks replaces the SQLite transaction and scales per store. | **Azure SQL**: a good fit transactionally, but needs a polling outbox relay and scales writes vertically; Cosmos gives the change feed as the outbox for free. |
| Compute | **Azure Functions (isolated worker)** with a session-enabled Service Bus trigger: scales with queue depth, no servers, same `IntakeProcessor` code. **Container Apps** for the read API. | **AKS**: more control than this service needs, at a large operational cost. |
| Publishing decisions | **Outbox documents + Cosmos change feed → Function → Service Bus topic**: an event is published if and only if the decision was committed, and OMS (and others) subscribe. | **Publishing directly from the intake function after saving**: a crash between the save and the send loses the decision, and OMS never re-routes the order. |

Capacity config would live in Cosmos (or App Configuration) so stores can be shut off without a deploy.

## AI artifacts

- [`AGENTS.md`](AGENTS.md): the context file used for AI coding agents in this repo.
- [`docs/ai-notes.md`](docs/ai-notes.md): key prompts, where AI helped, where it was wrong, and how its output was verified.
