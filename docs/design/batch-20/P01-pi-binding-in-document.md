# P01. Binding a cell to a PI tag in the document, also in year tables

For a decision by the owner. Read from the code at `1719e94a9`; nothing was built or run.
Everything here is **by reading**, except the numbers marked "measured" (existing report `docs/build/perf/D603-cell-binding-perf.md`, not repeated by me). All names are invented.

## The decision

**May a person with a special right bind a cell of one document to a PI tag, so that it acts in this document only, where the template allows it?**
Default: **yes**. Year tables come first, because without them the function works in no real table.

## What is wrong today

| # | Today | Where |
|---|---|---|
| 1 | "Bind to PI..." in a document creates a binding of the **template**: it acts in every document of that table | key is column + row, `CellSourceBindingConfiguration.cs:57-60`; written to all documents, `MaterializeCollectedDataJob.CellBindings.cs:174-177, 361-366` |
| 2 | Bound to a row that a person added in one document, the collection **creates that row in the other documents too** | such a key is accepted, `CellBindingHandlers.cs:194-197`; a missing row is created, `IntegrationCellPatcher.cs:676-680, 745-748` |
| 3 | The same binding is lost with the next template version: only rows of the template are copied | `TemplateVersionStore.CellBindings.cs:63-64` |
| 4 | Every table with a year layout is refused, and only after the dialog was opened: the button does not ask first | `CellBindingHandlers.cs:189, 321-334`; `DocumentGrid.tsx:2506-2526` |
| 5 | A number typed by a person is not looked at: the next collection replaces it unless it is marked as a manual value | `IntegrationCellPatcher.cs:633-643` |

## The setting

One yes/no per table, "Binding to PI in the document", **off** for all existing tables. It can be changed only in a draft, like the other table settings (`TableDefHandlers.cs:162`).
- Next version: the version copy takes the whole table description (`TemplateVersionStore.cs:231-275`), so the setting moves along by itself; a test holds it. Also needed: the template package (export and import) and the table editor. The setting `ZeroInputMonthGivesZeroResults` shows the size: about 12 source files.
- Publishing refuses nothing new. Copying a version, publishing it and deleting a column must touch **template** bindings only (`TemplateVersionStore.CellBindings.cs:44-66, 84-130`; `CellSourceBindingStore.cs:151-164`).
- Switched off in a later version: nobody can add bindings; those that exist keep working and can be removed. A number must not stop silently.

## The right

Today's right `Integration.Manage` does **not** fit: it also opens the connections and their secrets, it is marked dangerous (`00-prelude.sql:91`), and of the built-in roles only the system administrator has it (`99-epilogue.sql:376-392`). It also needs the grant Manage on every project that uses the column (`ColumnProjectGrants.cs:38-68`).

Proposed: a new project right **`Document.BindSource`**, not dangerous, and a built-in role "PI data binding" that holds it (as was done for `RegistryDeleter`, `00-prelude.sql:864-882`). Seed only, no migration. The system administrator gets it through the general rule (`:686`).
- **The owner of a project** has it in the own project without any role. Today "owner" is only a field: it is set by whoever may manage the project (`ProjectWindowHandlers.cs:442-513`; the period administrator can, `00-prelude.sql:697`, with the grant Manage), and the access rules do not read it. So no system administrator is needed.
- Others get the role for one project; role scopes already work this way (`AccessProfile.cs:742-746`).
- **The server checks, in this order:** the document is visible; the right in this project; the setting of the table; the person may write this cell (otherwise a binding would write where the person may not); the column is numeric and not calculated; the tag is **already collected**. A new tag stays with the administrator.
- The dialog reads the list of sources through a route for administrators (`BindingModal.tsx:85`), so it needs its own small list: tag names only, no connections.
- Template bindings keep today's right.

## What a binding applies to

`ext.CellSourceBinding` gets an optional document. Empty = template = all documents. Filled = only this document, and **it wins** over the template's for the same cell. When it is removed, the template's acts again.

| What happens | The document's own binding |
|---|---|
| Row added by a person | Can be bound; the key of the row is the same in all months of the year |
| Row deleted | Switched off in the same transaction. Otherwise the next collection would create the row again (`IntegrationCellPatcher.cs:745-748`) |
| Document deleted | Deleted with it, after its values and manual marks (`DocumentDeletionStore.cs:387-400`) |
| Document copied | A whole document cannot be copied today. A sheet copy gets nothing: the collection writes to originals only (`MaterializeCollectedDataJob.CellBindings.cs:244-247`) |
| Moved to another template version | Moves in the same transaction through the column map that waiting values already use (`DocumentVersionMigrationStore.cs:3439-3446`). With "from month X" only bindings of month X and later move. A binding without a counterpart is switched off and **named in the preview** |
| Next year | Does not go along: documents are not carried over (`ProjectSuccessorFactory.cs:76`). Template bindings stay, the template version is the same |

## Year tables

**What the refusal protects from.** A year table is one table for the year, and each cell is kept in one month, its owner (`MonthColumnRouter.cs:478-497`). The binding code does not know owners in four places:
1. A person cannot type over a bound cell: always refused (`PatchCellsHandler.FormulaOverride.cs:366-372`).
2. "Return to the PI value" looks in the opened month, not in the owner month (`:261-265, 302-305`).
3. The hint does the same: in July the March cell would say "no value yet" (`GetTableSliceHandler.cs:972-974, 1026-1040`).
4. The collection compares with the cell of its own month (`MaterializeCollectedDataJob.CellBindings.cs:203-218`).

| Layout | What breaks | Smallest change |
|---|---|---|
| **Months in columns** | The number itself **already goes to the right place**: the March window is written in the March month, which owns that column (`CellWindowRule.cs:47-55`, `MonthColumnRouter.cs:485-493`). Broken are 1, 2 and 3 | Marks, return and hint use the address of the owner. This already exists for calculated columns (`ComputedColumnOwners.cs:26-38`); add the bound ones |
| **Months in rows** | Refused twice, also as "not a month column" (`CellBindingSupport.cs:219-229`). The cell is kept in the first month of the year (`MonthColumnRouter.cs:496`): 1 to 4 all break. When January closes, a March number would be refused, because the state of the owner month is asked (`IntegrationCellPatcher.cs:808-837`) | The month comes from the **row** (`RowMonths.cs:34-40`). The March window writes that row; compared and marked at the owner; the state asked is that of March, as for a person (`AccessDecisionService.cs:2276-2285`) |
| **One table per period** | In a year template a cell without a month is **one cell for the year** (`YearSharedTables.cs:15-22`). Twelve months would write it in turn, and the last job would win | Same rule as for today's field mappings: the newest month with data decides (`MaterializeCollectedDataJob.SharedValues.cs:14-18, 97-200`). Until that step: refused with its own text. In a template with a copy per month the month is simply the opened period |

**Approved and submitted months: nothing new.** The number goes the same way as every collected number. If a month that shows the cell is approved, it waits for a decision in `ext.WaitingCellValue`; the approved number never changes. Binding a cell of an approved month is allowed, and the dialog says that the value will wait.

## Price

Per job (one source, one table, one month). Measured: a repeated collection costs **11 commands** with 500, 2 000 and 5 000 documents, 2 tags; that test had a year project **without** a year layout.

| | 1 document | 1 000 documents |
|---|---|---|
| Nothing new, tags of the template | 7 + 1 to 3 per tag | the same |
| Nothing new, **each document its own tag**, code as it is | 8 to 10 | **1 007 to 3 007**: every tag is read separately (`MaterializeCollectedDataJob.CellBindings.cs:433-448`) |
| The same, 100 tags in one read (to build with step 3) | 8 to 10 | about 17 to 37 |
| New numbers in a year table, code as it is | + at least 3 | **+ at least 3 000**: table, document and values are read per document (`IntegrationCellPatcher.cs:533-537, 673-674, 1261-1277`) |
| The same, when the owner is the written month (step 1) | normal batch | normal batch: 200 tables or 1 000 cells per transaction (`MaterializeCollectedDataJob.CellBindings.cs:1112-1115`) |

- With one source per plant unit there is one job per source, as for field mappings today: the work grows with sources, not with documents.
- Finding the jobs joins bindings with all documents and months (`MaterializationTargets.cs:415-436`). 12 000 own bindings and 12 000 table months would be 144 million pairs. So the document must be in the join, and own bindings are grouped by document first.
- **Indexes.** Collection: `IX_CellSourceBinding_Table`, with the document added. Opening a document: new unique `UQ_CellSourceBinding_Document` (document, table, column, row; active only) with the window included; one more command, only for tables with the setting. The template index `UQ_CellSourceBinding_Cell` gets "document is empty". Own bindings do not go into the memory cache of the template version (`CellSourceCatalog.cs:19-25`).
- **Growth.** 1 000 documents, 10 bound rows, 12 months = 120 000 bindings, roughly 40 MB with indexes (estimate). Stored PI values: one per bound cell, as today.

## What the person sees

The PI mark, the hint and "Where this value comes from" stay. The hint adds "bound in this document" or "bound in the template", by whom and when. If a typed number is in the cell when it is bound, it **stays as a manual value**, and the dialog says so. Typing over a bound cell needs `Document.OverrideFormula`, which only the system administrator has at first (`00-prelude.sql:129-134`); the dialog warns about it. All texts en/ru/kz; English drafts:

| Case | Text |
|---|---|
| Setting off, or no right | No button. In "Where this value comes from", only for holders of the right: "Table {table} does not allow binding in a document. A template administrator can allow it in the next version of the template." |
| Server: setting off | "The cell was not bound: the template does not allow this for table {table}. Ask a template administrator to allow it in the next version." |
| Server: no right | "The cell was not bound: you need the right to bind PI data in project {project}. The project owner has it, or an administrator can give you the role 'PI data binding'." |
| No write access to the cell | "The cell was not bound: you may not enter data in {column}. Ask for write access first." |
| Year cell without a month | "This cell holds one number for the whole year, and a tag gives one per month. Bind a cell that belongs to a month." |

## Order of delivery

| Step | Contents | Migration |
|---|---|---|
| 0 | Hide the button in the document until step 3; today it binds for all documents | No |
| 1 | Year tables, months in columns, for bindings made in the template; written in batches. **Can go first alone** | No |
| 2 | Months in rows; after it the year cell without a month (newest month decides) | No, the month of a row exists |
| 3 | Setting + document's own binding + right and role + button; reading 100 tags at once | **Yes, one.** Another migration is first in the queue; this one is written only when its turn comes |

The migration, in words: one column on `cfg.TableDef` (default 0), one empty column with a foreign key on `ext.CellSourceBinding`, two indexes rebuilt, one new. No data is moved; both tables are small. Going back is refused while own bindings exist.

## Tests

| Step | Red first, then green |
|---|---|
| 0 | No button in the grid, also for an administrator |
| 1 | Year layout, 12 windows: each number in its month, one cell per month. In July: hint, typing over and return work for March. March approved: number unchanged, one waiting value. Commands for 1 and 1 000 written documents grow with batches only |
| 2 | March row in a table kept in January, January closed: the number arrives. March approved: it waits. Second run writes nothing. Year cell: jobs in any order give the newest month |
| 3 | Setting: off after the migration, survives copy, publishing and package. Right: owner and role yes; `Integration.Manage` alone, another project, no write access: no, with the text above. Two documents, one bound: the other unchanged, no new row. Own wins; removed, the template's acts. Row deleted: does not come back. Version move, also "from month X": number and mark stay. Document deleted: nothing left. Two people bind the same cell at once: one succeeds. Commands and page reads with 1 and 1 000 documents, each its own tag |

## Questions for the owner

1. **Who is "the owner role"?** Default: the owner of the project, plus the new role. The owner of a single document gets it only through the role.
2. **May this person choose any tag?** Default: only tags that are already collected; new ones are added by the administrator.
3. **A number already typed in the cell:** default: it stays as a manual value until someone returns the cell to PI.
4. **Next year:** default: own bindings are not taken along; what is needed every year belongs in the template.
5. **Setting switched off later:** default: existing bindings go on, no new ones.
