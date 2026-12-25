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

**Database.** Scripts `05-rpt-views.sql` and `17-rpt-datasets.sql`; no migration. The views are built again in the background after the update.

**Building the views.** The background job of one template has 30 minutes instead of 5, does not build again what is current, and is repeated later
when another run has the template (before, the run over all templates ended well without it). A missing or changed view for "Rows by month" is
built again by itself. While another run builds the views, the health check says so and stays green; it turns yellow when the repeats have ended
(after 30 minutes, `Jobs:Recalculation:MaxDeferralMinutes`).
