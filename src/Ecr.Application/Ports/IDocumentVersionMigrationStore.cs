using Ecr.Application.Documents.VersionMigration;

namespace Ecr.Application.Ports;

/// <summary>Що лежить у документах проєкту — вхід планувальника переносу (ФВ-7.5).</summary>
/// <param name="DocumentIds">Документи проєкту.</param>
/// <param name="Cells">Непорожні значення за колонками й описами рядків поточної версії.</param>
/// <param name="HeaderValues">Непорожні значення шапки за полями поточної версії.</param>
/// <param name="LockedSheets">Скільки пар «аркуш × період» подано або затверджено.</param>
/// <param name="LockedSheetRefs">Самі ці пари (LP-32): за ними план вирішує, чи зачіпає перенос подане.</param>
public sealed record VersionMigrationScope(
    IReadOnlyList<long> DocumentIds,
    IReadOnlyList<VersionMigrationCellUsage> Cells,
    IReadOnlyDictionary<int, long> HeaderValues,
    int LockedSheets,
    IReadOnlyList<VersionMigrationLockedSheet>? LockedSheetRefs = null);

/// <summary>What the marker of a migration in progress knows about its rows.</summary>
/// <param name="StartedAt">When the migration started (UTC); an interrupted and resumed migration keeps its first start.</param>
/// <param name="RemovedRowMonths">Document and period pairs a row was removed from, also a row without a result.</param>
public sealed record VersionMigrationStart(DateTime StartedAt, IReadOnlyList<CalculationTarget> RemovedRowMonths);

/// <summary>Подана або затверджена пара «аркуш × період» документа проєкту (LP-32).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="SheetDefId">Аркуш вихідної версії.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="Status"><c>Submitted</c> або <c>Approved</c>.</param>
/// <param name="SheetCopyId">The copy of the sheet the state belongs to; <c>null</c> - the original.</param>
/// <param name="CopyOrdinal">Number of the copy (2, 3 …); <c>null</c> - the original.</param>
/// <param name="HoldsBindings">Approved with the bindings of its own (R4): the bindings of a version do not reach its numbers.</param>
public sealed record VersionMigrationLockedSheet(
    long DocumentId, int SheetDefId, int PeriodKey, string Status, long? SheetCopyId = null, short? CopyOrdinal = null,
    bool HoldsBindings = false);

/// <summary>A month in which a column the target version hides holds a number.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="SheetCopyId">Copy of the sheet; <c>null</c> - the original.</param>
/// <param name="ColumnDefId">Column of the TARGET version.</param>
/// <param name="PeriodKey">Month the value is stored in.</param>
public sealed record VersionMigrationHiddenValue(long DocumentId, long? SheetCopyId, int ColumnDefId, int PeriodKey);

/// <summary>An active binding of a column to a result of a methodology (<c>cfg.CalculationBinding</c>).</summary>
/// <param name="Id">Id; the largest one wins when two bindings match a cell.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="MethodologyId">Methodology.</param>
/// <param name="OutputCode">Output.</param>
/// <param name="MatchJson">Condition; its keys are column ids.</param>
public sealed record VersionMigrationBinding(int Id, int ColumnDefId, int MethodologyId, string OutputCode, string MatchJson);

/// <summary>An approved month of a sheet or of its copy.</summary>
/// <param name="DocumentId">Document.</param>
/// <param name="SheetCode">Code of the sheet.</param>
/// <param name="PeriodKey">Month.</param>
public sealed record ApprovedSheetMonth(long DocumentId, string SheetCode, int PeriodKey);

/// <summary>Непорожнє значення шапки документа проєкту (мапа Lookup: вхід планувальника й аудиту).</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="HeaderFieldDefId">Поле шапки вихідної версії.</param>
/// <param name="EntryId">Запис довідника; <c>null</c> — значення без запису (аномалія).</param>
/// <param name="Locked">У документа є подані/затверджені аркуші (інформативно: на допуск не впливає).</param>
public sealed record HeaderLookupValueRow(long DocumentId, int HeaderFieldDefId, long? EntryId, bool Locked);

/// <summary>Мапінг збору, що адресує колонку вихідної версії шаблону (D-1 RC20).</summary>
/// <param name="MappingId">Мапінг (<c>ext.EntityFieldMap.Id</c>).</param>
/// <param name="ColumnDefId">Колонка вихідної версії, на яку він вказує.</param>
/// <param name="IsActive"><c>false</c> — призупинений (збір за ним нічого не пише).</param>
/// <param name="ColumnPath">Шлях колонки за кодами <c>SHEET.TABLE.COLUMN</c> (джерело й поле не розкриваються).</param>
/// <param name="TableDefId">Таблиця колонки вихідної версії (режим рядків і рядок-адресат — D-1b P2-1/P2-2).</param>
/// <param name="TargetRowKey">
/// Ключ рядка-адресата (<c>null</c> — мапінг не матеріалізується). Для фіксованої таблиці рядок мусить існувати в
/// цільовій версії, інакше мапінг «переїде» й писатиме в нікуди.
/// </param>
public sealed record CollectionMappingRef(
    int MappingId, int ColumnDefId, bool IsActive, string ColumnPath, int TableDefId = 0, string? TargetRowKey = null);

/// <summary>How many projects and documents, other than the one being migrated, remain on the template version (D-1b P3).</summary>
/// <param name="Projects">Projects.</param>
/// <param name="Documents">Documents in them.</param>
public sealed record ProjectsOnVersion(int Projects, int Documents);

/// <summary>Поле мапінгу подій «атрибут → колонка» (D-1b RC20).</summary>
/// <param name="FieldId"><c>ext.SourceEventFieldMap.Id</c>.</param>
/// <param name="ColumnDefId">Колонка-ціль.</param>
public sealed record EventFieldRef(int FieldId, int ColumnDefId);

/// <summary>Мапінг подій джерела на динамічну таблицю документа (D-1b RC20).</summary>
/// <param name="MapId"><c>ext.SourceEventMap.Id</c>.</param>
/// <param name="SourceEntityId">Event template entity.</param>
/// <param name="DocumentId">Site document.</param>
/// <param name="TableDefId">Target table.</param>
/// <param name="IsActive"><c>false</c> — suspended.</param>
/// <param name="Fields">Mapping fields.</param>
public sealed record EventMapRef(
    int MapId, int SourceEntityId, long DocumentId, int TableDefId, bool IsActive, IReadOnlyList<EventFieldRef> Fields);

/// <summary>"Attribute → column, window = row" binding (D-1b RC20).</summary>
/// <param name="MapId"><c>ext.RowWindowMap.Id</c>.</param>
/// <param name="TableDefId">Таблиця.</param>
/// <param name="TargetColumnDefId">Колонка-ціль.</param>
/// <param name="StartColumnDefId">Початок вікна.</param>
/// <param name="EndColumnDefId">Кінець вікна.</param>
/// <param name="SelectorColumnDefId">Селектор; <c>null</c> — немає.</param>
/// <param name="IsActive"><c>false</c> — призупинена.</param>
public sealed record RowWindowMapRef(
    int MapId, int TableDefId, int TargetColumnDefId, int StartColumnDefId, int EndColumnDefId,
    int? SelectorColumnDefId, bool IsActive);

/// <summary>Нова колонка поля мапінгу подій.</summary>
/// <param name="FieldId">Поле.</param>
/// <param name="ColumnDefId">Колонка цільової версії.</param>
public sealed record EventFieldRemap(int FieldId, int ColumnDefId);

/// <summary>Куди переїжджає мапінг подій.</summary>
/// <param name="MapId">Мапінг.</param>
/// <param name="TableDefId">Таблиця цільової версії.</param>
/// <param name="Fields">Нові колонки його полів.</param>
public sealed record EventMapRemap(int MapId, int TableDefId, IReadOnlyList<EventFieldRemap> Fields);

/// <summary>Куди переїжджає прив'язка вікна.</summary>
/// <param name="MapId">Прив'язка.</param>
/// <param name="TableDefId">Таблиця цільової версії.</param>
/// <param name="TargetColumnDefId">Колонка-ціль.</param>
/// <param name="StartColumnDefId">Початок вікна.</param>
/// <param name="EndColumnDefId">Кінець вікна.</param>
/// <param name="SelectorColumnDefId">Селектор.</param>
public sealed record WindowMapRemap(
    int MapId, int TableDefId, int TargetColumnDefId, int StartColumnDefId, int EndColumnDefId, int? SelectorColumnDefId);

/// <summary>Plan decision: which event and window mappings are migrated (D-1b RC20).</summary>
/// <param name="Events">Event mappings.</param>
/// <param name="Windows">Window bindings.</param>
/// <param name="CollectionMappingIds">Collection mappings (<c>ext.EntityFieldMap</c>) that are migrated (D-1, D-1b P2-1/P2-2).</param>
public sealed record ExtendedMappingRemap(
    IReadOnlyList<EventMapRemap> Events,
    IReadOnlyList<WindowMapRemap> Windows,
    IReadOnlyList<int>? CollectionMappingIds = null)
{
    /// <summary>Nothing to migrate.</summary>
    public static ExtendedMappingRemap Empty { get; } = new([], []);
}

/// <summary>Користувачі, чиї профілі в кеші треба скинути після переносу.</summary>
/// <param name="Ids">Користувачі (не більше стелі).</param>
/// <param name="Overflow">Користувачів більше за стелю: перелік неповний, скидати треба ВЕСЬ кеш.</param>
public sealed record GrantedUsers(IReadOnlyList<int> Ids, bool Overflow);

/// <summary>
/// ✎ B74 P3 (D-576): пара (проєкт, шаблон) документа, з якого відкрили перенос, і її чинна версія. Нова версія шаблону
/// переносить разом усі документи ЦЬОГО шаблону в проєкті; інші шаблони проєкту незалежні.
/// </summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="TemplateId">Шаблон документа (<c>Document.TemplateId</c>; <c>NULL</c> — основний шаблон проєкту).</param>
/// <param name="IsPrimary">Шаблон — основний (шаблон <c>Project.TemplateVersionId</c>; до P6 його версію дублює проєкт).</param>
/// <param name="CurrentVersionId">
/// Current version of the pair: <c>doc.ProjectTemplate.CurrentTemplateVersionId</c>; for the main template without a pair row —
/// <c>Project.TemplateVersionId</c>.
/// </param>
public sealed record VersionMigrationTemplatePair(int ProjectId, int TemplateId, bool IsPrimary, int CurrentVersionId);

/// <summary>Store for migrating a project's documents to a new template version (FR-7.5).</summary>
/// <remarks>
/// ✎ B74 P3 (D-576): after <see cref="UseTemplate"/> every call with <c>projectId</c> sees only the documents of the pair's template
/// (and the lock/version — the pair's version). Without it — the whole project (main template), as before B74: this is how direct calls
/// to the store work in tests. The handler sets the template before the first call — by the same instance-configuration technique
/// as the handler's <c>BackupConfirmation</c>/<c>Range</c> (the store is scoped, one migration per instance).
/// </remarks>
public interface IDocumentVersionMigrationStore
{
    /// <summary>
    /// ✎ B74 P3 (D-576): пара (проєкт, шаблон) документа і її чинна версія; <c>null</c> — документа (чи пари) немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<VersionMigrationTemplatePair?> ReadTemplatePairAsync(long documentId, CancellationToken ct);

    /// <summary>
    /// ✎ B74 P3 (D-576): обмежує подальші виклики документами шаблону <paramref name="templateId"/>
    /// (<c>Document.TemplateId = templateId</c>, а для основного шаблону — і <c>NULL</c>).
    /// </summary>
    /// <param name="templateId">Template of the pair.</param>
    /// <param name="isPrimary">The template is the project's main template.</param>
    public void UseTemplate(int templateId, bool isPrimary);

    /// <summary>
    /// Блокує рядок проєкту до кінця транзакції й повертає його поточну версію
    /// шаблону; <c>null</c> — проєкту немає.
    /// </summary>
    /// <remarks>
    /// ✎ B74 P3 (D-576): блок — той самий рядок <c>doc.Project</c> (як і створення документа), а «поточна» — версія ПАРИ
    /// (<see cref="UseTemplate"/>), прочитана під цим блоком.
    /// </remarks>
    /// <remarks>
    /// ⚠ Лише всередині транзакції: без неї блок знімається одразу, і два
    /// переноси того самого проєкту розійшлися б з планом, який перевіряли.
    /// </remarks>
    public Task<int?> LockProjectVersionAsync(int projectId, CancellationToken ct);

    /// <summary>Ключі періодів проєкту за зростанням (RPT-STABLE Part B). Типова реалізація (обгортки) — порожній перелік.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<int>> ListPeriodKeysAsync(int projectId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<int>>([]);

    /// <summary>Документи проєкту за зростанням <c>Id</c> — порядок, у якому перенос блокує їхню структуру.</summary>
    public Task<IReadOnlyList<long>> ListDocumentIdsAsync(int projectId, CancellationToken ct);

    /// <summary>Рахує, що лежить у документах проєкту.</summary>
    public Task<VersionMigrationScope> ReadScopeAsync(int projectId, CancellationToken ct);

    /// <summary>
    /// The same, but only for periods ≥ <paramref name="fromPeriodKey"/> (RPT-STABLE Part B, migration "from a month"): values,
    /// submitted/approved pairs — only from these periods; the document header does not depend on a period. <c>0</c> — the whole project.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="fromPeriodKey">Ефективний початок.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>⚠ Типова реалізація (обгортки у тестах) ігнорує межу: перенос усього проєкту.</remarks>
    public Task<VersionMigrationScope> ReadScopeAsync(int projectId, int fromPeriodKey, CancellationToken ct)
        => ReadScopeAsync(projectId, ct);

    /// <summary>
    /// Непорожні значення шапки документів проєкту для вказаних полів: документ, поле, запис довідника та ознака
    /// «у документа є подані/затверджені аркуші». Викликається ЛИШЕ коли запит несе мапу Lookup.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="headerFieldDefIds">Поля шапки вихідної версії.</param>
    /// <param name="max">Стеля рядків: повертається не більше <c>max + 1</c> (надлишок — сигнал переповнення).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<HeaderLookupValueRow>> ListHeaderLookupValuesAsync(
        int projectId, IReadOnlyCollection<int> headerFieldDefIds, int max, CancellationToken ct);

    /// <summary>
    /// Approved months of the documents, of all their months whatever the range of the move: the header belongs to every month. Without
    /// the months of a version that has no approval. A store
    /// without them (a test) has none.
    /// </summary>
    /// <param name="documentIds">Documents.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<ApprovedSheetMonth>> ListApprovedMonthsAsync(IReadOnlyCollection<long> documentIds, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<ApprovedSheetMonth>>([]);

    /// <summary>
    /// How many grants (of any kind: prohibition and permission) are on the listed sheets,
    /// tables and columns of the source version — those the new version has nowhere to copy.
    /// </summary>
    /// <remarks>
    /// ⚠ Not only <c>IsDeny</c>: a lower-level permission on a resource (Read under the project's Write)
    /// also narrows access — the finest level is taken — so losing it widens access.
    /// </remarks>
    public Task<int> CountDenyGrantsAsync(
        IReadOnlyCollection<int> sheetIds, IReadOnlyCollection<int> tableIds, IReadOnlyCollection<int> columnIds,
        CancellationToken ct);

    /// <summary>
    /// D-6: скільки копій аркушів (<c>doc.DocumentSheet.CopyOfId IS NOT NULL</c>) у документах проєкту мають аркуш
    /// вихідної версії, якого цільова версія не має. Такий аркуш перенос не прибирає: копію спершу видаляють.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="sheetDefIds">Аркуші вихідної версії без відповідника в цільовій.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> CountSheetCopiesAsync(int projectId, IReadOnlyCollection<int> sheetDefIds, CancellationToken ct);

    /// <summary>
    /// D-10-b: скільки передач зрізу (<c>doc.EditAssignment</c>) проєкту, які перенос перейменував би з таблиці
    /// <c>X</c> на <c>Y</c> (пункти <c>Renamed</c> мапи), дали б ключ зрізу, що в документі вже зайнятий (наявна
    /// передача під <c>Y</c>) — запис упав би на <c>UQ_EditAssignment</c>. Без мапи перейменувань — 0 без звернення.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="plan">План переносу (пункти перейменування й «з місяця»).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int> CountAssignmentRenameConflictsAsync(int projectId, VersionMigrationPlan plan, CancellationToken ct);

    /// <summary>
    /// Скільки АКТИВНИХ прив'язок методологій до колонок вихідної версії не переїде: колонка не має
    /// відповідника в цільовій версії (<paramref name="columnMap"/>) або на відповідній колонці немає
    /// активної прив'язки тієї ж методології й виходу (D-13).
    /// </summary>
    /// <param name="sourceVersionId">Source template version.</param>
    /// <param name="columnMap">Source version column → target column (from the plan).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A binding lives on the methodology and is addressed by a column, while the column identifiers differ per version: after
    /// migration the run looks for bindings by columns of the TARGET version, and without a counterpart the computed column
    /// would stay empty without any error.
    /// </remarks>
    public Task<int> CountUnmappedBindingsAsync(
        int sourceVersionId, IReadOnlyDictionary<int, int> columnMap, CancellationToken ct);

    /// <summary>
    /// ✎ LAND-YEAR L3: те саме з мапою місяців — прив'язка немісячної колонки перенесена, коли кожна з її місячних
    /// колонок (<paramref name="monthColumnMap"/>) має активну прив'язку тієї ж методології й виходу.
    /// </summary>
    /// <param name="sourceVersionId">Source template version.</param>
    /// <param name="columnMap">Source version column → target column (from the plan, 1:1).</param>
    /// <param name="monthColumnMap">Non-monthly column of the source version → its monthly columns of the target.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The default implementation (wrappers in tests) does not see the month map: monthly columns count as not migrated —
    /// a refusal, not a silent permission.
    /// </remarks>
    public Task<int> CountUnmappedBindingsAsync(
        int sourceVersionId, IReadOnlyDictionary<int, int> columnMap,
        IReadOnlyDictionary<int, IReadOnlyList<int>> monthColumnMap, CancellationToken ct)
        => CountUnmappedBindingsAsync(sourceVersionId, columnMap, ct);

    /// <summary>The bindings that the count above counts, by name: <c>SHEET.TABLE.COLUMN (METHODOLOGY: OUTPUT)</c>, sorted.</summary>
    /// <param name="sourceVersionId">Source template version.</param>
    /// <param name="columnMap">Source version column → target column (from the plan, 1:1).</param>
    /// <param name="monthColumnMap">Non-monthly column of the source version → its monthly columns of the target.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<string>> ListUnmappedBindingsAsync(
        int sourceVersionId, IReadOnlyDictionary<int, int> columnMap,
        IReadOnlyDictionary<int, IReadOnlyList<int>> monthColumnMap, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// A mark of everything <see cref="ReadAnchorFillAsync"/> reads of the documents of the project: equal marks, equal answer. The long
    /// reading can so be done before the documents are locked; under the lock only the mark is read again. <c>null</c> - the store has
    /// none (a test), then the reading is done under the lock.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<string?> ReadContentStateAsync(int projectId, CancellationToken ct) => Task.FromResult<string?>(null);

    /// <summary>What fills these columns besides formulas: two commands, however many columns.</summary>
    /// <param name="columnDefIds">Columns of the target version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ColumnFillers> ReadFillersAsync(IReadOnlyCollection<int> columnDefIds, CancellationToken ct) => Task.FromResult(ColumnFillers.None);

    /// <summary>
    /// Takes one portion of the calculated numbers out of the columns, except those a submitted, approved or closed month shows; fewer than <paramref name="batch"/>
    /// - there are no more.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="fromPeriodKey">First month of the move; 0 - all.</param>
    /// <param name="columns">Columns of the target version.</param>
    /// <param name="closed">The closed months of each document, by the rule of its template too.</param>
    /// <param name="batch">Size of the portion.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What was taken, for the journal of the caller, who holds the transaction.</returns>
    public Task<IReadOnlyList<NumberWithoutFormula>> TakeNumbersWithoutFormulaAsync(
        int projectId, int fromPeriodKey, IReadOnlyList<ColumnWithoutFormula> columns, IReadOnlyCollection<CalculationTarget> closed, int batch,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<NumberWithoutFormula>>([]);

    /// <summary>
    /// How many numbers <see cref="TakeNumbersWithoutFormulaAsync"/> would take, by column and month: asked before the move, without deleted rows. After a move
    /// that was stopped too: those that stand in their new columns already are counted with the rest.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="fromPeriodKey">First month of the move; 0 - all.</param>
    /// <param name="columns">Columns that lose their formula.</param>
    /// <param name="closed">The closed months of each document, by the rule of its template too.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<NumbersWithoutFormulaCount>> CountNumbersWithoutFormulaAsync(
        int projectId, int fromPeriodKey, IReadOnlyList<ColumnWithoutFormula> columns, IReadOnlyCollection<CalculationTarget> closed, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<NumbersWithoutFormulaCount>>([]);

    /// <summary>
    /// Active bindings of the columns of both versions to results of methodologies, in the order of their ids. A store without them
    /// (a test) has none.
    /// </summary>
    /// <param name="sourceVersionId">The version the documents are on.</param>
    /// <param name="targetVersionId">The version they move to.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<VersionMigrationBinding>> ListBindingsAsync(int sourceVersionId, int targetVersionId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<VersionMigrationBinding>>([]);

    /// <summary>
    /// Months in which the columns hold a value: a stored one, or a result of a methodology bound to the column. For an added column that
    /// is a result another column already had: the month shows it as soon as the version binds the column. A store without them (a test)
    /// has none.
    /// </summary>
    /// <param name="documentIds">Documents with an approved month.</param>
    /// <param name="columns">Columns the target version hides.</param>
    /// <param name="added">Columns the target version adds.</param>
    /// <param name="fromPeriodKey">The first month of the move.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<VersionMigrationHiddenValue>> ListHiddenValuesAsync(
        IReadOnlyCollection<long> documentIds, IReadOnlyList<VersionMigrationColumn> columns, IReadOnlyList<VersionMigrationAddedColumn> added,
        int fromPeriodKey, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<VersionMigrationHiddenValue>>([]);

    /// <summary>
    /// F183: the kept renames of the project in the template of a version, and every column, in all versions, that stands under a path one of them or one
    /// of <paramref name="columnIds"/> mentions. Two empty lists - nothing was renamed, and no column was asked for.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="versionId">The version the project is on.</param>
    /// <param name="columnIds">Columns the move renames or puts into other ones.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<ColumnHistory> ReadColumnHistoryAsync(int projectId, int versionId, IReadOnlyCollection<int> columnIds, CancellationToken ct)
        => Task.FromResult(new ColumnHistory([], []));

    /// <summary>F183: the cells that the two versions connect to a source: the binding and its mapping are both switched on, as the load wants it.</summary>
    /// <param name="sourceVersionId">The version before the move.</param>
    /// <param name="targetVersionId">The version after it.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyList<CellBindingOfVersion>> ListCellBindingsAsync(int sourceVersionId, int targetVersionId, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<CellBindingOfVersion>>([]);

    /// <summary>
    /// F183: how many cells hold a number of a person whose entry in the journal would no longer say so after the move, or that nothing holds any more
    /// because the new version connects the cell to a source, by the column of the source version.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="fromPeriodKey">The first month of the move.</param>
    /// <param name="entries">The columns the entries may name; one with several targets is given once for each.</param>
    /// <param name="bound">The cells the new version connects; one with the mark of a manual value is safe.</param>
    /// <param name="yearTarget">The new version keeps its tables once a year.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<int, long>> CountTypedNumbersInDoubtAsync(
        int projectId, int fromPeriodKey, IReadOnlyCollection<TypedNumberEntry> entries, IReadOnlyCollection<NewlyBoundCell> bound, bool yearTarget,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<int, long>>(new Dictionary<int, long>());

    /// <summary>
    /// ✎ LAND-YEAR L3 (B-static): що зробить крок «немісячне значення → якір року» переходу на рік. Для кожної комірки
    /// колонки з <see cref="VersionMigrationPlan.AnchorColumns"/>, якої немає в якорі (найменший період року календаря
    /// проєкту, у межах переносу), — значення місяців того самого документа, таблиці й рядка (за <c>RowKey</c>): згодні —
    /// копія з найпізнішого місяця; різні — конфлікт. Якір без такого рядка — поза кроком (нічого не копіюється).
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="plan">План (мапи колонок/таблиць, «з місяця», колонки якоря).</param>
    /// <param name="maxConflicts">Стеля переліку конфліктів.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>Типова реалізація (обгортки в тестах) — кроку немає.</remarks>
    public Task<VersionMigrationAnchorFill> ReadAnchorFillAsync(
        int projectId, VersionMigrationPlan plan, int maxConflicts, CancellationToken ct)
        => Task.FromResult(VersionMigrationAnchorFill.None);

    /// <summary>
    /// Collection mappings (<c>ext.EntityFieldMap</c>) that address columns of the source template version (D-1 RC20).
    /// </summary>
    /// <param name="sourceVersionId">Source template version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ A mapping has neither a project nor its own version: it addresses a column by the numeric <c>ColumnDefId</c> of a specific
    /// template version, and materialization looks for table instances precisely by this column. After the project is moved
    /// to another version, a mapping that stayed on the old column writes nothing (collection "succeeds", but the cells are empty).
    /// </remarks>
    public Task<IReadOnlyList<CollectionMappingRef>> ListCollectionMappingsAsync(int sourceVersionId, CancellationToken ct);

    /// <summary>
    /// Moves collection mappings from columns of the source version to columns of the target by the migration map (D-1 RC20).
    /// </summary>
    /// <param name="columnMap">Source version column → target column (from the plan).</param>
    /// <param name="mappingIds">
    /// Which mappings exactly to move (a plan decision: taking into account the row mode and the target row). The rest,
    /// even with a column in the map, stay in place (a suspended mapping without a suitable place).
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many mappings were moved.</returns>
    /// <remarks>
    /// ⚠ Лише всередині транзакції переносу, після <see cref="LockProjectVersionAsync"/>: мапінги й документи
    /// перемикаються разом, інакше збір писав би за мапінгом, чия колонка вже не відповідає версії проєкту.
    /// Чіпає лише мапінги на колонку (<c>TargetKind = Column</c>) з ключем у мапі — решту (довідники, колонки
    /// інших версій) не зачіпає.
    /// </remarks>
    public Task<int> RemapCollectionMappingsAsync(
        IReadOnlyDictionary<int, int> columnMap, IReadOnlyCollection<int> mappingIds, CancellationToken ct);

    /// <summary>
    /// How many OTHER projects (and their documents) are on the source template version (D-1b P3).
    /// </summary>
    /// <param name="projectId">Project being migrated (not counted).</param>
    /// <param name="versionId">Source version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Collection, event and window mappings are global (one target per mapping): after migration they point to the new
    /// version, and projects that stay on the old one stop collecting until they are migrated. Counts only —
    /// without a project list (non-disclosure).
    /// </remarks>
    public Task<ProjectsOnVersion> CountOtherProjectsOnVersionAsync(int projectId, int versionId, CancellationToken ct);

    /// <summary>
    /// Мапінги подій джерела (<c>ext.SourceEventMap</c> із полями) документів проєкту (D-1b RC20).
    /// </summary>
    /// <param name="documentIds">Documents of the project being migrated (a mapping belongs to a specific document).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⛔ Only mappings of THESE documents: mappings of other projects are neither read nor changed.
    /// </remarks>
    public Task<IReadOnlyList<EventMapRef>> ListEventMapsAsync(IReadOnlyCollection<long> documentIds, CancellationToken ct);

    /// <summary>
    /// "Window = row" bindings (<c>ext.RowWindowMap</c>) on tables of both template versions (D-1b RC20).
    /// </summary>
    /// <param name="tableDefIds">Tables of the source and target versions (the target ones are needed to detect an occupied target).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<RowWindowMapRef>> ListRowWindowMapsAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>
    /// Moves event and window mappings to tables/columns of the target version, and the provenance of pulls
    /// (<c>ext.RowWindowValue</c>) of the project — to the new columns (D-1b RC20).
    /// </summary>
    /// <param name="projectId">Project being migrated (provenance — only of its table instances).</param>
    /// <param name="remap">What to migrate (plan decision).</param>
    /// <param name="columnMap">Source version column → target column (from the plan).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// ⚠ Only inside the migration transaction, after <c>ApplyAsync</c>. The composite keys <c>FK_RWM_*</c> are
    /// (TableDefId, ColumnDefId): the table and all columns change in ONE statement.
    /// </remarks>
    public Task RemapEventAndWindowMapsAsync(
        int projectId, ExtendedMappingRemap remap, IReadOnlyDictionary<int, int> columnMap, CancellationToken ct);

    /// <summary>
    /// Ключі опублікованих версій методологій, прив'язаних до цільової версії, що посилаються на колонки
    /// ІНШОЇ версії того самого шаблону (правила <c>MatchJson</c> і обов'язкові входи) і НЕ мають відповідника за
    /// шляхом (аркуш/таблиця/колонка) у цільовій версії (C1: з відповідником ключ перекладається при читанні).
    /// </summary>
    /// <param name="targetVersionId">Target template version.</param>
    /// <param name="limit">List ceiling (the rest is not needed: the refusal is single anyway).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Labels "methodology version rule|input sheet.table.column" of the foreign column; empty — all fine.</returns>
    /// <remarks>
    /// ⚠ <c>MatchJson</c>/<c>ColumnDefId</c> правила — ідентифікатори колонок конкретної версії шаблону, а версія
    /// методології обирається за датою, не за версією шаблону. Після переносу документ шукає ключі серед колонок
    /// ЦІЛЬОВОЇ версії: предикат не збігається ніколи (прогін нічого не рахує), а вимога <c>Block</c> блокує
    /// збереження. Чужими вважаються лише колонки версій ТОГО САМОГО шаблону — методологія може обслуговувати
    /// й інші шаблони. Активні прив'язки, активні правила, версії з <c>EffectiveFrom</c> (опубліковані й виведені).
    /// </remarks>
    public Task<IReadOnlyList<string>> ListForeignMethodologyKeysAsync(
        int targetVersionId, int limit, CancellationToken ct);

    /// <summary>
    /// Users with a DIRECT assignment of a role that has grants on sheets/tables/columns
    /// of the source version being migrated: their cached profiles must be reset after the commit.
    /// </summary>
    /// <param name="plan">Migration plan.</param>
    /// <param name="limit">List ceiling; exceeding it — <see cref="GrantedUsers.Overflow"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<GrantedUsers> ListUsersWithGrantsAsync(VersionMigrationPlan plan, int limit, CancellationToken ct);

    /// <summary>
    /// Migrates the data of all project documents per the plan and switches the project
    /// version. Called only in a transaction, after
    /// <see cref="LockProjectVersionAsync"/>.
    /// </summary>
    public Task ApplyAsync(int projectId, int targetVersionId, VersionMigrationPlan plan, CancellationToken ct);

    /// <summary>
    /// The same as <see cref="ApplyAsync(int, int, VersionMigrationPlan, CancellationToken)"/>, and after each
    /// command (batch) reports the stage and the number of changed rows.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="plan">План переносу.</param>
    /// <param name="onStep">Приймач прогресу; <c>null</c> — без прогресу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Типова реалізація прогрес ігнорує (обгортки у тестах, що знають лише чотириаргументний виклик):
    /// фонова задача тоді просто не бачить кроків усередині транзакції.
    /// </remarks>
    public Task ApplyAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep, CancellationToken ct)
        => ApplyAsync(projectId, targetVersionId, plan, ct);

    /// <summary>
    /// Те саме, що п'ятиаргументний <c>ApplyAsync</c>, але перед ВАЖКОЮ частиною (перенос комірок діапазонами з окремими
    /// комітами) викликає <paramref name="beforeCells"/> — усе, що може відмовити й має відкотитися разом із переносом
    /// (журнал аудиту, мапінги збору), щоб відмова не лишила частину комірок уже перенесеною.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="plan">План переносу.</param>
    /// <param name="onStep">Приймач прогресу; <c>null</c> — без прогресу.</param>
    /// <param name="beforeCells">Дії в транзакції переносу до важкої частини; <c>null</c> — немає.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Типова реалізація (обгортки у тестах) викликає <paramref name="beforeCells"/> до всього переносу — для сховища
    /// без діапазонних комітів різниці немає: все одно одна транзакція.
    /// </remarks>
    public async Task ApplyAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep,
        Func<CancellationToken, Task>? beforeCells, CancellationToken ct)
    {
        if (beforeCells is not null)
        {
            await beforeCells(ct).ConfigureAwait(false);
        }

        await ApplyAsync(projectId, targetVersionId, plan, onStep, ct).ConfigureAwait(false);
    }

    // ── Two transactions with an "migration in progress" marker (B1, P1-1/P1-2) ────────────────────────────────────────
    // The heavy part (cells, index, validation) goes in ranges with separate commits BETWEEN two transactions:
    // the first sets a committed marker on the project (writers and readers refuse with 409 ECR-DOC-4091), the second switches the version
    // and removes the marker atomically. Default implementations do nothing / do everything in the second transaction (wrappers in tests).

    /// <summary>Цільова версія незавершеного переносу проєкту (маркер); <c>null</c> — переносу в процесі немає.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> ReadMigrationMarkerAsync(int projectId, CancellationToken ct) => Task.FromResult<int?>(null);

    /// <summary>
    /// Start of the migration in progress and the months it removed rows from so far (the marker); <c>null</c> - no migration in
    /// progress.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<VersionMigrationStart?> ReadMigrationStartAsync(int projectId, CancellationToken ct)
        => Task.FromResult<VersionMigrationStart?>(null);

    /// <summary>
    /// Document and period pairs whose rows the migration changed (<c>aud.RowChange</c>, origin <c>VersionMigration</c>) since
    /// <paramref name="since"/>. An empty removed row is not journalled: see <see cref="VersionMigrationStart.RemovedRowMonths"/>.
    /// </summary>
    /// <param name="projectId">Project.</param>
    /// <param name="since">Start of the migration (UTC).</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<CalculationTarget>> ListRowChangesAsync(int projectId, DateTime since, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<CalculationTarget>>([]);

    /// <summary>Ставить маркер «міграція в процесі» (у транзакції виклику, яка його й фіксує).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="plan">План (його мапа дає відбиток, з яким відновлення після обриву звіряє повтор; інша мапа - 422).</param>
    /// <param name="startedByUserId">Хто розпочав (у маркері: хто/коли).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task BeginMigrationAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, int? startedByUserId, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>Переносить комірки, оформлення, рядки, індекс пошуку й валідацію діапазонами з комітом (поза транзакцією).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="plan">План.</param>
    /// <param name="onStep">Приймач прогресу.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task MoveDataAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep, CancellationToken ct)
        => Task.CompletedTask;

    /// <summary>
    /// The rest of the migration in the caller's transaction: header, composition, instances, new rows, grants, project version and removal of the marker.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="targetVersionId">Цільова версія.</param>
    /// <param name="plan">План.</param>
    /// <param name="onStep">Приймач прогресу.</param>
    /// <param name="beforeFinish">Дії в транзакції до фінішу (журнал, мапінги збору).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task CompleteAsync(
        int projectId, int targetVersionId, VersionMigrationPlan plan, VersionMigrationStepReporter? onStep,
        Func<CancellationToken, Task>? beforeFinish, CancellationToken ct)
        => ApplyAsync(projectId, targetVersionId, plan, onStep, beforeFinish, ct);
}
