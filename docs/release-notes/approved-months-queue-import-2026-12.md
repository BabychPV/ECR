# Release note: approved months, recalculation, Excel import, calculation streams, issues in the document list (12.2026)

No migration and no new database rights. Going back to the previous build needs one step before it starts, see section 6. The examples below use invented data.

## 1. An approved month stays as it was approved

**What changed.** Nothing changes a value that an approved month shows until that month is returned to work: not a person, a data source, a
permit, or a move to another template version.

**In a year sheet** the values without a month (for example a comment or a name) belong to all twelve months. Once one month is approved,
they can no longer be changed or cleared, from any month. The message says: "Approved months show this value. Return those months for
editing, change the value and recalculate."

Example: January is approved, February is a draft. The unit name of the row "Boiler 1" is shared by the year, so it can't be edited while
February is open either. Return January to work first.

**Rows added after the approval** are free: their shared values can be entered, changed and cleared, and the row can be deleted, until
another month is approved.

**Rows.** A row isn't deleted while an approved month shows its shared values, also when that month is on another sheet that reads them.

**Data sources and permits.**
- A new value from a source isn't written into a submitted or approved month. The other months of the same collection are written. The
  collection events name the cell, the value and the months.
- A permit adds no rows to a submitted or approved month.
- Return the month to work, and the system asks for the held-back values and rows again. Nobody has to start it. If the month is closed, it
  has to be reopened first.
- Two mappings that write the same cell are named in the events, with the one that was used. Delete or switch off the extra one.

**For the administrator.** The nightly check has a new rule, "Approved month changed after its approval". It repairs nothing. If it reports a
sheet, compare the values with the approved ones; to correct them, return the month to work. After the update it can also report changes made
before it.

## 2. Recalculation shows whole months

**What changed.** A recalculated month appears all at once: its formulas and its calculated results together. While a year is being
recalculated, the finished months are new and the others still show their previous numbers. If a month fails, it and the months after it keep
the previous numbers. Before, new formulas could stand next to old results.

**The page says which numbers you see.** While a month is being recalculated, the words "previous results shown" stand next to the state of
the calculation, with the months they are about. If the new results are ready but the table still shows the old ones, press "Refresh".

**The job says what it left out.** If a month is closed or approved, the last message of the job names the document, the months, the reason
and the next step. Example: 'Document "Site A 2026", not recalculated because they are approved: 2026-01, 2026-02. These months keep their
previous numbers. To recalculate them, reopen their sheets for edits, then recalculate the document.'

**Less waiting.** When many documents are recalculated together, a month is no longer calculated twice. A press of the button and the
recalculation after somebody's edit still go before the system's own work.

**For the administrator.** Three new settings. The defaults are right for most installations, nothing has to be set:

| Setting | Default | Meaning |
|---|---|---|
| `Jobs:Recalculation:YieldToSystemAfterMs` | 30000 | how long a waiting system job lets a running recalculation go on before it takes the turn; 0 means never |
| `Jobs:Recalculation:YieldToStartedAfterMs` | 600000 | the same for a system recalculation that has already started; 0 means never |
| `Recalculation:PendingFormulaMaxCells` | 1000000 | how many calculated cells one step may hold in memory. Above it the step isn't written, its previous numbers stay, and the message names this setting |

## 3. Excel import and cells divided between permits

**What changed.** When a permit changes in the middle of a month, a cell can hold one part per permit. An import used to replace the parts
with the number from the file, and only the journal showed it. Now such cells keep their parts, and the rest of the file is written.

**What you see.**
1. Before "Apply": how many cells won't be written, with their parts and the value in the file.
2. A cell that is empty in the file deletes the parts only if you mark "Clear the cell and delete these parts".
3. One number over several permits is never written, because it doesn't say which permit it belongs to.
4. After the import, the same cells are listed. Open one to enter a part for each permit.
5. If somebody changed the parts after your preview, nothing is written. Open the file in the import again.

Example: the cell holds 5.5 for permit P-1 and 6.5 for permit P-2, and the file has 14. The cell keeps 5.5 and 6.5. Open the split window
and enter the new parts.

A month that two permits share but nobody has divided yet is listed in the same way. Before, one such cell refused the whole file.

If you may not see the permits of a table, you learn only that the cell is divided and whom to ask.

## 4. Publishing a methodology

- **Two outputs in one column.** A publication refuses to bind a second output of the same methodology to a column that already takes one, and
  names the column and both outputs. Rename the output or switch off the extra binding. Before, both were kept and one of them won without a
  word. Columns that already had two outputs can still be published; nothing is removed.
- **Methodologies with thousands of bindings** can be published again. Before, more than 5,000 bindings ended in a server error.

## 5. Calculation streams

**Months outside the projects.** A stream now calculates only the months of its linked projects. A month outside them is named "Months outside
projects". To calculate it, link a project whose dates cover it. A stream without any linked project works as before.

**Out of date numbers say so.** A month is marked "Out of date" or "Last run failed" when the numbers shown come from an earlier calculation.
It can't be approved until it is recalculated or, for a month outside the projects, until a project is linked.

**Rejected rows have a reason.** "Rejected rows" lists the source rows without a result and why, for example: 'No data in the source document
"Fuel composition" for 2026-03. Fill it in and recalculate the month.'

**For report authors.** One new column at the end; no existing column changes its name, type or order.

| Object | New last column |
|---|---|
| `rpt.v_FlaringResults`, `rpt.v_CalcSubjectIssue` | `OutdatedReason` |
| views of a stream, `rpt.cs_<code>` | `_OutdatedReason` |
| report datasets with a stream among their sources | `_OutdatedReason` |

It is empty when the numbers are up to date. Otherwise it is `OutsideProjects` or `LastRunFailed`. A report that must show only current
numbers should filter on it. `rpt.v_CalcSubjectIssue` also has two new kinds of rows about a whole month, `RunFailed` and
`MonthOutsideProjects`; they have no row key.

**For the administrator.** The nightly check has a second new rule, "Calculated numbers are older than the last failed run". Fix the cause and
recalculate the period.

## 6. Issues in the document list

**What changed.** The column "Issues" now shows a number for a year document too, the sum of its months. Before, it showed "—".

- **Warnings count as issues**, also in the month view and in the counter "With issues". Before, only errors did, so the numbers can grow
  although nothing in the documents has changed. The hint shows both: "Errors: 3, warnings: 45".
- **"48+"** means that there can be more: notes about the source document are not in this number. Open the document to see them.
- **"—"** says why: the document has not been checked yet, or a part of it is not open to you.

**For the administrator: going back to the previous build.** A check saved by the new build carries its counts in front of the findings
(`wf.ValidationResult.MessagesJson` starts with `[{"IssueCounts":`). The previous build doesn't know them and would take them for two findings
without a rule. So, if you go back: stop the services, take the first two elements of the array off in these rows, and only then start the
previous build:

```sql
SET XACT_ABORT ON;
BEGIN TRANSACTION;
UPDATE v
   SET MessagesJson = N'[' + ISNULL((SELECT STRING_AGG(CAST(j.value AS nvarchar(max)), N',') WITHIN GROUP (ORDER BY CAST(j.[key] AS int))
                                       FROM OPENJSON(v.MessagesJson) AS j WHERE CAST(j.[key] AS int) >= 2), N'') + N']'
  FROM wf.ValidationResult AS v
 WHERE LEFT(v.MessagesJson, 16) = N'[{"IssueCounts":';
COMMIT;
```

The step of the note `methodology-substance-registry-use.md` is needed at the same moment. The findings, their numbers and the times of the checks stay. Checks without the counts are not touched, so the script can run twice. The new
build reads both forms.

## 7. After the update: reload the page

Tabs that were open during the update, or while going back to the previous build, need a reload. Pasting and "go to cell" now load their part
of the page when they are used, and an old tab doesn't find it any more. It then says "Nothing was pasted" and asks for a reload; no data is
lost, paste again afterwards.
