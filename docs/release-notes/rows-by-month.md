# Report data sets: rows by month

**What is new.** In a data set, "Rows by month" can now split every column that belongs to a month, not only columns with codes like
`Volume_M01`. The form offers such values as new columns at the end of the list, and as soon as a data set takes one, it has a row for each month.
Reports and data sets that exist keep their columns and their names, also when a later template version names the months otherwise: a new version
only adds names. Their numbers change only where they were wrong, see below.

The name of a new column is the first that fits: the name the template links the month columns to (the first by alphabet, if there are two); the
code of the table, if one header group has each month once or the table has one column a month; otherwise the code of the column of the first
month, for columns that stand in the same place of the header groups of their months. The check of a data set names month columns that fit no
rule, and second names.

**A year table with its months in rows counts once in a data set.** The wide views and `rpt.v_*_m` still show its rows in every month. A data set
gives one row a year in the form "Table rows", and one row in the month of the row in "Rows by month" (month 0 for a total). A row has the
approval status of its month. This does change a data set over such a table: its sums were too high before.

**Numbers that change.** The table views, "Rows by month" and the data sets over them now show the number the document shows. It is another
one than before in these cases:
- A calculated column of another month, when a binding of the table has a condition: it showed the number of the month of the row.
- A year table with an older or newer template version of another layout (months in rows, a sheet for each month): the year
  sheet showed old copies of other months. Each row now follows the layout of its own version.
- An entered month column that a formula writes into: it could show the number of another month.
- "Rows by month" for a document of a monthly version, when the table later became a year table: values that stood in the sheet of another month
  were left out, now they are there. So are the columns without a month from February on (rows with `_Month` 0): in a monthly version every
  month has its own, as in templates that have only monthly versions.
- "Rows by month" of monthly versions, also where a template has no others: an approved month has only the values of its own sheet, not
  those that stand in its column on the sheet of another month. Before, the total of an approved month moved with an edit or an approval of
  another sheet. The table views (not "Rows by month") still show such a value, in the row of the month whose sheet it stands on.

**Database.** Scripts `05-rpt-views.sql` and `17-rpt-datasets.sql`; no migration. Beside `rpt.v_*_m` there is a second view `rpt.v_*_mm` for the
tables this concerns; data sets choose it by themselves. The views are built again in the background after the
update. No new rights: the new functions are read with `db_datareader`.
