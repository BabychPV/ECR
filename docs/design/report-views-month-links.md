# Proposal: "month is a row" report views follow the links of month columns

Nothing here is built. Red tests: `ReportViewMonthLinkTests`, `ReportDatasetMonthFamilyCoverageTests` (linked names).

1. Today `rpt.usp_GenerateMonthView` puts month columns into one column only when the code ends with `_Mmm` of the column's own month. `JanVolume` or `Quantity_M02` holding January stays a column of its own, also when the template links it to `Volume`.
2. Names of columns in existing views never change and none disappears. Reports and datasets read them by name.
3. A column with the usual code goes into the column named in its code, as today, whatever its link says: `Quantity_M01` linked to `Volume` stays in `Quantity`.
4. Any other month column with exactly one linked name additionally gives its value in the row of its month under that name (`Volume`). Its own column stays as it is.
5. A month column linked to several names keeps only its own code. Choosing one name would be a guess, and giving the value under each name would double it in a sum over the names.
6. If the name already has a column for that month by code, the column by code stays and the linked one is not added.
7. The present rules stay: one type per name, a month once, the suffix `_M` when the name is taken by another column of the view.
8. The generator passes the linked name with each column (`@Codes`, new field); one query for the links per table. Without links the text of the views is the same, so nothing is rebuilt.
9. `TemplateTableColumn.MonthFamily` (dataset warnings) changes in the same commit, because it must say what the view gives.
10. To decide: whether the own column of point 4 may be left out in views that are generated for the first time.
