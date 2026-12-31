# F400, methodologies: what the change touches

Base `17dc7298`. "Read" = seen in the code, not run. "Proven" = a test in the repository says so (named). Nothing here was measured.

**Reading today (`src/`)**
- Text to tree: `Ecr.Scripting/Parsing/ScriptParser.cs`, `Binding/ScriptBinder.cs`, `CompiledScript.cs`. Functions and their modes: `Ecr.Expressions/Functions/DialectCatalog.cs`.
- Registries, permits, gas: `Ecr.Expressions/Evaluation/RegistryForms.cs`. No row passes: `Accumulator.Outcome` gives **0** for REGSUM and REGCOUNT, blank for REGAVG/MIN/MAX, `RegOne` gives `#N/A`. ⚠ The class is shared by methodologies of both engines **and by formulas of template cells**.
- Snapshot of registries: `RegistrySnapshotLoader.cs` reads whole registries in 5 commands (links, definitions, keys, entries, values), whatever the number of rows; `RegistrySnapshot.Create` leaves out drafts, entries not in force on the last day, and parts of a hidden owner. The hidden entries are in memory at that moment and are thrown away.
- Tables of the same document and month: `ScriptRuntime.LoadAliasAsync` → `ScriptEvaluationContext` (`$agg`). A table the document does not have gives no rows, so `Sum` = **0**, `Count` = 0, `Any` = false.
- Source document: `SourceDocumentForms.cs` (DOCVALUE), `SourceDocumentLookups.cs`, `SourceDocumentReader.cs`. Only templates with one document per project, only the month calculated, only month columns, not columns of the type Calculated (F332). Gives a cause: `SourceDocumentMiss`.
- PI: `ReferenceStreamForms.cs` (STREAMVALUE), literal stream; script of a calculation stream. Results of other methodologies: `ScriptRuntime.LoadCalculatedAsync`, same document.
- `NumericMode` Legacy turns x/0 into 0, with the mark "masked" in the trace (`CalculationSteps.FinishStep`).

**Writers of what is watched**
- Publication (`PublishMethodologyHandler`, `MethodologyRegistryUseBuilder`, `RegistryReadResolver`, `ScriptReadFields`, `ScriptDerivedRules`): `cfg.RegistryUse` (SourceKind 1), `cfg.FormulaDependency` (SourceKind 2, DependsOnKind 6), `calc.MethodologyReadTable`, `calc.MethodologyReadField`, `calc.MethodologyDependency`, `calc.MethodologyImport`. ⚠ `CK_FDep_Source` lets a methodology version write only kind 6 with a template (no PI kind, no offset of the month); `calc.MethodologyDependency` holds two methodologies, no document or month.
- Start-up completion of old versions: `MethodologyRegistryUseBackfill`, `MethodologyReadFieldsBackfill`, `SourceReadEdgesBackfill`, `MethodologyArgumentsBackfill` (`ReadersStartupStep`).

**Readers of what is watched (jobs)**
- `DependencyGraphProvider` and `MethodologyRegistryEdges` (graph of documents, cycles) (a document read is always "same month"; readers are found by the word DOCVALUE), `MethodologyReaders`, `EditAutoRecalculation`, `AddedOrDeletedRows`, `ReaderMonthMarks`, `RegistryMonthMarks`, `RegistryImpactRecalculationJob`, `CalcSubjectInputEdges`, `SourceEmptyMonths`, `ScriptFreshnessScope`, `StaleFormulaRegistries`, the submit gate (`SourceCascadePendingGate`).
- Scope in time: `ScriptRegistryScopes` (month / year / all; unproven = all).

**Results and reasons**
- `TraceRecorder`, `CalculationSteps`, `calc.CalculationIssue` (Kind, StepCode, ErrorCode ≤ 16, Reason ≤ 400), `RegistryMiss` → `RegistryMissTexts` → `GetCalculationIssuesHandler`, `GetCalculationStepsHandler`, `GetTableSliceHandler`, `ScriptPreviewRunner`, `CalcSubjectEvaluator` (`calc.CalcSubjectIssue`), the report views `rpt.cs_*`.

**Months.** Approved months keep their content (R4); open and closed ones are recalculated by the usual rules. A new reason needs a new run: nothing changes by itself on the day of the upgrade.

**Rights.** Save/validate/preview: `MethodologyVersionScope` with the permissions of the handlers; tables for suggestions: `Calculation.View`. A calculation reads without the rights of a person; a preview and a suggestion are shown to one. The catalogue must therefore filter by the person (names) and never give values.

**Exports and imports.** `ExportMethodologyPackageHandler`, `ImportMethodologyScriptPackageHandler`, conversion of formulas (`Scripting/Migration`), comparison of numbers (`ScriptParityRunner`: must run under the same rule on both sides).

**Editor.** `features/methodologyScript/*` (`scriptCompletion.ts` takes columns, functions, DOCVALUE arguments; it offers **no registry, field, permit, gas, stream or entry code**), `features/expressions/sourceArguments.ts`, `GetScriptTablesHandler`, `GetExpressionMetadataHandler`.

**Texts and documents.** Seed feature file of the section (en/ru/kz, `#UiChanged` for changed ones), `docs/user/methodology-script.md` 9a, 13, 14.1, 16, 17, 18, 19, guide pages, `FEATURE-PERMITS.md` "Прогалини".

**Tests that will speak.** `RegistryAggregateFunctionTests`, `ScriptEnvironmentCheckerTests`, `SgFlaringBindingEngineTests`, `Hse301GoldenTests`, `ClientServerEquivalenceTests`, `DialectCatalogTests`, `RegistryUseExtractionTests`, `PermitFormulasModeTests` (cells: must stay as they are), `DependencyGraphMethodologyReadGuardTests`, `EndpointCoverageTests`, seed text guards.
