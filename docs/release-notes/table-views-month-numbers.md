# Report table views: the number of a month is the one the document shows

**What was wrong.** In a year table a table view could differ from the document. A number was missing when a calculation has a condition on a value
that stands on the sheet of another month and its result is not also stored in the cell; "Rows by month" and the data sets missed it too. In the
row of one month the column of another month could show another number, when a calculation has a condition or when the template has versions of
another layout.

**Now.** The table views, "Rows by month" and the data sets over them show the number the document shows, in the row of every month.

**Numbers that change**, also in reports of approved months, because they were wrong there; the documents do not change:
- a calculated column with a condition;
- a year table whose template has versions of another layout (months in rows, a sheet for each month): each row follows the layout of its version;
- an entered month column that a formula writes into, and a column that is entered in one version and calculated in another.

In the row of one month, the column of another month can change in three ways:
- it was empty, now it shows the number stored for that month;
- it showed a number although nothing is stored for that month, now it is empty;
- it showed another month's number, now it shows its own.

A column that belongs to the whole year, a value chosen from a list for example, now stands in the row of every month and not only in the first,
as in every other year table. ⚠ A report that adds such a column over the rows of all months gets twelve times the number now: take "Rows by month"
or one row a year for a sum. This concerns only year tables whose template has versions of another layout.

**Very wide tables.** A view with so many calculated columns that the server refused to read all of them (error 8618) can now be read whole. The
view then reads its numbers in blocks; the names, the order and the types of the columns do not change. The generator decides by the calculated
width of a row, never by the name of a table. Reading a very wide view takes more processor time than before, and so does the first reading after the server has
restarted or the views were built again. ⚠ Beside the widest views stands one more, with `_b` at the end of its name. Only the data sets
read it: its numbers are packed, the names of its columns can change. Do not use it in a report; take the view without `_b`.

**Database.** Scripts `05-rpt-views.sql` and `17-rpt-datasets.sql`; no migration. The views are built again in the background after the update.

**Building the views.** The background job of one template has 30 minutes instead of 5, does not build again what is current, and is repeated later
when another run has the template (before, the run over all templates ended well without it). A missing or changed view for "Rows by month" is
built again by itself. While another run builds the views, the health check says so and stays green; it turns yellow when the repeats have ended
(after 30 minutes, `Jobs:Recalculation:MaxDeferralMinutes`).
