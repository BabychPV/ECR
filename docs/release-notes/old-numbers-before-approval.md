# Old numbers are not submitted or approved unseen

**Submission.** A sheet that uses an old number of another sheet or of another month is not submitted. The refusal names the months to recalculate and who can do it. Recalculating the sheet's own month alone does not help then. A number that is missing because a calculation of formulas was cut off counts as old too.

**After a recalculation of one sheet** the sheets that read it may still hold numbers from before it. If a registry changed in between, their submission is refused until the whole document is recalculated. In a month with an approved sheet this can come back after the next recalculation of one sheet, although nothing changed again: recalculate the whole document, not the single sheet. The other way round: if a month was never calculated as a whole, only by edits, and its first calculation after a changed registry is one of a single sheet, the submission does not notice yet that other sheets are old. The same holds when the sheet that was calculated anew has been approved since: a sheet between it and yours may still hold an old number. After a change of a registry recalculate the whole document before you submit.

**A document of a year:** a number of the whole year is kept in the first month. Since batch 21 the submission of another month that shows it is refused too if it was not calculated after a change; the refusal names the first month. Recalculate the document, then submit. Before batch 21 the submission of another month did not notice that.

**Approval.** If the numbers of a submitted sheet are out of date, the approval asks first and lists what changed after the calculation. "Approve the old numbers" records in the history that it was done knowingly. For new numbers press "Return for edits": the sheet is calculated and submitted again. If something changes while the question is open, nothing is approved and the list is shown again.

**While the formulas of the last edit are calculated,** Submit and Approve wait and say why. It takes seconds; if other months are still being recalculated, usually up to a minute.

**Two people who submit different months of one sheet at the same moment** may wait for each other, 3 seconds at most. Then one of them gets the refusal that names the busy month; nothing was lost, try again in a moment.

**If another sheet or another month of the document is submitted, approved or returned for edits** while yours is being submitted or approved, the action may be refused: its numbers were calculated before that. Nothing was saved; repeat the action.

**After an approved sheet is returned for edits,** its month is shown as out of date until its recalculation has ended. The recalculation starts by itself.

**An opened month that could not be recalculated** holds the submission and the approval of that document only. The refusal names the months and says when the system tries again; a person with the right to recalculate can do it at once.

**After the update** some sheets may ask for a recalculation although nobody changed them today: their numbers were old before, and nothing said so. No number changes by itself, and an approved month keeps its numbers.

**A change that is saved while a month is being approved** marks the approved month as out of date: its number was calculated before the change. What the mark says and what to do: return the sheet for edits, it is calculated again. Months approved before the update don't notice such a change.

**A month that was approved and calculated again before the update** keeps the number it had then, and no list names such months: nothing was recorded that could tell them apart. If you doubt a number of such a month, return its sheet for edits, let it calculate and approve it again.

**A row added after a sheet was approved** is not part of that approved month. Another sheet that reads it no longer counts the row in a number of that month; the number can change with the next recalculation. A number of the whole year still counts it, because the page of the year shows the row. When the approved sheet is returned for edits, the row belongs to the month again, and approved sheets that read it are marked as out of date, also in the first month of the year.

For the administrator: no new rights, nothing to set. For a program that approves through the API: such an approval is answered with 409 `ECR-DOC-0409` until it is repeated with `confirmedOutOfDate` = `outOfDate.hash` of the same answer.
