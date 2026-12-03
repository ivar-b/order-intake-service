# AI usage notes

## Setup
The code was written with **Claude in Claude Code**, running on my machine in this repository and driven from a
Claude project conversation where I made the decisions. `AGENTS.md` is the agent context file.

## Key prompts (mine, in order)
1. "I think we should go for the SQLite option. We need to run it locally. I just installed .NET 10 SDK, can you verify"
2. "I moved the json files to the data folder as per instructions. I think we can start with step 1" (intake consumer)
3. "For the bad order I'll go with your recommendation. We keep the commits local for now" (keep `INVALID_ORDER`)
4. "Let's start" (step 2, read API), then "keep it separated" (worker and API stay separate processes)
5. "Yes start" (this README and the AI artifacts)
6. "Build blazor page" (the optional `/board` page)
7. "Can we add .NET aspire to have a single point of entry to start the application"

Decisions I made myself: SQLite as the store, keep `INVALID_ORDER`, separate worker/API processes, local commits only.

## Where AI helped
- Turning the business rules into a pure, testable domain layer, and enumerating the edge cases
  (out-of-order versions, updates that move an order to another date, DST, exactly-at-cutoff).
- The concurrency design: one `BEGIN IMMEDIATE` transaction per message, an idempotency ledger and a transactional outbox.
- Working out the expected outcome of every sample message by hand *before* running the code, which became the golden test.
- Drafting the design notes and the Azure mapping.

## Where it was wrong or needed correcting
- **Wrong SDK by default.** SDK 11 is also installed, so without a pin `dotnet new` would have created
  net11.0 projects. This was caught during the environment check, and `global.json` was added before scaffolding.
- **Incompatible package.** `dotnet add package Microsoft.EntityFrameworkCore.Sqlite` picked 11.0.0, which
  only supports net11.0, and the restore failed. Fixed by pinning 10.0.15. Now noted in `AGENTS.md`.
- **Corrupted text from a shell edit.** A PowerShell 5.1 `Get-Content | Set-Content` edit re-encoded a source
  file and turned em dashes in a comment into `â€”`. It slipped into one commit; I noticed it on re-reading the file and fixed it in the next one, after a grep for other mojibake found none;
  file edits now go through the editor tools.
- **Vulnerable template version.** The Aspire AppHost template pinned Aspire 13.5.3. The build reported a
  high-severity advisory (GHSA-f7vh-h5g3-7jrh), so it was moved to 13.6.5, which builds clean. An
  attempt to drop the Aspire CLI bundle failed at startup, because the http launch profile requires
  unsecured transport to be allowed. The template's bundle setting was restored, and it is the one verified.
- **Schema-creation race (found by me, under Aspire).** The first Aspire version let the worker and the API
  each call EF's `EnsureCreated` at the same moment, with a retry when the call failed. The capacity API then
  logged `Failed executing DbCommand ... CREATE TABLE "CommittedLoads"`. The retry also hid a real window where
  one process could return before the other had finished creating the tables. Starting both processes
  together on a fresh database reproduced the error 5 out of 5 times. The fix creates the whole schema in one
  `BEGIN IMMEDIATE` transaction. After the fix the same check gave 0 out of 5, the Aspire dashboard showed no
  errors, and a regression test (6 concurrent initializers, 10 rounds) was added.
- **Judgment calls that the AI proposed and I had to decide**: whether invalid orders get a new reason code
  or are only dead-lettered, and whether the worker and API should be one process or two.

## How the output was verified
- **Expected results were written first.** Each sample message's outcome was computed by hand from the rules
  (including Detroit DST on 10-30 vs 11-02) and encoded in the golden test before relying on the code.
- **Tests that check the risky properties**: a concurrent test with 80 deliveries against a 3-order limit
  (run 6 times, always exactly 3 accepted), the DST and exactly-at-cutoff tests, and precedence tests. 33 tests in total.
- **End-to-end runs**: the worker on the sample file (14 events in `decisions.jsonl`), a second run without
  reset (all 16 duplicates, no new events), and the API queried over HTTP while the worker was running.
