// tests/Ecr.Architecture.Tests/DenyLeakGuardTests.cs
using System.Text;
using System.Text.RegularExpressions;
using Ecr.TestKit;
using Xunit;

namespace Ecr.Architecture.Tests;

/// <summary>
/// T1-01: тексти помилок, деталі відмов, повідомлення валідації й логи не несуть
/// імен чи значень заборонених (<c>Deny</c>) колонок і таблиць.
/// </summary>
/// <remarks>
/// ⛔ Предмет. T1-01 закрив значення джерела в повідомленні Check: текст звірки
/// містить значення ОБОХ сторін, а видимість рахувалась лише за приймачем, тож
/// читач із <c>Deny</c> на колонку-джерело бачив її значення в панелі валідації,
/// на «Подати» і в експорті. Виправлення — <c>ValidationMessage.SourceTableDefId</c>
/// і фільтр <c>HiddenValidationIssues.CanSee</c>/<c>ForViewer</c>. Сторож тримає
/// цей клас дефектів закритим для НОВИХ місць:
/// <list type="number">
/// <item>кожен виклик <c>CheckEvaluator.ToMessages</c> передає таблицю джерела
/// (параметр необов'язковий — пропуск компілюється й мовчки відкриває значення);</item>
/// <item>кожен файл, що віддає <c>ValidationMessage</c> назовні, фільтрує їх за
/// видимістю, або стоїть у <see cref="UnfilteredConsumers"/> з причиною;</item>
/// <item>у файлах Deny-контексту (ті, що питають межі читання чи рішення про
/// заборону, <see cref="DenyMarker"/>) кожен вираз, який називає колонку, таблицю
/// чи несе значення комірки (<see cref="NamesOrValuesIn"/>), у тексті
/// інтерпольованого рядка або в деталях відмови (<c>["key"] = …</c>) — лише за
/// поіменним записом у <see cref="Reviewed"/> з причиною, чому це не витік;</item>
/// <item>логи в цих файлах таких виразів не несуть зовсім (переліку немає).</item>
/// </list>
///
/// ⚠ D-276 — свідомий виняток, і сторож його не чіпає: <c>Deny</c> на даних не діє
/// на Rollup-агрегати й регуляторні зрізи (<c>rpt.v_*</c>, <c>ReportSnapshot</c>).
/// Їхні файли не питають межі читання документа, тож у Deny-контекст не входять;
/// додавати їм фільтр, щоб «задовольнити сторож», — зламати рішення замовника.
///
/// ⚠ Статичний сторож (<see cref="TestCategories.Static"/>): він ловить НОВЕ місце
/// за текстом, а не доводить, що наявні місця не течуть. Поведінку тримають
/// <c>CheckSourceDenyValidationTests</c>, <c>HiddenValidationIssuesTests</c>,
/// <c>SubmitRelationCheckTests</c>. Перелік <see cref="Reviewed"/> — храповик:
/// новий вираз червоний, зниклий — теж (перелік мусить зменшуватись, а не гнити).
///
/// Мутації (прогнано локально, не запушено): (1) прибрати
/// <c>relation.SourceTableDefId</c> у <c>RelationCheckRunner</c> — червоний перший
/// тест; (2) новий файл Application, що проектує <c>ValidationMessage.Message</c>
/// без фільтра, — червоний другий; (3) <c>$"… {columnCodeById[address.ColumnDefId]}"</c> у
/// винятку <c>GetTableSliceHandler</c> — червоний третій; (4)
/// <c>LogWarning("Denied column {Column}", code)</c> там само — червоний четвертий.
/// </remarks>
public sealed partial class DenyLeakGuardTests
{
    /// <summary>
    /// Файли, що споживають <c>ValidationMessage</c> без власного фільтра видимості, — з причиною.
    /// </summary>
    private static readonly Dictionary<string, string> UnfilteredConsumers = new(StringComparer.Ordinal)
    {
        // Визначення й виробники: тут повідомлення народжуються, назовні їх віддають обробники нижче.
        ["src/Ecr.Application/Validation/ValidationMessage.cs"] = "визначення запису",
        ["src/Ecr.Application/Validation/ValidationEngine.cs"] = "виробник: правила таблиці",
        ["src/Ecr.Application/Validation/TableValidation.cs"] = "виробник: структура й обов'язковість",
        ["src/Ecr.Application/Documents/Issues/SheetMonthState.cs"] =
            "виробник і кеш (P-1204-ISSUES-ONE-SOURCE): «застаріло» аркуша (FromSheetRefusal) і «перевірка застаріла»; назовні — через ForViewer у ValidateDocumentHandler/GetValidationResultHandler",
        ["src/Ecr.Application/Workflow/SourceCascadePendingCheck.cs"] =
            "producer: the warning about a recalculation that is not queued yet; its text and parameters are the period and the minutes, no "
            + "table, column or value; it leaves through SheetMonthState.LiveGatesAsync (Validate and GetValidationResult)",
        ["src/Ecr.Application/Documents/Issues/CheckIssueCounts.cs"] =
            "only numbers by sheet and keys of rows, saved with the check; the list gives the total to a reader of the whole document only (DocumentSheetVisibility.For), and ValidationResultStore takes the counts off before anyone reads the findings",
        ["src/Ecr.Application/Documents/RequiredInputs/MethodologyRequiredInputs.cs"] =
            "виробник: обов'язкові входи методологій (D-577, винесено з PatchCellsHandler); назовні — через PATCH (фільтр там), перелік/подання/«Перевірити» нижче",
        ["src/Ecr.Application/Documents/RequiredInputs/RequiredInputsScanner.cs"] =
            "виробник: вимоги по всіх рядках зрізу; GetRequiredInputsHandler відсіює сховані колонки (CanReadAt), подання — HiddenValidationIssues.ForViewer, «Перевірити» — фільтр читання результату",
        ["src/Ecr.Application/Documents/RequiredInputs/GetDocumentRequiredInputsHandler.cs"] =
            "✎ perf-missing-inputs-panel: перелік документа лише тримає в пам'яті нефільтровані переліки сканера (спільний кеш з таблицею); назовні — через GetRequiredInputsHandler.ToDto (CanReadAt), таблиці — за CanReadTable; доказ — DocumentRequiredInputsEquivalenceTests (схована таблиця і колонка)",
        ["src/Ecr.Application/Validation/RequiredHeaderCheck.cs"] = "producer: empty required header fields (D-PS); codes and labels only, no values",
        ["src/Ecr.Application/Validation/UnitLimitScope.cs"] =
            "a condition (F334): says whether the checked month answers for the cell of a finding and passes nothing on; SubmitSheetHandler and "
            + "ValidateDocumentHandler, which ask it, filter what is left with HiddenValidationIssues",
        ["src/Ecr.Application/Validation/UnitLimitIssues.cs"] =
            "producer (F82): a number outside the limits of its unit; its address is the cell, so ValidateDocumentHandler, SubmitSheetHandler and "
            + "GetValidationResultHandler filter it with HiddenValidationIssues.ForViewer as every other finding",
        ["src/Ecr.Application/Validation/RelationCheckRunner.cs"] = "виробник: зв'язки Check (джерело — правило 1)",
        ["src/Ecr.Application/Validation/OtherSheetNote.cs"] =
            "producer (F335): adds the table and the sheet of the other number to a comparison of a submission; SubmitSheetHandler filters these findings by "
            + "SourceTableDefId with HiddenValidationIssues.ForViewer after it",
        ["src/Ecr.Application/Validation/ResultsInRules.cs"] =
            "F335: only takes findings about out-of-date results off the list of ValidateDocumentHandler, which filters the rest with HiddenValidationIssues.ForViewer",
        ["src/Ecr.Application/Validation/PermitCoverageIssues.cs"] =
            "виробник (rule h4): дозвіл рядка/шапки не покриває місяців з даними; адреса — таблиця/рядок/колонка дозволу, назовні лише через ValidateDocumentHandler (HiddenValidationIssues.ForViewer)",
        ["src/Ecr.Application/Validation/FormulaErrorIssues.cs"] =
            "виробник (C-1, D-475): помилка формули комірки; джерело «не оновлено» — SourceTableDefId/SourceColumnCode; назовні лише через SubmitSheetHandler і ValidateDocumentHandler (HiddenValidationIssues.ForViewer)",
        ["src/Ecr.Application/Workflow/ApprovalSnapshotRefresh.cs"] =
            "виробник (C-1, D-475, PO 12.11): повідомлення FORMULA-ERROR для блоку затвердження; назовні лише через ApproveSheetHandler (HiddenValidationIssues.ForViewer)",
        ["src/Ecr.Application/Calculations/CheckEvaluator.cs"] = "виробник: текст звірки, SourceTableDefId",
        ["src/Ecr.Application/Validation/ValidationMessageTemplates.cs"] =
            "шаблони й Localize: працює над УЖЕ відфільтрованим списком (GetValidationResultHandler маскує до Localize; доказ — T1_01_Check_з_ключем_…)",
        ["src/Ecr.Application/Documents/GetTableStatusHandler.cs"] =
            "лише лічильники Error/Warning по таблицях, видимих за CanReadTable; ні тексту, ні колонки",
        ["src/Ecr.Application/Validation/ValidationColumnHeaders.cs"] =
            "✎ D-584: лише додає заголовок колонки до УЖЕ відфільтрованого списку (ValidateDocumentHandler — після HiddenValidationIssues.ForViewer, GetValidationResultHandler — після ForViewer і Localize)",
        ["src/Ecr.Application/Documents/PatchCellsHandler.Workbook.cs"] =
            "partial PatchCellsHandler: повідомлення йдуть через EnsureValidationPassesAsync (фільтр visible)",
        ["src/Ecr.Api/Controllers/DocumentsController.cs"] =
            "✎ P-1204-ISSUES-FINAL: лише відображення в DTO (ValidationFindingDto.From) повідомлень, які обробники (ValidateDocumentHandler, GetValidationResultHandler) вже пропустили через HiddenValidationIssues.ForViewer; контролер нічого не читає й не фільтрує, ключ каталогу без параметрів, значень немає",
    };

    /// <summary>
    /// Вирази, що називають колонку/таблицю чи несуть значення, у текстах і деталях Deny-контексту — з причиною.
    /// </summary>
    /// <remarks>
    /// Ключ — <c>файл | вид | вираз</c>; значення — скільки разів і чому не витік.
    /// ⚠ Рядки з позначкою «⚠ ВІДОМИЙ ВИТІК» — справжні знахідки сторожа, не виправдання:
    /// перевірка режиму рядків іде ДО рішення про доступ, тож код таблиці під <c>Deny</c>
    /// дістається тому, хто пише в неї за ідентифікатором екземпляра. Виправлення — окремою
    /// задачею (код таблиці → ідентифікатор або перевірка після доступу), тоді рядок прибрати.
    /// </remarks>
    private static readonly Dictionary<string, (int Count, string Why)> Reviewed = new(StringComparer.Ordinal)
    {
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs | текст | c.Column.Code"] =
            (9, "fx-integration-approved-month: the address \"row:column\", without a value, of a cell the integration did not write; a key inside the batch and a line of the coverage journal of the integration (as KeptManual). No person's request gets it: the writer is the system user of a job. The ninth: a cell of a year table the plan already knows to have no row of its own month, a lookup in the same set"),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs | текст | c.ColumnCode"] =
            (1, "the same: the cells of a write that kept losing the race"),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs | текст | code"] =
            (3, "the same: cells that wait for a confirmation or belong to an approved month. The third: the key by which the last entry of a person is looked up, compared and never shown"),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs | текст | column.Code"] =
            (6, "the same address, as the key of a planned cell. The sixth: the same set of cells without a row of their own month"),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs | текст | s.SheetCode"] =
            (1, "fx-integration-approved-month: the sheet whose approved month holds a value of a source back, for the coverage journal of the integration (its readers see the collected values as well); not a refusal to a person"),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs | текст | EntriesUnderCodesOfToday.StayValuesSql"] =
            (1, "a constant piece of the text of a query: the defaults of the bounds of a stay; no name and no value of a cell, and not a text for a person"),
        ["src/Ecr.Infrastructure/Integration/IntegrationCellPatcher.cs | текст | target.PeriodKey.Value"] =
            (1, "the period of the request of the job, in the error about a table instance that does not exist"),
        ["src/Ecr.Infrastructure/Persistence/DocumentStore.cs | текст | templateCode"] =
            (1, "✎ B74 P3 (D-576): префікс бізнес-ключа документа `{код шаблону}-P{проєкт}-` (DocumentStore.TemplateKeyPrefix) — код шаблону, структура конфігурації, не колонка і не значення комірки; не текст відмови"),
        ["src/Ecr.Application/Security/DependentMonthsRule.cs | деталь sheetCode | b.SheetCode"] =
            (1, "B79, квіз людини 16.11 («і користувач має побачити чому»): код аркуша-ЧИТАЧА, чиї затверджені місяці залежать від стовпця; DependentMonthsLocked — ОСТАННЄ правило, ПІСЛЯ гранта на стовпець і рядок (NoGrant перемагає), тож читач із забороною на цю колонку цієї деталі не отримує; код аркуша — структура шаблону, не колонка і не значення; аркуш, якого користувач не бачить, — питання до AU в листі готовності"),
        ["src/Ecr.Application/Integration/RawData/PiEventDataHandler.cs | деталь eventMapId | mapId.Value.ToString(CultureInfo.InvariantCulture)"] =
            (1, "D-465: ехо параметра запиту mapId (ідентифікатор мапінгу) адміністратору інтеграції ПІСЛЯ права Integration.View/Manage; не колонка і не значення комірки"),
        ["src/Ecr.Application/Documents/CalculationYear/CalculationYearExport.cs | текст | MonthNames[m.Month - 1]"] =
            (1, "Name of a month of the calendar, a heading of the workbook of results; not a refusal and not a value of a cell."),
        ["src/Ecr.Application/Documents/EditAssignments/EditAssignmentHandlers.cs | текст | HeaderSheetLayout.PeriodLabel(p, periodKind.ToString())"] =
            (1, "Name of the period of the handover in its own mail; the mail goes only to those who see it."),
        ["src/Ecr.Application/Documents/EditAssignments/EditAssignmentHandlers.cs | деталь sheetCodes | own.VisibleSheetCodes"] =
            (1, "коди аркушів, які передавач САМ бачить (DocumentReadScope.CanReadSheetCode) і не може писати; схований аркуш не називається, а лише дає перевищення без імені"),
        ["src/Ecr.Application/Consistency/GetConsistencyIssuesHandler.cs | деталь severity | severity.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)"] =
            (1, "ехо числового параметра запиту (вага 1..3), не колонка і не значення; відмова ДО читання журналу"),
        ["src/Ecr.Adapters.Excel/ExcelExporter.cs | текст | title.GetString()"] =
            (1, "F337: the title of an event table that is already in the file; a table the reader may not see is left out before anything is written"),
        ["src/Ecr.Adapters.Excel/ExcelExporter.cs | текст | Ecr.Application.Documents.HeaderSheetLayout.PeriodLabel(periodKey, null)"] =
            (1, "F337: the month of that table; a month the reader may not see it in is left out by EventMonthsExport (NamedMonths.MayName)"),
        ["src/Ecr.Adapters.Excel/ExcelExporter.cs | текст | quotedSheetName"] =
            (1, "посилання між аркушами книги, куди йдуть лише видимі таблиці (HiddenTableDefIds); block.SheetName з подвоєним апострофом (аудит 2026-11 X-7)"),
        ["src/Ecr.Adapters.Excel/ImportDiffBuilder.cs | текст | table.Code"] =
            (1, "таблиця книги, яку ExcelImporter уже пропустив за CanReadTable"),
        ["src/Ecr.Adapters.Excel/ImportDiffBuilder.cs | деталь tableCode | table.Code"] =
            (1, "те саме, що текст TooManyChanges"),
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs | деталь tableCode | r.TableCode"] =
            (1, "RC21 EA-6: перелік заборонених комірок відмови застосування — лише відмови прав з перегляду цього ж користувача по колонках, які він ЧИТАЄ; комірки прихованих колонок (S6) у перелік не йдуть, лише в deniedCount (тест «Відмова_не_розкриває_прихованих_колонок»)"),
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs | деталь columnCode | r.ColumnCode"] =
            (1, "те саме, що tableCode: колонка з видимої відмови перегляду; прихована колонка лише рахується"),
        ["src/Ecr.Application/Documents/CreateRowHandler.cs | текст | key.Value"] =
            (2, "ключ рядка — ввід самого запиту або щойно згенерований GUID, не дані колонок"),
        ["src/Ecr.Application/Documents/CreateRowHandler.cs | деталь rowKey | key.Value"] =
            (1, "те саме: ключ із запиту"),
        ["src/Ecr.Application/Documents/CreateRowHandler.cs | текст | table.Code"] =
            (2, "⚠ ВІДОМИЙ ВИТІК: «RowMode» іде ДО RequireCreateAllowedAsync; «межа рядків» — після доступу"),
        ["src/Ecr.Application/Documents/CreateRowHandler.cs | деталь tableCode | table.Code"] =
            (2, "⚠ ВІДОМИЙ ВИТІК: те саме, що текст (rowsFromTemplate до доступу, rowLimitReached після)"),
        ["src/Ecr.Application/Documents/CreateRowHandler.cs | деталь tableName | table.NameL10n"] =
            (2, "fx-names-in-refusals: the name of the table the person adds a row to; a table that is hidden from the person is a 404 before both"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | деталь tableName | table.NameL10n"] =
            (2, "fx-names-in-refusals: the name of the table the person writes to; a hidden table is a 404 before that"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.FormulaOverride.cs | деталь columnName | columnName"] =
            (1, "fx-names-in-refusals: the column of a manual value; the reason is asked for after the access decision about the cell"),
        ["src/Ecr.Adapters.Excel/ImportDiffBuilder.cs | деталь tableName | table.NameL10n"] =
            (1, "fx-names-in-refusals: ExcelImporter gives the builder only tables with CanReadTable; a hidden one is refused before (S6), as if it did not exist"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | текст | change.Code"] =
            (1, "поле шапки з запиту, якого немає у версії (ехо вводу); шапка — не Column/Table"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | деталь headerFieldCode | change.Code"] =
            (1, "те саме, що текст"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | текст | field.Code"] =
            (3, "поле шапки, яке пише сам автор запиту; шапка — не Column/Table; другий — ECR-HDR-4223 (PS-P1D): те саме поле запиту, відмова після перевірки гранта на проєкт; третій — ECR-HDR-4223 permitNotCoveringMonths (rule h1): те саме поле запиту"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | деталь headerFieldCode | field.Code"] =
            (3, "те саме, що текст"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | текст | monthsText"] =
            (1, "rule h1: календарні місяці з числовими даними документа — лише ті, дані яких автор ЧИТАЄ в самому місяці (SeenDataMonthsAsync), решта — «…»; не назва колонки і не значення"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | деталь months | monthsText"] =
            (1, "те саме, що текст"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.PermitValidity.cs | деталь columnCode | permitColumnCode"] =
            (1, "rule h2/h3: колонка дозволу рядка — лише коли автор її ЧИТАЄ (scope.CanReadColumn), інакше порожньо; доказ — A_hidden_month_is_refused_without_being_named / PermitRefusal(permitReadable)"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.PermitValidity.cs | деталь month | first.Unit.Label"] =
            (1, "C-10 (4225): підпис ОДИНИЦІ ПОДІЛУ — місяць `MM.yyyy` або межі періоду `MM.yyyy–MM.yyyy` комірки, яку автор САМ пише; це календар проєкту, а не колонка, таблиця чи значення (до C-10 тут стояв той самий місяць форматом дати)"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.PermitValidity.cs | текст | first.Unit.Label"] =
            (1, "те саме, що деталь month"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.PermitValidity.cs | деталь row | rowName"] =
            (1, "feature (j) j3 (4225): назва рядка, у комірку якого автор САМ пише (після рішення про доступ до цієї комірки); не hex-ключ"),
        ["src/Ecr.Application/Documents/GetValidationResultHandler.cs | текст | sheet.Code"] =
            (1, "a key by which the findings of one shared number are compared between the versions of two months, inside SharedOnceAsync; it is in no text and in no answer"),
        ["src/Ecr.Application/Documents/GetValidationResultHandler.cs | текст | table.Code"] =
            (1, "a key by which the findings of one shared number are compared between the versions of two months, inside SharedOnceAsync; it is in no text and in no answer"),
        ["src/Ecr.Application/Permits/History/SaveCellSplitsHandler.cs | деталь month | plan.Unit.Label"] =
            (2, "F200: the sum of the parts, and a number that is not one result: the name of the month whose number the person divides, in a cell they write themselves; no column, table or value of others"),
        ["src/Ecr.Application/Permits/History/SaveCellSplitsHandler.cs | деталь month | unit.Label"] =
            (1, "F200: the name of the month whose number the person divides, in a cell they write themselves; no column, table or value of others"),
        ["src/Ecr.Application/Permits/History/PermitHistoryHandlers.cs | деталь headerFieldCode | header.Field.Code"] =
            (1, "feature (j) jh1: поле шапки, яке пише сам автор запиту (permitGap) — після гранта на проєкт; шапка — не Column/Table"),
        ["src/Ecr.Application/Permits/History/PermitHistoryHandlers.cs | деталь headerFieldCode | fieldCode"] =
            (1, "feature (j) jh1: те саме поле шапки запиту (foreignRegistry/deletedEntry/inactiveEntry), як у DocumentHeaderHandlers"),
        ["src/Ecr.Application/Permits/History/PermitHistorySupport.cs | текст | columnCode"] =
            (1, "echo of the column code of the request itself, after RequireTableVisibleAsync: the same text for a code that does not exist"),
        ["src/Ecr.Application/Permits/History/PermitHistorySupport.cs | текст | fieldCode"] =
            (1, "echo of the header field code of the request itself; a header field is neither a column nor a table"),
        ["src/Ecr.Application/Documents/DeleteDocumentHandler.cs | текст | period.PeriodKeyValue"] =
            (1, "a closed month with data of the document: named only when the person sees it (NamedMonths.Month), otherwise the text has no month"),
        ["src/Ecr.Application/Documents/DeleteDocumentHandler.cs | деталь periodKey | period.PeriodKeyValue.ToString(CultureInfo.InvariantCulture)"] =
            (1, "the same month"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | NamedMonths.WithHidden(DependentMonthsRule.Describe((dto.LockedSheetItems ?? []).Where(i => i.Affected).Select(i => (i.SheetCode, i.PeriodKey)), kind), anyHidden)"] =
            (1, "sheets and months the reader sees only (SeenByAsync); the rest is told as hidden"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | i.SheetCode"] =
            (2, "sheets and months the reader sees only (SeenByAsync); the rest is told as hidden"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | VersionMigrationLookupRemaps.MaxHeaderValues"] =
            (1, "a constant limit"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | c.Code"] =
            (1, "a code from the definition of the template, which the person edits (Template.Edit is asked first); no value"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | s.Code"] =
            (1, "a code from the definition of the template, which the person edits (Template.Edit is asked first); no value"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | t.Code"] =
            (1, "a code from the definition of the template, which the person edits (Template.Edit is asked first); no value"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | src.Code"] =
            (1, "code of a header field of the template, the same right"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | names[id].Name"] =
            (1, "Registry entry in a difference: only of columns the reader sees (DifferencesSeenAsync runs first) and of registries not denied to the reader (IsDeniedIn filters `names`)."),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | names[id].Code"] =
            (1, "Registry entry in a difference: only of columns the reader sees (DifferencesSeenAsync runs first) and of registries not denied to the reader (IsDeniedIn filters `names`)."),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | c.Name"] =
            (1, "name of a link between month columns of the template, the same right"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | i.NewValue"] =
            (1, "the path of the column in the new version of the template, not a value of a cell"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | dto.LostValues"] =
            (1, "a number, no value and no month"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | guardedValues"] =
            (1, "a number, no value and no month"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | plan.TransferredValues"] =
            (1, "a number, no value and no month"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | names.Count - NamedColumns"] =
            (1, "a number, no value and no month"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | c.SheetCode"] =
            (1, "address of a cell whose months differ, only where the reader sees it in the months that differ (DifferencesSeenAsync)"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | c.TableCode"] =
            (1, "address of a cell whose months differ, only where the reader sees it in the months that differ (DifferencesSeenAsync)"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | текст | c.ColumnCode"] =
            (1, "address of a cell whose months differ, only where the reader sees it in the months that differ (DifferencesSeenAsync)"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | деталь transferredValues | plan.TransferredValues.ToString(CultureInfo.InvariantCulture)"] =
            (1, "a number of values in the summary of a move, told to the person with Template.Edit who makes it"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | деталь lostValues | dto.LostValues.ToString(CultureInfo.InvariantCulture)"] =
            (1, "a number of values, no value and no month"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | деталь guardedValues | guardedValues.ToString(CultureInfo.InvariantCulture)"] =
            (1, "a number of values, no value and no month"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | деталь bindings | DescribeNames(unboundResults ?? [])"] =
            (1, "names from the definition of the template, which the person edits (Template.Edit is asked first)"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | деталь methodologyKeyList | foreignKeys.Count > 0 ? MessageNames.Listed(foreignKeys) : null"] =
            (1, "keys of methodologies in the template, the same right"),
        ["src/Ecr.Application/Documents/VersionMigration/MigrateDocumentVersionHandler.cs | деталь name | monthLinkConflicts?.Select(c => c.Name).FirstOrDefault()"] =
            (1, "a link between month columns of the template, the same right"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | текст | missingCode"] =
            (1, "D-12: поле шапки, яке пише сам автор запиту (неіснуючий запис довідника); шапка — не Column/Table"),
        ["src/Ecr.Application/Documents/DocumentHeaderHandlers.cs | деталь headerFieldCode | missingCode"] =
            (1, "те саме, що текст"),
        ["src/Ecr.Application/Documents/CalcStatus/GetDocumentCalcStatusHandler.cs | текст | key.Value"] =
            (1, "key of the server's own cache: the period the request itself names; it is not in the answer"),
        ["src/Ecr.Application/Workflow/SubmitSheetHandler.cs | деталь headerFieldCodes | Validation.RequiredHeaderCheck.Codes(emptyFields)"] =
            (1, "D-PS: codes of the empty required fields of the HEADER (not a column or a table: the header has no visibility rules); no values"),
        ["src/Ecr.Application/Workflow/SubmitSheetHandler.cs | деталь headerFieldNames | Validation.RequiredHeaderCheck.Names(emptyFields)"] =
            (1, "D-PS: the labels of the same fields"),
        ["src/Ecr.Application/Workflow/SubmitSheetHandler.cs | деталь fields | emptyFields.Select(f => f.Code).ToList()"] =
            (1, "D-PS: the same codes as a list"),
        ["src/Ecr.Application/Workflow/SubmitBlockChecks.cs | деталь sheetCode | source.Code"] =
            (1, "the sheet that has to be calculated first: named only after CanReadSheet of the month, otherwise the text has no name"),
        ["src/Ecr.Application/Workflow/SubmitBlockChecks.cs | деталь sheetName | source.NameL10n"] = (1, "the name of the same sheet"),
        ["src/Ecr.Application/Workflow/SubmitBlockChecks.cs | деталь month | monthText"] =
            (2, "the month the person submits: a key of a period, no column and no value"),
        ["src/Ecr.Application/Workflow/OutOfDateApproval.cs | текст | r.Code"] =
            (1, "code of a registry, not of a table or column; it goes into the hash of the facts only"),
        ["src/Ecr.Application/Documents/SlicePermissionMaps.cs | текст | code"] =
            (2, "перф зрізу: ключ «рядок:колонка» причин/підтверджень, винесений з GetTableSliceHandler; лише колонки, що пройшли CanReadColumn (S6)"),
        ["src/Ecr.Application/Documents/CellStyleAccessPolicy.cs | текст | cell.ColumnCode"] =
            (1, "CELL-STYLE P1A: ключ «рядок:колонка» лише для ВИДИМИХ колонок відповіді (visibleColumnCodeById); причина — enum, не значення"),
        ["src/Ecr.Application/Documents/GetTableSliceHandler.cs | текст | visibleCodeById[cell.ColumnDefId]"] =
            (1, "D-461: комірки формул, що дозволяють ручне значення, — лише видимих колонок відповіді (visibleCodeById)"),
        ["src/Ecr.Application/Documents/GetTableSliceHandler.cs | текст | visibleCodeById[b.ColumnDefId]"] =
            (1, "D-603: ключ «рядок:колонка» PI-комірок з «Дозволити ручне значення» — лише видимих колонок і рядків відповіді (visibleBindings)"),
        ["src/Ecr.Application/Documents/GetTableSliceHandler.cs | текст | visibleCodeById[binding.ColumnDefId]"] =
            (1, "D-603: ключ «рядок:колонка» sourceCells — лише видимих колонок і рядків відповіді (visibleBindings); не відмова"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.FormulaOverride.cs | деталь columnCode | columnCode"] =
            (1, "D-461: колонку назвав сам запит, і запис у неї рішення доступу вже дозволило (заборона читання забороняє й запис); причину не повертаємо"),
        ["src/Ecr.Application/Documents/GetTableSliceHandler.cs | текст | column.Code"] =
            (1, "ключ формату по колонках зрізу, вже відфільтрованих CanReadColumn"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | текст | code"] =
            (1, "колонки з запиту немає у версії (ехо вводу)"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | деталь columnCode | code"] =
            (1, "те саме, що текст"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | текст | columnCode"] =
            (1, "ехо вводу (колонки немає у версії)"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | деталь columnCode | columnCode"] =
            (1, "колонки з запиту немає у версії (ехо вводу)"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | текст | codeById[a.ColumnDefId]"] =
            (1, "ключі «рядок:колонка» лише комірок, які батч щойно записав з дозволом"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | текст | cell.ColumnCode"] =
            (1, "колонку назвав сам запит; текст — причина рішення, не значення"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | текст | table.Code"] =
            (2, "⚠ ВІДОМИЙ ВИТІК: EnforceRowCreationRules іде ДО EnsureAccessAsync (fixedRowMode, dynamicRowLimit)"),
        ["src/Ecr.Application/Documents/PatchCellsHandler.cs | деталь tableCode | table.Code"] =
            (2, "⚠ ВІДОМИЙ ВИТІК: те саме, що текст"),
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs | деталь tableCode | tableCode ?? string.Empty"] =
            (1, "OverwriteNotConflict (AN-114): ехо рядка, який людина сама просила перезаписати (overwriteRows із запиту), а не дані бази; рядок, якого немає серед конфліктів, нічого не розкриває"),
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs | деталь tableCode | tableCode"] =
            (1, "SplitNotReplaceable: echo of the cell the person marked in the request (overwriteRows), not data; a cell that is not in the preview is refused with the same text whether it exists or not"),
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs | деталь columnCode | columnCode"] =
            (1, "the same echo of the request as tableCode"),
        ["src/Ecr.Adapters.Excel/ExcelImporter.cs | деталь columnName | columnName"] =
            (1, "only the name the preview already showed this person at a divided cell (ShownName); otherwise null"),
        ["src/Ecr.Application/Documents/Discussions/TableDiscussionQueries.cs | текст | chat.Key.StateCode"] =
            (1, "ETag стрічки чату: ПІСЛЯ ResolveAsync (без доступу до таблиці — 404); код таблиці й аркуша читач назвав сам у запиті"),
        ["src/Ecr.Application/Documents/RecalculateDocumentHandler.cs | текст | periodKey.Value"] =
            (1, "TargetOf: ключ злиття черги з Id документа й періоду з самого запиту; ні колонки, ні значення, не потрапляє у відповідь"),
    };

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "T1-01")]
    public void Повідомлення_Check_завжди_несуть_таблицю_джерела()
    {
        var calls = new List<string>();
        var offenders = new List<string>();

        foreach (var file in SourceTree.Production())
        {
            var code = Lex(file.Text).Code;

            foreach (Match match in ToMessagesCall().Matches(code))
            {
                var open = match.Index + match.Length - 1;
                var args = TopLevelArguments(code, open);
                var where = $"{file.Path}:{LineOf(code, match.Index)}";
                calls.Add(where);

                if (args.Count < 6 && !args.Exists(a => a.TrimStart().StartsWith("sourceTableDefId:", StringComparison.Ordinal)))
                {
                    offenders.Add($"{where}: аргументів {args.Count}, таблиці джерела немає");
                }
            }
        }

        Assert.NotEmpty(calls);
        Assert.True(
            offenders.Count == 0,
            "CheckEvaluator.ToMessages без таблиці джерела (T1-01): текст звірки містить значення ОБОХ сторін, "
            + "і без SourceTableDefId читач із Deny на джерело бачить його значення:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "T1-01")]
    public void Повідомлення_валідації_назовні_лише_через_фільтр_видимості()
    {
        var consumers = ValidationMessageConsumers();
        var fresh = consumers
            .Where(f => !UnfilteredConsumers.ContainsKey(f.Path) && !VisibilityFilter().IsMatch(f.Code))
            .Select(f => f.Path)
            .Order(StringComparer.Ordinal)
            .ToList();
        var gone = UnfilteredConsumers.Keys
            .Except(consumers.Select(f => f.Path), StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        Assert.True(
            fresh.Count == 0,
            "Файл споживає ValidationMessage без фільтра видимості (T1-01, S6): повідомлення називає колонку "
            + "і несе її значення — пропусти його через HiddenValidationIssues.ForViewer/CanSee "
            + "(або DocumentReadScope.CanReadAt), або впиши файл у UnfilteredConsumers з причиною:"
            + Environment.NewLine + string.Join(Environment.NewLine, fresh));
        Assert.True(
            gone.Count == 0,
            "Файл більше не споживає ValidationMessage — прибери його з UnfilteredConsumers:"
            + Environment.NewLine + string.Join(Environment.NewLine, gone));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "T1-01")]
    public void Тексти_й_деталі_відмов_у_Deny_контексті_не_називають_нових_колонок_і_значень()
    {
        var actual = Inventory();
        var fresh = new List<string>();
        var gone = new List<string>();

        foreach (var (key, places) in actual.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var allowed = Reviewed.TryGetValue(key, out var entry) ? entry.Count : 0;
            if (places.Count > allowed)
            {
                fresh.Add($"{key}  ×{places.Count} (у переліку {allowed}): {string.Join(", ", places)}");
            }
        }

        foreach (var (key, entry) in Reviewed.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            var count = actual.TryGetValue(key, out var places) ? places.Count : 0;
            if (count < entry.Count)
            {
                gone.Add($"{key}  ×{count} (у переліку {entry.Count})");
            }
        }

        Assert.True(
            fresh.Count == 0,
            "Новий вираз з іменем колонки/таблиці чи значенням комірки в тексті або деталях відмови файлу, "
            + "що працює з Deny (T1-01). Перевір: чи може це побачити читач із забороною на цю колонку/таблицю "
            + "(відмова ДО рішення про доступ, ехо чужого рядка, лог)? Якщо ні — впиши в Reviewed з причиною; "
            + "якщо так — заміни ідентифікатором або перенеси після перевірки доступу:"
            + Environment.NewLine + string.Join(Environment.NewLine, fresh));
        Assert.True(
            gone.Count == 0,
            "Запис Reviewed більше не відповідає коду — зменш лічильник або прибери рядок:"
            + Environment.NewLine + string.Join(Environment.NewLine, gone));
    }

    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Architecture)]
    [Trait(TestCategories.Check, TestCategories.Static)]
    [Trait("Requirement", "T1-01")]
    public void Логи_в_Deny_контексті_не_несуть_імен_колонок_і_значень()
    {
        var offenders = new List<string>();

        foreach (var file in DenyContextFiles())
        {
            var lexed = Lex(file.Text);

            foreach (Match match in LogCall().Matches(lexed.Code))
            {
                if (Declaration().IsMatch(lexed.Code[..match.Index]))
                {
                    continue;
                }

                var open = match.Index + match.Length - 1;
                var close = ClosingParen(lexed.Code, open);
                var args = lexed.Code[(open + 1)..close];

                // Шаблон повідомлення — звичайний літерал: його текст не дані; дані — аргументи й дірки $"…".
                var plain = PlainLiteral().Replace(args, "\"\"");
                var holes = lexed.Holes.Where(h => h.Position > open && h.Position < close).Select(h => h.Expression);

                if (NamesOrValuesIn(InterpolatedLiteral().Replace(plain, "\"\"")) || holes.Any(NamesOrValuesIn))
                {
                    offenders.Add($"{file.Path}:{LineOf(lexed.Code, match.Index)}: {match.Groups["name"].Value}(…)");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Лог у файлі Deny-контексту несе ім'я колонки/таблиці чи значення (T1-01): журнал читає не той, "
            + "кому дозволено дані. Логуй ідентифікатори (TableDefId, ColumnDefId) і причину відмови:"
            + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    /// <summary>Поточний перелік: <c>файл | вид | вираз</c> → місця (рядки).</summary>
    private static Dictionary<string, List<int>> Inventory()
    {
        var result = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        void Add(string path, string kind, string expression, int line)
        {
            var key = $"{path} | {kind} | {Normalize(expression)}";
            if (!result.TryGetValue(key, out var lines))
            {
                result[key] = lines = [];
            }

            lines.Add(line);
        }

        foreach (var file in DenyContextFiles())
        {
            var lexed = Lex(file.Text);

            foreach (var hole in lexed.Holes.Where(h => NamesOrValuesIn(h.Expression)))
            {
                Add(file.Path, "текст", hole.Expression, LineOf(lexed.Code, hole.Position));
            }

            foreach (Match match in DetailEntry().Matches(lexed.Code))
            {
                var expression = match.Groups["expr"].Value;
                if (NamesOrValuesIn(PlainLiteral().Replace(expression, "\"\"")))
                {
                    Add(file.Path, $"деталь {match.Groups["key"].Value}", expression, LineOf(lexed.Code, match.Index));
                }
            }
        }

        return result;
    }

    private static IEnumerable<SourceFile> DenyContextFiles()
        => SourceTree.Production().Where(f => DenyMarker().IsMatch(Lex(f.Text).Code));

    private static List<(string Path, string Code)> ValidationMessageConsumers()
        => [.. SourceTree.Production()
            .Where(f => !f.Path.EndsWith("/HiddenValidationIssues.cs", StringComparison.Ordinal))
            .Select(f => (f.Path, Code: Lex(f.Text).Code))
            .Where(f => ValidationMessageType().IsMatch(PlainLiteral().Replace(f.Code, "\"\"")))];

    private static string Normalize(string expression) => Whitespace().Replace(expression.Trim(), " ");

    private static int LineOf(string text, int position)
    {
        var line = 1;
        for (var i = 0; i < position; i++)
        {
            if (text[i] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    /// <summary>Аргументи верхнього рівня виклику, що починається з дужки <paramref name="open"/>.</summary>
    private static List<string> TopLevelArguments(string code, int open)
    {
        var close = ClosingParen(code, open);
        var args = new List<string>();
        var depth = 0;
        var start = open + 1;

        for (var i = open + 1; i < close; i++)
        {
            var c = code[i];
            if (c == '"')
            {
                i = SkipLiteral(code, i);
                continue;
            }

            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                args.Add(code[start..i]);
                start = i + 1;
            }
        }

        if (code[start..close].Trim().Length > 0)
        {
            args.Add(code[start..close]);
        }

        return args;
    }

    private static int ClosingParen(string code, int open)
    {
        var depth = 0;
        for (var i = open; i < code.Length; i++)
        {
            var c = code[i];
            if (c == '"')
            {
                i = SkipLiteral(code, i);
                continue;
            }

            if (c == '(')
            {
                depth++;
            }
            else if (c == ')' && --depth == 0)
            {
                return i;
            }
        }

        throw new InvalidOperationException($"Незакрита дужка на позиції {open}.");
    }

    /// <summary>Грубий пропуск літерала в уже очищеному від коментарів коді (лапки з екрануванням).</summary>
    private static int SkipLiteral(string code, int quote)
    {
        var verbatim = quote > 0 && (code[quote - 1] == '@' || (quote > 1 && code[quote - 2] == '@'));
        for (var i = quote + 1; i < code.Length; i++)
        {
            if (!verbatim && code[i] == '\\')
            {
                i++;
                continue;
            }

            if (code[i] == '"')
            {
                if (verbatim && i + 1 < code.Length && code[i + 1] == '"')
                {
                    i++;
                    continue;
                }

                return i;
            }
        }

        return code.Length - 1;
    }

    /// <summary>
    /// Код без коментарів (тієї ж довжини: коментар → пробіли, переноси рядка збережено) і дірки
    /// інтерпольованих рядків верхнього рівня з позиціями.
    /// </summary>
    /// <remarks>
    /// ⚠ Власний лексер, а не <c>SourceTree.CodeLines</c>: той замінює літерали порожніми, а саме
    /// дірки <c>{…}</c> в <c>$"…"</c> — предмет сторожа. Розуміє звичайні, дослівні (<c>@</c>) і сирі
    /// (<c>"""</c>, <c>$$</c>) рядки, символьні літерали й екранування <c>{{</c>.
    /// </remarks>
    private static Lexed Lex(string text)
    {
        var code = new StringBuilder(text.Length);
        var holes = new List<Hole>();
        var i = 0;

        while (i < text.Length)
        {
            var c = text[i];

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
            {
                while (i < text.Length && text[i] != '\n')
                {
                    code.Append(' ');
                    i++;
                }

                continue;
            }

            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                var end = text.IndexOf("*/", i + 2, StringComparison.Ordinal);
                end = end < 0 ? text.Length : end + 2;
                for (; i < end; i++)
                {
                    code.Append(text[i] == '\n' ? '\n' : ' ');
                }

                continue;
            }

            if (c == '\'')
            {
                var end = i + 1;
                while (end < text.Length && text[end] != '\'' && text[end] != '\n')
                {
                    end += text[end] == '\\' ? 2 : 1;
                }

                end = Math.Min(end + 1, text.Length);
                code.Append(text, i, end - i);
                i = end;
                continue;
            }

            if (c is '"' or '$' or '@' && StringStart(text, i) is { } start)
            {
                var end = ReadString(text, start, holes, record: true);
                code.Append(text, i, end - i);
                i = end;
                continue;
            }

            code.Append(c);
            i++;
        }

        return new Lexed(code.ToString(), holes);
    }

    private sealed record StringShape(int Quote, int Dollars, bool Verbatim, int Quotes);

    /// <summary>Чи починається з <paramref name="i"/> рядковий літерал, і якого виду.</summary>
    private static StringShape? StringStart(string text, int i)
    {
        if (i > 0 && (char.IsLetterOrDigit(text[i - 1]) || text[i - 1] is '_' or '$' or '@'))
        {
            return null;
        }

        var j = i;
        var dollars = 0;
        var verbatim = false;
        while (j < text.Length && text[j] is '$' or '@')
        {
            if (text[j] == '$')
            {
                dollars++;
            }
            else
            {
                verbatim = true;
            }

            j++;
        }

        if (j >= text.Length || text[j] != '"')
        {
            return null;
        }

        var quotes = 0;
        while (j + quotes < text.Length && text[j + quotes] == '"')
        {
            quotes++;
        }

        // `""` — порожній звичайний літерал, не сирий.
        return new StringShape(j, dollars, verbatim, quotes >= 3 ? quotes : 1);
    }

    /// <summary>Читає літерал; повертає позицію за ним. Дірки верхнього рівня — у <paramref name="holes"/>.</summary>
    private static int ReadString(string text, StringShape shape, List<Hole> holes, bool record)
    {
        var raw = shape.Quotes >= 3;
        var open = Math.Max(1, shape.Dollars);
        var i = shape.Quote + shape.Quotes;

        while (i < text.Length)
        {
            var c = text[i];

            if (raw)
            {
                if (c == '"' && Run(text, i, '"') >= shape.Quotes)
                {
                    return i + shape.Quotes;
                }
            }
            else if (shape.Verbatim)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        i += 2;
                        continue;
                    }

                    return i + 1;
                }
            }
            else
            {
                if (c == '\\')
                {
                    i += 2;
                    continue;
                }

                if (c is '"' or '\n')
                {
                    return i + 1;
                }
            }

            if (shape.Dollars > 0 && c == '{')
            {
                var run = Run(text, i, '{');
                if (!raw && run >= 2)
                {
                    i += 2;
                    continue;
                }

                if (run >= open)
                {
                    var exprStart = i + run;
                    var exprEnd = HoleEnd(text, exprStart, out var after);
                    if (record)
                    {
                        holes.Add(new Hole(exprStart, text[exprStart..exprEnd]));
                    }

                    i = after;
                    continue;
                }

                i += run;
                continue;
            }

            i++;
        }

        return i;
    }

    /// <summary>Кінець виразу дірки (без формату й вирівнювання) і позиція за її закривною дужкою.</summary>
    private static int HoleEnd(string text, int start, out int after)
    {
        var depth = 0;
        var exprEnd = -1;
        var i = start;

        while (i < text.Length)
        {
            var c = text[i];

            if (c is '"' or '$' or '@' && StringStart(text, i) is { } nested)
            {
                i = ReadString(text, nested, [], record: false);
                continue;
            }

            if (c == '\'')
            {
                i++;
                while (i < text.Length && text[i] != '\'')
                {
                    i += text[i] == '\\' ? 2 : 1;
                }

                i++;
                continue;
            }

            if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']')
            {
                depth--;
            }
            else if (c == '}')
            {
                if (depth == 0)
                {
                    after = i + Run(text, i, '}');
                    return exprEnd < 0 ? i : exprEnd;
                }

                depth--;
            }
            else if (depth == 0 && exprEnd < 0 && (c == ',' || (c == ':' && !(i + 1 < text.Length && text[i + 1] == ':'))))
            {
                exprEnd = i;
            }

            i++;
        }

        after = text.Length;
        return exprEnd < 0 ? text.Length : exprEnd;
    }

    private static int Run(string text, int i, char c)
    {
        var n = 0;
        while (i + n < text.Length && text[i + n] == c)
        {
            n++;
        }

        return n;
    }

    private sealed record Hole(int Position, string Expression);

    private sealed record Lexed(string Code, List<Hole> Holes);

    /// <summary>Що робить файл Deny-контекстом: межі читання документа чи рішення про заборону.</summary>
    [GeneratedRegex(@"\b(DocumentReadScope|CanReadAt|CanReadColumn|CanReadTable|CanReadSheet|CanReadSheetCode|HiddenTableIds|HiddenColumnIds|HiddenTableDefIds|HiddenColumnDefIds|HiddenValidationIssues|EditDenyReason)\b")]
    private static partial Regex DenyMarker();

    /// <summary>
    /// Чи називає вираз колонку, таблицю, аркуш чи несе значення комірки: бодай один ідентифікатор у ньому —
    /// <c>Code</c>/<c>Name</c>/<c>Title</c>/<c>Caption</c>/<c>Label</c>/<c>Text</c>/<c>Value</c> (з префіксом і
    /// суфіксом мапи: <c>columnCodeById[…]</c>, <c>codeById</c>, <c>cell.ColumnCode</c>, <c>ValueNumeric</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ За ідентифікаторами, а не за <c>.Code</c> наприкінці: пошук у мапі кодів
    /// (<c>columnCodeById[id]</c>) — той самий витік, і ранній варіант сторожа його пропускав
    /// (мутація: дірка <c>{columnCodeById[address.ColumnDefId]}</c> лишалась зеленою).
    /// </remarks>
    private static bool NamesOrValuesIn(string expression)
        => Identifier().Matches(expression)
            .Select(m => m.Value)
            .Any(token => !NotData.Contains(token) && DataWord().IsMatch(token));

    /// <summary>Ідентифікатори, що лише схожі на дані: типи, службові члени, коди помилок.</summary>
    private static readonly HashSet<string> NotData = new(StringComparer.Ordinal)
    {
        "ErrorCodes", "StatusCode", "HttpStatusCode", "GetHashCode", "HasValue", "nameof", "ValueTuple",
        "MessageKey", "TryGetValue", "GetValueOrDefault", "CellValueReader",
    };

    [GeneratedRegex(@"[A-Za-z_]\w*")]
    private static partial Regex Identifier();

    [GeneratedRegex(@"^(?:\w*[a-z_])?(?:Code|Name|NameL10n|Title|Caption|Label|Text|Value\w*)s?(?:ById|ByCode|ByKey|Of|Map|Lookup)?$|^(?:code|name|title|caption|label|text|value)s?(?:[A-Z]\w*)?$")]
    private static partial Regex DataWord();

    [GeneratedRegex(@"\bCheckEvaluator\s*\.\s*ToMessages\s*\(")]
    private static partial Regex ToMessagesCall();

    [GeneratedRegex(@"\bHiddenValidationIssues\s*\.\s*(ForViewer|CanSee)\b|\.CanReadAt\s*\(")]
    private static partial Regex VisibilityFilter();

    [GeneratedRegex(@"\bValidationMessage\b")]
    private static partial Regex ValidationMessageType();

    /// <summary>Виклик логера: <c>logger.LogWarning(</c>, <c>.Log(</c>, метод <c>[LoggerMessage]</c> <c>LogX(</c>.</summary>
    [GeneratedRegex(@"(?<![\w])(?<!\bMathF?\.)(?<name>Log(?!2\b|10\b)\w*)\s*\(")]
    private static partial Regex LogCall();

    /// <summary>Перед збігом стоїть оголошення методу (<c>void LogX(</c>), а не виклик.</summary>
    [GeneratedRegex(@"\b(void|partial|Task)\s+$")]
    private static partial Regex Declaration();

    /// <summary>Запис деталей відмови в ініціалізаторі словника: <c>["key"] = вираз</c>.</summary>
    [GeneratedRegex(@"\[\s*""(?<key>\w+)""\s*\]\s*=\s*(?<expr>[^,;\r\n}]+)")]
    private static partial Regex DetailEntry();

    /// <summary>Звичайний (не інтерпольований) літерал.</summary>
    [GeneratedRegex(@"(?<![$@\w])""(?:[^""\\\n]|\\.)*""")]
    private static partial Regex PlainLiteral();

    [GeneratedRegex(@"\$@?""(?:[^""\\\n]|\\.)*""")]
    private static partial Regex InterpolatedLiteral();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
