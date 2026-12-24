# Report data sets: rows by month

**What is new.** In a data set, "Rows by month" can now split every column that belongs to a month, not only columns with codes like
`Volume_M01`. The form offers such values as new columns at the end of the list, and as soon as a data set takes one, it has a row for each month.
Reports and data sets that exist do not change: the same columns, the same rows, the same numbers.

The name of a new column is the first that fits: the name the template links the month columns to (the first by alphabet, if there are two); the
code of the table, if one header group has each month once or the table has one column a month; otherwise the code of the column of the first
month, for columns that stand in the same place of the header groups of their months. The check of a data set names month columns that fit no
rule, and second names.

**Wide views.** A calculated column of another month shows the number of its own month also when a binding of the table has a condition.

**Database.** Scripts `05-rpt-views.sql` and `17-rpt-datasets.sql`; no migration. Beside `rpt.v_*_m` there is a second view `rpt.v_*_mm` for the
tables this concerns; data sets choose it by themselves. The views are built again in the background after the
update. No new rights: the new functions are read with `db_datareader`.
