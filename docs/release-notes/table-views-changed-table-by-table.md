# Report views are replaced table by table

- When a template is published or the application is updated, the views of its tables (`rpt.v_<template>_<sheet>_<table>` and those beside them) are now replaced one table at a time. Before, a report had to wait until the views of the whole template were replaced; now it waits for one table at most.
- For a short time a report that reads several tables can meet new views of one table and old views of another. Both read the current data.
- If a long report holds a table, only that table keeps its old views. The job repeats by itself and makes only what is missing. The health page and the job name the tables that wait.
- A table whose views cannot be made is named with the error number and what to do. The other tables get their new views.
- One exception: when a project gets another set of renamed columns, the views of the whole template are still replaced together, so that a renamed column is never empty in between.

For the database administrator: no new rights are needed. `EXEC rpt.usp_GenerateStableViews` works as before. A run that is cancelled or reaches its time limit holds nobody up: the tables it finished stay new, and the next run goes on. If two runs meet on one template, the later one goes on and the earlier one ends with error 50423.
