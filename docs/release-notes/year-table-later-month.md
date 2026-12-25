# Report table views: a year table shows a later month only where the page does

**What was wrong.** A year table without month columns and without months in its rows has one set of values for the year, those of the first
month. The page shows them whatever month is opened. The table views could add a row of a later month when the database still held something
stored there earlier, for example a number of an earlier way of calculating.

**What changes.** Such a row is no longer in the views. Copies of a sheet and projects that are not kept by months have values of their own;
their rows stay. Tables with their months in rows do not change. A year table of the kind "one per period" that has month columns is now shown like any other year
table with month columns: in every month, each value from the month that owns it. No stored data is changed or deleted.

The long views (`rpt.v_DocumentCells`, `rpt.v_DocumentCellsByPermit`) keep a row for each stored cell, as before. A typed value of another
month of a year table now shows the value of the month that owns the cell, or nothing if that is empty. Until now only calculated ones did.

**What to do.** Nothing: the views are made again by themselves after the update. No new right in the database is needed.
