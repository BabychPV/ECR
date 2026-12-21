# Handoff: two small UI tasks — the Discussion/History row and adding a relation from the Relations tab

Priority: P5 (low). Make each its own PR to main.

## 1. `lane/fx-doc-discussion-history-placement` (S)
The human (screenshot of a document page): «move Discussion and History closer to the table, onto the same row as Document header». Today the «Discussion» link and the History icon sit in a row of their own under the action buttons (Return for edits / More / Approve), above the «Document header» toggle.

**Rule:** for any document, template and screen width, «Discussion» and «History» are on the «Document header» row, right-aligned, with no extra row above it.

| AC | What | Evidence |
|---|---|---|
| AC-0 | the e2e stand document: Discussion and History on the «Document header» row, no empty row under the action buttons; screenshots at 1366 and 1600 px | e2e + screenshots |
| AC-1 | a red-first `[TEST]` geometry e2e test checks the same row as the header toggle, right alignment, no wrap and no clipping; then the `[FIX]` | red run id + green run id |
| AC-U | the same on another template/document: header collapsed, expanded, and a document without a header | e2e |

## 2. `lane/fx-registry-relations-add-from-ui` (M)
The human (screenshot of a registry designer, Relations tab): «how do I add a relation from the UI? I think there is no way».

Facts on main:
- The Relations tab only lists relations derived from fields and data, and can retarget an existing link (`RegistryConstructor.tsx` around lines 309–336).
- The only way to add one is on the Fields tab: add a field of type `Lookup` (`definition.ts` lines 20–27, `RegistryFieldForm.tsx` line 71) with a target registry, then Save draft or Publish.
- Many-to-many relations come only from data; master-detail comes only from «Edit with parts».

**Rule:** for any registry, a user with the right can add, retarget and remove a relation from the Relations tab itself. Under the hood this creates or edits the Lookup field through the same draft → publish (with Reason) flow, and the tab says where each relation comes from.

| AC | What | Evidence |
|---|---|---|
| AC-1 | «Add relation» on the Relations tab: pick a field name and a target registry, and a Lookup field appears in the draft. Disabled without the right. UI texts in en/ru/kz. | test + screenshots 1366/1600 |
| AC-2 | Remove or retarget follows the existing server rule (refused while records hold values), with a clear message | test |
| AC-3 | Each row says its origin (field / data many-to-many / master-detail) and links to its field | screenshot |
| AC-U | The same on another registry created in the test, both hierarchical and flat | test |
| AC-P | не застосовно: designer UI over the existing draft API, no new queries per row (show this in the network log) | network log |

The coordinator checks the human's own case on live after deployment.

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
