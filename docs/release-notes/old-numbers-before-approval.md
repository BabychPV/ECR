# Old numbers are not submitted or approved unseen

**Submission.** A sheet that uses an old number of another sheet or of another month is not submitted. The refusal names the months to recalculate and who can do it. Recalculating the sheet's own month alone does not help then. A number that is missing because a calculation of formulas was cut off counts as old too.

**Approval.** If the numbers of a submitted sheet are out of date, the approval asks first and lists what changed after the calculation. "Approve the old numbers" records in the history that it was done knowingly. For new numbers press "Return for edits": the sheet is calculated and submitted again. If something changes while the question is open, nothing is approved and the list is shown again.

**While the formulas of the last edit are calculated,** Submit and Approve wait and say why. It takes seconds; if other months are still being recalculated, usually up to a minute.

**Two people who submit different months of one sheet at the same moment** may wait for each other, 3 seconds at most. Then one of them gets the refusal that names the busy month; nothing was lost, try again in a moment.

**An opened month that could not be recalculated** holds the submission and the approval of that document only. The refusal names the months and says when the system tries again; a person with the right to recalculate can do it at once.

**After the update** some sheets may ask for a recalculation although nobody changed them today: their numbers were old before, and nothing said so. No number changes by itself, and an approved month keeps its numbers.

For the administrator: no new rights, nothing to set. For a program that approves through the API: such an approval is answered with 409 `ECR-DOC-0409` until it is repeated with `confirmedOutOfDate` = `outOfDate.hash` of the same answer.
