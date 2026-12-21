# Handoff: three fixes — «view as» for recipients, cloning a PI stream, flaky e2e on main

Do them in this order. Each is its own `lane/<task>` branch and PR to `main`. Task 1 is small; start it first.

## 1. `lane/fx-simulation-recipient-flag` (S)

**Defect.** Admin «view as» (simulation) shows 404 and an empty document list for a user who is a *recipient* of an edit assignment in an OwnerScoped project, while a real login by the same user works (200). Cause: `SimulationService.BuildProfileAsync` (`src/**/SimulationService.cs`, ~lines 116–142) builds the access profile by hand and never copies `HasDocumentParticipations`, which defaults to false. The real profile sets it (`AccessDecisionService.cs` ~:83 and ~:795); the recipient branch then returns 404 when it is false (`DocumentQueryHandlers.cs` ~:913, `AccessDecisionService.cs` ~:1051).

**Rule:** for any user, «view as» gives exactly the access that user has on a real login.

| AC | What | Evidence |
|---|---|---|
| AC-1 | `[TEST]` API test: an OwnerScoped project, an owner, a recipient with a Visible edit assignment from the active owner; simulating the recipient opens the document and lists it. Red on main (404), green after `[FIX]` that copies the flag | red run + green run |
| AC-U | guard test: the simulation profile carries every field of the real profile (compare both profiles for the same user field-by-field, or reflection over the profile type), so a future field can't be forgotten. Show it goes red when one field is dropped | test + mutation output |
| AC-P | not applicable: one profile build per simulation | — |

## 2. `lane/fx-stream-clone-viewcolumns-422` (M)

**Defect.** In the PI/calculation streams admin, «Clone» of an existing stream that has view columns fails with 422 on `viewColumns.sourceName`: the clone request sends view columns without their source names (or the validator expects a field the clone path does not fill). Separately, reopening an approved period of a stream that is read by no single owning project returns 409 «no single owning project», so an admin cannot reopen it at all.

**Rule:** for any configured stream, Clone produces a valid new stream with the same view columns and source names; reopening an approved period works for a user with the right, however many projects read the stream; if it must be refused, the message says why and what to do.

| AC | What | Evidence |
|---|---|---|
| AC-1 | `[TEST]`: create a stream with view columns in the test (synthetic), clone it through the same API the UI uses → 422 on main; `[FIX]` → 201 and the clone's view columns equal the source's | red + green |
| AC-2 | reopen rule for a stream read by 0, 1 and 2 projects: decide (and write one line in the PR why); tests for all three cases | tests |
| AC-U | a second stream shape (different source type / column set) created in the test clones correctly | test |
| AC-P | not applicable: single admin action | — |

The coordinator will check AC-0 (the real case) on a copy of live after merge; you don't need live data.

## 3. `lane/fx-e2e-main-flaky-2112` (M, tests only)

**Defect.** The full e2e (`e2e-stand.yml`, 6 shards) on the **same** main SHA `1b6a4a22f` was green in run 50754963915 and red in shards 1, 2, 4, 5 in run 50784397965. Same code → the tests are flaky. Failures:
- `e2e/gridFrozenColumns.spec.ts:381` — axe `scrollable-region-focusable` (2×);
- `e2e/keyboardPath.spec.ts:42` — axe `aria-required-children` «прогін 1/5»;
- `e2e/zz-walkthrough.spec.ts:567` WALK 2 — `toEqual` and «кроки … нічого не довели»;
- `page.waitForResponse` 90 s timeout (2×) and `toHaveText` (2×) — find which specs in the log.

Compare both runs' logs (`gh run view <id> --log-failed`). Typical causes here: waiting on time instead of a condition, a response that already arrived before `waitForResponse` was set up, data created by another spec, order between shards, axe run before the grid finished rendering.

**Rule:** any e2e spec on an unchanged SHA gives the same verdict in 5 runs in a row.

| AC | What | Evidence |
|---|---|---|
| AC-1 | the cause of each failing spec named in the PR (one line each, with the log line) | PR text |
| AC-2 | fix in the tests only (no product change unless a real product defect is found — then stop and comment `QUESTION FOR COORDINATOR`); each touched spec green 5/5 via `gh workflow run e2e-stand.yml -f ref=<SHA> -f grep=<spec>` | 5 run ids |
| AC-U | the same pattern fixed everywhere it occurs in `src/Ecr.Web/e2e/` (list the grep you used) | diff + grep |
| AC-P | not applicable: tests only | — |

Mind the CI queue: if more than 15 runs are queued (`gh run list --status queued`), wait before dispatching more e2e runs.

## Common rules (apply to every handoff task)

You are a Claude Code session on a different PC from the coordinator. The coordinator, another Claude session working for the same human, reviews and merges your PRs. You never merge.

**Setup**
- Clone `BabychPV/ECR`. Read `CLAUDE.md` in the repo root: it is binding. Code comments and identifiers are in English, UI texts are UiString keys in en/ru/kz, and commits use the format `[TYPE] description`.
- Work on your own branch `lane/<task>` cut from fresh `origin/main`, not on this `handoff/*` branch. Leave this branch untouched.
- Repo is PUBLIC: only synthetic data in code, tests and PR text. No credentials, hostnames, customer documents or screenshots of real data.

**Quality bar** (the human's standing decisions)
- No hardcoding: every template, registry, row, column or document works without a code change. No template codes, row names or ids in code.
- Performance for 1000 concurrent users: no N+1, no reading whole tables into memory. Give real before/after numbers and never tune a test to pass.
- 100 % data integrity: an operation never leaves wrong or duplicated values.
- A defect fix starts with a `[TEST]` commit that is red without the fix. Record the red CI run or local output in the PR. Then the `[FIX]` commit.
- The PR description has a table with every AC from this file, each with evidence: SHA, test name, CI run id, or numbers. **A PR with any AC lacking evidence will not be merged.**
- Keep each PR to ≤ 400 changed lines, excluding generated files. Split bigger work into stacked PRs.

**Checks before push** (keep local runs narrow; CI runs the full suites)
- `dotnet build Ecr.sln`
- `dotnet test tests/Ecr.Architecture.Tests`
- Server tests of the classes you changed, with `--filter`.
- For client changes: in `src/Ecr.Web`, run `npm ci` once, then `npx vitest related <changed files> --run` and `npx tsc --noEmit`.
- A UI PR also needs e2e: right after pushing, run `gh workflow run e2e-stand.yml -f ref=<SHA> -f grep=<touched spec names>`, and put the run id in the PR. CI must be green on the PR head.
- Never use force-push, `--no-verify` or `git add -A`. Never run anything against a live or customer database.

**When done:** open the PR(s) to `main` with the AC evidence table. Add a PR comment that starts with `READY FOR COORDINATOR`, listing the SHA, CI run id and e2e run id. If you are blocked by a missing fact, comment `QUESTION FOR COORDINATOR: …` on the PR, state the default you assumed, and carry on.
