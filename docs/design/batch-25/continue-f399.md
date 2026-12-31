# F399: how to go on after the permit slice

State of 31.12.2026. Base: `lane/pc2-b25-datasets-2` @ `95f69ce67` (portion 1 and the permit slice of portion 2, on `abbbe1ffc`). Line numbers are of that commit. The design is `design-f399.md`; its table of portions stays valid. Points marked "proposal" are not decided and not tried.

## What works now

| Shape | Base | State |
|---|---|---|
| 4 | permit | check, preview, publication, joins; no test run on this head yet |
| 5 | table of a permit | kept in a draft, refused with `rds.check.baseNotBuilt` |
| 6 | registry | the same |
| 7 | gas composition | the same, portion 4 of the design |

## Where a new shape goes in

`SQL` = `src/Ecr.Infrastructure/Persistence/Sql/17-rpt-datasets.sql`, `H`, `B`, `V` = `ReportDatasetHandlers.cs`, `ReportDatasetBase.cs`, `ReportDatasetValidator.cs` in `src/Ecr.Application/ReportDatasets`.

| Place | What to do |
|---|---|
| SQL 851-887 | reads `BaseJson`: codes, drafts, in force, refusal of month bounds. Only shape 4 gets its code here, the others stop with an error |
| SQL 888-903 | name of the view; error when it doesn't exist |
| SQL 905 | shared name of the view |
| SQL 919-936 | service columns that may be mapped; project, document and month as typed NULL |
| SQL 1006-1030 | joins of a source with a base; holds for all shapes from 4 on |
| SQL 1092 | "permit valid at period end" and template versions are refused |
| SQL 1213, 1264, 1379 | service values, order, `_SourceTable` |
| SQL 1839 | the months of the preview don't hide these rows: today only `Shape = 4` |
| SQL 2100-2118 | rows outside the bounds of months: only sources with bounds are read there, so the new shapes are skipped; nothing to do |
| H 261 | which view is described for the check |
| H 336-339 | `NotBuilt`: take the finished shape out here, in the LAST commit of the slice |
| H 345-400 | the right to the base and to each join, one answer for "missing" and "not open to you" |
| H 420-434 | `RequireBuilt`; the second one, for a single shape, is asked by the list of columns, which has no field for a permit type yet |
| V 273, 278 | view missing, view name shared |
| B 97-111 | which codes each shape needs (done for all shapes) |

**Caution:** `@Shape = 4` of `rpt.fn_DatasetSourceView` (SQL 37) is the view of the months, not a permit. Never pass 4 to 7 to it; branch before the call.

## Slice "table of a permit" (5)

1. View: `rpt.fn_DatasetJoinView(1, <type>, <table>)`; it is generated already, joins read it.
2. **Owner.** A row often says "active, no end" while its permit is a draft. Drafts and "in force" are asked of the row AND of its permit. Look first whether the view of the table carries the state of the permit. If not, join the view of the permit by its key in the generated select (proposal), or add `_OwnerIsActive`, `_OwnerValidFrom`, `_OwnerValidTo` to the view as the design says. The second way also touches today's joins, so prove that their datasets stay the same.
3. Day: `ValidFrom` empty or `<= D`, and `ValidTo` empty or `> D` (first day NOT in force, as `RegistryResolver`).
4. Deleted rows and rows of a deleted permit never come.
5. Rights: the registry of the table and the registry of the header; `PermitTableRegistriesAsync` and `PermitTypeRegistriesAsync` give both.
6. Shared name: ask `rpt.fn_PermitViewShared` twice, `(type, table)` and `(type, NULL)`; it compares one view only.
7. A join of another table of the same permit is refused with the way out of the design (two sources, or one table as the base).

Red tests: a row of a draft permit is left out with it; a row of a permit that has ended; a row of a deleted permit; another table of the type isn't mixed in; header open and table closed, and the other way round; two tables side by side; preview equals the published view.

## Slice "registry" (6)

- **First** the repair of the view that a mere look creates (with the coordinator). A view is created at publication only.
- View: `rpt.usp_GenerateRegistryViews` (SQL 2193). Before the first publication there is none, so the check has to describe the fields from the definition (proposal), and the preview says that it needs the view.
- Rights: `RegistryIdsAsync` and the same rule. No owner, so only the entry's own state.
- Red tests: an imported registry has its view after the publication and none after a check; a deleted, a draft and an ended entry; a closed registry.

## After that

| Portion | Known already |
|---|---|
| 3, uses | `RegistryFieldReaderStore.cs:565` searches only `JoinsJson`: a field used through `BaseJson` isn't found, so it could be retired and the report goes empty without a word. The design wants this right after portion 2 |
| 4, gas composition | codes are kept by role; the owner's chain is component, variant, flow |
| 6, editor | a field for the permit type in the request for the list of columns; the names of the sources are done |
| 7, a row for each month | the validator refuses this form until then |

## Small things open in the permit slice

- `_LastDay` and the `_Owner…` columns of the design are not in the view.
- A field deleted from the registry gives NULL by the code; no test.
- The order of permits in a preview isn't fixed when there are more rows than the limit.
- The runbook 9.1 lacks one sentence: export the description of the dataset before step 2, because the numbers in "continues" are not renumbered.
- Published revisions with a new source block the way back of `RDS04`; this is decided, not a fault.
- Not measured: the design asks for the cost on 1 and 1,000 permits, with ceilings in the test.
- Kazakh texts need a reader.

## Tests

Permit slice: `ReportDatasetPermitBaseTests` (Infrastructure) and `ReportDatasetPermitSourceTests` (Application) are the patterns to copy; `Only_a_permit_is_read_so_far` has to be changed with every finished shape, `The_numbers_of_the_answers_do_not_change` never. Around it: `ReportDataset*`, `ReportRegistryView*`, `WayBackWithStatistics*`, `ReportDatasetsApiTests`, `OpenApiSnapshotTests`, all of Architecture.
