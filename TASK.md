# Handoff: next batch (21.12 night) — grouped, fewer PRs

Owner's rule: group related work in ONE PR per area to cut CI. Order: (1) now, (2) and (3) only after my `COORDINATOR ANSWER: go` in #1449 (they touch files of my PRs that merge tomorrow morning).

Steps marked «on a copy of live» (fx-flert AC-2 cause on 202612) are the coordinator's: you have no live copy; reproduce with synthetic data and ask in #1449 if blocked. Live-data facts in the cards are for context only: never put real data in git (repo is public); tests create their own synthetic data.


---

# fx-flert-sync-months-outside-project — calc-subject sync queues months outside the project; 202612 rejects 120 rows

Статус: planned
Пріоритет: P2
Після: —
Клас: M
Знайшов: ресинк FG_PI на live 21.12 (RUNBOOK-flert-fg-resync.md, «Виконано 21.12»). Sync of calc-subject 20 queued all 13 months: 202512 failed with ECR-CALC-4091 «рік 2025 не в проєкті», and 202612 rejected 120 rows with ECR-CALC-0422, the same as before the fix. After #1406 all LocalDate are within 2026-01-01…12-10.
Правило: for any calc-subject and project, sync queues only the project's months that have source data, and a month's rejected rows are explained to the user (reason per row) and are either a real data issue or a defect fixed generally.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-1 | sync never queues a month outside the project year/window; red before (202512) | test | |
| AC-2 | the cause of ECR-CALC-0422 for 202612 is found on a copy of live; fixed if a defect, otherwise the reason is shown per row | log + test | |
| AC-U | same with another calc-subject and project year | test | |
| AC-P | не застосовно: scope of queued months only (numbers of queued jobs before/after) | numbers | |
| AC-D | 202612 results: either complete and correct, or absent with a reason; no partial set presented as current | test | |

---

# integ-source-doc-reader-generic — the "HSE400" reader family is named and shaped after one template

Статус: planned
Пріоритет: P2
Після: perf-cellvalue-cross-doc-scan
Клас: L
Знайшов: людина 21.12 («в нас немає бути хардкоду але я бачу це поясни», на `Hse400CompositionReader.cs:250`). Fact on origin/main 1b6a4a22f: behaviour takes the source template code from data (binding.Link.TemplateCode, `Hse400DocumentReader.cs:66`, `SourceEmptyMonths.cs:141`), no "HSE400" literal in the reader; but 133 files in src name types after the template (Hse400*), the reader assumes a gas-composition shape (component rows, calculated rows `F_<X>`), and migration 20261116202423 flags templates by literal codes ("HSE400","HSE401").
Правило: for any source template and any consumer document, cross-document reading (DOCVALUE / composition) works through one generic "source document" reader whose shape (which rows/columns are inputs vs calculated) comes from template configuration, not from type names or row-name conventions; no template code in code or migrations.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-1 | inventory: every Hse400*/template-specific assumption with file:line, split into naming-only vs behaviour | list | |
| AC-2 | behaviour assumptions (F_<X>, composition rows) moved to template configuration; red test with another source template created in the test | test | |
| AC-3 | types renamed to generic (SourceDocument*), no behaviour change; separate refactor PR | diff | |
| AC-U | a second source template (not HSE400) feeds a consumer via DOCVALUE and composition, no code change | test | |
| AC-P | cell read seeks by the loaded row ids (see perf-cellvalue-cross-doc-scan), numbers on a copy | numbers | |
| AC-D | results 93/96/98 and calc-subjects identical before/after | numbers | |

---

# integ-recalc-self-heal — lost after-commit enqueues and integrity findings are repaired, not only logged

Статус: planned (дизайн готовий: DESIGN у design\)
Пріоритет: P2
Після: integ-recalc-atomic-visibility
Клас: L
DESIGN: design\DESIGN-recalc-self-heal.md
Знайшов: RECALC-MECHANISM-main.md, прогалина 5. After-commit enqueues that fail are only logged (MigrationRecalculation.cs:73-80, OpenedPeriodRecalculation.cs:62-65); only the stale chip and the nightly pick the work up. The 02:15 consistency job and the 6 invariants only report.
Правило: for any trigger, a committed change that needs recalculation always gets it (transactional outbox or a reconciler that re-enqueues within minutes), and an invariant violation leads to an automatic safe repair: mark stale and recalculate, never edit values directly.

Рішення людини 21.12 (квіз): порушення цілісності — АВТО: позначка «застаріло» + штатний перерахунок + звіт адміну «знайдено/виправлено»; значення напряму не правляться. Постановка перерахунку — у ТІЙ САМІЙ транзакції, що й зміна (outbox): або обидва, або жодного.

| AC | Що | Доказ | SHA |
|---|---|---|---|
| AC-1 | enqueue failing after commit (injected) still results in the recalculation within the bound; red before | test | |
| AC-2 | each of the 6 invariants: a violation is repaired by stale + recalculation, or raised to admin, per the quiz | test | |
| AC-U | same for another trigger (period open, migration, PI) | test | |
| AC-P | reconciler/outbox cost: queries per cycle constant in the number of documents; numbers on a copy | numbers | |
| AC-D | after repair: results equal a full recalculation, no duplicates; invariants 0 | numbers | |

PR-кроки (≤ 400 рядків, foundation першим; деталі — у DESIGN §8/§7):
1. Foundation: EF-міграція ops.RecalcOutbox + IRecalcOutbox + диспетчер (обидва режими) (~400)
2. Наміри A1–A4 (перенесення версії, відкриття періоду, публікація методології, затвердження/reopen джерела) у транзакції; AC-1 (~350)
3. Наміри A5–A8 (хук джерела, EditAuto, матеріалізація/PI, перміти, склад газу) + сторож Architecture; AC-U (~350)
4. OutboxingScheduler для Quartz (група B) (~250)
5. Ремонт: міграція №2 calc.StaleMark + колонки ConsistencyIssue, IntegrityRepairPlanner, повторна перевірка, звіт адміну; AC-2 (~400)
6. Предикат застарілості враховує aud.RowChange (причина CALC_UNMARKED_INPUT_CHANGE) (~150)
7. AC-P/AC-D на копії (без PR)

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
