# Handoff: server-side paging of a large document table — P1 (repo owner, 21.12)

**Priority P1. Do it before handoff/integrity.** Finish only what is already in flight first: the #1443 fixes and the MSI service-start job.

## Problem (measured)
The table-filter load test (`TableFilterConcurrentUsersLoadTests`, #1415) opens the largest table of a real-size document: 6 500 rows × 62 columns, a 26.8 MB JSON slice.

| Concurrent users | p95 open | SQL per user |
|---|---|---|
| 1 | 2.2 s | 26 |
| 10 | 5.4 s | 26 |
| 100 | 82.9 s | 26 |

The budget in `docs/reference/design/14-performance.md` §2.0 is set for 1000 users, and row 4 there budgets the «next page of rows» at 200 ms. Today the client gets the whole table at once: `CellsController` `GET documents/{id}/tables/{tableInstanceId}` and `/compact`.

**Rule:** for any document and table, opening loads only what the user sees: rows are fetched from the server in pages or windows. Time, bytes and memory per open do not grow with the table's size. Filter, sort, search, paste, fill, export and recalculation status still work on the WHOLE table.

## Step 1 — DESIGN first, no code (≤ 2 pages)
Write `docs/build/DESIGN-doc-server-paging.md` in `lane/integ-doc-server-paging` and open the PR as a **draft**. Then comment `QUESTION FOR COORDINATOR: design ready` on it. I review it and put the open choices to the owner as a quiz. Code starts after my `COORDINATOR ANSWER`.

The design must answer:
1. **Paging shape.**
   - offset/limit or keyset on `rowKey`/ordinal;
   - page size;
   - prefetch while scrolling;
   - how RevoGrid 4.11 virtual scrolling asks for rows (stay on 4.11).
2. **Filter and sort.**
   - Do they move to the server? That is phase 2 of the table filters: same semantics as the #1415 engine, typed comparison, collator by UI language.
   - Or do they stay on the client over a full lightweight index?
   - Pick one, give the cost of each, and keep 0 extra round-trips per keystroke.
3. **Edits.**
   - `PATCH` cells, insert or delete row, paste and fill-handle across pages, keyed by `rowKey`;
   - how a row edited out of the filter keeps its hatch mark (#1434).
4. **Totals and formula rows,** recalculation status per row, and the issues panel: what needs the whole table, and how to get it without the full slice.
5. **Export:** stays a full server-side export, not built from pages.
6. **Cache and invalidation.** React Query keys per page and version, and what invalidates them after a PATCH or a recalculation (see memory note «React Query split cache key defect class»: one key per resource).
7. **Contract.**
   - new endpoint(s) in `openapi.snapshot.json` and `schema.d.ts` (regenerated last, in the same commit);
   - the old full-slice endpoint kept for small tables? Give a size threshold from data, not hardcoded per template.
8. **SQL.** One set-based query per page, a seek on the clustered key, no per-row reads. Name the indexes it relies on, and say whether a migration is needed. If it is: stop and ask, because it is a migration token.

## Step 2 — after my answer: code, in ≤ 400-line PRs (stacked if needed)
Order: server endpoint plus contract → client paging → filter and sort per the decision → load test.

| AC | What | Evidence |
|---|---|---|
| AC-U | tables created in the test: 300 rows and 10 000 rows × 60 columns, monthly and yearly template | tests |
| AC-P | ceiling test: SQL commands **and response bytes** per open are equal for 300 and 6 500 rows. Re-run `TableFilterConcurrentUsersLoadTests` at 1/10/100 users: p95 open before and after (same machine, quiet), plus page fetch p95 ≤ 200 ms | test + numbers |
| AC-D | edit, insert, delete, paste across a page boundary, fill-handle and filter-then-edit all keyed by `rowKey` on the whole table; export unchanged; no lost or duplicated row when scrolling during a recalculation | tests + e2e |
| AC-E2E | e2e: open, scroll to the end, filter, edit, export on a 6 500-row synthetic document | e2e run id |
| AC-0 | the coordinator proves it on a live copy (doc 93) — not yours | — |

**Don't touch** files from my open PRs: `RecalculationJob*`, `RecalculationService*`, `NormalizedCellStore*`, `CalculationJobCache*`, `05-rpt-views.sql`, the Quartz chain. The filter PRs merge tomorrow morning; rebase onto main after they do.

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
