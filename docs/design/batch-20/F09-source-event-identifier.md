# F09. The link between a source event and its identifier

For a decision by the owner. Read from the code at `868705884`; nothing was built or run.
"Known" = read in the code. "Suspected" = read only, needs a test. All examples are invented.
I did not find the text of card F09. This note follows the one-line task: "the link of a source event with its identifier".

## The decision

**Should the system keep every identifier an event has ever had (option B), or only the latest one plus a line in the journal (option A)?**
Default: **B**. The two repairs in step 1 are needed in both cases and do not wait for this decision.

## How it works today (known)

An event in the source system (for example, a release that started at 10:00 on Unit 1) becomes one row in a document. The system remembers the pair "event identifier and row". At each synchronisation it looks for the identifier and updates that row.

The source can give the same event a **new** identifier, for example when the event is deleted and created again. The system then compares the start time and the equipment. If exactly one event fits, it keeps the row and **replaces the old identifier with the new one**.

## What goes wrong

| # | What happens | For a person | Status |
|---|---|---|---|
| 1 | The old identifier is overwritten and nothing is written down | The row carries the old identifier, the event the new one, and nobody can explain why | Known |
| 2 | An event gets a new identifier and later moves to another event type that feeds the same table | A second row appears and the first stays: **the event is counted twice**. The first row cannot be deleted by hand, because it came from the source | Suspected |
| 3 | The start of an event is corrected so that it equals another event on the same equipment | The synchronisation of that table **fails every time** until someone repairs it | Suspected |
| 4 | Identifier **and** start time change together, or two events look the same | A new row appears. The old one is removed only by the full comparison, and is kept if it was edited by hand, the month is approved, or too many rows would go | Known |
| 5 | The source changes all identifiers at once (for example, a server move) | Everything depends on start time and equipment. Switching to a business number later is refused once rows exist | Known |

## The choices

| | What changes for a person | Price | Risk |
|---|---|---|---|
| **A. Latest identifier only, plus a journal line** | Problems 2 and 3 are repaired. The journal says "event X now has identifier Y" | Small, no table change | An event that returns under an earlier identifier can be recognised only by time and equipment. Problem 5 stays |
| **B. Keep all identifiers** (default) | As A, and the event shows all its identifiers with dates. An event is recognised by any of them. A later switch to a business number becomes possible without double rows | Medium: one new table, filled for existing events, and a changed search | Low: rows and values are not changed |
| **C. Use a business number only** | Cleanest: the number of the event does not depend on the source's internal identifier | Small in ECR, but every event in the source must have such a number | Events without a number cannot be linked |

If events rarely change identifiers in your source and no switch to a business number is planned, A is enough. B is the default because lost identifiers cannot be recovered later.

## How B works

**Step 1, without a table change** (the same as option A):
- When an event moves to another event type of the same table, its link moves with it. Today the link is deleted and created again; that is how the second row can appear.
- When two events have the same start and equipment, the equipment mark of the changed one is cleared instead of stopping the whole run.
- Every change of identifier is written to the journal.

**Step 2, the table, in words.** A new table "event identifiers": one line for each identifier an event has had. It holds: which event link, which event mapping, the kind (the source's own identifier or a business number), the identifier, first seen, last seen, and whether it is the current one.
- The same identifier of the same kind can belong to only one event within a mapping.
- Each event has exactly one current identifier of the kind in use.
- The search goes: current identifier, then earlier identifiers, then time and equipment as today.
- If the answers point to two different rows, the system changes nothing and reports it.

The migration file is written only when its turn comes (after RF01 and TS01).

## Old data

- Every existing event gets one line with its present identifier. Nothing is guessed.
- Where the row still carries a different readable first identifier, it is added and marked "from the row".
- Identifiers already overwritten and not readable in the row are lost.
- Rows, values and approved months are not touched.
- Possible double rows that already exist are **listed for a person**, never deleted automatically.

## Open questions for the owner

1. **Do events in your source really get new identifiers**, and how often?
2. **Is there a business number** that every event has and that never changes?
3. **Double rows found in open months:** who decides which one stays? Default: the person who enters the data for that sheet; for approved months, only after reopening.

---

## Technical annex

| Fact | Where (`src/`) |
|---|---|
| Link: mapping + identifier + row; `RekeyTo` overwrites the identifier | `Ecr.Domain/Entities/External/SourceEventLink.cs:326`; called at `Ecr.Infrastructure/Jobs/SourceEventSyncJob.cs:2128` |
| Unique: mapping + identifier (`UQ_SEL_Event`); mapping + start + element where element is set (`UX_SEL_NaturalKey`) | `Ecr.Infrastructure/Persistence/Configurations/SourceEventConfiguration.cs` |
| Match by start + element, then start + name, one-to-one only | `Ecr.Application/Integration/SourceEvents/SourceEventSyncPlanner.cs:374` |
| Row key taken from the link, or built from the identifier if there is no link | same, `:463` |
| Moved event: link dropped, row left | `SourceEventSyncJob.cs:1081` |
| Key attribute locked once links exist | `SourceEntityKeyAttributeHandler.cs` (`keyAttributeLocked`) |
| Row with source data cannot be deleted by hand | `DeleteRowHandler.cs:472-479` |

**Suspicion 2, path.** The link of row `EF-old` is re-keyed to `new`. The event then appears under the sibling mapping. The first mapping drops its link and leaves the row. The sibling has no link, so it builds `EF-new`: a second row. The existing test covers a move with an **unchanged** identifier, where both sides build the same row key (`tests/Ecr.Infrastructure.Tests/Jobs/SourceEventSyncJobTests.cs:1829`). The missing test: re-key first, then move.

**Suspicion 3, path.** `ElementToStore` (planner `:436-452`) returns nothing when another link already holds start + element. `Observe` then takes the new start but keeps the **old** element (`SourceEventLink.cs:355-358`, `?? PrimaryElement`). If that element equals the other link's, the unique index refuses the save at `SourceEventSyncJob.cs:1130`. The missing test: two events on one element, then move the start of one onto the other.

**Notes for the code**
- The move must work in either order: the first mapping may run before or after the sibling. In both cases the link is transferred, not dropped, and its attribute values are refreshed for the new mapping.
- Identifiers follow the link when it is transferred. When a row is really removed, they go with the link.
- One read of identifiers per mapping per run and one bulk write for changes only, so the number of commands does not grow with the data.
- "From the row": only for row keys `EF-<identifier>` that are not hashed (`Ecr.Application/Ports/ICellPatcher.cs:182-205`).
- Whether an old identifier is the source's own or a business number is not stored today. The fill uses the mapping's present setting, which cannot have changed while links existed, and marks the line "filled from existing data".
- Order: failing tests for 2 and 3, then step 1, then the migration in its turn, then the search by earlier identifiers.

**Note on AC-2 (coordinator, 25.12.2026)**
- The card's original case, one event read by two different reading windows, is already right in today's code: it gives one record. The guard for it is in commit `d12b5b3f9` of `lane/pc2-source-event-identifier`; it has not been run yet.
- New AC-2: a second AF event identifier with the same key must not take the record silently. The record stays, and the person sees which two events share the key.
- New AC-2 comes together with the table step, after RF01 and TS01.
