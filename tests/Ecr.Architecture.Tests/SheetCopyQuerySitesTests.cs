using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// RS (копії аркушів, рішення людини 03.11): кожне місце, що читає чи пише <c>doc.TableInstance</c>,
/// <c>wf.ApprovalState</c>, <c>wf.ApprovalEvent</c> або <c>calc.SubmissionSnapshot</c>, ПЕРЕГЛЯНУТЕ на копії аркушів.
/// </summary>
/// <remarks>
/// ⛔ Предмет. Після RS1 ці таблиці мають <c>SheetCopyId</c> (<c>NULL</c> — оригінал), і запит, написаний як «один
/// рядок на (документ, таблицю, період)» чи «(документ, аркуш, період)», мовчки зливає копію з оригіналом
/// (<c>FirstOrDefault</c> бере рядок копії) або падає на дублі ключа (<c>ToDictionary</c>). Сторож тримає перелік
/// закритим: НОВИЙ файл, що звертається до цих таблиць (EF <c>db.TableInstances</c>… або сирий SQL
/// <c>doc.TableInstance</c>…), червоний, доки автор не вирішить, що він робить із копією, і не впише файл сюди.
/// Перевірка в обидва боки: файл, що більше не звертається, теж червоний — перелік не гниє.
///
/// ⚠ «Pending review» — місця, які ще НЕ перероблено під копії (коміти RS 5–8). Звідти файл переходить у
/// <see cref="Reviewed"/> разом із правкою, що його робить копієвідомим.
///
/// ⚠ Коментарі (<c>//</c>, <c>/* */</c>, SQL <c>--</c>) знімаються до пошуку: згадка таблиці в поясненні — не запит.
///
/// Мутаційний доказ (локально, виконано): додати у файл поза переліком (<c>Persistence/SheetCopyQueries.cs</c>) метод
/// <c>db.ApprovalStates.Count()</c> — червоніє <see cref="Нове_місце_запиту_до_таблиць_копій_потребує_рішення_про_копію"/>.
/// </remarks>
[Trait("Category", "LaneGuard")]
public sealed partial class SheetCopyQuerySitesTests
{
    /// <summary>A query of a page that is a stored procedure: read as the files of the program are.</summary>
    private const string IssueCountsScript = "src/Ecr.Infrastructure/Persistence/Sql/18-document-issue-counts.sql";

    /// <summary>Переглянуті місця: що файл робить із копією.</summary>
    private static readonly Dictionary<string, string> Reviewed = new(StringComparer.Ordinal)
    {
        // ✎ perf-phase2: прогрів гарячого документа читає лише ОРИГІНАЛИ (SheetCopyId IS NULL) — зріз копії гріє той самий код.
        ["src/Ecr.Infrastructure/Persistence/Deletion/SourceDeleteImpactProviders.cs"] =
            "перегляд видалення джерела: стан погодження ВСІХ екземплярів аркуша (оригінал і копії) — погоджена копія теж блокує",
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.TypedNumbers.cs"] =
            "F190: a cell a source fills is one of an original, and the state of the original holds it (SheetCopyId IS NULL on both); a number in doubt is counted by its own row, that of a copy too: it is moved with the original",
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.WithoutFormula.cs"] =
            "P61: every sheet by its own state: the number of a copy is held by the approval of that copy, the number of an original by that of the original",
        ["src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.OfProject.cs"] = "F190: originals only (SheetCopyId IS NULL), as FieldMapConversionStore.cs",
        ["src/Ecr.Infrastructure/Persistence/FieldMapConversionStore.cs"] =
            "D-603 крок 10: лише оригінали (SheetCopyId IS NULL) — комірки людини для позначок при переводі на прив'язку",
        ["src/Ecr.Application/Templates/DiscardTemplateVersionHandler.cs"] =
            "integ-pi-binding-next: not a query — table names from the store's list are only grouped into a refusal kind (projects/documents/…)",
        ["src/Ecr.Infrastructure/Jobs/DocumentOpenWarmer.cs"] = "прогрів: лише оригінальні екземпляри таблиць (SheetCopyId == null), відповіді відкидаються",
        // ── копієвідомі (RS 1–4) ──
        ["src/Ecr.Infrastructure/Persistence/ApprovedBindingReads.cs"] = "R4: each approval carries its SheetCopyId, the reader asks for the month of ONE copy (null - the original)",
        ["src/Ecr.Infrastructure/Persistence/ApprovedBindingSetSql.cs"] =
            "R4: a set belongs to a SHEET, whatever copy is approved; the count and the version migration take approvals of the original and of copies alike",
        ["src/Ecr.Infrastructure/Persistence/RowStore.cs"] =
            "цілі (таблиця, копія) у кожному періоді; Q-17 (рік, дзеркала якоря) — лише оригінал",
        ["src/Ecr.Infrastructure/Persistence/ArchiveAwareCellReader.cs"] =
            "архівні екземпляри несуть SheetCopyId; решта — за Id екземпляра",
        ["src/Ecr.Infrastructure/Persistence/SheetMonthApprovals.cs"] = "R4: approvals of the originals (SheetCopyId == null) - a copy has no mirrors of the first month",
        ["src/Ecr.Infrastructure/Persistence/RowMonthAnchors.cs"] =
            "rows of open months kept in an approved first month: tables and approvals of the originals (SheetCopyId == null) - a copy of the sheet keeps its months apart",
        ["src/Ecr.Infrastructure/Persistence/RowMonthFillDoubts.cs"] =
            "a copy of the sheet keeps its months apart after the change too: only originals are compared (SheetCopyId IS NULL)",
        ["src/Ecr.Infrastructure/Persistence/RegistryFieldReaderStore.cs"] =
            "a month is approved only when every included sheet instance has its own approval: matched by sheet and by copy "
            + "(SheetCopyId = the row of the copy, null - the original), so an approved original does not cover an open copy",
        ["src/Ecr.Infrastructure/Persistence/SheetEditGate.cs"] = "applock :c{copy}, стан своєї копії",
        ["src/Ecr.Infrastructure/Persistence/EditAssignmentManagementStore.cs"] =
            "аудит BL-3: подані стани документа рахуються і оригіналу, і копій — передача власника блокується будь-яким поданим",
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.cs"] =
            "I24: is the table of a number still there, whatever copy it is of; the copy itself is read with a lock against its deletion.",
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.Unchanged.cs"] =
            "H20: a decision about any sheet of the month, original or copy, keeps the present run as it is.",
        ["src/Ecr.Infrastructure/Persistence/CalculationResultStore.Year.cs"] =
            "огляд року: екземпляри документа (усі копії) за Id з будівника; зведення групує за (TableDefId, SheetCopyId) — копія окремою таблицею",
        ["src/Ecr.Infrastructure/Security/AccessDecisionService.cs"] = "стан і крок маршруту — своєї копії (SheetKey)",
        ["src/Ecr.Infrastructure/Security/FormulaOverrideFacts.cs"] =
            "manual marks of a table: an instance by its id (the original and a copy each have their own); the marks kept in another "
            + "month are looked for in originals only (SheetCopyId IS NULL), because a copy keeps every cell in its own month",
        ["src/Ecr.Infrastructure/Persistence/OverrideMarkOwnerRepair.cs"] =
            "moves misplaced marks of originals only, to the original of the owner's month (SheetCopyId IS NULL on both sides); the "
            + "marks of a copy were never misplaced",
        ["src/Ecr.Infrastructure/Persistence/TableQueryCellReader.cs"] =
            "filter and sort of one table: everything by the id of the instance, and a sheet copy has its own instance",
        ["src/Ecr.Infrastructure/Persistence/RowLockStore.cs"] =
            "B75: наявні рядки блокування — екземпляр САМЕ своєї копії (SheetCopyId = запиту; NULL — оригінал)",
        ["src/Ecr.Infrastructure/Persistence/WorkflowStore.cs"] =
            "стан, зрізи, журнал — за копією; календар подання — оригінал (копія — коміт 8)",
        ["src/Ecr.Infrastructure/Persistence/RegistryStore.cs"] =
            "NAE purge: «де вживається» id запису в зрізах подання — навмисно в усіх копіях і оригіналі (будь-який зріз блокує); "
            + "ФВ-8.14: документи із записом у комірках — так само в усіх копіях",
        ["src/Ecr.Infrastructure/Persistence/PartialRunInheritance.cs"] =
            "F398: the earliest approval of the month, originals and copies alike: a run leaves out an approved copy too, and its registries are named by copy",
        ["src/Ecr.Infrastructure/Persistence/KeptYearNumbers.cs"] =
            "F419: a kept number and the approval that keeps it are of the same copy (SheetCopyId equal, null - the original)",
        ["src/Ecr.Infrastructure/Persistence/StaleFormulaRegistries.cs"] =
            "fx-registry-use-complete: which tables the document has in the month - originals and copies, grouped to one line per document",
        ["src/Ecr.Infrastructure/Persistence/StepApproverStore.cs"] = "AN-59: подані стани оригіналів І копій документа за період — кожен несе SheetCopyId у SubmittedStepRef",
        ["src/Ecr.Infrastructure/Persistence/ApprovalQueueStore.cs"] = "кандидати несуть SheetCopyId; склад і журнал — своєї копії",
        ["src/Ecr.Infrastructure/Jobs/SubmissionSnapshotRetentionJob.cs"] = "ранжування й зрізи погодження — на (аркуш, копія)",
        ["src/Ecr.Infrastructure/Jobs/CalculationConsistencyChecks.cs"] =
            "правила узгодженості розрахунку: екземпляри оригіналів І копій, проблеми й затвердження — на (документ, таблиця/аркуш, копія); R1 «затверджений місяць» — оригінал",
        ["src/Ecr.Infrastructure/Persistence/CalculationIssueStore.cs"] =
            "AN-69: прохід замінює проблеми на (документ, таблиця, копія); читання — за sheetCopyId, null — оригінал",
        ["src/Ecr.Infrastructure/Persistence/CalculationRowStatusStore.cs"] =
            "R3 F2: статуси рядків — за екземпляром таблиці (оригінал і копія мають власний TableInstanceId); рік — з SheetCopyId екземпляра",

        ["src/Ecr.Infrastructure/Persistence/BindingMonthStore.cs"] =
            "fx-binding-change-marks-months: calculated months - the state of the original and of every copy that has the table; the refusal reads the "
            + "original and every copy, each line carries SheetCopyId",
        // ── лише оригінал (Q5: інтеграція, збір, події джерел, дозволи) ──
        ["src/Ecr.Infrastructure/Jobs/AddedOrDeletedRows.cs"] =
            "today's code of a table by the id of the instance an entry names. Scripts read rows of the original only (ScriptRuntime.LoadAliasAsync), but an "
            + "edit of a copy marks its sheet like one of the original, so a new row of a copy counts too: a month is marked too often, never too seldom",
        ["src/Ecr.Infrastructure/Jobs/SourceFeeds.cs"] = "what a source feeds: the originals only, a collection writes no copies",
        ["src/Ecr.Infrastructure/Jobs/SourceRefreshJob.cs"] = "names of the sources that the rows of a table ask: the originals only, a collection writes no copies",
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs"] = "запис у екземпляр копії відхиляється",
        ["src/Ecr.Infrastructure/Jobs/RecalcIntentHandlers.cs"] =
            "integ-recalc-self-heal: the approval state of the source sheet itself (SheetCopyId == null); a copy is no source",
        ["src/Ecr.Infrastructure/Jobs/MonthSwitchedIntentHandler.cs"] =
            "G10: the submitted sheets a run has changed, the original and each copy with its own state and its own entry (SheetCopyId in the key)",
        ["src/Ecr.Infrastructure/Jobs/MaterializationScheduler.cs"] = "OriginalOnly",
        ["src/Ecr.Infrastructure/Jobs/MaterializationScheduler.PermitRows.cs"] = "OriginalOnly",
        ["src/Ecr.Infrastructure/Jobs/MaterializationScheduler.Windows.cs"] = "originals only (SheetCopyId IS NULL): row windows are not read into a copy",
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.SharedValues.cs"] = "OriginalOnly",
        ["src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.cs"] =
            "огляд b11 №3: обраний документ-джерело зв'язки за рік — лише екземпляри оригіналу (SheetCopyId = NULL), як DocumentSourceStore",
        ["src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.Publish.cs"] =
            "integ-recalc-self-heal: only whether the document has a table bound to the methodology in the year; a publish recalculates the document with its copies, so an original and a copy hold it alike",
        ["src/Ecr.Infrastructure/Jobs/PeriodStateJob.cs"] =
            "P-1123-18: лише факт ЗАТВЕРДЖЕНОГО стану в періоді — оригінал чи будь-яка копія однаково знімає період із прибирання",
        ["src/Ecr.Infrastructure/Jobs/OpenedPeriodRecalculation.cs"] =
            "D-575: лише DISTINCT DocumentId екземплярів відкритого періоду — перерахунок документа сам рахує оригінал і кожну копію",
        ["src/Ecr.Infrastructure/Jobs/OutOfDateMarks.cs"] =
            "the first table of the sheet: an original or a copy, each instance is journalled under its own id; the job calculates all of them; after a change of the header a stored number of any of them counts",
        ["src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.Bindings.cs"] =
            "fx-binding-change-marks-months: DISTINCT tables of a document in a year, the originals and the copies alike",
        ["src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.cs"] =
            "whole document month: every instance counts, original and copies; a table and a row are journalled under their own instance, the job calculates all of them",
        ["src/Ecr.Infrastructure/Persistence/TemplateVersionDiscardStore.cs"] =
            "лише факт існування рядків за аркушем/таблицею версії — і копія, і оригінал однаково блокують відкидання",
        ["src/Ecr.Infrastructure/Jobs/MaterializationTargets.cs"] = "OriginalOnly (адресати й відсутні екземпляри)",
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.cs"] = "OriginalOnly: задача на копію мапінгів не має",
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.CellBindings.cs"] =
            "D-603: OriginalOnly — прив'язки екземпляра задачі й екземпляри документів, у які пише синк, лише оригінали",
        ["src/Ecr.Infrastructure/Persistence/OwnerCellsAtCommit.cs"] = "the original only: the collection does not write into a copy",
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.YearCells.cs"] =
            "pi-binding-year: OriginalOnly - the table of the document in the first month of the year; a copy has no bindings",
        ["src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.cs"] = "OriginalOnly (екземпляри, стан блокування, сирий SQL)",
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.Settled.cs"] =
            "The instance comes from the task (OriginalOnly); a sheet returned to work, a copy too, only leads to one more fold",
        ["src/Ecr.Infrastructure/Jobs/RowWindowFetchJob.cs"] = "OriginalOnly",
        ["src/Ecr.Infrastructure/Jobs/EmptiedWindowCells.cs"] = "originals only (SheetCopyId IS NULL): row windows are not read into a copy",
        ["src/Ecr.Infrastructure/Jobs/RowWindowRefetchJob.cs"] = "originals only (SheetCopyId IS NULL): row windows are not read into a copy",
        ["src/Ecr.Infrastructure/Persistence/RowWindowMapStore.cs"] = "OriginalOnly",
        ["src/Ecr.Infrastructure/Persistence/MonthlyEventTablesReader.cs"] =
            "F337: the months of the originals only (SheetCopyId == null): events are not written into a copy",
        ["src/Ecr.Infrastructure/Persistence/SourceEventViewStore.cs"] = "OriginalOnly (стан блокування)",
        ["src/Ecr.Infrastructure/Persistence/ApprovableMonths.cs"] =
            "months with anything submitted, the original or a copy: they are only locked, so a submitted copy adds a month and never hides one",
        ["src/Ecr.Infrastructure/Persistence/PermitBindingService.Year.cs"] =
            "rows of a permit belong to the original only: its table and its state in the first month (OriginalOnly, SheetCopyId == null)",
        ["src/Ecr.Infrastructure/Persistence/PermitBindingService.cs"] = "OriginalOnly: рядки з дозволу — лише оригіналу",
        ["src/Ecr.Infrastructure/Persistence/PermitDataMonthsReader.cs"] =
            "rule (h): місяці з даними документа для дозволу шапки — лише оригінали (OriginalOnly), як «Перевірити»",

        ["src/Ecr.Infrastructure/Persistence/DirectSourceProjectCheck.cs"] =
            "hse400-direct-ref P1: чи є в проєкті документ шаблону-джерела за рік — екземпляри оригіналу (SheetCopyId == null), як у читачі складу",
        ["src/Ecr.Infrastructure/Persistence/ArchivedSourceDocuments.cs"] =
            "A source is the original of a sheet (SheetCopyId IS NULL), as in SourceDocumentCompositionReader",
        ["src/Ecr.Infrastructure/Persistence/SourceDocumentReader.cs"] =
            "✎ огляд #1111: остання зміна документа-джерела — лише оригінал (SheetCopyId IS NULL), як читання складу в SourceDocumentCompositionReader",
        ["src/Ecr.Infrastructure/Persistence/SourceDocumentCompositionReader.cs"] =
            "HSE400: склад газу для Land — лише екземпляри оригіналу (SheetCopyId == null); копії аркуша складу не дають",
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceGate.cs"] =
            "B80: ворота «лише затверджене» — стан оригіналу аркуша (ApprovalState.SheetCopyId == null), як у завантажувачі складу",
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceStore.cs"] =
            "B80: обраний документ-джерело року — екземпляри оригіналу (SheetCopyId == null), як у завантажувачі складу",
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.cs"] =
            "B80 N4: an approved consumer month - states of the originals (ApprovalState.SheetCopyId == null); a month not approved yet: each "
            + "sheet is judged by its own state, the original and every copy (a copy is submitted by itself)",
        ["src/Ecr.Infrastructure/Persistence/SourceFormulaTables.cs"] =
            "which tables of a source have formulas: a table counts if the document has it at all, original or copy - a copy never exists "
            + "without its original, and the statement that uses the answer reads originals only (DocumentSourceIssues.States.cs)",
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.Sheets.cs"] =
            "approvals of the originals and of the copies: an approved copy keeps its numbers as well, so a changed source is named for it too; whether the month is approved is asked of the originals only",
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.MonthCopies.cs"] =
            "H04: the numbers of other months in the first instance of a source - originals only (SheetCopyId IS NULL), as in DocumentSourceIssues.States.cs",
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.Planned.cs"] =
            "F268: the approvals of originals and copies, each named with its copy; the pages of the source are originals only, for a reader takes nothing from a copy",
        ["src/Ecr.Infrastructure/Persistence/DocumentSourceIssues.States.cs"] =
            "#1353: the source state fingerprint (rows and F_ results) and the choice of the source document - only original instances "
            + "(SheetCopyId IS NULL), because the consumer reads only the original from the source (SourceDocumentCompositionReader, DocumentSourceStore): "
            + "a change to a copy does not change what the consumer reads and must not wake its recalculation",
        ["src/Ecr.Infrastructure/Jobs/StaleApprovedDependentCheck.cs"] =
            "B80 N4: кандидати STALE_APPROVED_DEPENDENT — затверджені стани оригіналу аркуша (SheetCopyId == null), як у DocumentSourceIssues",
        ["src/Ecr.Infrastructure/Persistence/SourceImpactAssessor.cs"] =
            "B80 N5: наслідки зміни джерела (sourceImpact) — затверджені стани споживачів лише оригіналу аркуша (ApprovalState.SheetCopyId == null), як у DocumentSourceIssues",
        ["src/Ecr.Infrastructure/Jobs/SourceCascadePendingGate.ApprovedMonths.cs"] =
            "A22: approved months of a source document, the originals only (SheetCopyId == null): the consumer reads the original",
        ["src/Ecr.Infrastructure/Persistence/FullyApprovedMonths.cs"] =
            "a month counts as approved only with the original AND every copy approved, each by its own state (SheetCopyId = Id of its row)",
        ["src/Ecr.Infrastructure/Persistence/RegistryImpactStore.cs"] =
            "B179 L2: «документ-споживач × період є» — екземпляри оригіналу (SheetCopyId == null); перерахунок методологій — лише оригінал; "
            + "readers by a template formula: the original or a copy, the document is recalculated with its copies",
        ["src/Ecr.Infrastructure/Persistence/GasCompositionStore.cs"] =
            "D-610: замкнений період складу газу — затверджений аркуш ОРИГІНАЛУ (ApprovalState.SheetCopyId == null), як і результати методологій",
        ["src/Ecr.Infrastructure/Jobs/MethodologyReaders.cs"] =
            "fx-common-column-freshness: DISTINCT tables of a document in a year, the originals and the copies alike",
        ["src/Ecr.Infrastructure/Jobs/FailedFormulaJobMarks.cs"] =
            "the document of ONE instance by its id, the original or a copy; the marks it asks for are per sheet and month, the original and "
            + "its copies together, because one run calculates all of them (ReaderMonthMarksTests.SheetCopies)",
        ["src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.cs"] =
            "Only on which template versions a month stands is read: a copy has the tables of the version of its original, so originals and copies are read together",
        ["src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.OfRun.cs"] =
            "approvals of the originals (SheetCopyId == null): an approved original gets no pass of its own; the marks themselves are per sheet and month",
        ["src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.Header.cs"] =
            "F46: which sheets the document has in its months, the originals and the copies alike: the marks are per sheet and month (OutOfDateMarks)",
        ["src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LateRows.cs"] =
            "A21: the approval and the mirror of the row's own instance, the original or the same copy",
        ["src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LostFormulas.cs"] =
            "the document of ONE instance by its id, the original or a copy; which months the document has, of the originals and the copies alike: the marks are per sheet and month (OutOfDateMarks)",
        ["src/Ecr.Infrastructure/Jobs/EditAutoRecalculation.cs"] =
            "D-577 (Q2): «чи є в документі методологія» — будь-який екземпляр (оригінал чи копія) у періодах правки з прив'язаною таблицею: копії мають ту саму таблицю шаблону, а перерахунок документа рахує обидві",
        ["src/Ecr.Infrastructure/Jobs/SourceDocumentChangeHook.cs"] =
            "B179 L2: «чи документ — джерело зв'язки» — за екземплярами оригіналу (SheetCopyId == null), як у завантажувачі складу",
        ["src/Ecr.Infrastructure/Jobs/SourceApprovalChangeTrigger.cs"] =
            "B80 N2a / B179 L2: роки документа-джерела перед видаленням — екземпляри оригіналу (SheetCopyId == null), як у завантажувачі складу",
        ["src/Ecr.Infrastructure/Persistence/SystemHealthStore.cs"] =
            "B105: «чи є документ HSE400 року» для попередження про прапор — екземпляри оригіналу (SheetCopyId == null), як у завантажувачі складу",
        ["src/Ecr.Infrastructure/Persistence/ArchivedDocumentMonth.cs"] =
            "Whose is a month of a document, the archive's or the live tables': a year is archived and returned with all its copies, so an instance of any copy answers",
        ["src/Ecr.Infrastructure/Persistence/ArchivedEntryUsage.cs"] =
            "The archived twin of PermitHistoryUsage: a part and the history of a row meet the instance of the same copy; a cell of any copy is a use",
        ["src/Ecr.Infrastructure/Persistence/PermitHistoryUsage.cs"] =
            "B56: живий рядок історії дозволів — екземпляр тієї ж копії (SheetCopyId сегмента/частини, null = оригінал)",

        ["src/Ecr.Infrastructure/Persistence/PermitTaskStore.cs"] =
            "F295: a row of a copy uses its permit by itself: a later month and the history are compared within one copy; only an original keeps the permit of the year in the first month",

        // ── байдужі до копії: адресація за Id екземпляра/рядка або агрегат без ключа таблиці ──
        ["src/Ecr.Infrastructure/Persistence/SoughtRows.cs"] = "the instance of a row by its id, whatever copy it is of; whoever asks for it is in this list too",
        ["src/Ecr.Infrastructure/Persistence/PermitStore.cs"] = "«де вжито» за Id екземпляра рядка",
        ["src/Ecr.Infrastructure/Persistence/WhereUsedStore.cs"] =
            "ФВ-8.14: «чи є значення колонки в документах» — навмисно в усіх копіях і оригіналі (будь-яке значення — використання)",
        ["src/Ecr.Infrastructure/Persistence/NormalizedCellStore.cs"] = "за Id екземпляра",
        ["src/Ecr.Infrastructure/Persistence/OrphanScanner.cs"] = "рядок → екземпляр за Id",
        ["src/Ecr.Infrastructure/Persistence/ConsistencyIssueReader.cs"] = "рядок → екземпляр за Id",
        ["src/Ecr.Infrastructure/Jobs/ConsistencyCheckJob.cs"] = "анти-з'єднання рядок → екземпляр за Id",
        ["src/Ecr.Infrastructure/Persistence/CollectionStore.cs"] = "проєкти мапінгу (без ключа таблиці)",
        ["src/Ecr.Infrastructure/Persistence/CellSourceBindingStore.cs"] = "пояс таблиці прив'язки (D-603) — лише оригінал (OriginalOnly)",
        ["src/Ecr.Infrastructure/Persistence/DocumentAccessModeStore.cs"] = "причина «подано» для перемикання режиму: рахуються всі стани, копії так само, як оригінал",
        ["src/Ecr.Infrastructure/Persistence/TableDiscussionStore.cs"] = "перелік періодів документа (Distinct); чат — окремий на копію: ключ SheetCopyKey в усіх запитах чату (TC02)",
        ["src/Ecr.Infrastructure/Persistence/RuleCoverageReader.cs"] = "лічильники рядків і документів (копії — теж рядки)",

        // ── перерахунок і Q-17 (RS5): «вид» копії, каскад усередині копії ──
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.cs"] =
            "формули — усі «види» (RecalculationService); методології, стани подання й гейти — лише оригінал",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.BeforeApproval.cs"] =
            "approvals of the originals (OriginalOnly): a copy of the sheet keeps its months apart and has no number of the year that an approved month holds",
        ["src/Ecr.Infrastructure/Jobs/MonthRowsCheck.cs"] = "a copy of the sheet keeps its months apart: only originals are asked (SheetCopyId IS NULL)",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.InProcessChain.cs"] =
            "is this document a source - instances of the ORIGINAL only (SheetCopyId == null), the same rule as the hook's own query "
            + "(SourceDocumentChangeHook) and the composition reader: consumers read the original, a sheet copy is not a source",

        // ✎ recalc-window (план «вікно проєкту» 12.12, §6 п. 4): запис «перераховано після закриття вводу» — на кожен «вид»
        // окремо: ключ (SheetDefId, SheetCopyId) і в екземплярах, і в станах подання (поданий/затверджений вид — без запису).
        ["src/Ecr.Infrastructure/Jobs/SubmittedSheetRecalcLog.cs"] =
            "позначка чернетки за видами: (аркуш, копія) з екземплярів мінус подані й затверджені види",

        // ✎ PSS-15 (D-562): пропуск нічного перерахунку — консервативно БЕЗ розрізнення копій: змінений екземпляр і повернення
        // в роботу будь-якої копії — вхід документа; версії шаблону й документи-джерела — за екземплярами всіх видів.
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.Nightly.cs"] =
            "версії шаблону документа й документи шаблону-джерела — за екземплярами будь-якого виду (копія тієї ж версії)",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.Forecast.cs"] =
            "D-581: пізніші читачі для політики впливу джерела — періоди й версії за екземплярами ОРИГІНАЛУ (SheetCopyId == null), як план каскаду",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.Selective.cs"] =
            "✎ PERF-06b (D-572): покривні періоди документа-джерела — за екземплярами ОРИГІНАЛУ (SheetCopyId IS NULL), як завантажувач складу; "
            + "F231: the quarters a run records per sheet - the original and every copy, each by its own approval",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.ChangedReads.cs"] =
            "the tables of a month as a fingerprint, copies included on purpose: a copy added or removed makes what changed unknown",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.WatchLaterMonths.cs"] =
            "only which months the document has; a copy is in the same months as its original",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.ReaderMarks.cs"] =
            "the tables of changed results by the id of the instance: the marks are per sheet and month (OutOfDateMarks); a switched binding only in the originals, no methodology calculates a copy",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.YearResults.cs"] =
            "an approval holds the results of the ORIGINAL sheet (SheetCopyId == null in every query), an approved copy holds none",
        ["src/Ecr.Infrastructure/Jobs/RecalculationJob.VanishedResults.cs"] =
            "the instances of numbers that go: each belongs to the original or to one copy, and only that one is marked",
        ["src/Ecr.Infrastructure/Jobs/SourceMonthChangeSql.cs"] =
            "moved out of RecalculationJob.Selective.cs, rule unchanged: an approval of any copy of a source sheet wakes the month",
        ["src/Ecr.Infrastructure/Jobs/NightlyInputChangeQuery.cs"] =
            "зміни екземплярів і повернення затвердженого — будь-яка копія будить документ (надмножина, «сумніваєшся — рахуй»)",
        ["src/Ecr.Infrastructure/Jobs/NightlyChangeDependence.cs"] =
            "fx-nightly-dependent-docs: template versions of the source documents - instances of any view (a copy is of the same version)",
        ["src/Ecr.Infrastructure/Jobs/NightlyPassChanges.cs"] =
            "F27: the branches of NightlyInputChangeQuery for all documents of a night, rule unchanged: any copy wakes the document",
        ["src/Ecr.Infrastructure/Jobs/MonthsOfDocument.cs"] =
            "which months a document has and on which versions, of the originals and the copies alike: a copy stands on the version of its month",
        ["src/Ecr.Infrastructure/Persistence/FormulaOverrideStore.cs"] = "позначки ручних значень — за Id рядка; лічильник за TableDefId; "
            + "marks kept in another month (ReadRoutedInstanceAsync) - originals only (SheetCopyId IS NULL), a copy is never read this way",
        ["src/Ecr.Infrastructure/Persistence/MonthColumnRouter.cs"] = "Q-17 для копій не діє: екземпляр копії не «маршрутизований»",
        ["src/Ecr.Infrastructure/Persistence/ArchivedOwnerCells.cs"] = "originals only (SheetCopyId IS NULL): a sheet copy has no months of its owner",
        ["src/Ecr.Infrastructure/Persistence/MonthRoutedCellStore.cs"] = "Q-17 — лише оригінали (OriginalOnly)",
        ["src/Ecr.Infrastructure/Persistence/ApprovedNumbersMoment.cs"] = "the history row of the approval itself: the same copy (NULL is the original)",
        ["src/Ecr.Infrastructure/Persistence/OutdatedYearResults.cs"] = "originals only (SheetCopyId IS NULL), like LateRowYearResults",
        ["src/Ecr.Infrastructure/Persistence/LateRowYearResults.cs"] = "originals only, like LateRowReader",
        ["src/Ecr.Infrastructure/Persistence/MatchRuleEntryUsage.cs"] =
            "copies as well: a set of rules is held by any approval, that of a copy too, and no document is read",
        ["src/Ecr.Infrastructure/Persistence/MethodologyStore.cs"] = "originals only (SheetCopyId IS NULL): approved sheets no run calculates",
        ["src/Ecr.Infrastructure/Persistence/LateColumnReader.cs"] = "by SheetCopyId: the approval of a copy concerns its instances alone, one value of the year is a matter of the original",
        ["src/Ecr.Infrastructure/Persistence/ChangedInputStore.cs"] = "originals only (SheetCopyId IS NULL): registries behind the results of the sheet",
        ["src/Ecr.Infrastructure/Persistence/SharedReadChangesReader.cs"] =
            "originals only (SheetCopyId IS NULL): a sheet copy has its own approval and no shared numbers of the year",
        ["src/Ecr.Infrastructure/Persistence/LateRowReader.cs"] = "originals only: a sheet copy has its own rows and no first month of the year",
        ["src/Ecr.Infrastructure/Persistence/TableFillStore.Archive.cs"] = "originals only (SheetCopyId IS NULL), as the live counters",
        ["src/Ecr.Infrastructure/Persistence/TableFillStore.cs"] = "заповненість — лише оригінали (OriginalOnly), копії не входять",
        ["src/Ecr.Infrastructure/Persistence/PeriodStore.cs"] = "HasReopenedSheetAsync — оригінал; HasReopenedSheetCopyAsync — своя копія",
        ["src/Ecr.Infrastructure/Persistence/CellSourceCatalog.cs"] =
            "values of PI kept in another month of the year: originals only (SheetCopyId IS NULL), a copy has no bindings",
        ["src/Ecr.Infrastructure/Persistence/CellSourceStore.cs"] = "останній запис журналу — екземпляра своєї копії (@copy)",

        // ── звітність і зведення (RS7): копія — окремий аркуш складу зі СВОЇМ станом ──
        ["src/Ecr.Infrastructure/Persistence/CampaignSummaryStore.cs"] =
            "підсумки кампанії: стан СВОГО рядка складу (a.SheetCopyId = s.Id або обидва NULL)",
        ["src/Ecr.Infrastructure/Persistence/CampaignDocumentStore.cs"] =
            "кампанія по документах (campaign-attention): стан СВОГО рядка складу (a.SheetCopyId = s.Id або обидва NULL), копія — окремий аркуш у лічильниках; хто діє — стани без копій не відрізняються (подавач/відхилений будь-якого рядка)",
        ["src/Ecr.Infrastructure/Persistence/ArchiveReadinessStore.cs"] =
            "готовність року (project-window §10.1): стан СВОГО рядка складу (a.SheetCopyId = s.Id або обидва NULL), копія — окремий рядок з номером",
        [IssueCountsScript] =
            "Issues of the document list: findings of a check are about originals, so their sheet state is the original's "
            + "(SheetCopyId IS NULL); a calculation problem takes the state of its own copy.",
        ["src/Ecr.Infrastructure/Persistence/DocumentListSummaryStore.cs"] =
            "смуга переліку: копія — окремий аркуш складу зі своїм станом",

        // ── контракт (RS8): відповідь API знає копію ──
        ["src/Ecr.Infrastructure/Persistence/DocumentStore.cs"] =
            "SheetStates/Sheets: ключ КОД#sheetCopyId, стан СВОГО рядка складу; WhereState — те саме; Distinct id/кодів аркушів",
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.cs"] =
            "fx-approved-month-mark: the state, the instances and the journal entry of the same copy (NULL is the original); what a methodology "
            + "reads marks only originals, and never by a change on the page of a copy",
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Rows.cs"] =
            "fx-approved-month-mark: rows added or deleted, by the copy they are on (0 is the original): one of a copy is nothing to a methodology",
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Planned.cs"] =
            "F268: the approvals of all sheets of a project before a move, originals and copies; each is named with its copy, and a copy only for what its formulas read",
        ["src/Ecr.Infrastructure/Persistence/ApprovedReadsMark.Formulas.cs"] =
            "F210: the versions of all approved sheets, originals and copies; a changed value counts only in the copy the formula reads (0 is the original)",
        ["src/Ecr.Infrastructure/Persistence/BindingCondition.cs"] =
            "the row that a condition of a binding is asked about: its values are looked for in the copy the caller names (0 - the original)",
        ["src/Ecr.Infrastructure/Persistence/ApprovalOrder.cs"] =
            "the last approval of a document, of whatever sheet, original or copy: what a calculation writes gets a moment after it",
        ["src/Ecr.Infrastructure/Persistence/MonthNumbers.cs"] =
            "fx-approved-month-later-input: whether the year has ANY sheet that is approved or waits for it, the original or a copy: then changed numbers are written down; "
            + "the numbers are of the original, no methodology calculates a copy",
        ["src/Ecr.Infrastructure/Persistence/RecalculatedAfterSubmissionMark.cs"] =
            "B79: позначка «перераховано після подання» — рядок стану СВОЄЇ копії (кореляція …:{аркуш}#{копія}:{період}; NULL — оригінал)",
        ["src/Ecr.Infrastructure/Persistence/SheetChangeStore.cs"] =
            "опитування змін і стан аркуша — екземплярів і стану своєї копії (@copy)",
        ["src/Ecr.Infrastructure/Persistence/AuditReader.cs"] = "журнал переходів несе SheetCopyId події",
        ["src/Ecr.Infrastructure/Persistence/AuditReader.SubmittedSheet.cs"] =
            "changes since the submission: cells and rows of the instances of the copy asked for (@copy, NULL is the original)",
        ["src/Ecr.Infrastructure/Persistence/AuditReader.ChangedCellMarks.cs"] =
            "cells and results that aren't the submitted ones: instances of the copy asked for (@copy, NULL is the original)",
        ["src/Ecr.Infrastructure/Persistence/SupersededResultsPurger.cs"] =
            "the run of a submission is kept while the original or any copy waits for its decision: a run covers all of them, each "
            + "submission keeps the run of its own moment; I24: numbers of deleted copies go unless any sheet of the month, original or copy, is approved",
        ["src/Ecr.Infrastructure/Persistence/AuditWriter.cs"] =
            "moment of a cell change: never before the latest submission of its document and month, original and copies alike "
            + "(the journal of cells knows no copy)",
        ["src/Ecr.Infrastructure/Jobs/SubmittedSheetResultNote.cs"] =
            "history row of changed results: for the sheet of its own copy (0 in the key is the original, NULL in the table)",
        ["src/Ecr.Infrastructure/Persistence/AuditReader.PermitLabels.cs"] =
            "(j6) назва рядка в підписі зміни дозволу/поділу — з екземпляра копії, яку несе запис (sheetCopyId; NULL — оригінал)",
        ["src/Ecr.Infrastructure/Persistence/AuditReader.Lineage.cs"] =
            "(B49) поточні колонки — з екземпляра САМОГО рядка журналу (r.TableInstanceId): копія чи оригінал, таблиця та сама",

        // ── склад документа, видалення, перенос версії (RS6) ──
        ["src/Ecr.Infrastructure/Persistence/DocumentSheetCopyStore.cs"] =
            "додає/перейменовує/видаляє копії; видалення — по періодах за SheetCopyId, потім перенумерація",
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.Waiting.cs"] =
            "the integration writes to the original only: the owning instance of a value of the year is SheetCopyId == null",
        ["src/Ecr.Infrastructure/Jobs/MaterializeCollectedDataJob.Waiting.cs"] =
            "the instance of the job by its Id; a job never points at a copy",
        ["src/Ecr.Infrastructure/Jobs/WaitingValueSweep.cs"] =
            "approved states with SheetCopyId in the key: a copy blocks a waiting value on its own",
        ["src/Ecr.Infrastructure/Persistence/WaitingValueStore.cs"] =
            "approved states of the original and of each copy, SheetCopyId is in the answer; instances by their Id",
        ["src/Ecr.Infrastructure/Persistence/WaitingIssueReader.cs"] =
            "states with SheetCopyId in the key and the copy of the cell in the answer: each copy has its own numbers and decision",
        ["src/Ecr.Infrastructure/Persistence/DocumentDeletionStore.cs"] =
            "видалення документа забирає ВСІ екземпляри, стани й склад (копії теж); стани копій входять у «чернетка»",
        ["src/Ecr.Infrastructure/Persistence/DocumentPurgeStore.cs"] =
            "✎ 29.11: видалення документа з даними забирає ВСІ його екземпляри, стани, події й зрізи (копії теж); архів B69 — усі копії",
        ["src/Ecr.Infrastructure/Persistence/ProjectPurgeStore.cs"] =
            "✎ 25.11: видалення проєкту з даними забирає ВСІ екземпляри, стани, події й зрізи (копії теж); вибір джерела B80 — лише оригінал (SheetCopyId == null), як у завантажувачі",
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionMigrationStore.cs"] =
            "перенос версії міняє TableDefId/SheetDefId на місці — SheetCopyId лишається; значення копій входять у «втрату» (Q4); "
            + "the check of submitted and approved months (LockedChangesSql) is about originals: a copy shows the values of each month itself",
        ["src/Ecr.Infrastructure/Persistence/DocumentVersionStore.cs"] =
            "перелік і порівняння зрізів — за Id зрізу/рядка; рядки копій мають власні Id",
        ["src/Ecr.Infrastructure/Persistence/CalculationBindingStore.cs"] =
            "template batch AC-3: кандидати перерахунку після публікації — DISTINCT (документ, період); копія чи оригінал не важить, перерахунок іде на весь документ за період",
        ["src/Ecr.Infrastructure/Persistence/SourceEmptyMonths.cs"] =
            "land-gas-silent-zero: копієвідомий — розрахункові рядки беруться за Id екземпляра (кожна копія — свій екземпляр), клітинки зіставляються за (TableDefId, SheetCopyId, RowKey), SheetCopyId іде в рядок проблеми; перевірено читанням запиту (рядки 168-233)",
    };

    /// <summary>
    /// Pending review (RS commits 5–7): місця, ще НЕ перероблені під копії. Порожньо — усі 8 комітів RS завершено;
    /// словник лишено, щоб наступна зміна могла знову відкласти місце до рішення, а не мовчки його пропустити.
    /// </summary>
    private static readonly Dictionary<string, string> PendingReviewCommits5To7 = new(StringComparer.Ordinal);

    /// <summary>Pending review (RS commit 8 — контракт/UI): порожньо (див. <see cref="PendingReviewCommits5To7"/>).</summary>
    private static readonly Dictionary<string, string> PendingReviewCommit8 = new(StringComparer.Ordinal);

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Decision", "RS-1103")]
    public void Нове_місце_запиту_до_таблиць_копій_потребує_рішення_про_копію()
    {
        var querying = SourceTree.Production()
            .Where(f => !f.Path.Contains("/Configurations/", StringComparison.Ordinal)
                        && QueriesCopyTables(f.Text))
            .Select(f => f.Path)
            .ToHashSet(StringComparer.Ordinal);
        if (QueriesCopyTables(File.ReadAllText(Path.Combine(SourceTree.Root, IssueCountsScript))))
        {
            querying.Add(IssueCountsScript);
        }

        var known = Reviewed.Keys.Concat(PendingReviewCommits5To7.Keys).Concat(PendingReviewCommit8.Keys).ToList();

        var fresh = querying.Except(known, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var gone = known.Except(querying, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();

        Assert.NotEmpty(querying);
        Assert.True(
            fresh.Count == 0,
            "Файл звертається до doc.TableInstance / wf.ApprovalState / wf.ApprovalEvent / calc.SubmissionSnapshot, "
            + "але не переглянутий на копії аркушів (RS): врахуй SheetCopyId (NULL — оригінал; OriginalOnly() для "
            + "інтеграції) і впиши файл у SheetCopyQuerySitesTests.Reviewed з причиною:"
            + Environment.NewLine + string.Join(Environment.NewLine, fresh));
        Assert.True(
            gone.Count == 0,
            "Файл більше не звертається до таблиць копій — прибери його з SheetCopyQuerySitesTests:"
            + Environment.NewLine + string.Join(Environment.NewLine, gone));
        Assert.Empty(Reviewed.Keys.Intersect(PendingReviewCommits5To7.Keys.Concat(PendingReviewCommit8.Keys)));
    }

    /// <summary>Сито впізнає обидві форми звернення й не бачить коментарів і схожих імен.</summary>
    [Theory]
    [InlineData("var x = db.TableInstances.Where(t => t.Id == 1);", true)]
    [InlineData("join t in SoughtRows.TablesById(db)", true)]
    [InlineData("await db.ApprovalStates\n    .AsNoTracking()", true)]
    [InlineData("from e in db.ApprovalEvents.AsNoTracking()", true)]
    [InlineData("_db.SubmissionSnapshots.Add(entity);", true)]
    [InlineData("var sql = \"\"\"\n SELECT 1 FROM doc.TableInstance AS i\n\"\"\";", true)]
    [InlineData("const string Q = \"SELECT Status FROM [wf].[ApprovalState] a\";", true)]
    [InlineData("FROM calc.SubmissionSnapshot AS s", true)]
    [InlineData("INSERT INTO arc.TableInstance (PeriodKey)", true)]
    [InlineData("// db.TableInstances.Where(...) — пояснення", false)]
    [InlineData("/// <c>wf.ApprovalState</c> — єдине джерело істини", false)]
    [InlineData("/* calc.SubmissionSnapshot */ var a = 1;", false)]
    [InlineData("  -- doc.TableInstance truncate'ить разом із партицією", false)]
    [InlineData("await loader.ReserveIdsAsync(\"doc.TableInstanceSeq\", 1, ct);", false)]
    [InlineData("var t = new TableInstanceRef(1, 2, 3, 4, 5);", false)]
    [InlineData("db.TableInstanceCopies.Count();", false)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait("Decision", "RS-1103")]
    public void Сито_впізнає_EF_і_сирий_SQL_без_коментарів(string code, bool expected)
        => Assert.Equal(expected, QueriesCopyTables(code));

    private static bool QueriesCopyTables(string text)
    {
        var code = SqlLineComment().Replace(LineComment().Replace(BlockComment().Replace(text, " "), " "), " ");
        return EfQuery().IsMatch(code) || SqlQuery().IsMatch(code);
    }

    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline, matchTimeoutMilliseconds: 2000)]
    private static partial Regex BlockComment();

    [GeneratedRegex(@"//[^\n]*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex LineComment();

    [GeneratedRegex(@"--[^\n]*", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SqlLineComment();

    /// <summary>DbSet у ланцюгу EF: <c>.TableInstances</c>, <c>.ApprovalStates</c>, <c>.ApprovalEvents</c>, <c>.SubmissionSnapshots</c>.</summary>
    [GeneratedRegex(@"(?:\.\s*(?:TableInstances|ApprovalStates|ApprovalEvents|SubmissionSnapshots)|\bSoughtRows\.TablesById)\b", RegexOptions.None, matchTimeoutMilliseconds: 2000)]
    private static partial Regex EfQuery();

    /// <summary>Сирий SQL: схема + таблиця, з дужками чи без; <c>doc.TableInstanceSeq</c> — не таблиця.</summary>
    [GeneratedRegex(
        @"\b(?:doc|wf|calc|arc)\]?\.\[?(?:TableInstance|ApprovalState|ApprovalEvent|SubmissionSnapshot)\b(?!\w)",
        RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 2000)]
    private static partial Regex SqlQuery();
}
