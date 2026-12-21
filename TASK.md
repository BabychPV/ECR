# Handoff: hardcode guard gaps + replacement plan (stage 1 of the generic source-document reader)

Priority: P4. The human's words: «we must not have hardcode, but I see it — explain», about the `Hse400*` reader family.

**Context.** `INVENTORY.md` (next to this file) lists template-specific code on main:
- 12 behaviour items (b), for example: stream = table code; synthetic zero `F_` rows; source document = max id per year, duplicated in 3 places; a fixed "rows × 12 month columns" shape; FLERT and flaring field codes; `hse400` names in UI keys and in the health API.
- 11 naming groups (a).
- 10 migration and seed literal groups (c).
- Guard gaps G1–G5 in `tests/Ecr.Architecture.Tests` `NoTemplateCodeLiteralsTests`.

**Rule (target):** cross-document reading (DOCVALUE and composition) works for any source template through one generic "source document" reader. Its shape (input vs calculated rows and columns, the stream key, how the year's document is chosen) comes from template configuration, not from type names, row-name conventions or literals.

**Do NOT touch in this stage** (another stream is changing them now): `src/Ecr.Infrastructure/Persistence/Hse400CompositionReader.cs`, `src/Ecr.Infrastructure/Jobs/**`, `RecalculationService`, `NormalizedCellStore`. No product behaviour change in this stage.

**Tasks**
1. PR `lane/hardcode-guard`: extend `NoTemplateCodeLiteralsTests` to close the gaps:
   - G1: FLERT and flaring field codes, and the `"P" + column + "_" + train` stream-code pattern.
   - G2: case-insensitive token matching, so `hse400Tools`, `openHse400` and `*.hse400.*` i18n keys are caught.
   - G4: user-visible template codes in seed UI-string rows under `Sql/seed/features/`.
   - G5: migrations newer than a cutoff date; already-applied migrations are exempt.

   Keep it a ratchet: today's hits go into a baseline file, each with file:line and its INVENTORY id, and any new hit is red. For each new rule, prove it with a temporary injected violation: record the red run, then remove the violation. Show in the PR that the baseline captures the existing hits.
2. Add `docs/build/PLAN-template-hardcode.md` (≤ 2 pages, in the same PR or a docs-only PR). For each (b) item give:
   - the generic replacement (template configuration, a row or column role, or a binding setting);
   - the PR order;
   - the AC-U test (a second source template created in the test feeds a consumer via DOCVALUE and composition with no code change);
   - the risk to existing calculation results, which must stay identical.

   Plan the renames of type names (a) as one separate refactor PR, last.

**AC**

| AC | What | Evidence |
|---|---|---|
| AC-1 | G1, G2, G4, G5 closed; baseline lists every existing hit with its INVENTORY id | test + baseline diff |
| AC-2 | each new rule is red on an injected violation (mutation), green after removal | red run ids |
| AC-3 | the plan covers all 12 (b) items, each with a replacement, a PR, an AC-U test and a risk | plan file |
| AC-P | не застосовно: a test-only guard, build time ≤ +5 s (measure it) | numbers |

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
