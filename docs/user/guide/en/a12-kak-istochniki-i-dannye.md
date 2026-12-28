<!-- audience: admin -->
# A12. How to: sources and data

Step-by-step recipes for the “Interfaces”, “Reports” and “Configure” groups: connections to PI and databases, collection entities and schedules, mapping, the pipeline, the dependency graph and report datasets. The screens are described in section [A4](a04-istochniki-i-dannye.md).

## A12.1. How to add a source connection

Goal: connect a PI System or an SQL database from which values will be collected.

**Who can:** the “System administrator” role or a role with the “Manage integration” permission (Integration.Manage).

1. Open “Sources” in the “Interfaces” group.
2. Click “New connection”.
3. In the dialog, fill in:
   - “Code” — a short unique code (Latin letters, digits and underscores; the first character is a letter; up to 64 characters). It cannot be changed after saving, for example `PI_MAIN`.
   - “Name” — the name shown in lists, for example “Main PI server”.
   - “Transport” — the way data is read. For PI AF choose “PI SQL Client (ODBC, RTQP)”.
   - “Endpoint” — the ODBC connection string. Do not put a user name or password into it: choose “User name and password” in the “Authentication” field.
   - “Secondary endpoint” — optional; it is used if the main address cannot be reached.
4. Save the connection.

![The “New connection” dialog with the “Code”, “Name”, “Transport”, “Endpoint” and “Secondary endpoint” fields](img/admin-howto/a12-connection-new-dialog.webp)

**Result:** the connection appears in the list on the left. For it to start collecting data, add entities (A12.2) and a schedule (A12.3).

**If it does not work:**
- The code cannot be saved. Start with a letter; use Latin letters, digits and underscores.
- The endpoint contains a password. Remove it and choose the authentication in the separate field.
- The connection does not respond. Open it, click “Test connection” (A12.4) and check the availability of the server from the ECR network.

## A12.2. How to add a collection entity

Goal: set which tag or table of the source is collected into which place.

**Who can:** the “System administrator” role or a role with the “Manage integration” permission.

1. Open “Sources” and choose the connection on the left. A connection used only for gas composition has no collection entities.
2. Click “Add collection entity”; for PI SQL Client — “Add PI data”.
3. Choose what to read and save it.

![The “Sources” screen: connections on the left, what is read on the right](img/admin-howto/a12-sources.webp)

**Result:** the entity appears in “What is read” and takes part in the next collection by schedule.

**If it does not work:**
- There are no entities yet. An empty list means collection is not set up yet: add an entity to a connection.
- The entity is not collected. Check the schedule (A12.3) and the state of the connection (A12.4).

## A12.3. How to set up a collection schedule

Goal: set when the source collects data.

**Who can:** the “System administrator” role or a role with the “Manage integration” permission.

1. Open “Sources”, choose the connection on the left and open its “Schedule” tab.
2. Set the schedule of the entity: each entity has its own.
3. Save the schedule.

![The “Sources” screen: the “Schedule” column in “What is read”](img/admin-howto/a12-sources.webp)

**Result:** collection starts by schedule. Runs are visible under “Read history” (A12.4).

**If it does not work:**
- There are no runs. No schedule has fired in the selected interval. Check whether the schedule is enabled.
- Collection runs but collects nothing. Check the entities (A12.2).

## A12.4. How to check the connection state and collection runs

Goal: find out whether a connection works, and find a run that failed.

**Who can:** a role with the permission to view the system state (“View system health”).

1. Open “Sources”. The number next to a connection on the left says how many of its items need attention.
2. To check the connection itself, open it and click “Test connection”.
3. In “What is read” click the counter “failed” or “with a gap”, then the name of the item: its page says why the last read failed and since when nothing is read.
4. After the cause is fixed, click “Read from <date>” to read everything from the beginning of the gap.
5. All reads are in the “Read history” tab; filter them by state and by the period “From” — “To”. The “Not applied” tab shows values that were collected but not written to documents.

![The “Sources” screen: the counters and the list of what is read](img/admin-howto/a12-sources.webp)

**Result:** you can see which runs succeeded, which failed and which values were not applied.

**If it does not work:**
- Values are collected but do not appear in a document. Check the mapping (A12.5) and how the values are applied.
- A run failed. The job is visible in “Jobs” (section [A14](a14-kak-ekspluatatsiya.md)): restart it after the cause is fixed.

## A12.5. How to view the mapping

Goal: check which values of the source will go into which cells of a document.

**Who can:** the “System administrator” role.

1. In the “Interfaces” group, open “Mapping preview”.
2. If no sources are set up, click “Set up sources” and complete A12.1–A12.3.
3. When the sources are set up, choose an entity and check the preview of values that will go into the cells.

![The mapping preview: while no sources are set up, the “Set up sources” button is available](img/admin-howto/a12-mapping.webp)

**Result:** you see where each value will go.

**If it does not work:**
- The preview is empty. Sources are not set up, or the entity is not linked to a document column.

## A12.6. How to view PI data

Goal: confirm that values arrive from PI.

**Who can:** the “System administrator” role.

1. Open “PI data”.
2. If the PI source is not set up, click “Set up sources” and complete A12.1.
3. Choose an entity and a period to see the collected values.

![The “PI data” screen without a configured source: the “Set up sources” button](img/admin-howto/a12-pi-data.webp)

**Result:** the values collected from PI are visible.

**If it does not work:**
- There are no values. Check the state of the connection (A12.4) and the schedule (A12.3).

## A12.7. How to check the data pipeline

Goal: see the whole path of a value from the source to the document.

**Who can:** a role with the “Manage integration” permission.

1. Open “Data pipeline”.
2. If no sources are set up, the system reports that the system works without sources and that data is entered manually. Click “Set up sources” to connect collection.

![The data pipeline without sources: the message and the “Set up sources” button](img/admin-howto/a12-pipeline.webp)

**Result:** you see at which stage of the pipeline each value is.

**If it does not work:**
- The pipeline is empty. Connect a source (A12.1).

## A12.8. How to view the document dependency graph

Goal: see which documents depend on each other before you change one of them.

**Who can:** the “System administrator” role or a role with the permission to view methodologies.

1. Open “Dependency graph” in the “Configure” group.
2. Look at the diagram: the columns are the levels “Level 1”, “Level 2” and further, the arrows go from a source to the documents that read it. Point at a box to highlight its path.
3. To find a template, type its name or code in “Find a template”.
4. Click a box or an arrow to see the details and “What proves it” on the right. For the links in more detail, see section [A8](a08-detali-i-svyazi.md).

![The document dependency graph with the levels “Level 1” and “Level 2”](img/admin-howto/a12-dependency-graph.webp)

**Result:** you see which documents will be affected by a change.

**If it does not work:**
- The graph is empty. Links between documents are not set up yet.

## A12.9. How to create a report dataset

Goal: expose the data of a template table to an SSRS report through a `rpt.ds_…` view.

**Who can:** the “System administrator” role.

1. Open “Report datasets” in the “Reports” group.
2. Click “Create dataset”.
3. Choose the way: “From a template table”, “Empty” or “From a file”.
4. Fill in the fields:
   - “Code” — becomes the view name `rpt.ds_…`. It cannot be changed later.
   - “Name · English”, “Name · Русский”, “Name · Қазақша”.
   - “Read by” — the report or system that reads the view, for example the SSRS report name.
   - “Template”, “Sheet”, “Table” — where the data comes from.
   - “Row shape” — one row per table row, or one row per table row and month.
5. Click “Create”.

![The “New report dataset” dialog with the way choice and the fields “Code”, “Read by”, “Template”, “Sheet”, “Table” and “Row shape”](img/admin-howto/a12-dataset-new-dialog.webp)

**Result:** the dataset appears in the list with the “View”, “Templates”, “Read by”, “Revision” and “State” columns. The view is created in the database.

**If it does not work:**
- The “Create” button is unavailable. “Code”, “Name” and “Template table” are not filled in.
- The code is taken. The view name in the database must be unique.

## A12.10. How to view or archive a report dataset

Goal: find a dataset, check its revision and retire an outdated one.

**Who can:** the “System administrator” role.

1. Open “Report datasets”.
2. Look at the columns “Dataset”, “View”, “Templates”, “Read by”, “Revision” and “State”.
3. To retire a dataset, click “Archive” in its row.

![The report datasets: the columns “Dataset”, “View”, “Templates”, “Read by”, “Revision”, “State” and the “Archive” action](img/admin-howto/a12-datasets.webp)

**Result:** an archived dataset is no longer offered to reports. The view in the database stays.

**If it does not work:**
- A report still reads the dataset. First switch the report to another dataset or disable it.
