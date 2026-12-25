# Report data sets: rows by month

**What is new.** In a data set, "Rows by month" can now split every column that belongs to a month, not only columns with codes like
`Volume_M01`. The form offers such values as new columns at the end of the list, and as soon as a data set takes one, it has a row for each month.
Reports and data sets that exist keep their columns and their names, also when a later template version names the months otherwise: a new version
only adds names. Their numbers change only where they were wrong, see below.

The name of a new column is the first that fits: the name the template links the month columns to (the first by alphabet, if there are two); the
code of the table, if one header group has each month once or the table has one column a month; otherwise the code of the column of the first
month, for columns that stand in the same place of the header groups of their months. The check of a data set names month columns that fit no
rule, and second names.

**Numbers that change.** "Rows by month" and the data sets over it now give each month once, with the values of its own sheet. The table views (one row
for each month of the document) keep their numbers. It is another number than before in these cases:
- "Rows by month" for a document of a year version, when a newer version of the table has another layout (months in rows, a sheet for each
  month): a month came once for every opened month, so a sum was too large. Now it comes once.
- "Rows by month" of monthly versions, also where a template has no others: a month has only the values of its own sheet, not those that stand
  in its column on the sheet of another month. The empty rows a month had from other sheets go too, so a count of rows is smaller. Its number is the same before and after the approval. The table
  views still show such a value, in the row of the month whose sheet it stands on.
- "Rows by month" for a document of a monthly version, when the table later became a year table: the columns without a month (rows with `_Month`
  0) are there for every month, as in templates that have only monthly versions.

**Known, corrected in a later version.** In a year table a report can differ from the document, as before this update. The document itself shows the
right number. Only calculated columns and tables with template versions of different layouts are concerned:
- A number can be missing: when a calculation has a condition on a value that stands on the sheet of another month (September is calculated only if
  March has a certain value), and the result is not also stored in the cell. It is missing in the table views, in "Rows by month" and in the data
  sets over them, in the row of its own month too.
- A table view can show another number, or none, in the column of one month when you look at it in the row of another month: when the
  calculation has a condition, or when the template has versions of another layout. Take the number of a month from the row of that month.

**Database.** Scripts `05-rpt-views.sql` and `17-rpt-datasets.sql`; no migration. Beside `rpt.v_*_m` there is a second view `rpt.v_*_mm` for the
tables this concerns; data sets choose it by themselves. The views are built again in the background after the
update. No new rights: the new functions are read with `db_datareader`.
