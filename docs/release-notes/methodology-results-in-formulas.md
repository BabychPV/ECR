# A template formula no longer takes a methodology's result for zero

The result of a methodology is shown in the grid, but it is not stored in the cell. A template formula takes stored cells. So a sum over a column that a methodology fills gave 0, and nobody was told.

Such a formula is now refused when it is saved, in the editor, at import and at publication. The text names the column and says to do that calculation in the methodology. The same holds for a condition that names such a column, for a month of a calculated row, for a relation between tables that sums, and for `DOCVALUE` over month columns that a methodology fills.

**After the update.** Published versions stay as they are, and documents keep their numbers. A copy of a version with such a formula opens for edits, but it is not published until the formula is changed. No migration, no new right, no setting.
