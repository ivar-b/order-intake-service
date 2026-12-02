# Assumptions and open questions (working notes, feed into README design notes)

| # | Situation | Decision taken | Question for the product owner |
|---|-----------|----------------|--------------------------------|
| 1 | Partial acceptance | Never. An order is accepted or rejected as a whole. | Should a store ever accept part of an order (split shipment)? |
| 2 | `OrderUpdated` for an order we have not seen (m-003 before m-004) | Evaluate it as the order's current state. The later, lower-version `OrderCreated` is **stale** and ignored. | Should OMS guarantee create-before-update, or is version the contract? |
| 3 | Ordering | `version` per order is authoritative; arrival order and message type are not. Same-or-lower version = stale, no event. | Confirm versions are monotonic per order. |
| 4 | Update to an accepted order | Release its load, then re-evaluate the new version against everyone else. If it no longer fits, the order becomes **rejected** and its capacity is freed. | Should a failed update keep the original acceptance instead (store already committed)? |
| 5 | "Late" | `sentAt` strictly after cutoff = `PAST_CUTOFF`; exactly at cutoff is on time. Cutoff is store-local wall clock on the ship date (DST-aware). | Is the boundary inclusive? Should updates after cutoff that don't change store/date/items be exempt? |
| 6 | Invalid messages (unknown store, qty <= 0, no items, missing fields) | Rejected with an extra code `INVALID_ORDER` + details, so OMS can re-route/fix. Envelope problems (no messageId/orderId, unknown type, bad JSON) are dead-lettered, no event. **Decided 2026-12-02: keep `INVALID_ORDER`.** | Confirm OMS can handle the extra reason code. |
| 7 | Shut-off | Reported as `STORE_SHUT_OFF` only; the implied zero capacity is not repeated as capacity codes. Carrier/cutoff problems are still reported. | Does OMS want capacity codes as well? |
| 8 | Carrier not configured / not assigned / blackout | All map to `CARRIER_UNAVAILABLE` (once), with details. | — |
| 9 | Date with no effective base schedule | Capacity 0 (source `None`). | — |
| 10 | Duplicate `messageId` | No-op, no event (the original event is already in the outbox). | Should we re-publish the original decision on duplicates? |
| 11 | Decision events | Published at-least-once via an outbox; OMS de-duplicates by `orderId` + `version`. | — |
