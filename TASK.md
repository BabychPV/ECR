# Handoff: dependency upgrade lane — replaces six stale bot PRs

Priority: P5 (low). The human: «yes, make handoff/deps, let it take care of this».

**State on main:** vite 6.4.5, @vitejs/plugin-react 4.3.4, TypeScript 5.7.2, react 19.1.9, Microsoft.Data.SqlClient 7.0.0, Microsoft.Extensions.* 10.0.16.

Open upgrade PRs (all except #1345 were red at their last CI):

| PR | What | Last CI |
|---|---|---|
| #1344 | nuget group: SqlClient 7.1.2, OpenTelemetry 1.22, 10.0.x patches | test, server-part red |
| #1343 | npm group: react/react-dom 19.3.1, monaco 0.58, revolist 4.35, playwright 1.66, … | client, msi, windows red |
| #1345 | Hosting/Configuration.Abstractions 11.0.1 | green, but splits Extensions.* versions |
| #1346 | Hosting.WindowsServices 11.0.1 | build red |
| #1176 | vite 8 + plugin-react 6 (manual lane `lane/deps-vite8`) | client red |
| #1130 | TypeScript 6.0.3 | client, a11y, msi, windows red |

**Rule:** dependencies are upgraded in one lane, step by step from the lowest risk to the highest. Every step is green on full CI, including `msi (windows)`, `msi-install (windows)` and `windows`, plus e2e for client steps. The bot PRs a step supersedes are closed with a link to it.

**How**
- Branch `lane/integ-deps-2612` from fresh origin/main. Open one PR per step, stacked or sequential, each ≤ 400 changed lines, excluding lock files.
- Change versions only in `Directory.Packages.props` (central package management) and `src/Ecr.Web/package.json` + `package-lock.json` (`npm install`, never edit the lock by hand). Keep `nuget.config` as is.
- Fix only the code that a new version breaks. No unrelated refactors. If a step needs real product changes larger than about 100 lines, stop and comment `QUESTION FOR COORDINATOR` on the PR.
- Never disable, skip or loosen a test to get green. A test that fails because a library's behaviour changed gets a real fix, explained in the PR.
- For client steps, run `gh workflow run e2e-stand.yml -f ref=<SHA>` (full, no grep) and put the run id in the PR.
- Close a superseded bot PR only after its replacing step is green, with `gh pr close <n> --comment "superseded by #<step PR>"`.

**AC**

| AC | What | Evidence |
|---|---|---|
| AC-1 | Step 1: #1344 patches + SqlClient 7.1.2 + OpenTelemetry 1.22. Full CI green. | CI run id |
| AC-2 | Step 2: #1343 npm minor/patch. Client, a11y (dark/light) and full e2e green. | CI + e2e run ids |
| AC-3 | Step 3: all Microsoft.Extensions.* to 11.x together (#1345 + #1346). windows/msi/msi-install green; the Windows service starts in the msi-install job. | CI run id |
| AC-4 | Step 4: vite 8 + plugin-react 6 (#1176), then TypeScript 6 (#1130) as a separate PR. Bundle budget check green; report bundle size before/after. | CI + numbers |
| AC-P | Bundle size (gz) of the entry chunk, total client test time and server test time before/after each step, with numbers from CI logs. No step makes them worse by more than 5 % without an explanation. | numbers |
| AC-D | SqlClient step: the CI `smoke (linux)` job and the server-part DB tests are green; no change in query results. | CI run id |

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
