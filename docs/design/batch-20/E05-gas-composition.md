# E05. Gas composition as an entity of its own

For a decision by the owner. Read from the code at `868705884`; nothing was built, run or counted.
"Known" = read in the code. "Assumed" = not checked. All examples are invented.

## The decision

**Should an approved month remember exactly which composition version it used, with the data staying where it is (option B), or should gas composition move to tables of its own (option C)?**
Default: **B**.

## What exists today (known)

Gas composition already works as an entity of its own for the person who edits it. It has its own page: a stream (for example "Mix A") has design cases, and each case has versions.

- **Versions.** A version is valid from the first day of a month until the next version starts. Two versions cannot overlap. The components must add up to 100 % (± 0.5); otherwise the person must confirm the difference.
- **Who edits.** One right for the whole system, given at installation only to the system administrator. Five other roles can look. Saving takes effect at once: there is no draft and no second person.
- **History.** Every change is in the audit with the values before and after.
- **After a change.** Open months that use the composition are recalculated. Approved and closed months keep their numbers.
- **Approved month.** A change that touches an approved or closed month is refused. The message names the months and offers a new version from the first open month.

Underneath, the data is stored in the general reference lists, the same storage as any other list.

## What is not good enough

1. **The lock is too wide.** The system does not record which streams a month used. So one approved month that read the composition locks *all* streams for that month, in all projects.
2. **The lock has a hole.** It works when a calculation method names the composition list. If a sheet takes the composition through a drop-down column or a template formula, the change is accepted and the approved number stays based on the old values. This is the open question of issue #1483.
3. **An approved month does not show its composition.** It keeps its number and the moment of the calculation. The old values can in principle be found in the history by that moment, but no screen says "this month used version March of Mix A".
4. **Component properties are less protected.** The component list (molar mass and so on) can be changed in the general list editor, without this page's rules.

## The choices

| | What changes for a person | Price | Risk |
|---|---|---|---|
| **A. Leave it** | Nothing. The four points stay. | None | Too wide a lock; a hole for some sheets |
| **B. The month remembers what it used** (default) | An approved month shows "Mix A, version from March" with its values. Only versions really used are locked; other streams can be edited. The lock also covers drop-downs and template formulas. A version shows which months use it. | Medium: one new table, a record written with each calculation, the lock rule, two places on screen | Low: formulas and methods are not touched, so no number changes |
| **C. Tables of its own** | The same as B on screen, nothing more | Large: move all data; switch every calculation method, template formula, export and history that reads the lists today | High: every switched method must be proven to give the same numbers |

B can be the first half of C, so choosing B now does not close the way to C. C is worth it only if the general lists become too slow or too limiting. I saw no evidence of that, but nothing was measured.

## What B means in practice

- **Versions:** as today.
- **Who edits:** as today, plus the component list comes under the same page and the same right.
- **Approved month keeps:** its number, the versions used, and a copy of their values. The copy stays readable even if a stream is later deleted or renamed.
- **Correcting a wrong composition in an approved month:** reopen the month, correct, calculate, approve again. No silent way around.
- **Months approved before this change:** nothing is guessed. They have no record, so they keep today's wide lock and show "version not recorded". If wanted, the record can be rebuilt from history by the moment of calculation and marked "restored from history".

## Open questions for the owner

1. **Who may edit besides the administrator?** Default: a separate "composition owner" role with the existing right.
2. **Must a second person confirm a new version?** Default: no, because the audit shows who changed what. If yes, drafts and a confirmation step are extra work on top of B.
3. **Issue #1483:** B assumes the answer "protect approved months for drop-downs and template formulas too". Is that the answer?
4. **Component properties:** may a molar mass change if approved months used it? Default: no, the same rule as for the composition.

---

## Technical annex

| Fact | Where (`src/`) |
|---|---|
| Page operations, one transaction and audit per change | `Ecr.Application/GasComposition/GasCompositionService.cs` |
| Storage found by system role: stream, case, composition, component | `Ecr.Infrastructure/Persistence/GasCompositionStore.cs:24-42`; `Ecr.Application/Registries/Flert/FlertCompositionSchema.cs:36-48` |
| Version rules, lock refusal (`err.ECR-REG-0409.gasCompositionLocked`) | `Ecr.Application/GasComposition/GasCompositionRules.cs` |
| Sum tolerance and value checks | `Ecr.Application/GasComposition/GasCompositionValidation.cs:60-120` |
| Lock by month, only methodologies that name a list | `GasCompositionStore.cs:206-255` (`Named()`, `MethodologyVersionSource`) |
| "Records read by a run are not stored" (no read set) | comment in `Ecr.Application/Registries/FlaringRegistryLock.cs` |
| The moment at which a run reads the lists | `Ecr.Domain/Entities/Calculations/CalculationRun.cs:52, 122` (`RegistryAsOfUtc`; empty for runs before that migration) |
| Rights | seed `00-prelude.sql:769, 774-776`; `PermissionScopes.cs:65-66` |
| General editors refuse stream, case and composition, not component | `Ecr.Application/Registries/ExternalRegistryGuard.cs` (`IsGasCompositionRegistry`); `FlertCompositionSchema.cs:48` (`PageOwnedRoles`) |

**Table for B, in words.** "Composition used": calculation run, document, month, case, version, valid from, and the values as one text block. One line per version per document and month. Written in the same transaction as the results, in one bulk write, so the number of database commands does not grow with the data. Read by the lock and by the two screens.

**Main technical question for B.** The calculation must report which versions it really read. Methods read the lists through a shared snapshot, so the record has to be made where a value is looked up, not where the snapshot is loaded; otherwise every month would again "use" everything. This was not tried and is the main uncertainty in the price.

**Assumed, to check first:** how many approved months use the composition through a drop-down or template formula (needs a count in the database); how long the list history is kept; whether the calculation trace already contains the version.
