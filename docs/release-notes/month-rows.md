# Months in rows of a year table

**What was wrong.** A year sheet may hold a table with its twelve months in rows. Every month of the document kept a copy of its own of the
whole table: a value typed while October was open was missing in November, an approved month did not lock its rows in the other months, and an
approved number could change after an edit of another month.

**Now.** Such a table is kept once for the year. A value is the same in whichever month it is opened. The month of its row decides whether a cell
may change: an approved January locks the rows of January only. A calculation never writes a row of an approved month, and the rows after it
calculate with the approved number.

**After the update.** One background job (*Record the months of rows in year tables*) gives the rows their months, only where the table proves
them: twelve blocks of the same size, each named by a month. Its log names every table it left alone and why. A table with a value typed into
another month than the first one is not changed, or that value would not be seen any more; it is named in the log as an error.

**In the template editor** a row has the field *Month*, for tables of the layout *Separate instance per period*. A published version is not changed;
a wrong month is corrected in a new version.

**Database.** Migration `MR02RowDefMonthNumber`: column `cfg.RowDef.MonthNumber`. No new rights for the service account.
