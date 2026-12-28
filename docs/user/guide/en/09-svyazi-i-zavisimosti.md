<!-- audience: all -->
# 9. Links between documents, methodologies and registries

Some numbers in the system are taken from others. For example, emissions in a Land document are calculated from the gas composition entered in the HSE400 document. This section explains what kinds of links there are, what happens when a source changes, what stops you from submitting a sheet, and how to see where a value came from. How to set up links is written in section A8 (for administrators only).

## 9.1. What kinds of links there are

| Link | Where the data is read from | How you see it |
|---|---|---|
| A formula in a table | From other tables and sheets of the same document and from registries | The cell is calculated, and you cannot change it by hand (section 4.8). It recalculates by itself after saving |
| A link between tables inside a template | From another table of the same document and period: a total by rows (the Rollup kind) or a reconciliation of two columns (the Check kind) | The total column is filled in by the system. A reconciliation mismatch is shown in “Issues” |
| A methodology | From the rows of a table whose columns the methodology is bound to, and from registries | The calculation results are on the “Calculation results” page (section 9.6). They are recalculated by themselves after an edit, or with the “Recalculate” button (section 4.10) |
| A registry | The registry entries that a formula or a methodology reads | If a registry entry was changed, the results are marked “These results are out of date” |
| A direct reference to another document | A value from the source document of the same project, the same year and the same month | “Issues” shows which month of the source is missing. Example — HSE400 → Land |

There is one source document for direct references per project. At the moment the source is HSE400 (gas composition and heating value). Land documents (and other templates that read HSE400) are called consumers.

## 9.2. In what order everything is calculated

The system does not calculate all documents in a row but by levels:

1. “Level 1” — documents that do not read data from other documents. They are calculated first.
2. “Level 2” — documents that read level 1 documents. They are calculated after them.
3. If needed, there are levels 3 and higher by the same scheme.

The administrator sees this order on the “Dependency graph” screen. On the test server, HSE400 is in the “Level 1” column, Land, which reads HSE400 directly, is in the “Level 2” column, and an arrow goes from HSE400 to Land. HSE401 and a test template read no other documents and are in the “Without links” group.

![Dependency graph: HSE400 on level 1, LAND_UI on level 2](img/admin/dependency-graph.webp)

If two templates read each other’s data, the order is undefined. The system rejects such a publication and shows “Dependency cycle” in the graph.

## 9.3. “Any data” or “Approved only”

The source has an admission setting. The administrator sets it (section A8.1), but your work depends on it:

- “Any data” — Land reads everything entered in HSE400, even if the HSE400 month is still a draft. The Land numbers may change when HSE400 is corrected.
- “Approved only” — Land reads only those HSE400 months that are approved. While the source month is not approved, Land has no gas composition for that month, and the rows that need it are not calculated.

The second setting is more reliable for reporting, but it requires the HSE400 owner to approve the month before you submit Land.

“Whole year” on the consumer card means that the document reads the source not only for its own month but for the whole year. The labels “Via template formulas” and “Via methodologies” tell you how the data is read.

## 9.4. What happens when a source changes

Example: the HSE400 owner corrected the gas composition for November.

1. The system finds the documents that read HSE400 and queues them for recalculation by itself. In the status line of such a document you see “Recalculating…”. If you select this state, the hint gives the reason: “after a source document changed”.
2. If recalculation is not on (the administrator can turn it off, section A8.1), the consumer’s results simply become out of date until someone selects “Recalculate”.
3. These are not recalculated:
   - approved months and sheets of the consumer (“approved — will NOT be recalculated”). The approved numbers stay as they were, and the Issues list of the document says under “For your information, not counted” that the HSE400 data changed after approval;
   - closed months after the project window has ended, and months of an archived project. While the window is open, months closed for input are recalculated too;
   - months that cannot be written to.
4. The banner “These results are out of date” appears above the results table. While it is there, you cannot submit a sheet with a methodology.

If you edit or approve a sheet that is itself a source for other documents, the system first shows the window “You are editing a sheet that is a data source for other documents”. It lists the dependent documents and periods and says which of them will be recalculated and which will not. There are similar windows for the actions “Approve” and “Return for edits” (“Impact of approval on dependent documents”, “Impact of returning to work on dependent documents”). The buttons in the windows: “Continue editing”, “Approve anyway”, “Return anyway”. If the link policy forbids the action while dependent periods are approved, the system offers to return them to work first.

If a dependent document must be recalculated for the whole year, the window explains why (for example, the source formula turns a month into a yearly value).

### If a registry changed

Editing a registry entry also makes results out of date. Under the banner “These results are out of date”, a line appears for each such registry: the registry was changed after the calculation. The registry administrator sees all affected documents on the “Registry impact” screen (section A3.1): it has the buttons “Recalculate affected” and “Recalculate selected”.

## 9.5. What blocks submitting and approving because of links

| Reason | What you see | What to do |
|---|---|---|
| The methodology results are out of date | The banner “These results are out of date”. The submission is rejected | Select “Recalculate” (section 4.10) |
| The source month is not approved (with the admission “Approved only”) | A message that the month cannot be sent or approved until the HSE400 source month is approved | Ask the HSE400 owner to approve the month |
| There is no HSE400 document in the project | In “Issues”: “No source document in this project for …” | Contact the project owner |
| Recalculation is running after a source change | “The sheet cannot be submitted or approved: recalculation is running after a source change (HSE400)” | Wait a minute and try again |
| A reconciliation error in a link of the Check kind with the Block severity | An error in “Issues” | Correct the data in one of the reconciled tables |

Approval does not check for out-of-date results by itself. So whoever approves looks at the banner on their own (section 5.7).

## 9.6. How to see where a value came from

1. Open the document and select the number of issues in the status line (“0 on this sheet · 49 in the document”). The “Inspector” panel opens on the right with the tabs “Issues”, “History” and “Info”.
2. On the “Issues” tab, the “This sheet” / “Whole document” switch changes the scope. Issues about links are collected in the blocks “Source data” and “Calculation”.
3. An issue about the source document (in these examples it is HSE400) says what is missing: for example, “No data in the source document for November 2026”, which source document it is and which months it concerns. The “Go to” button leads to the problem cell, “Open source document” opens the source document (if you have access to it), “Show cells” and “Where exactly” list the affected cells, and “Details” expands the explanation.

![Inspector: issues about the HSE400 source document in a Land document](img/user/issues-panel.webp)

4. Typical issues about the link with HSE400:
   - “The source document for … is not approved” — its owner must approve the period;
   - “The source data for … changed after this period was approved” — the numbers of the period may be out of date: return the period to work and recalculate. This line stands under “For your information, not counted”: it does not change the number of issues;
   - “The source document has only zeros for this period, so the results that use it are zero or wrong.” — ask the owner of the source document to enter the data.
5. The “Calculation results” page (the address `/documents/<number>/results`) shows all calculated values of the document side by side by month. Open it from the document. The rows are grouped “Sheet › table › equipment › methodology › output”. A row has a unit, and each month has a number. There are filters by sheets, methodologies and substances, the “Problems only” button, collapsing of groups and the “Excel export” button. The color of a cell and the caption above the table show what is out of date, where there is no value or no calculation, and which month is currently open on the sheet. If you select a number, a card opens on the right with the methodology, the version, the calculation time and the yearly total.

![The “Calculation results” page: months side by side, groups by tables and methodologies](img/user/document-results.webp)

6. For data from PI, the source of a cell is shown on the “Info” tab (section 4.12).

## 9.7. Example: Land reads HSE400

1. The HSE400 owner enters the gas composition for a month and approves the month.
2. The system calculates the Land document: it takes the gas composition for the same month from HSE400 and calculates the emissions from fuel burning.
3. If the HSE400 month is not approved (and the admission is “Approved only”), Land shows the issue “HSE400 … is not approved”, and the rows are not calculated.
4. If the composition was changed after HSE400 was approved, the approved Land month is not recalculated by itself, and the Issues list says under “For your information, not counted” that the source data changed. Return the Land month to work, select “Recalculate” and submit the sheet again.
5. The administrator sees the whole chain on the “Dependency graph” screen and in the template card (section A8).
