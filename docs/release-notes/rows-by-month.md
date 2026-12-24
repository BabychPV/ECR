# Report data sets: rows by month

**Rows by month follow the month of the column, not its code.** Until now only columns with codes like `Volume_M01` were split by month. Now
every month column is. The name of the value is the first that fits:

1. the usual code `<Code>_Mmm`: `<Code>`, as before;
2. the name the template links the column to (the first by alphabet, if there are two);
3. one header group with each month once, or one column a month in the table: the code of the table;
4. the same place in the header group of its month: the code of the column of the first month.

**Nothing that exists is renamed.** The views `rpt.v_*_m` keep all their columns in their order; a newly found value is added after them. For such
a table the view now has rows of months 1-12 beside the row of month 0, so a report that counts rows of it sees more of them; sums of the
columns it already used do not change. The check of a data set names month columns that fit no rule, and second names.

**A year table with its months in rows counts once.** The wide views still show its rows in every month. A data set gives one row a year in the
form "Table rows", and one row in the month of the row in "Rows by month" (month 0 for a total). A row has the approval status of its month.

**Wide views.** A calculated column of another month shows the number of its own month also when a binding of the table has a condition.

**Database.** Scripts `05-rpt-views.sql` and `17-rpt-datasets.sql`; no migration. The views are built again in the background after the
update. No new rights: the new functions are read with `db_datareader`.
