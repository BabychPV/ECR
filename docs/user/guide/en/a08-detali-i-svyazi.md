<!-- audience: admin -->
# A8. Card screens and setting up links between documents

This section describes the screens you reach by opening a row in a list: the card of a project, template, registry, permit, methodology and report dataset. It also describes how to set up links between documents, tables and methodologies (the user side is section 9).

## A8.1. The source of direct references: admission and auto-recalculation

The “Dependency graph” screen (the “Configure” group) shows the links and levels as a diagram. Click the box of the source template (on the test server it is HSE400) or press Enter on it: the details open on the right. The “Source of direct references” block there has two settings.

![Dependency graph: the source HSE400, the consumer LAND_UI](img/admin/dependency-graph.webp)

1. The admission switch: “Any data” or “Approved only”.
   - “Any data”: consumers read everything entered in the source.
   - “Approved only”: consumers read only the approved months of the source.
2. The switch “Recalculate dependent documents automatically”. The label: “Emergency switch: editing a source stops queueing recalculation of consumers”. When it is off, dependent documents become out of date until they are recalculated by hand.

Every change is confirmed with the window “Change source …?”. It says what will happen (for example, “Consumers will read only approved months of the source; dependent documents will be recalculated”). The change is written to the security log. A special right to manage the source is needed.

How to change the admission safely: while the source months are not approved and the admission is “Approved only”, consumers have no source data for these months. First approve the months in HSE400, then switch the admission. If this is not so, the “Health” screen shows the warning “Not every month of the HSE400 source for Land is approved”.

The details of a consumer (“Reads source data”; click its box or the arrow that leads to it) say that it reads the document directly. The labels: “Whole year”, “Same month” or “Months: …” — for which months; “Via template formulas” and “Via methodologies” — in which way. The “What proves it” block lists the grounds of the link: a template formula, a column that refers to a registry, a methodology that reads a registry or the results of another methodology.

![The “What proves it” block: template formulas that read HSE400](img/admin/dependency-graph-proof.webp)

If templates read each other in a circle, the screen shows the warning “The graph has a dependency cycle”, and the system does not accept a publication that closes the cycle. If the graph is too large, only part of the links is shown.

## A8.2. How a methodology is bound to a table

A methodology calculates the rows of a document table. The link between them is called a binding. Open “Methodologies”, choose a methodology, then “Versions”.

![Methodology versions and “Bindings to document columns”](img/admin/methodology-versions-bindings.webp)

On the “Versions” screen:

1. The “Current script version” block: the number, the status and the start date. The “Open script editor” button.
2. The table of versions: “Version”, “Status”, “Modes” (arithmetic, calendar convention, tracing), “Valid from”. The versions have the buttons “Open” and “Compare”. A draft has “Publish” and “Delete draft”. The “New version” button is in the top right corner.
3. The “Modes” block: “Arithmetic”, “Calendar convention”, “Trace level”. They quietly change every number of the version, so they take part in the comparison when publishing. For a published version the fields are not available. A draft has the “Save modes” button.
4. The “Bindings to document columns” block: a table “Table”, “Column”, “Output”, “Predicate”, “Active”. A row says: the methodology output is written to this column of this table. The “Predicate” (`{}` — no conditions) chooses which rows the binding applies to. The buttons “Add binding” and “Edit”. Without a binding, recalculation finishes successfully but calculates nothing: an empty set of bindings is not an error.
5. The blocks “Intermediate-step tracing” and “Publication log” (collapsed).

The binding to a registry column also matters for reading a registry in the script: first pin the methodology to the table, then check and publish.

### The methodology script

The “Open script editor” button opens the “Methodology script” page. On the left is the script text, on the right are the tabs: “Preview”, “Inputs & outputs”, “Tests”, “Required columns”, “Problems”.

![The script of a published methodology: read-only](img/admin/methodology-script-published.webp)

- In the script, the first line of the block `rows from <table>` says by the rows of which table the methodology is calculated. The condition `where …` selects rows (for example, by the inventory number of the equipment), and `active when …` keeps only rows with the needed status from a registry (in the screenshot — “Running”). This is how a methodology is linked to rows and registries.

![The methodology script: the choice of table, rows and status](img/admin/methodology-script-docvalue.webp)

- A published version has the banner “Read-only”: to change the script, create a new version by copying this one.
- The “Preview” tab: choose “Document”, “Period” and “Table” and select “Calculate”. The text from the editor is calculated, and nothing is written to the document.
- The “Compare with version…” button shows the differences between versions.
- The function `DOCVALUE("template", "table", "indicator")` reads a value of the source document (on the test server, HSE400) of the same project, year and month. This is the direct reference between documents. On the test server it is used by methodologies of the ECW_C11 and ECW_C12 kind (gas composition).

![Versions of a methodology that reads a source document](img/admin/methodology-docvalue-versions.webp)

## A8.3. Links between tables inside a template

Open a template, a version, then “Table relations” (the address `/admin/templates/<number>/versions/<number>/relations`). Links are optional: a template without links is a valid structure.

![The “Table relations” screen: for a published version, links are not changed](img/admin/template-relations-hse400.webp)

- You cannot change the links of a published version. The banner explains: a link decides where a table takes its numbers from, so changing it would quietly change forms that were already submitted. To change a link, clone the version.
- There are two working kinds of link: Rollup (the receiving table sums, averages, takes the minimum or maximum, or counts the rows of the source table) and Check (comparing two columns with a tolerance and the severity Block, Warn or Info). The names of the kinds in the interface are in English. The other kinds (Mirror, Reference, Cascade, Copy) are saved but have no effect.
- The row-matching keys and the column mapping are set as JSON; details are in the administrator’s help.

## A8.4. The template card and the version editor

The template card (`/admin/templates/<number>`) shows:

- the template “Code” (a business key: projects refer to it and it cannot be changed later);
- “Dependent work”: how many projects are bound to the version and how many documents they have;
- “Documents per project” (for example, “Several” or one) and “Default rule in a project”;
- a list of versions with a state (“Published”, “Deprecated”, “Current version”) and an “Export” link; the “New version” button.

![The template card: code, dependent work, versions](img/admin/template-card.webp)

The version page (`/admin/templates/<number>/versions/<number>`) is the structure editor:

![The template version editor: the structure on the left, table tabs on the right](img/admin/template-editor.webp)

1. At the top: “Template version …”, the status (“Published”), “Layout” (on the test server “Year, months in columns”), the buttons “Compare versions” and “More”.
2. The banner for a published version: the version is frozen, and structural changes go through “Clone to new draft”.
3. On the left “Structure”: a tree of sheets and tables with the search “Find a table”.
4. On the right, for the selected table, the tabs: “Columns”, “Rows”, “Formulas”, “Validation rules”, “Preview”. The “Column groups…” button.
5. The block “Rows excluded when”: the status column and the values at which a row is counted in the calculation. The rule is stored in the template version and is changed only in a draft.
6. The table of columns: order, name and code, type, unit of measure, group.

## A8.5. The project card

Open “Projects” and select the name of a project. The page has four tabs.

1. “Periods”: month tiles with a state (“Open”, “Late (flagged)”, “Locked”, “Scheduled”). A locked month has “Reopen” (it asks for a reason). The “Recalculate project…” button.

![The “Periods” tab](img/admin/project-periods.webp)

2. “Templates”: which templates are available in the project, the version, the number of documents and “Approval”. The buttons “Edit approval route…”, “Edit exception”, “Detach”, “Add template”. The mark “MAIN” is the main template of the project.

![The “Templates” tab](img/admin/project-templates.webp)

3. “Lifecycle”: “Activate project…”, “Clone project…” (a new draft with the same templates, settings and route, for example for the next year), “Archive project…”, “Delete draft project…”, “Return to access by role…” (owner mode: people see only their own documents) and “Delete project with all data…” (irreversible, administrator only). Next to each button it says why it is not available.

![The “Lifecycle” tab](img/admin/project-lifecycle.webp)

4. “General”: “Current period” (by default “automatic by date”), “Pin current period…”, “Manage period policies…” and the time zone of the site.

![The “General” tab](img/admin/project-general.webp)

### The approval route

The “Edit approval route…” button opens the “Approval route” window with the explanation “Who approves, and in what order”. It has the steps in order, and each has a role (on the test server one step, “Approver”). The buttons: “Remove” for a step, “Add a step” (choose a role from the list), “Save”, “Cancel”.

![The “Approval route” window](img/admin/approval-route-dialog.webp)

The “Edit exception” window is built the same way and sets a route for only one template.

![An exception for a template](img/admin/approval-route-exception.webp)

Rules: the same role may appear twice, but not twice in a row; there are no more steps than the set limit. If there are no steps, one-stage approval applies: one person with the “Approve” level is enough. The route can be set for all templates of the project or separately for one template (“Edit exception”). “Remove own route” brings back the inherited one.

When you save, the system warns you: changing the route returns every submitted sheet that it covers to the first step of the new route. A list of sheets is shown (“Restart submitted sheets (N) from the first step?”) and the “Save and restart” button.

## A8.6. A registry: entries, designer, impact

Open “Registries” and choose a registry. Each registry has several screens:

1. Entries (`…/entries`): a table of entries with search, the buttons “New entry”, “Export”, “Save” and the link “Registry designer”. A row has a “…” menu and a delete icon.

![Registry entries](img/admin/registry-entries.webp)

2. The designer (`…/definition`): the tabs “Fields”, “Relations”, “Rules”, “History”, “Used in”. The “Reason” field, the buttons “Save draft” and “Save and publish”. Changes go into a draft and take effect after publishing. The “Archive and delete” block (administrator only).

![The registry designer](img/admin/registry-definition.webp)

3. The “master — subordinate” editor (`…/composition`): lets you edit an entry together with its parts. There is a date choice “As of”, and the buttons “Add entry”, “Check”, “Save changes”. If the registry is not part of another one, the screen says so.

4. “Registry impact” (`…/impact`): documents of open periods whose results were calculated by a methodology that reads this registry. Closed periods are not shown and are not recalculated. If there are no such documents, the screen says “No affected documents” (as in the screenshot). If there are, you can select documents and select “Recalculate selected” or “Recalculate affected”. Recalculation is queued: each document is recalculated by a separate job, and the progress is visible in “Jobs”.

![Registry impact: documents affected by the edit](img/admin/registry-impact-hse400.webp)

## A8.7. Permits: sub-screens

The “Permits” screen has the tabs: “Permits”, “Permit types”, “Lists”, “Groups”, “Sheet bindings”, “NAE structure”.

1. The permit card (`/admin/permits/<number>`): at the top the number, the status (“Valid”), the chain “Draft › Valid › Expired”, the buttons “Import parameters…”, “Renew…”, “More”. Tabs: “Overview”, “Sources & parameters”, “Emission limits” (the number of rows), “Used in”. On “Overview” there are the blocks “Permit details”, “Valid” with a scale and “Totals”. The warning “Ends in N days” reminds you that sheets of periods after this date will not find limits unless a renewal is filed.

![The permit card](img/admin/permit-card.webp)

2. Import of parameters (`/admin/permits/<number>/import`) — uploading the permit parameters from a file with a check before applying.
3. “Permit types” — a list of types. A type opens in an editor: the tabs “Structure”, “Checks”, “Versions”. A published version cannot be edited; there is the “New version…” button.

![The permit type editor: the structure of tables](img/admin/permit-type-editor.webp)

4. “Lists” and “Groups” — reference lists and groups of values that permits use.
5. “Sheet bindings” — which sheet table reads which permit table. The page shows the bindings, but they are created on the Permit tab of the template version. If there are no bindings, it says “No bindings yet”.
6. “NAE structure” — a tree of regions, districts, sites and positions that permits refer to. The buttons “Add region”, “Import from Excel…”, “Load from PI AF” and the filter “Retired”. A node is retired, not deleted.

![NAE structure](img/admin/permits-nae.webp)

## A8.8. A report dataset

Open “Report datasets” and choose a dataset. The page sets up the data view for SSRS reports.

![A report dataset: sources, columns and mapping](img/admin/report-dataset.webp)

- At the top: the name, the revision state (“Revision 1 published”), the buttons “Download description”, “Contract”, “Check”, “Save draft”.
- “General”: the name in three languages and “Read by” (the report or system that reads the view).
- “Sources”: from which sheet tables the data is taken; the modes “Table rows”, “Joins”, “Row filters”, “Label”, “First month”, “Last month”, “Continues source”. The buttons “Add source” and “Add unread columns”.
- “Columns and mapping”: the dataset column, the type and where the value comes from in each source.
- Reports will see the changes only after the draft is published.

Step by step: [A16. How to: cards and links between documents](a16-kak-svyazi.md)
