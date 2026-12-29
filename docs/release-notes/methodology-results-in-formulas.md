# A template formula no longer takes a methodology's result for zero

The result of a methodology is shown in the grid, but it is not stored in the cell. A template formula takes stored cells. So a sum over a column that a methodology fills gave 0, and nobody was told.

Such a formula is now refused when it is saved, in the editor, at import and at publication. The text names the column and says to do that calculation in the methodology. The same holds for a condition that names such a column, for a month of a calculated row, for a relation between tables that sums, and for `DOCVALUE` over month columns that a methodology fills.

## A methodology no longer takes the document header without a word

A methodology does not get the header of the document: `header.X` in a script and `HDR.X` in a formula gave an error in every row. Such a version is now refused at publication, and a script says so when it is saved. The text names the way that works: a column of the template with the formula `HDR.X`, which the methodology reads. The editor no longer offers the header.

## A rule over a methodology's result is computed

A validation rule over a column that a methodology fills said "did not return a logical answer" in every row. Now "Validate" and the submission give the rule the number that the grid shows, and so does a comparison of two tables. A row without a number gives a warning, which the person confirms. **A rule of the kind "error" over such a column, silent before in effect, now stops the submission when its number breaks it**: look through such rules before the update.

**After the update.** Published versions stay as they are, and documents keep their numbers. A copy of a version with such a formula opens for edits, but it is not published until the formula is changed. No migration, no new right, no setting.
