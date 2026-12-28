<!-- audience: admin -->
# A11. How to: registries, permits, methodologies, units, gas composition

Step-by-step recipes for the “Configure” group (registries, permits, methodologies, units of measure and gas composition). The screens are described in section [A3](a03-redaktirovanie-spravochnikov.md).

## Registries

### A11.1. How to create a registry

Goal: create a new registry from which cells, formulas and mappings take their values.

**Who can:** a role with the permission to manage registries (for example, “System administrator”).

1. Open “Registries” in the “Configure” group.
2. Click “New registry”.
3. Fill in “Code” (Latin letters, digits and underscores; it cannot be changed later) and “Name”.
4. Decide whether the registry is time-bound. Tick “Time-bound (entries have a validity window)” if entries have a validity period. This decision cannot be changed without recalculating the entries.
5. Click “Save”.

![The “New registry” dialog with the “Code” and “Name” fields and the time-bound checkbox](img/admin-howto/a11-registry-new-dialog.webp)

**Result:** the registry appears in the “Registries” list. Next, set up the fields (A11.3) and add entries (A11.2).

**If it does not work:**
- The “Save” button is unavailable. “Code” and “Name” are not filled in.
- The code is taken or contains invalid characters. Use Latin letters, digits and underscores.

### A11.2. How to add entries to a registry

Goal: enter the values of a registry manually or export them to a file.

**Who can:** a role with the permission to manage registries.

1. Open “Registries” and click the registry name.
2. On the entries page, click “New entry” and fill in the fields of the row.
3. Click “Save”. Changes are saved when you click the button.
4. To export to a file, click “Export”.

![The registry entries: the “New entry”, “Export” and “Registry designer” buttons and the table of entries](img/admin-howto/a11-registry-entries.webp)

**Result:** the entry appears in the table. The value is available to the cells that refer to it.

**If it does not work:**
- The entry is not saved. Check the required fields and whether the key value matches an existing entry.
- The values are not visible in a document. A cell may refer to an older version of the registry. Recalculate the document (section [4](04-dokument.md)).

### A11.3. How to set up registry fields

Goal: add a field or change the rules of a registry and publish the changes.

**Who can:** a role with the permission to manage registries.

1. Open the registry and click “Registry designer”.
2. In the “Fields” section, click “Add field” and set its parameters.
3. Check the “Relations”, “Rules” and “History” sections.
4. Click “Save draft” to keep your work without publishing it.
5. When everything is ready, click “Save and publish”.

![The registry designer: the “Fields”, “Relations”, “Rules”, “History” and “Where used” sections and the buttons “Add field”, “Save draft”, “Save and publish”](img/admin-howto/a11-registry-constructor.webp)

**Result:** the draft is saved, or the changes are published and take effect in cells and formulas. The “History” section records what changed and when.

**If it does not work:**
- Publishing fails. Check the “Relations” and “Rules” sections: the error names the field that does not match.
- You need to retire the registry. Use “Archive registry…”; nothing is deleted immediately.

### A11.4. How to check where a registry is used before a change

Goal: see which cells and formulas depend on the registry and recalculate them after a change.

**Who can:** a role with the permission to manage registries.

1. Open the registry and go to “Where used” in the registry designer.
2. Check which templates and columns refer to the registry.
3. After the change, click “Recalculate affected”.

![The registry impact: the list of affected templates and the “Recalculate affected” button](img/admin-howto/a11-registry-impact.webp)

**Result:** the affected documents are recalculated. The values are updated without opening each document by hand.

**If it does not work:**
- The list is empty although the registry is used. Refresh the page; the list is built from the published version.
- The recalculation does not start. Check the recalculation permission (section [A14](a14-kak-ekspluatatsiya.md)).

## Permits

### A11.5. How to create a permit type

Goal: create a kind of permit (for example, for emissions) by which individual permits are created later.

**Who can:** a role with the permission to manage permits.

1. Open “Permits” and the “Permit types” section.
2. Click “New type”.
3. On the “Basics” step, fill in “Name” (required) and “Category”. The category groups types in lists and reports.
4. Click “Next”, check the “Review” step and confirm the creation.

![The “New permit type” dialog, “Basics” step, with the “Name” and “Category” fields](img/admin-howto/a11-permit-type-dialog.webp)

**Result:** the type appears in the “Permit types” list with its status. You can then link it to a group (A11.6).

**If it does not work:**
- The “Next” button is inactive. Fill in “Name”.
- The type is not visible in lists. Check the category and the status.

### A11.6. How to create a permit group

Goal: combine permit types that are used in the same templates.

**Who can:** a role with the permission to manage permits.

1. Open “Permits” and the “Groups” section.
2. Click “New group”.
3. Fill in “Code” (Latin letters, digits and underscores, starting with a letter; it cannot be changed later), “Name · English” and, if needed, the description.
4. Tick “Active” so the group is offered in template columns. An inactive group is not offered, but columns that already use it keep working.
5. Click “Create group”.

![The “New permit group” dialog with the “Code”, “Name”, “Description” fields and the “Active” checkbox](img/admin-howto/a11-permit-group-dialog.webp)

**Result:** the group appears in the “Groups” table with the status “Active”.

**If it does not work:**
- The code is rejected. Use Latin letters, digits and underscores, starting with a letter, up to 59 characters.
- The group is not offered in a template. Check that it is active.

### A11.7. How to create a permit

Goal: enter a specific permit (number, validity period, rows) for a chosen type.

**Who can:** a role with the permission to manage permits.

1. Open “Permits” and click “New permit”.
2. Wait for the permit types to load (“Loading permit types…”) and choose a type.
3. Fill in the fields of the dialog and confirm the creation. If the permit type has its own required fields, the dialog asks for them too. The optional ones are filled in later, on the permit page.
4. Open the new permit to fill in “Sources & parameters” (A11.8).

![The permits list: the “New permit” button and the columns “Type”, “Validity”, “Rows”, “Used in documents”, “State”](img/admin-howto/a11-permits-list.webp)

**Result:** the permit appears in the list with the “Validity” and “State” columns. The counters at the top show how many permits are active and how many end within the next 120 days.

**If it does not work:**
- The dialog stays on “Loading permit types…”. Refresh the page: the types did not load.
- The permit is not visible in a document. Check that the number and the validity period are entered correctly and that the permit is not retired.

### A11.8. How to fill in permit parameters

Goal: set the validity period, the issue date and the parameters by which the permit is checked in documents.

**Who can:** a role with the permission to manage permits.

1. Open the permit from the list.
2. Fill in “Issued”, “Valid from” and “Valid to”. “Valid from” and “Valid to” are required.
3. Open the “Sources & parameters” tab and check the parameters.
4. To load the parameters from a file, click “Import parameters…”.
5. Click “Save changes”. To cancel the edit, click “Discard changes”.
6. To extend the validity, click “Renew…”.

![The permit card: the “Import parameters…”, “Renew…”, “Save changes” buttons and the tabs “Overview”, “Sources & parameters”, “Used in”](img/admin-howto/a11-permit-card.webp)

**Fields of the permit type.** Fields that were added to the permit type in the type editor are in the “Further details” section on the “Overview” tab. They are saved together with the rest by “Save changes”. If there are many of them, the empty optional ones are hidden behind “Show empty fields”. A field that became required later is asked for at the next save, before a draft is activated and when you renew the permit. It doesn’t prevent ending an active permit early. A number with more than 18 digits before the decimal point, 16 after it or 28 in all is refused, not rounded. In the tables on “Sources & parameters”, pasted numbers are kept to 16 decimals.

**Result:** the parameters are saved. The “Used in” section shows the documents where the permit is applied.

**If it does not work:**
- The permit is not saved. Check the required dates “Valid from” and “Valid to” and the marked fields in “Further details”.
- The import does not accept the file. Use the format described in the import dialog.

### A11.9. How to set up the NAE structure

Goal: maintain the tree of regions, areas, sites and equipment to which permits refer.

**Who can:** a role with the permission to manage permits.

1. Open “Permits” and the “NAE structure” section.
2. To add a region, click “Add region”. Child nodes are added with the Insert key.
3. To load the structure, click “Import from Excel…” or “Load from PI AF” (if a PI source is set up, section [A12](a12-kak-istochniki-i-dannye.md)).
4. Select nodes with the arrow keys. Right and Left expand and collapse a branch, Enter selects a node.
5. To retire a node, select it and press Delete. Nodes are not deleted; they are retired.
6. To see retired nodes, click “Retired”.

![The NAE structure: the “Add region”, “Import from Excel…”, “Load from PI AF” and “Retired” buttons and the tree of regions](img/admin-howto/a11-permit-nae.webp)

**Result:** the tree is updated. Permits refer to nodes by code, so retiring a node does not break permits already created.

**If it does not work:**
- A node cannot be moved. Alt+M moves it; Alt+Up and Alt+Down change the order.
- The import from Excel fails. Check the columns of the file against the expected ones.

## Methodologies

### A11.10. How to create a methodology

Goal: create a calculation methodology to which versions, the script and formulas are attached.

**Who can:** a role with the permission to view and change methodologies (for example, “System administrator”).

1. Open “Methodologies” in the “Configure” group.
2. Click “New methodology”.
3. Fill in “Code” (Latin letters, digits and underscores; it cannot be renamed), “Name” and “Kind”. A “Library” methodology is one whose formulas other methodologies refer to. The “Bespoke” kind has no binding rule.
4. If needed, choose “Group” (for grouping in the list only).
5. Click “Create methodology”.

![The “New methodology” dialog with the “Code”, “Name”, “Kind” and “Group” fields](img/admin-howto/a11-methodology-new-dialog.webp)

**Result:** the methodology appears in the “Methodologies” list with the “Versions” column.

**If it does not work:**
- The code is already used by imports or bindings. Choose another code before you start: it cannot be renamed.
- The kind you need is not clear. Check which kind fits your case, and see section [A8](a08-detali-i-svyazi.md) if your question is about links.

### A11.11. How to create a methodology version and open its script

Goal: prepare a new methodology version, edit its script and publish it.

**Who can:** a role with the permission to publish methodologies.

1. Open the methodology in the list and click “Versions”.
2. Click “New version”.
3. Click “Open script editor” to edit the script, its tests and the required input columns.
4. Set the “Modes”: “Arithmetic”, “Calendar convention”, “Trace level”. Click “Save modes”.
5. Click “Publish”. Before publishing, the system compares the modes: they change every number of the version.
6. To delete a draft, click “Delete draft”.

![The methodology versions: the “New version”, “Open script editor”, “Publish” buttons, the table of versions and the “Modes” block](img/admin-howto/a11-methodology-versions.webp)

**Result:** the published version is used in calculations from the date you set. A draft is not used until it is published.

**If it does not work:**
- Publishing is blocked. Open the script editor and check the tests and the required input columns.
- The version does not calculate. Check the “Effective from” date on the versions page.

## Units of measure

### A11.13. How to add a unit of measure

Goal: create a unit that template columns will use.

**Who can:** a role with the permission to manage units.

1. Open “Units of measure” in the “Configure” group.
2. Click “New unit”.
3. Fill in “Code” (Latin letters, digits and underscores; it cannot be changed later), “Symbol” (shown next to values, for example “kg”), “Name” and “Dimension”.
4. Fill in “Factor to base” — the multiplier to the base unit of the dimension.
5. Fill in “Offset to base” only for temperature units (°C to K). For other units it is zero.
6. Click “New unit” at the bottom of the dialog.
7. To check the conversion between units, click “Check a conversion”.

![The “New unit” dialog with the “Code”, “Symbol”, “Name”, “Dimension”, “Factor to base” and “Offset to base” fields](img/admin-howto/a11-unit-new-dialog.webp)

**Result:** the unit appears in the list with the “Dimension”, “Base unit” and “Factor to base” columns.

**If it does not work:**
- The conversion does not match. Check the factor and the base unit of the dimension.
- The unit is not used anywhere in the list. This is normal: it has not been chosen in any column yet.

## Gas composition

### A11.14. How to create a gas stream

Goal: create a stream for which the gas composition by component is kept.

**Who can:** a role with the permission to manage gas composition.

1. Open “Gas composition” in the “Configure” group.
2. Click “New stream”.
3. Fill in “Name” (required). The “Number” is assigned automatically.
4. Choose “Location”: “Onshore” or “Offshore”. The “Hidden in lists” checkbox hides the stream from lists.
5. If needed, fill in “Group” and “HMB document”.
6. Click “Save”.

![The “New stream” dialog with the “Name”, “Number”, “Location” and “Hidden in lists” fields](img/admin-howto/a11-gas-new-dialog.webp)

**Result:** the stream appears in the “Gas composition” list with the “Versions” column.

**If it does not work:**
- The stream is not saved. Fill in “Name”.
- The stream is not visible in the list. Check the “Hidden in lists” checkbox.

### A11.15. How to check the sum of a gas composition

Goal: find streams where the sum of components is not 100 %.

**Who can:** a role with the permission to view gas composition.

1. Open “Gas composition”.
2. Look at the counters above the table: “Σ not 100 %”, “Σ below 90 %” and “No composition”. The limit 90 comes from the sum rule of the registry: the field “Probably incomplete below” on its “Rules” tab. If the field is empty, 90 is used.
3. Click a counter to show only those streams.
4. Open a stream to correct the composition or add a version.

![The gas composition: the counters “Σ not 100 %”, “Σ below 90 %”, “No composition” and the “Σ check” column](img/admin-howto/a11-gas-list.webp)

**Result:** the list shows only streams with the problem. The “Σ check” column shows which streams pass the check.

**If it does not work:**
- The counter does not filter. Refresh the page.
- The sum is “not 100 %” after the correction. Check the component values: rounding away from 100 % also counts as a deviation.
