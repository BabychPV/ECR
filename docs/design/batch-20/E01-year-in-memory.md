# E01: calculating a whole year in memory

For a decision by the owner. 25.12. Nothing described here is in the product. It is a plan.

**In short.** Today a large document takes 15-20 seconds to calculate for a year, because the program asks the database again for every month. The proposal: read the year once, calculate it in memory, then save it. We expect about 3 seconds. The part we have **not measured is the saving**, and it decides whether this is worth building.

## What changes for a person

- Pressing "Recalculate" for a year on a large document: about 3 seconds instead of 15-20 (expected).
- The numbers must be the same as today. That is the condition for switching it on.
- Approved months keep their numbers, as today. Submitted months are recalculated and marked, as today.
- Each month still changes as a whole: nobody sees a month that is half old and half new.
- If somebody types a value while the year is being calculated, that value is not lost. The months it affects are calculated again, so this press takes longer.
- No new screens or buttons.

## What we know and what we only expect

| | Today | In memory | How sure |
|---|---|---|---|
| Large document, reading and calculating | 15-20 s, saving included | 2.3-3.0 s, **without saving** | Measured on a copy, quiet computer |
| 50 documents | 375 s | 28-42 s, **without saving** | Measured in the same trial |
| Saving one large year | included above | 0.3-0.6 s | **An estimate only** |
| Large document, everything | 15-20 s | about 2.6-3.6 s | Expected: the two lines added up |
| Saving while others type, or with 4 and 8 documents at once | - | unknown | **Not measured** |
| Memory of the whole program | not recorded | 0.6-1.1 GB with 2-10 documents in work | Early trial, busy computer |

Three things to know before deciding:

1. **The measuring tools and a new test are written but have never run.** They are in commit `73b1239c4`, which has not even been built. No number in this paper comes from them.
2. **The goal of 1 second is not reached by this plan.** Reading and calculating alone take more than 2 seconds. The upper limit of 3 seconds is possible, but not certain.
3. **In the early trial about 10 results of 1,750 differed** from the stored ones in most documents. The cause is not recorded. Until each difference is explained, nothing is switched on.

## The steps

Each step is useful or harmless by itself, and we can stop after any of them.

| Step | What it gives | What it costs | How it is switched off |
|---|---|---|---|
| **0. Measure the saving** on invented data | The missing number. Above 1 second for a large document we stop and come back to you | A computer with nothing else running. No change to the product | Nothing to switch off |
| **1. Calculate twice and compare.** Today's way still makes every number; the new way runs after it and only writes differences to a log | Proof on real documents that the numbers are the same | The largest piece of work. Where it is on, a calculation takes longer (about 2-3 s for a large year) and uses more memory. So: first on a copy, then for chosen projects | Setting to `Off` |
| **2. Use it for the year button**, first in one project | The shorter wait: about 3 s instead of 15-20 | Numbers now come from the new way. The main risk, which is why step 1 comes first | Remove the project from the list, or `Off` |
| **3. Use it for the night and for many documents** | A shorter night: 50 documents in about half a minute plus saving, instead of 6 minutes | Needs the memory limit below. More load on the database in a shorter time | Its own switch; the year button stays on |
| **4. Continue instead of starting again** when somebody types meanwhile | Busy documents gain too | Extra work, worth it only if step 0 shows that this happens often | Its own switch; without it today's way finishes the document |

**Switching off** needs no change to the data, because both ways save the same things in the same places. A calculation already running finishes the way it started; the next one uses the old way. That this works without a restart is a requirement of step 1 and will be proven by a test there.

**If the new way meets something it does not know**, it steps aside and today's way calculates the document. A person gets the number later, not an error.

## The memory limit

- One setting says how many values all years in work may hold together. Proposed start: **600,000 values**, about two large documents at once (a large one has about 95,000 cells and 190,000 results).
- A document that does not fit now waits. A document larger than the whole limit is calculated today's way.
- After saving, the year leaves memory. Nothing is kept between presses.
- 600,000 is a proposal, not a measured value. Step 0 gives the memory per large document, and the number is set from that. Step 1 must also show that memory does not grow over 20 calculations in a row.

## The default

**`Off`**, for every installation, also after an update. Switching on is a separate decision each time: first `Compare`, then one project, then the rest.

## The one decision needed

**Do we build step 1, if step 0 shows that saving a large year takes at most 1 second?**

You agreed to the work in general on 23.12; this is about how far we go before asking you again.

| Choice | What it means |
|---|---|
| **A. Yes, up to step 1 (recommended)** | We measure, then build the comparison. No number in the product comes from the new way. You decide again before step 2, with the list of differences in front of you |
| B. Yes, straight to step 2 | People get the shorter wait sooner, without your second look. Not recommended while the differences are unexplained |
| C. Only measure | Cheapest. The year button stays at 15-20 seconds, and we look for smaller gains in today's way |

If you say nothing, we do C: step 0 only, and come back with the number.

<div style="page-break-before: always"></div>

# Technical annex (not needed for the decision)

Everything here is from reading the code at `5ea053580`, except where it says measured.

**How step 1 is built.** The engine only reads and calculates. It hands its result to the parts that exist: the deferred formula writes and the rows of a `Running` run. The switch of a month in `RecalculationJob` stays as it is, with its roughly ten checks (approvals, marks, "numbers unchanged", readers in other months, dependent documents). A second writer would have to repeat all of them.
*Consequence:* step 0 measures a writer of its own, a close stand-in. The time of the existing switch must be measured again in step 1.

**Settings.** Proposed names; none exists yet.

| Setting | Values | Default |
|---|---|---|
| `Jobs:Recalculation:YearEngine:Mode` | `Off`, `Compare`, `On` | `Off` |
| `...:Projects` | list; empty = none | empty |
| `...:Night` (step 3) | true, false | false |
| `...:Continue` (step 4) | true, false | false |
| `...:MaxLoadedValues` | cells plus results | 600,000, to be set by measurement |

The mode is read once, at the start of a job. Memory is taken before the document lock, never while holding it.

**What must be right in step 1**

- *No lost edit.* The boundary "what was typed before we read" comes from `CellChangeWatermarks.CommittedAsync`, not from the highest journal number. If it is not obtained, today's way runs.
- *Inputs the cell journal does not show:* added and deleted rows, registries, bindings, methodology versions, source documents. They are compared again at the switch.
- *Approvals of the whole year* are known before January is calculated, because an approved month can hold a number of the year.
- *What a run has read* is recorded where the calculation asks, not where the database is asked; otherwise the second month records nothing.
- *Both queue modes* are tested.

**Open question about today's way.** When a script result reads another month, and that one reads a third, one press may not be enough today. Suspicion from reading; three tests are written (`73b1239c4`), not built, not run. If it is true, the new way gives the right number after one press and `Compare` shows a difference that is not its fault. Such a difference counts as explained only if a second press of today's way gives the same number.

**Where the numbers come from.** 15-20 s, 2.3-3.0 s, 375 s and 28-42 s: the coordinator's design of 23.12, sections 9 and 11; I did not repeat them. 0.6-1.1 GB is the highest working set in the logs of `lane/exp-write-2312`; the processor was 98-100 % busy. "10 of 1,750" is from the same logs (20 of 3,498 results for 2 documents; in the mixed set 2 of 4 documents had no difference). The "write" in those logs went to a temporary table and was rolled back, so it says nothing about real saving.
