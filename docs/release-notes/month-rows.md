# Months in rows of a year table

**What was wrong.** A year sheet may hold a table with its twelve months in rows. Every month of the document kept a copy of its own of the
whole table: a value typed while October was open was missing in November, an approved month did not lock its rows in the other months, and an
approved number could change after an edit of another month.

**Now.** Such a table is kept once for the year. A value is the same in whichever month it is opened. The month of its row decides whether a cell
may change: an approved January locks the rows of January only. A calculation never writes a row of an approved month, and the rows after it
calculate with the approved number.

**After the update.** The first start gives the rows their months, before anyone can work, and only where the table proves them: twelve blocks
of the same size, each named by a month. A table stays a separate copy in every month where the change could lose or alter something: a value was
typed into another month than the first one, any month, open or approved, shows other numbers than the first one, a month is in the archive, a
methodology gives results in the table, a formula of a cell in a column people type into allows a manual number, or its documents are in use. The log of the application names every such table and the reason, and the
next update tries again. An update compares one table for at most 15 seconds and
spends at most 5 seconds more on all of them; the tables it does not come to stay as they were until the next update. With many documents (about
half a second each when a table has 80,000 cells in all months of one) raise `Jobs:RowMonths:CompareSeconds` for that update: the application
answers only afterwards. The
nightly consistency check names every table that is left, with the reason and what to do.

**In the template editor** a row has the field *Month*, for tables of the layout *Separate instance per period*. A published version is not changed;
a wrong month is corrected in a new version.

**Database.** Migration `MR02RowDefMonthNumber`: column `cfg.RowDef.MonthNumber`. No new rights for the service account.

**Going back to the previous build** (migration `MR02RowDefMonthNumber` down):

- The months of the rows are kept in `cfg.KeptRowMonth`, and the next update puts them back. Values entered meanwhile are not lost: these tables
  stay one table of the year in the previous build too.
- After the migration down, run `05-rpt-views.sql` of the previous build. The view procedures of this build read `cfg.RowDef.MonthNumber` and fail
  without it, for example when a template is published.
- Do not start recalculations while the previous build runs: it does not know the months of the rows, so it can change rows of an approved month.
