# Handoff: data integrity and test stability — four tasks

Priority P2 (data integrity is the human's standing rule: results are either correctly calculated or absent, never stale-but-current). Each task is its own `lane/<task>` branch and PR to `main`. Order: 1 → 2 → 3 → 4. Task 4 is small; do it whenever you wait for CI.

**Don't touch** files changed by the coordinator's open PRs: `RecalculationJob*.cs`, `RecalculationService*`, `NormalizedCellStore*`, `CalculationJobCache*`, `Hse400CompositionReader*`, `05-rpt-views.sql`, and the Quartz recalculation chain. If a task needs a change there, comment `QUESTION FOR COORDINATOR` in issue #1449 first.

## 1. `lane/fx-stale-on-row-delete` (L) — deleting a row makes results stale

**Defect.** `DeleteRowHandler` does a soft delete and writes only `aud.RowChange`. The staleness predicate counts only `aud.CellChange` (and the registry `DataChangedAt`), so it doesn't see row deletes. If the recalculation queued after the delete fails or is disabled, the deleted row's numbers stay shown as current.

The same blind spot is in every staleness query. Find them with `git grep -n "aud.CellChange" -- src/Ecr.Infrastructure/Persistence/StaleResults*`: `StaleResultsQuery.cs` (2 sites), `StaleResultsByIdsQuery.cs` (2), `StaleResultsYear.cs` and `StaleResultsMapCache.cs`. Consumers: `DocumentStore`, `DocumentListSummaryStore`, the approval gate on stale results, and reports.

**Rule:** for any document, template and period, deleting, inserting or restoring a row makes the current results of that document×period **stale** until the next successful recalculation.

| AC | What | Evidence |
|---|---|---|
| AC-1 | `[TEST]` red on main: delete a row in a document with a current run → the document is stale at once; after recalculation → current | red + green |
| AC-U | parameterised: a monthly and a yearly template, documents and periods created in the test; insert and restore of a row also give «stale» | tests |
| AC-D | delete a row while a recalculation is running → stale = yes and no unmarked input change (`DataIntegrityInvariantChecks`, `CALC_UNMARKED_INPUT_CHANGE` = 0); after the next recalculation 0 findings | test |
| AC-P | SQL command count for the document list and document card does not grow (ceiling test, 1 vs 10 documents/rows); the `aud.RowChange` lookup is a seek. If an index is needed, stop and ask in #1449 (it needs a migration) | ceiling test + query plan note |
| AC-R | cell edits, registries, `Origin` Recalculation/CalcError behave as before; approved documents are not recalculated (existing `StaleResults*` and `CalculationConsistencyChecksTests` green) | CI |

## 2. `lane/fx-publish-failed-run-counts` (M) — publishing a methodology and failed runs

**Defect.**
- `CalculationBindingStore.cs` (~:547) counts a period as «calculated» if it has a run of **any** status, including Failed, so publish may skip or wrongly include periods.
- `PublishMethodologyHandler.cs` (~:126, ~:228) discards the enqueue result, so the publisher sees neither how many periods were queued nor an enqueue failure.

**Rule:** for any methodology and project, publish recalculates exactly the periods whose last run produced results, and the publisher sees how many were queued and any failure.

Decide the predicate and write it as one line in the PR. Suggested: Succeeded → counts; Failed after an earlier good run → counts (it has results); Failed-only or none → doesn't count.

| AC | What | Evidence |
|---|---|---|
| AC-1 | predicate tested for Succeeded-only / Failed-after-good / Failed-only / none; red on main for Failed-only | red + green |
| AC-2 | publish response carries the queued count and failures; UI shows them (UiString keys en/ru/kz in a seed feature file `Sql/seed/features/<AREA>-<slug>.sql`) | test + e2e of the publish screen |
| AC-U | another methodology and project created in the test | test |
| AC-P | one set-based query per publish, no per-period loop (ceiling test 1 vs 12 periods) | test |
| AC-D | no period with results is left un-recalculated after publish | test |

## 3. `lane/fx-scenarios-validation-count` (M) — flaky scenario S-19

`Ecr.Scenarios.Tests.DataEntryScenarios.Валідація_віддає_повідомлення_а_не_лише_кількість` (`DataEntryScenarios.cs` ~:727, `Assert.Equal(messages.Count, stored.Count)`) sometimes gets Expected 3, Actual 2 (CI run 50678542788). Same code is green elsewhere and 20/20 locally.

Hypothesis to check: `POST /validate` stores 3 messages, then the background recalculation after the PATCH finishes and `RecalculationRevalidation` (`ValidateDocumentHandler.cs` ~:115-137) replaces them with its own set. If that is real, it's a product question (whose validation result wins?). Fix the product behaviour so the latest *user-visible* validation is consistent, and wait for a condition instead of time in the test.

| AC | What | Evidence |
|---|---|---|
| AC-1 | cause proven: a deterministic test reproduces 3 vs 2 | red run |
| AC-2 | fix (product or test, with the reason in the PR); the scenario green 20/20 locally and 5/5 in CI | runs |
| AC-U | the same race checked for the other validation-message readers | grep + test |

## 4. `lane/fx-arch-rule6-where-case` (S) — guard depends on letter case

Architecture rule 6 (`LayerRulesTests.Правило_6_у_застосунку_немає_ToList_без_Take`) treats a query as bounded only if it contains lower-case `where`. A bounded query written with `WHERE` fails it, and any unbounded query passes once `where` appears in lower case.

| AC | What | Evidence |
|---|---|---|
| AC-1 | `[TEST]` in the guard's own tests: `WHERE` is recognised as bounded; red on main | red + green |
| AC-2 | the rule's patterns are case-insensitive; Architecture green on the PR | CI |
| AC-U | other Architecture guards that look for SQL keywords: same check (`git grep -n -i "where" tests/Ecr.Architecture.Tests`), list in the PR | list |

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
