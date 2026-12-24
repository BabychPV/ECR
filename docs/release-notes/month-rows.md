# Months in rows of a year table

**What was wrong.** A year sheet may hold a table with its twelve months in rows. Every month of the document kept a copy of its own of the
whole table: a value typed while October was open was missing in November, an approved month did not lock its rows in the other months, and an
approved number could change after an edit of another month.

**Now.** Such a table is kept once for the year. A value is the same in whichever month it is opened. The month of its row decides whether a cell
may change: an approved January locks the rows of January only. A calculation never writes a row of an approved month, and the rows after it
calculate with the approved number.

**After the update.** The first start gives the rows their months, before anyone can work, and only where the table proves them: twelve blocks
of the same size, each named by a month. A table stays a separate copy in every month where the change could lose or alter something: a value was
typed into another month than the first one, a submitted or approved month shows other numbers than the first one, a month is in the archive, a
methodology gives results in the table, or its documents are in use. The log of the application names every such table and the reason, and the
next update tries again. An update spends at most 20 seconds on it; the tables it does not come to stay as they were until the next update. The
nightly consistency check names them too.

**In the template editor** a row has the field *Month*, for tables of the layout *Separate instance per period*. A published version is not changed;
a wrong month is corrected in a new version.

**Database.** Migration `MR02RowDefMonthNumber`: column `cfg.RowDef.MonthNumber`. No new rights for the service account.
