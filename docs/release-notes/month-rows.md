# Months in rows of a year table: prepared, not in use yet

A year sheet may hold a table with its twelve months in rows. Such a table works exactly as before: every month of the document keeps a copy of
its own. The change that keeps it once for the year comes with a later version.

**Nothing to do after the update.** No table is changed by the start, and no background job records months. In the template editor a row has no
field *Month* yet; a month in an imported template package is refused with a text that says so.

**Database.** Migration `MR02RowDefMonthNumber`: column `cfg.RowDef.MonthNumber`, empty in every row. No new rights for the service account.
