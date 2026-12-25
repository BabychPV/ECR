# E02: how fast a calculation starts

For a decision by the owner. 25.12. Goal: 95 % of the calculations start within 3 seconds. Nothing described here has been built.

**In short.** We have two numbers, 0.6 s and 7.1 s, from different situations. (7.1 s was seen twice, on 20.12 and on 24.12; this paper explains the one of 20.12, the one of 24.12 has no proven cause.) The likely reason for the 7.1 s: both places where calculations run were busy with whole years, and a new one had to wait until one of them finished its month. This fits every wait we have, but it **is not proven**. The 7.1 s is also from 20.12, and the program has changed since. We propose to measure again before changing anything.

## What a person waits for

A calculation needs a free **place**. A whole-year calculation keeps its place for many months, but at the end of each month it lets a waiting person go first. So a press starts at once if a place is free. If all are busy, it waits for the first month to end. After typing a value the program also waits 1.5 seconds on purpose, so that several values make one calculation.

## What was measured

| Situation | Start of a press | Time of one month |
|---|---|---|
| **20.12**, copy of real data, 2 places, both busy with whole years; 18 presses | Half within 2.8 s, **worst 7.1 s**; 10 of 18 within 3 s | 1.6-9.6 s in one document, 3.1-15.1 s in the other |
| The same day, one place free (older variant) | 0.4-1.0 s | the same documents |
| **23.12**, 50 documents at once; one run | Typical 1.3 s, worst 2.5 s | not recorded |
| **24.12**, 20 and 24 small invented documents, all 4 places busy; 27 presses in 3 runs | Half within about 0.1 s, 95 % within about 3 s, **longest 7.1 s**; the two waits over 3 s came from one run, within 4 s of each other, when everything was slow | about 0.5 s |
| **24.12**, 100 small invented documents, all 4 places busy; 34 presses in 1 run | Half within about 0.1 s, **95 % within 0.6 s**, longest 0.8 s | about 0.5 s |

- With 18 presses, "95 %" is simply the worst one. The 7.1 s is **one press**; the next was 5.4 s.
- One wait of **58.8 s** on 20.12, in a variant we did not choose, was never explained.
- None of these runs recorded what each press was waiting for. That is why the 7.1 s cannot be split today.

## What we only counted from the program

Read at version `868705884`. These are limits, not measurements.

| Part of the wait | Possible time | Where in the code |
|---|---|---|
| **All places busy:** the rest of the month that ends first | 0 to one whole month: up to 9.6 s on 20.12, up to 0.5 s on 24.12 | `RecalculationJob.cs:314`, `:4573` |
| A free worker in another program or on another machine looks for work once a second | 0-1 s; no wait inside the same program | `JobWorker.cs:391`, `DbBackgroundJobScheduler.cs:439` |
| The same document is already being calculated | Until its month ends. If the lock is still busy after that (rare): 1 s, then a new try after 5 s | `DbJobQueue.cs:215`, `RecalculationDocumentLock.cs:45`, `:53` |
| Tidying up after a calculation | Normally 0. Until 24.12 it kept the place; repaired since | `JobWorker.cs:727` |
| **After typing:** formulas first, then the wait on purpose | About 1 s (a note in the code), then 1.5 s | `JobWorker.cs:40`, `CalculationTrigger.cs:349` |
| **After typing, all places busy with years that people pressed** | Until one whole year ends, not one month: a pressed year stops only for another press | `DbJobQueue.cs:1836` |

- **Why 0.6 s:** the months were short. All 4 places were busy and none was kept free, so "keep one place free" (choice B) has no proof yet. The missing measurement is the wait on a copy of real data with long months.
- **What probably changed since 20.12:** a large year now takes 15-20 s, so about 1.5 s a month. If those are similar documents, the 7.1 s would be about 2-3 s today. This is arithmetic only.

## The choices

| Choice | What it gives | Price |
|---|---|---|
| **A. Measure again, change nothing (recommended)** | Tells us whether there is still a problem, and which part is the largest | One session on a computer with nothing else running. The tool is written but has never been built or run |
| **B. Keep one place free of whole years** | A press nearly always finds a place, also after typing | A small change. Whole years wait for each other: with 2 places the second starts when the first ends (1-2.5 minutes on 20.12). With 4 or more places this is hardly felt |
| C. More places | Fewer moments when all are busy, but no promise: enough long years fill them too | A setting. Up to 2 GB of memory for each worker, more load on the database. Above 5 it needs a second setting: no more than 5 calculations run at once (`QuartzJobTypeLimiter.cs:81`) |
| D. Stop in the middle of a month | Shortest wait of all | A large change; work already done is thrown away. Not recommended |
| E. A record of every start: who waited, how long, for whom | Makes nothing faster. Explains cases like the 58.8 s afterwards | One new small table, so a database change; at most 200,000 rows or 14 days. A little extra work for each start, not measured |

Calculating a year in memory (E01) would also help: the whole year would take about 3 s instead of a month up to 10 s. If E01 is built, B may not be needed.

**The default, if you say nothing:** A only. The program stays as it is.

## The one decision needed

**If the new measurement still shows more than 3 seconds while all places are busy with whole years, may we build B, knowing that whole years will then wait for each other?**

- **Yes (recommended):** we measure; we build B only if the goal is missed *and* the cause is confirmed.
- **No:** we measure and come back with the numbers.

E is separate. We suggest it only if the measurement again shows a wait that nobody can explain.

## The smallest measurement that settles it

On the current version, with invented data and an otherwise idle computer:

1. Two workers with one place each, both busy with whole years.
2. 20 small presses, one after another. Three runs, so 60 presses.
3. Everything twice: once with months of about 0.5 s, once with months of 5-10 s.

For each press the tool records how long the place was still calculating, how long it was tidying up, and how long it stood free. **If the wait grows with the length of the month and "still calculating" is nearly all of it, the cause is proven.** If not, B is the wrong repair and we do not build it.

It does not cover typing, running imports, or two real machines: both workers run on one computer.
