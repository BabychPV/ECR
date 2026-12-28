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

Every change is confirmed with the window “Change source …?”. It says what will happen (for example, “Consumers will read only the approved periods of the source; dependent documents will be recalculated.”). The change is written to the security log. A special right to manage the source is needed.

How to change the admission safely: while the source periods are not approved and the admission is “Approved only”, consumers have no source data for these periods. First approve them in the source document, then switch the admission. If this is not so, the “Health” screen shows the warning “Not every period of source template … is approved”.

The details of a consumer (“Reads source data”; click its box or the arrow that leads to it) say that it reads the document directly. The labels: “Whole year”, “Same period” or “Periods: …” — for which periods; “Via template formulas” and “Via methodologies” — in which way. The “What proves it” block lists the grounds of the link: a template formula, a column that refers to a registry, a methodology that reads a registry or the results of another methodology.

![The “What proves it” block: template formulas that read HSE400](img/admin/dependency-graph-proof.webp)

If templates read each other in a circle, the screen shows the warning “The graph has a dependency cycle”, and the system does not accept a publication that closes the cycle. If the graph is too large, only part of the links is shown.

## A8.2. How a methodology is bound to a table

A methodology calculates the rows of a document table. The link between them is called a binding. Open “Methodologies”, choose a methodology, then “Versions”.

![Methodology versions and “Bindings to document columns”](img/admin/methodology-versions-bindings.webp)

On the “Versions” screen:

1. The “Current script version” block: the number, the status and the start date. The “Open script editor” button.
2. The table of versions: “Version”, “Status”, “Modes” (arithmetic, calendar convention, tracing), “Valid from”. The versions have the buttons “Open” and “Compare”. A draft has “Publish” and “Delete draft”. The “New version” button is in the top right corner.
3. The “Modes” block: “Arithmetic”, “Calendar convention”, “Trace level”. They quietly change every number of the version, so they take part in the comparison when publishing. For a published version the fields are not available. A draft has the “Save modes” button.
4. The “Bindings to document columns” block. A binding says: the methodology output is shown in this column of this table. The program creates nearly all of them itself when the methodology is published, so the block says in one line how many tables and outputs are connected automatically. Below it are only exceptions and problems, each with what to do next. “Show all bindings” opens the full list with a search. The “Condition” (`{}` — no conditions) chooses which rows the binding applies to. The buttons “Add binding” and, in the full list, “Edit”. Without a binding, recalculation finishes successfully but calculates nothing: an empty set of bindings is not an error.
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

2. “Templates”: which templates are available in the project, the version, the number of documents and “Approval”. The buttons “Edit approval route…”, “Edit exception”, “Detach”, “Add template”. The mark “MAIN” is the main template of the project. The “Rule” column shows the rule of the template in this project and the end of its window; “Change rule” changes it (see “Template rules in a project” below).

![The “Templates” tab](img/admin/project-templates.webp)

3. “Lifecycle”: “Activate project…”, “Clone project…” (a new draft for the next year with the same templates and their rules, period policy, time zone and window setting; the approval route, access and registries are not copied), “Archive project…”, “Delete draft project…”, “Return to access by role…” (owner mode: people see only their own documents) and “Delete project with all data…” (irreversible, administrator only). Next to each button it says why it is not available. Below the buttons there is the “Next-year project” block: the previous and the next year and the “Create next-year project” action (see “The next-year project” below).

![The “Lifecycle” tab](img/admin/project-lifecycle.webp)

4. “General”: “Current period” (by default “automatic by date”) and “Pin current period…”; “Project window” (“Change window…”, “Change owner…”, “System default…”); “PI stream rules”; “Next-year project” (“Change year rollover…”, “Year rollover system defaults…”); “Manage period policies…” and the time zone of the site.

![The “General” tab](img/admin/project-general.webp)

### The approval route

The “Edit approval route…” button opens the “Approval route” window with the explanation “Who approves, and in what order”. It has the steps in order, and each has a role (on the test server one step, “Approver”). The buttons: “Remove” for a step, “Add a step” (choose a role from the list), “Save”, “Cancel”.

![The “Approval route” window](img/admin/approval-route-dialog.webp)

The “Edit exception” window is built the same way and sets a route for only one template.

![An exception for a template](img/admin/approval-route-exception.webp)

Rules: the same role may appear twice, but not twice in a row; there are no more steps than the set limit. If there are no steps, one-stage approval applies: one person with the “Approve” level is enough. The route can be set for all templates of the project or separately for one template (“Edit exception”). “Remove own route” brings back the inherited one.

When you save, the system warns you: changing the route returns every submitted sheet that it covers to the first step of the new route. A list of sheets is shown (“Restart submitted sheets (N) from the first step?”) and the “Save and restart” button.

### The project window

The “General” tab, the “Project window” block, shows the project year, “Days after the year ends” (“As in the system: N days” or “Own: N days”), “Last day of the window” and the “Owner”.

“Change window…” opens a dialog: choose “As in the system” or “Own number of days” and enter the “Reason”. The reason is required and is kept in the change log of the project. Before saving, the dialog shows “What will change”: the last day of the window before and after, the months whose state changes right away and the template windows that move. If a template has its own window wider than the new window of the project, saving is refused and such templates are listed: narrow them first. After saving, the states of the months follow the new window at once. An archived project is read-only. This needs the “Manage projects” permission and Manage-level access to the project.

“Change owner…” sets the person responsible for the project. To choose another person you need the user management permission; without it you can assign yourself or clear the owner.

“System default…” is shown to those who have the “Manage projects” permission in general. It sets the default number of days (0 to 3660) for all projects set to “As in the system” whose year has not ended yet. Projects whose year has already ended keep their window: the preview lists them, and their current number becomes their own. A reason is required. The same dialog has the switch “Reopen closed periods automatically after the year ends” (on by default). On: after the year ends, closed periods reopen for late edits until the window ends. Off: closed periods stay closed, and input is possible only after a manual reopening (not later than the end of the window); a template rule can override the switch. Recalculation does not depend on the switch.

### Template rules in a project

On the “Templates” tab each template has a rule that belongs to the pair “project + template”. It decides until when and how the documents of the template accept edits:

- “As in the project” — months close by the period policy of the project.
- “Monthly” — months close by the period policy chosen in the rule (“Period policy”), not by the policy of the project.
- “Whole window: year data” — year data of the template can be edited until the window of the template ends, whatever the state of the months; monthly data follows the policy of the project.
- “Whole window: all data” — all data of the template can be edited until the window of the template ends.

The rule also has “Template window” (“As in the project” or an own number of days from 0 to the project window; never wider than the project) and “Closed periods after the year ends” (“As in the system”, “Reopen automatically”, “Keep closed”). The same editor opens from the template lane of the policy calendar (“Manage period policies…”). The rights are the same as for the window of the project; in an archived project the rules are read-only. The switch “Default rule in a project” on the template card sets which rule a project gets when the template is attached.

### Recalculation within the window

While the project window is open, recalculation works in any month of the project, including a month already closed for input: the “Recalculate” button, automatic recalculation after an edit or after data collection, the cascade of dependent documents and the nightly recalculation. Only calculated numbers change; entering data into a closed month is still impossible.

- A draft sheet (not submitted, not approved) whose numbers changed in a month closed for input gets the mark “Recalculated after input closed” in the status row of the sheet. The mark disappears when the sheet is submitted; the fact stays in the change log.
- Submitted sheets are recalculated with the mark “Recalculated after submission” for the approver. Approved sheets are never recalculated.
- After the window ends, and in an archived project, a closed month is not recalculated: the system refuses with “The project window has ended…”. Extend the window of the project or reopen the month with a reason.
- A draft project (not activated yet) has no window: a closed month in it is not recalculated.
- The nightly recalculation covers every year of the project while its window is open.
- The “what will be recalculated” dialog (on approval, return or edit of a source document) shows a closed month of a dependent document as one that will be recalculated while the window is open.

### Archive of the year

- **Readiness.** On the “Lifecycle” tab of an active project, the panel “Year readiness for archive” lists what still stops the archive: an open window, unlocked months, reopened documents, submitted sheets that are not approved yet, queued recalculations or stream synchronisations. Sheets returned for rework (rejected, or back in draft after they were submitted) are listed separately and stop the archive; sheets that were never submitted are not listed and do not stop it. A rejected sheet can be waived with “Not submitted…” (reason required; the sheet is then counted separately in the campaign, not as overdue); “Expect again” undoes it. The “Archive project…” button works as before.
- **Automatic archive.** “Archive settings…” (the “Manage projects” permission in general; it applies to all projects) has two switches, both on by default: “Mark projects archived automatically” and “Move archived years to the archive at night”. When every project of a year is archived and the year is ready, the data of that year is moved to the archive storage at night.
- **Letters.** The owner (or the managers if there is no owner) receives “project cannot be archived yet” with the reasons and “project is archived”.
- **At night.** At 03:45 a banner announces “Archive transfer scheduled” for everyone; from 04:00 the banner says “Archive transfer in progress”, background calculations and data collection are paused, and saving may wait for a while.
- **After the transfer nothing changes for readers.** Sheets, the year overview, exports, report views and datasets read the archived year as before (marked “in archive”). Writing to an archived year is refused.
- **Return from archive.** On the “Lifecycle” tab of an archived project, “Return from archive…” (the permission “Return a project from the archive to work”, given to no role by default): enter a reason and the new last day of the window, at least 7 days from today. If the year has not been moved yet, the project is in work at once. Otherwise “Return scheduled for tonight” is shown and the data comes back at night; the archive copy of the year is removed, and this affects all projects of that year (the others stay archived).
  If an earlier return of this year did not finish, the return can take several minutes. The page shows “The project is being returned from the archive” and how much is done; the project stays closed until the end, and you may leave the page. “Stop the return” is there for whoever started it and for those who manage background jobs: the project then stays in the archive, and nothing in it changes. If the return fails, the page says why: remove the reason and press “Return from archive…” again. If the page says “This could not be read again. Shown as of …; it may have changed since”, this is about reading the page, not about what you have just done: only the numbers and states on it may be old. Press “Retry” in that notice. Do not refresh the page in the browser: that loses what you have typed and not saved.

### PI data under the project window

The rules below apply to a project only after the administrator turns on strict PI stream rules for it: “General” tab, “PI stream rules”, “Turn on strict rules…”. The dialog first checks the stream links of the project and does not allow turning the rules on while violations are shown; a reason is required. Until then everything works as before.

- One stream — one object: a stream cannot be linked to this project together with another project whose dates overlap or whose time zone differs. Reference streams are not checked.
- The month of a stream row is taken from the local start time of the event: an event that began on December 31 at 23:30 belongs wholly to December.
- While the window is open, synchronization writes, deletes and queues recalculation. When the window is closed, synchronization still reads the source but writes and deletes nothing in the months of this project; every discrepancy (a row changed, appeared or disappeared in the source) is recorded and counted in the stream state. After the window is extended, the next synchronization applies the postponed changes. An archived project is not reconciled at all.
- Running the calculation of a month of a project with a closed window is refused (“…the window of that project is closed… An administrator can extend the project window”); automatic runs skip such a month without an error.
- A month without a single owner project (or whose owner is still a draft) is “without a project”: its rows are stored but not recalculated, and they are hidden from reports and export. When the project is activated, the next synchronization queues the recalculation.
- An approved month of a stream can be returned to work: “External calculations” → the calculation → the “Periods and rows” tab → “Return to work”. It needs the permission “Return an approved stream month to work” and a reason; it is possible only while the window of the owner project is open and the project is not archived.

### The next-year project

Before the year ends the system creates the project for the next year as a **draft**; the administrator can also create it by hand. Automatic creation is on by default and covers only projects for one calendar year.

- When it is created automatically: the project is active, no project for the next year exists yet, and no more than 60 days remain until the end of the year (the number is set by the system or by the project, 1 to 366). If a project for that year already exists, nothing is created. A deleted draft is not created again; use the button.
- By hand: the “Lifecycle” tab, the “Next-year project” block, “Create next-year project”. Check the “Code of the new project” (the year in the code is replaced with the next one, otherwise the suffix _YYYY is added) and click “Create draft”. The window “What was copied” lists the numbers; what could not be copied (for example, stream links that would break the rule “one stream — one object”) is listed under “Not copied”.
- What is copied: the dates shifted by one year; the period policy, time zone, kind of period, document access mode, owner and window setting (own or “As in the system”); the templates in the same versions with their rules; the approval routes with their steps; the access to the project, both granted and denied; the stream links; the source project record for the new year. The new project is also added to the scope of every role that had the old one.
- Roles keep their period bounds per project. A role scope “project 2026, periods 2026-01…2026-12” goes on working as before. The new project is added to the same scope with its own bounds shifted by a year (2027-01…2027-12). If the scope had no bounds, the new project is added without bounds. The bounds of each project are shown read-only in the access form of the user.
- What is not copied: documents and data, periods, reopenings, the pinned current period.
- Draft → activation. The draft takes no data. Open it and read the block “Before activation, check”: no templates, no approval routes, fewer stream links than the year before, no source project of documents for the year. These are warnings; activation is still allowed. When it is ready, activate it with “Activate project…” on the “Lifecycle” tab. After activation the synchronization of the streams linked to the project is queued at once.
- Settings: the “General” tab, the “Next-year project” block. “Change year rollover…” turns automatic creation on or off for this project and sets the days before the end of the year (or “As in the system”). “Year rollover system defaults…” (the “Manage projects” permission in general) sets the same for all projects that follow the system, and the reminder, in days before January 1, for a draft that is still not activated.

- Notifications: the draft created by the job is announced by letter, and while it is still not activated, a reminder letter comes (days before January 1, see above). A draft you create by hand sends no letter. Who is notified is set in the block “Year rollover notifications” of the project (“General” tab, “Next-year project”) and, for all projects without their own list, in “Year rollover system defaults…”. A recipient is a user or a role; for each, choose the channel: “Email”, “My tasks” or both. The line “Notified now” shows who is notified at the moment. With an empty list the system defaults apply; without them, the project owner; without an owner, the users who hold a role with the “Manage projects” permission. If mail is not configured, letters wait in the queue.

### Source project of documents by year

The calculation of an external stream takes document values from the project of the year of the period. The records are kept on the screen “External calculations” → the calculation → the “Settings” tab → the block “Source project of documents by year”. The table “Year · Project” has the actions “Add year”, “Change project” and “Delete”.

- Every action needs a **reason** (up to 400 characters); it is saved in the log together with your name.
- The list offers projects of that year that are available to you and not archived. If several projects fit the year, choose the one whose documents should be used.
- A year without a record is not calculated if the methodology reads documents: the run is refused as “source project not set”. A record for the next year is created together with the next-year draft.
- A year that has approved months cannot be changed or deleted: first return these months to work (“Return to work”).
- For projects with strict PI stream rules, adding, changing or deleting a record is refused while the window of the owner project of any month of that year is closed; extend the window first.
- Viewing needs the right to view calculations; changing needs the same rights as setting up a stream.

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
