# F399, Report datasets: what the change touches

Base `17dc7298`. "Read" = seen in the code, not run. Nothing here was measured.

**What is there**
- A dataset = view `rpt.ds_<Code>`, a UNION ALL of sources. Shapes (`ReportDatasetSourceShape`): Wide 0, MonthRows 1, PermitFact 2, CalcSubject 3. All start from cells of documents, 3 from a calculation stream.
- Permits and registries come in **only as joins** (`ReportDatasetJoinKind`: PermitHeader, PermitTable, Registry, TemplateTable), and a join adds no rows: LEFT JOIN by a key of the source. So a permit no document uses is in no dataset.
- The views the new bases need: `rpt.pt_<Type>` and `rpt.pt_<Type>_<Table>` are always built; `rpt.reg_<Registry>` **only on demand**, today when a join is described (`DescribeJoinAsync`), and is kept up to date from then on (`rpt.usp_GenerateRegistryViews` in `Sql/17-rpt-datasets.sql`). They leave out only deleted entries; drafts and entries out of force are in, with `_IsActive`, `_ValidFrom`, `_ValidTo`. `_ProjectId` is always NULL there.

**Model.** `Domain/Entities/ReportDatasets/ReportDatasets.cs`, `ReportDatasetConfiguration.cs`. ⚠ `CK_ReportDatasetSource_Shape` allows only 0..3, `CK_ReportDatasetSource_CalcSubject` gives codes their places, the constructor requires template, sheet and table: new shapes need **one migration** (check constraints and one column).

**Writers.** `SaveReportDatasetHandler`, `PublishReportDatasetHandler`, `ReportDatasetLifecycleHandlers`, `ReportDatasetStore`, trigger `TR_ReportDatasetSource_Immutable`; `ReportDatasetSpec` is also the format of export (`GET {id}/export`) and of the import, old files must be read.

**Generator (SQL).** `usp_BuildDatasetSelect` (branch, service columns, joins, filter), `fn_DatasetSourceView`, `fn_DatasetJoinView`, `usp_DescribeDatasetSource`, `usp_DescribeDatasetJoin`, `usp_CheckDatasetJoin`, `usp_PreviewDataset`, `usp_DatasetViewState`, `usp_GenerateDatasetViews`, `usp_DatasetOutOfRangeRows`, `v_DatasetColumn`. `fn_DatasetYear*` and `usp_DatasetYearSource` are for year sheets only and stay.

**Readers.** SSRS and other consumers of `rpt.ds_*` (D-53: a contract, columns are only added), `ReportDatasetColumnChain`, `ReportDatasetCoverageRules`, `RegistryFieldReaderStore.ListReportDatasetUsesAsync` (a field in use cannot be retired: must know the new bases), `SourceDeleteImpactProviders`, health check, `UsageKinds`.

**Jobs.** `ReportViewsJob` (rebuild after publication of a template, permit type, registry), `DatasetRangeCheckJob` (bounds in months: has no sense for a base without a month), order: registry views first, then datasets.

**Months.** Every branch has `_PeriodKey`. A permit has none: it is in force from..to. The new bases must say what stands in `_PeriodKey` (design, "Time").

**Rights.** View/Edit/Publish/PreviewData of `ReportDataset.*`. A preview asks for a project and is written to the security journal; permits and registries belong to no project. The right to read them has its own permissions (`Registry.View`, `GasComposition.View`): see design, "Rights".

**Interface.** `features/reportDatasets/*`: AddSourceModal, SourceTablePicker, SourcesPanel, JoinsModal, MappingMatrix, SourceFilterModal, SourceTimeline, CheckResult, PublishDatasetDialog, DatasetPreviewPanel, CoverageCard; tablet and phone widths.

**Texts and documents.** Seed files `RDS-*.sql` (one new file for this card), guide pages, `docs/design/report-datasets/PLAN.md` stays the plan of the first version.

**Tests that will speak.** `ReportDatasetValidatorTests`, `ReportDatasetLegacySpecJsonTests` (old JSON), `ReportDatasetJoinTests`, `ReportDatasetViewTests`, `ReportDatasetCalcSubjectSourceTests`, `ReportDatasetsApiTests`, `RegistryFieldRetirementSqlTests.Elsewhere`, `ServiceAccountLeastPrivilegeTests`, `EndpointCoverageTests`, `SeedTests`, e2e `reportDatasets*.spec.ts`.
