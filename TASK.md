# Handoff: table filters and sorting — finish PRs #1415 and #1416, plus the row mark

Priority: P3 (after the coordinator's recalculation and data-integrity work).

**State**
- PR #1415 (`lane/integ-table-filter-engine` → main): the filter and sort engine, no UI, with parity against a reference. Status BLOCKED.
- PR #1416 (`lane/integ-table-filter-ui` → `lane/integ-table-filter-engine`, stacked): filter chips over the grid (layout variant D, chosen by the human), grid integration, texts and e2e. Status UNSTABLE.
- The human's words: «filters for template tables so the user can filter and sort; a standard and scalable solution that respects the data type and is performant; mockup first». Later: «account for 100 concurrent users».

**Rule:** for any template, table and column type (`CellDataType` 0–8, `RowKind`, Fixed/Dynamic/Mixed, monthly columns, copy sheets), the user filters and sorts rows by several columns. The available operators come only from the data type. Filtering never changes stored data.

**Tasks**
1. Bring #1415 up to date with `git merge origin/main` (no force). Make CI green and fill its AC evidence.
2. Do the same for #1416. After #1415 merges, retarget #1416's base to `main`. Run e2e for the touched specs and attach screenshots at 1366 and 1600 px from the e2e stand, which uses synthetic data.
3. New S PR `lane/fx-table-filter-row-hatch`: while a filter is active, a row that is edited and no longer matches stays visible, with a row-level mark (hatching or a side marker plus aria text) until the filter is re-applied. Start with a red `[TEST]`.

**AC (#1415 / #1416)**

| AC | What | Evidence |
|---|---|---|
| AC-U | A template created in the test with all 9 `CellDataType`s, Fixed/Dynamic/Mixed rows, Group/Balance rows with a parent, monthly columns and a copy sheet: operators and results come only from DataType/RowKind | parameterised vitest |
| AC-P | 0 HTTP requests per action. Synthetic 6 500 rows × 62 columns: filter + sort p95 ≤ 150 ms; one grid re-render on Apply; typing 10 characters triggers ≤ 1 recompute (300 ms debounce) | perf vitest with numbers |
| AC-P100 | 100 concurrent users each open a large document and filter. Server requests and SQL reads per user do not grow with the number of users. Real numbers. | load script output |
| AC-D | Filter/sort never change stored data: `CellValue` and `TableRow.Ordinal/RowKey` change only through explicit edits; paste and fill touch only visible rows; row numbers stay document-wide; export ignores the filter. Mutation proof. | test + mutation |
| AC-1 | Group rows show "k of n". Balance and totals cover all rows, with "Σ of N shown" in the status line. Sorting reorders only siblings of the same parent. | vitest + screenshot |
| AC-2 | Ctrl+Shift+L opens the filter. Esc returns focus to the grid. Grid has aria-sort and an aria-live counter. axe reports 0 issues in dark and light. Geometry correct at 1366 and 1600 px. | a11y + e2e geometry |

**AC (row mark)**

| AC | What | Evidence |
|---|---|---|
| AC-1 | An edited non-matching row gets a visual mark plus aria text | vitest + screenshot 1366 |
| AC-U | Any column type and template (parameterised) | vitest |
| AC-P | No extra requests; unrelated rows don't re-render | render/request counting test |
| AC-D | Stored data and row order are unchanged | test |

The coordinator does the live check on the human's document after deployment, so you don't need live access.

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
