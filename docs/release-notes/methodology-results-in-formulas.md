# A template formula no longer takes a methodology's result for zero

The result of a methodology is shown in the grid, but it is not stored in the cell. A template formula takes stored cells. So a sum over a column that a methodology fills gave 0, and nobody was told.

Such a formula is now refused when it is saved, in the editor, at import and at publication. The text names the column and says to do that calculation in the methodology. The same holds for a condition that names such a column, for a month of a calculated row, for a relation between tables that sums, and for `DOCVALUE` over month columns that a methodology fills.

## A methodology no longer takes the document header without a word

A methodology does not get the header of the document: `header.X` in a script and `HDR.X` in a formula gave an error in every row. Such a version is now refused at publication, and a script says so when it is saved. The text names the way that works: a column of the template with the formula `HDR.X`, which the methodology reads. The editor no longer offers the header.

## A rule over a methodology's result is computed

A validation rule over a column that a methodology fills said "did not return a logical answer" in every row. Now "Validate" and the submission give the rule the number that the grid shows, and so does a comparison of two tables. A rule that gets no number, and so no answer, gives a warning, which the person confirms. A comparison leaves an empty side out: the other sheet may not be filled in yet, and it is compared again when that sheet is submitted. **A rule of the kind "error" over such a column, silent before in effect, now stops the submission when its number breaks it**: look through such rules before the update.

**A comparison between tables of two sheets** was shown by "Validate" only, so two sheets that contradict each other could be submitted without a word. Of the kind "error", it now stops the submission of either sheet, and the text names the table and the sheet of the other number. If a result that a rule or a comparison (of the kind "error" or "warning") reads is out of date, in another sheet or in another period of a year document, the submission asks for the recalculation first, also when the two numbers agree now. A warning does not hold a person who cannot see that sheet or start its recalculation. "Validate" and the list of what holds a submission say the same.

- **Documents whose sheets contradict each other today are stopped after the update** at the next submission of either sheet. "Validate" shows them before that.
- **The other sheet is approved already**: its number does not change any more. Correct the number in your own sheet, or ask a person with the right to reopen that sheet to do so and correct it there. The same holds for a sheet that you may not edit.

**After the update.** Published versions stay as they are, and documents keep their numbers. A copy of a version with such a formula opens for edits, but it is not published until the formula is changed. No migration, no new right, no setting.
