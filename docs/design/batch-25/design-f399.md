# F399: Report datasets that start from a permit, a registry or a gas composition

**Today** a source is a table of a document or a PI calculation; permits and registries only add columns to its rows. So a permit without a document cannot be reported. **Everything there stays**: the four shapes, joins, saved JSON, view names, column order.

## New bases

| Base | One row is | Read from (exists today, except gas) |
|---|---|---|
| Permit | one permit (one version of its validity) | `rpt.pt_<Type>` |
| Table of a permit | one row of the table; the permit's own fields come along | `rpt.pt_<Type>_<Table>` + `rpt.pt_<Type>` |
| Registry | one entry | `rpt.reg_<Registry>` |
| Gas composition | the level chosen: flow, variant or component | the registry views of the roles `gas.*`, flow → variant → component |

A source keeps the base **by codes** (gas by role). Existing joins work on the new bases too: from a permit to the registry it points to. The choice of bases, fields and links comes from the catalogue.

**Drafts and those not in force: always asked, never guessed.** Two switches with no default: "Drafts: leave out / show", "Not in force: leave out / show". The source cannot be saved as complete until both are answered; the check says which. `_IsActive`, `_ValidFrom`, `_ValidTo` are always in the view, so a report can tell them apart.

**Time.** A permit has no month. Two forms, the author chooses:
- *as it is*: one row, `_PeriodKey` empty; "in force" is judged on the day the report runs;
- *one row for every month in force*: from and to are then required (at most 120 months), `_PeriodKey` is filled, "in force" = on the last day of the month, the rule of the calculations. Numbers repeat in every month: the preview says so.

`_ProjectId` and the document columns are empty: such rows belong to no project. A report that filters by project does not show them, and the check says that.

## Rows multiply: said before publishing

1. **From the links, at once, no command:** the catalogue knows each link as one or many. "Flow → variant → component: a flow stands in as many rows as it has components."
2. **Counted, on request and always in the publishing dialog:** rows of the base, rows after each step, the largest number of rows for one base row, base rows that find nothing.

   `12 flows → 31 variants → 402 rows. One flow stands in up to 58 rows. 2 flows have no variant.`
3. **Columns that repeat** (a number of the flow in rows of components) are marked in the mapping: "SUM over this column counts it up to 58 times". Publishing then needs a tick "I know"; the tick goes to the journal with the numbers.

Two tables of one permit side by side would give each row of one with each row of the other. This is refused with the way out: two sources of one dataset, or one table as the base. For today's bases a join still adds no rows; `usp_CheckDatasetJoin` stays.

## Rights

Edit and publish as today. A preview of a new base shows data outside any project, so it needs also the right to read that thing (`Registry.View`, `GasComposition.View`), checked on the server, and is written to the security journal as today. The mandatory project of a preview is not asked when every source chosen is a new base.

## Portions (each at most 800 lines)

| # | What | Red test first | Price: commands for 1 / 1,000 rows |
|---|---|---|---|
| 1 | Model: shapes 4 to 7, column `BaseJson` (codes, two answers, form of time), checks, export and import of JSON, validator. **One migration** | `ReportDatasetValidatorTests.A_permit_source_without_an_answer_about_drafts_is_not_complete`; old JSON unchanged | save as today; no reading |
| 2 | Generator: permit, table of a permit, registry; describing, preview | `ReportDatasetPermitBaseTests.A_permit_no_document_uses_is_in_the_dataset` | describe 1 / 1, preview 1 / 1 |
| 3 | Gas composition: three levels, by role | `ReportDatasetGasBaseTests.A_variant_without_components_is_shown_with_a_note_not_lost` | 1 / 1 |
| 4 | One row a month in force | `…A_permit_that_ends_in_June_has_no_row_for_June` (last day of the month) | 1 / 1 |
| 5 | Multiplication: numbers, repeated columns, tick in the publishing dialog | `ReportDatasetGrainTests.A_flow_with_58_components_is_told_before_publishing` | 1 per source, ≤ 12, for any number of rows |
| 6 | Editor (critique.md); needs the catalogue | e2e: from "Permit" to a published dataset by keyboard | 1 request for the catalogue |
| 7 | Uses: a field in a dataset cannot be retired; column chain; rebuild after a change of type or registry; guide pages | `RegistryFieldRetirementSqlTests.A_field_a_permit_dataset_shows_is_named` | +1 / +1 in the check |

Order 1, 2, 5, 6, then 3, 4, 7: after 6 the owner can work with permits. **7 must be in the same release as 2**, or a retired field empties a report without a word.

**Pages.** The registry views gather the values of each entry by its key (`UQ_RegistryValue` starts with the entry): a report over all entries reads in proportion to them, in one command. To measure before portion 2 is done, on 1 and 1,000 permits, with ceilings in the test. A filter on a field value does not seek there: if a large registry is too slow, the answer is an index or a stored form, not now.

**Way back.** Portion 1's `Down` refuses while a source of shape 4 to 7 exists and names the datasets; without them it drops the column and restores the checks. 2 to 4: the older generator does not know the shapes, so those datasets are archived first (`usp_ArchiveDataset`); others are untouched. 5 to 7: remove. The migration waits for the token (stream B has it).

**Not proven:** that `usp_BuildDatasetSelect` accepts views without a document in every place (its rule for PI calculations, `_ProjectId` empty and `_SourceTemplate` empty, looks reusable); the time of the numbers in point 2 on a large base (limit 300 s as for joins today, then "not counted" and no publishing without a tick).

## Open decisions of the owner (both cards)

| # | Question | Recommended |
|---|---|---|
| 1 | Hidden permit or variant, or none chosen: a reason instead of 0, also in the mode Legacy that repeats the old system? | Yes, in both modes. A component missing in a visible composition stays 0 with a note |
| 2 | May an author say "if it is not there, take 0"? Until now errors cannot be caught in methodologies | Yes, `IfAbsent`, only for "not there" |
| 3 | A computed name of a template or registry | Only from a closed list in the script; open names refused |
| 4 | Documents of another project in a script | No; only the same project, as with DOCVALUE |
| 5 | Permits in a report: one row, or one row for every month in force | Both, "one row" offered first; the author chooses |
