using Ecr.Application.Calculations;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Application.Documents;

/// <summary>
/// Зріз таблиці для grid. **Найважчий регулярний запит системи**: бюджет
/// p95 1.5 с на 500×60, з яких 600 мс — вибірка з SQL (tz/08 §8.2).
/// </summary>
/// <param name="rowStore">Рядки екземпляра таблиці.</param>
/// <param name="cellStore">Значення комірок.</param>
/// <param name="metadata">Знімок структури версії шаблону.</param>
/// <param name="units">Довідник одиниць.</param>
/// <param name="access">Рішення доступу.</param>
/// <param name="methodologies">Конфігурація методологій.</param>
/// <param name="periods">Періоди документа.</param>
/// <param name="styles">Каталог стилів версії.</param>
/// <param name="memory">
/// Сховище кешу <c>RD-04</c>. У контейнері розв'язується завжди
/// (<c>Ecr.Infrastructure/DependencyInjection.cs:96</c>); значення за
/// замовчуванням існує лише заради тестів, що конструюють обробник вручну, і
/// вимикає кеш, а не підміняє його тихою заглушкою.
/// </param>
/// <param name="results">
/// Числа методологій (F-02). ⚠ Необов'язковий лише заради тестів, що
/// конструюють обробник вручну: у контейнері розв'язується завжди, і без нього
/// колонка <c>Calculated</c> була б порожньою — рівно дефект, який тут закрито.
/// </param>
/// <param name="conditionalFormats">
/// Правила умовного форматування версії (ФВ-2.6/2.7); один запит на зріз.
/// Необов'язковий лише заради тестів, що конструюють обробник вручну.
/// </param>
/// <param name="audit">
/// Журнал змін — для значка «правка поза вікном» (<c>ФВ-2.16</c>); один запит
/// на зріз. Необов'язковий лише заради тестів, що конструюють обробник вручну.
/// </param>
/// <param name="columnMapper">
/// C1: переклад Id колонок обов'язкових входів на колонки версії шаблону документа. <c>null</c> — Id локальні
/// (лише прямий конструктор у тестах).
/// </param>
/// <param name="registries">
/// CELL-STYLE L6: коди записів довідника для правил умовного форматування, що читають колонку-довідник
/// («статус рядка»). Запитується лише коли такі правила є в таблиці. Необов'язковий лише заради тестів.
/// </param>
/// <param name="formulaEngine">
/// Рушій виразів — для <c>ColumnDto.Expression</c> (UI-25, B4): розбір формули колонки й збір її
/// посилань. Необов'язковий лише заради тестів; без нього вираз не віддається ніколи.
/// </param>
/// <param name="cellStyles">
/// Користувацьке оформлення комірок (CELL-STYLE L3b); один запит на зріз. Необов'язковий лише заради
/// тестів, що конструюють обробник вручну.
/// </param>
/// <param name="overlayLog">
/// Журнал накладення результатів методологій (D-401: попередження про неоднозначні комірки).
/// Необов'язковий лише заради тестів.
/// </param>
/// <param name="groups">
/// Permits PRMG: резолвер груп - для колонки-довідника з ціллю-ГРУПОЮ правило умовного форматування читає КОД запису реєстру-члена.
/// <c>null</c> - груп немає (тести).
/// </param>
/// <param name="monthRouter">
/// Q-17: роутер власності місячних стовпців - значення колонки з іншим власником маскується, якщо період власника поза
/// областю ролі читача. <c>null</c> або прапор вимкнено - як до Q-17.
/// </param>
/// <param name="formulaOverrides">
/// ✎ D-461: позначки «ручне значення замість формули» (<see cref="FormulaOverrideSliceDto"/>). <c>null</c> — лише тести,
/// що конструюють обробник вручну (тоді ручних значень у відповіді немає).
/// </param>
/// <param name="formulaErrors">
/// ✎ C-1 (D-475): стан помилок формул (<see cref="TableSliceDto.CalcErrors"/>). <c>null</c> — тести, що конструюють
/// обробник вручну (тоді позначок у відповіді немає).
/// </param>
/// <param name="archivedCalculations">
/// ✎ project-window §10.4 (P6): знімок обчислених значень заархівованого періоду — для періоду з маркером колонки
/// <c>Calculated</c> і рядки <c>F_</c> беруть прив'язки й числа знімка, а не живі. <c>null</c> — лише тести, що
/// конструюють обробник вручну (тоді — наживо, як до P6).
/// </param>
/// <param name="cellSources">
/// ✎ D-603: прив'язки комірок до PI й останні значення PI (<see cref="TableSliceDto.SourceCells"/>). <c>null</c> — тести,
/// що конструюють обробник вручну (тоді прив'язок у відповіді немає).
/// </param>
/// <param name="rowStates">doc-server-paging: state of the page rows by id; <c>null</c> - tests (the full read).</param>
public sealed class GetTableSliceHandler(
    IRowStore rowStore,
    ICellStore cellStore,
    IMetadataCache metadata,
    IUnitCatalog units,
    IAccessDecisionService access,
    IMethodologyStore methodologies,
    IPeriodStore periods,
    IStyleCatalog styles,
    IMemoryCache? memory = null,
    ICalculationResultStore? results = null,
    IConditionalFormatStore? conditionalFormats = null,
    IAuditReader? audit = null,
    IFormulaEngine? formulaEngine = null,
    IColumnPathMapper? columnMapper = null,
    ICellStyleStore? cellStyles = null,
    IRegistryStore? registries = null,
    Microsoft.Extensions.Logging.ILogger<Calculations.CalculatedCellOverlay>? overlayLog = null,
    Permits.Groups.IPermitGroupResolver? groups = null,
    IMonthColumnRouter? monthRouter = null,
    IFormulaOverrideStore? formulaOverrides = null,
    IFormulaErrorStore? formulaErrors = null,
    IArchivedCalculationSnapshot? archivedCalculations = null,
    ICellSourceCatalog? cellSources = null,
    ITableRowStateReader? rowStates = null)
{
    /// <summary>
    /// Q-17: колонки таблиці з іншим власником, період якого НЕ в області ролі читача (<c>InPeriod(власник)</c>).
    /// </summary>
    /// <remarks>
    /// Правило спільне з переглядом прив'язки дозволу (B44) — <see cref="MonthOwnerReadScope"/>. Прапор вимкнено, таблиця
    /// поза маршрутизацією або власників нема — порожньо БЕЗ звернень до бази.
    /// </remarks>
    private Task<HashSet<int>> OwnerBlockedColumnsAsync(
        long documentId, Domain.Entities.Configuration.TableDef table, int viewPeriod, DocumentReadScope anyPeriod, CancellationToken ct)
        => MonthOwnerReadScope.BlockedColumnsAsync(monthRouter, documentId, table, viewPeriod, anyPeriod, ct);

    private readonly MethodologyRequiredColumnsCache _required = new(memory);

    /// <summary>
    /// Кеш позначки «обов'язкове за методологією».
    /// </summary>
    /// <remarks>
    /// ⚠ Відкритий заради <c>IsEnabled</c>: тест мусить мати змогу довести, що
    /// в зібраному контейнері кеш справді ввімкнений, а не мовчки вимкнувся
    /// разом із прискоренням, заради якого існує.
    /// </remarks>
    public MethodologyRequiredColumnsCache RequiredColumnsCache => _required;

    /// <summary>Читає зріз.</summary>
    public Task<TableSliceDto> HandleAsync(long documentId, long tableInstanceId,
                                           AccessProfile profile, string language, CancellationToken ct)
        => HandleCoreAsync(documentId, tableInstanceId, profile, language, rowLimit: null, head: null, ct);

    /// <summary>Найбільше рядків «першого екрана» (<see cref="HandleHeadAsync"/>) і сторінки (<see cref="HandlePageAsync"/>).</summary>
    public const int MaxHeadRows = 2000;

    /// <summary>
    /// ✎ perf-doc93: перші <paramref name="rows"/> рядків зрізу в порядку сітки — ті самі права, накладки й мапи, що й у
    /// <see cref="HandleAsync"/>, лише для цих рядків, — і скільки рядків у зрізі всього. Перший екран великої таблиці
    /// (HSE401: 6 430 рядків) приходить, поки весь зріз ще читається.
    /// </summary>
    /// <returns>Зріз перших рядків і кількість рядків усього зрізу.</returns>
    public async Task<(TableSliceDto Slice, int TotalRows)> HandleHeadAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, int rows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxHeadRows);
        var (slice, totalRows, _) = await HandlePageAsync(documentId, tableInstanceId, profile, language, cursor: null, rows, ct)
            .ConfigureAwait(false);
        return (slice, totalRows);
    }

    /// <summary>
    /// ✎ perf-open (all1217): сторінка зрізу — до <paramref name="rows"/> рядків ПІСЛЯ курсора в порядку сітки (той самий,
    /// що в <see cref="HandleAsync"/>: Ordinal опису рядка, далі Id), з тими самими правами, накладками й мапами лише для
    /// них, кількість рядків усього і курсор наступної сторінки (<c>null</c> — сторінка остання). Курсор — непрозорий ключ
    /// порядку останнього виданого рядка (<see cref="TableSliceCursor"/>), а не зсув: рядок, доданий чи видалений між
    /// запитами, не зсуває межу наступної сторінки (конвенція API — курсор, не offset). Без курсора — з початку;
    /// зіпсований курсор — теж з початку (як <c>CampaignCursor</c>): клієнт звіряє склеєне з <c>totalRows</c>.
    /// </summary>
    /// <returns>Зріз рядків сторінки, кількість рядків усього зрізу і курсор наступної сторінки.</returns>
    public async Task<(TableSliceDto Slice, int TotalRows, string? NextCursor)> HandlePageAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, string? cursor, int rows,
        CancellationToken ct)
    {
        var (slice, totalRows, nextCursor, _, _) = await HandleOpenAsync(
            documentId, tableInstanceId, profile, language, cursor, rows, ct).ConfigureAwait(false);
        return (slice, totalRows, nextCursor);
    }

    /// <summary>
    /// doc-server-paging (PR 1): <see cref="HandlePageAsync"/> plus the <c>rowsetToken</c> of the whole table.
    /// <paramref name="rows"/> = 0 is the frame: columns and maps, row count and token, no rows.
    /// </summary>
    /// <returns>
    /// The page, the row count, the next cursor, the <c>rowsetToken</c> and whether any live row of the table has a label.
    /// </returns>
    public async Task<(TableSliceDto Slice, int TotalRows, string? NextCursor, string RowsetToken, bool HasRowLabels)> HandleOpenAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, string? cursor, int rows,
        CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxHeadRows);
        var head = new HeadInfo { After = TableSliceCursor.Decode(cursor) };
        var slice = await HandleCoreAsync(documentId, tableInstanceId, profile, language, rows, head, ct).ConfigureAwait(false);
        return (slice, head.TotalRows, head.NextCursor, head.RowsetToken, head.HasRowLabels);
    }

    /// <summary>
    /// doc-server-paging (PR 1): up to <paramref name="rows"/> rows at grid position <paramref name="from"/>, or, with
    /// <paramref name="keys"/>, the rows with those keys (in grid order, unknown keys skipped). Same rights, overlays and
    /// maps as <see cref="HandleAsync"/>, only for these rows; plus the row count and the <c>rowsetToken</c> of the whole
    /// table (<see cref="Paging.TableRowOrder"/>).
    /// </summary>
    /// <remarks>
    /// The caller already has the frame, so what only describes COLUMNS is not read: unit symbols, methodology marks and
    /// provenance, the column style. Rights, masking and every per-row and per-cell map are the full ones.
    /// </remarks>
    /// <returns>The rows, the row count of the table and the current <c>rowsetToken</c>.</returns>
    public async Task<(TableSliceDto Slice, int TotalRows, string RowsetToken, int? Position)> HandleRowsAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, int from, int rows,
        IReadOnlySet<string>? keys, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(from);
        ArgumentOutOfRangeException.ThrowIfNegative(rows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxHeadRows);
        var head = new HeadInfo { From = from, Keys = keys, Detail = SliceDetail.Rows };
        var slice = await HandleCoreAsync(documentId, tableInstanceId, profile, language, rows, head, ct).ConfigureAwait(false);
        return (slice, head.TotalRows, head.RowsetToken, head.Position);
    }

    /// <summary>
    /// doc-server-paging: <see cref="HandleRowsAsync"/> for the first <paramref name="rows"/> rows whose reference is lost, with the count of
    /// all such rows and the places of the returned ones in grid order.
    /// </summary>
    /// <returns>The rows, the row count of the table, its <c>rowsetToken</c>, all lost rows and the places of the returned ones.</returns>
    public async Task<(TableSliceDto Slice, int TotalRows, string RowsetToken, int Lost, IReadOnlyList<int> Positions)> HandleLostReferencesAsync(
        long documentId, long tableInstanceId, AccessProfile profile, string language, int rows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rows);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(rows, MaxHeadRows);
        var head = new HeadInfo { LostReferences = true, Detail = SliceDetail.Rows };
        var slice = await HandleCoreAsync(documentId, tableInstanceId, profile, language, rows, head, ct).ConfigureAwait(false);
        return (slice, head.TotalRows, head.RowsetToken, head.Lost, head.Positions);
    }

    /// <summary>How much of the slice a request needs.</summary>
    private enum SliceDetail
    {
        /// <summary>Everything.</summary>
        Full,

        /// <summary>Rows with all per-row and per-cell maps; column descriptions are in the frame.</summary>
        Rows,
    }

    /// <summary>
    /// doc-server-paging (PR 1): version and orphan flag of the page rows only; <c>Live</c> is false when they came from the
    /// full read (an archived period has no live rows).
    /// </summary>
    private async Task<(IReadOnlyList<RowState> Rows, bool Live)> PageRowStatesAsync(
        long tableInstanceId, Domain.ValueObjects.PeriodKey period, HashSet<long> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return ([], true);
        }

        if (rowStates is not null)
        {
            var found = await rowStates.ReadAsync(tableInstanceId, period, ids, ct).ConfigureAwait(false);
            if (found.Count == ids.Count)
            {
                return (found, true);
            }
        }

        var all = await rowStore.GetRowsAsync(tableInstanceId, period, ct).ConfigureAwait(false);
        return ([.. all.Where(r => ids.Contains(r.Id))], false);
    }

    private sealed class HeadInfo
    {
        public TableSliceCursor.Key? After { get; init; }

        public int? From { get; init; }

        public IReadOnlySet<string>? Keys { get; init; }

        /// <summary>Only the rows whose reference is lost.</summary>
        public bool LostReferences { get; init; }

        /// <summary>All rows of the table whose reference is lost.</summary>
        public int Lost { get; set; }

        /// <summary>Places of the returned rows, for <see cref="LostReferences"/>.</summary>
        public IReadOnlyList<int> Positions { get; set; } = [];

        public SliceDetail Detail { get; init; }

        public int TotalRows { get; set; }

        /// <summary>Place of the row asked for by ONE key, in grid order.</summary>
        public int? Position { get; set; }

        public string? NextCursor { get; set; }

        public string RowsetToken { get; set; } = string.Empty;

        /// <summary>Some live row of the table, loaded or not, has a label in the reader's language.</summary>
        public bool HasRowLabels { get; set; }
    }

    /// <summary>A table the profile may read: the instance, the read scope (any period and this one) and the structure.</summary>
    internal sealed record OpenedTable(
        TableInstanceRef Instance, DocumentReadScope AnyPeriod, DocumentReadScope Readable,
        Domain.Entities.Configuration.TemplateVersionSnapshot Snapshot, Domain.Entities.Configuration.TableDef Table);

    /// <summary>Every read check of the slice, in one place for the slice and the totals; a hidden table is the same 404.</summary>
    internal async Task<OpenedTable> OpenAsync(
        long documentId, long tableInstanceId, AccessProfile profile, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ⛔ Право перевіряється ТУТ (`A7-53`). Контролер будував профіль і
        // передавав його далі, не питаючи нічого: `[Authorize]` пропускав
        // будь-кого, хто увійшов.
        if (!profile.HasInAnyProject("Document.View"))
        {
            throw new Errors.AccessDeniedException(
                "ECR-AUTH-0403", "Permission Document.View required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.permission",
                    ["permission"] = "Document.View",
                });
        }

        // ⛔ І ГРАНТ на проєкт (`A7-55`, `ФВ-6.13`). Функціональне право
        // каже «цей користувач узагалі працює з документами»; грант каже, з
        // ЯКИМИ. Без другої перевірки ресурсна модель — включно з `IsDeny`
        // (`ФВ-6.6`) — не діяла на читанні зовсім: `CanReadDocumentAsync`
        // існувала і не мала жодного виклику.
        // ⛔ B-08: невидимий документ — 404, як і `GET /documents/{id}`, а не 403
        // «NoGrant»: різниця відповідей сама розкривала б, що документ існує.
        // ФВ-6.14: і право — у проєкті документа.
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);

        // ⛔ Належність екземпляра таблиці документові з МАРШРУТУ (Q-171) і НЕрозкриття (P3/P3-7, EA6-D1): відсутній
        // екземпляр, екземпляр ЧУЖОГО документа й невидимий документ — ОДНА відповідь `err.ECR-DOC-0404.document`,
        // та сама, що в `PATCH /cells` і `POST /rows` (`DocumentVisibility.ResolveInDocumentAsync`). Окремі тіла
        // («не належить документу» / «екземпляра немає») давали оракул існування чужих `TableInstanceId`.
        var instance = await DocumentVisibility
            .ResolveInDocumentAsync(rowStore, documentId, tableInstanceId, ct).ConfigureAwait(false);

        // ⛔ S6 (ФВ-6.6): заборона на аркуш чи таблицю діє й на ЧИТАННЯ. До
        // цього зріз дивився лише на проєкт, і `IsDeny` на таблицю сірив
        // редагування, а числа віддавав. Прихована таблиця — той самий 404, що
        // й неіснуючий екземпляр (`RowStore.ResolveTableInstanceAsync`): 403
        // «заборонено» сам розповідав би, що таблиця є (той самий принцип, що й
        // B-08 для документа).
        var anyPeriodScope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyPeriodScope.InPeriod(new Ecr.Domain.ValueObjects.PeriodKey(instance.PeriodKey));

        if (!readable.CanReadTable(instance.TableDefId))
        {
            // P2-B (прохід A): схована таблиця - ТА САМА відповідь, що й неіснуючий/чужий екземпляр (`document`), байт у байт.
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // 1. Метадані — зі знімка, без звернення до БД (D-16).
        var snapshot = await metadata.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false);
        var table = snapshot.Sheets.SelectMany(sh => sh.Tables)
                        .FirstOrDefault(t => t.Id == instance.TableDefId)
                    // ⚠ Той самий факт, що й `ColumnDefHandlers.FindTable`/
                    // `ValidationRuleHandlers` (2026-09-23): «таблиці з таким Id
                    // немає в цій версії» — тому наявний ключ, а не новий.
                    ?? throw new Errors.NotFoundException(
                        "ECR-TMPL-0404", $"Table {instance.TableDefId} is not in the version structure.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-TMPL-0404.table",
                            ["tableDefId"] = instance.TableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            ["versionId"] = instance.TemplateVersionId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        });

        return new OpenedTable(instance, anyPeriodScope, readable, snapshot, table);
    }

    private async Task<TableSliceDto> HandleCoreAsync(long documentId, long tableInstanceId,
                                                      AccessProfile profile, string language, int? rowLimit,
                                                      HeadInfo? head, CancellationToken ct)
    {
        var detail = head?.Detail ?? SliceDetail.Full;
        var (instance, anyPeriodScope, readable, snapshot, table) =
            await OpenAsync(documentId, tableInstanceId, profile, ct).ConfigureAwait(false);

        // ⛔ L6-04: версії рядків читаються ДО значень. Навпаки (значення, потім
        //    версії) PATCH, що закомітився між двома читаннями, давав клієнту
        //    НОВУ версію зі СТАРИМ значенням — і наступна правка проходила
        //    перевірку версії, мовчки затираючи чужу. Стара версія з новим
        //    значенням безпечна: гірше, що буває, — зайвий 409.
        // doc-server-paging (PR 1): a page reads the row list index-only (`IX_TableRow_Live`: Id + RowKey) and the
        // version and orphan flag of ITS rows only (`PageRowStatesAsync`), not the state of every row of the instance.
        var rowIds = await rowStore.GetRowIdsAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct)
            .ConfigureAwait(false);

        // ✎ HU-16 (Q-17): склад рядків таблиці «місяці в колонках» — за якорем року. Екземпляр не-якірного періоду
        // (Scheduled/Open…), створений до прапора чи до появи якоря, не має дзеркал — добираємо їх (лише рядки).
        // Прапор вимкнено / таблиця поза маршрутизацією / період сам якір — жодного звернення до бази.
        IReadOnlySet<long> notCounted = new HashSet<long>();
        // RS: копії аркушів Q-17 не підтримують (рішення людини 03.11) — власний склад рядків, без дзеркал якоря.
        if (monthRouter is { Enabled: true } && instance.SheetCopyId is null && monthRouter.AppliesToTable(table))
        {
            var routing = await monthRouter.GetDocumentAsync(documentId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct).ConfigureAwait(false);
            var anchor = routing is null
                ? null
                : await monthRouter.AnchorOfAsync(routing.ProjectId, instance.PeriodKey / 100, ct).ConfigureAwait(false);
            if (anchor is { } anchorKey && anchorKey.Value != instance.PeriodKey)
            {
                // P2-1: добір рядків — best-effort. Документ під переносом версії/видаленням або зайнятий замок
                // (`ECR-DOC-4091`) — слайс віддаємо без добору, а не 409 на читанні.
                // ✎ perf-doc93 (огляд #1079): перший екран і зріз цілком ідуть паралельно. Добір повертає, скільки рядків,
                // яких цей запит НЕ бачив, тепер є (створив він сам або переможець гонки — дубль ключа теж), а зайнятий
                // замок (`ECR-DOC-4091`) означає, що копію, можливо, саме робить інший запит: в обох випадках склад
                // перечитується. Теплий запит (усе вже є) — без зайвого читання (бюджет команд Scheduled ≤ Open + 3).
                bool reread;
                try
                {
                    reread = await rowStore
                        .MirrorAnchorRowsIntoInstanceAsync(instance, anchorKey, [.. rowIds.Keys], table.SheetDefId, ct)
                        .ConfigureAwait(false) > 0;
                }
                catch (Errors.EcrException ex) when (string.Equals(ex.ErrorCode, "ECR-DOC-4091", StringComparison.Ordinal))
                {
                    reread = true;
                }

                if (reread)
                {
                    rowIds = await rowStore.GetRowIdsAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct)
                                           .ConfigureAwait(false);
                }
            }
            else if (anchor is not null && instance.HasApprovedSheet != false
                     && await rowStore
                         .GetLateRowIdsAsync(
                             [tableInstanceId], new Domain.ValueObjects.PeriodKey(instance.PeriodKey),
                             snapshot.YearLayout ? Security.LateRowsOf.Month : Security.LateRowsOf.Page, ct)
                         .ConfigureAwait(false) is { Count: > 0 } late)
            {
                // R4: the first month holds the rows of the whole year; approved, its page shows those it was approved with.
                // The page is taken from these rows below, so its rows, its number of rows and its token have no late one either.
                // F13: the page of a year shows them, marked: the sums of the approved month leave them out.
                if (snapshot.YearLayout)
                {
                    notCounted = late;
                }
                else
                {
                    rowIds = Security.LateRows.Without(rowIds, late);
                }
            }
        }

        // ✎ perf-doc93: перший екран — перші рядки В ПОРЯДКУ СІТКИ (той самий, що збирає рядки нижче: Ordinal опису
        // рядка, далі Id); решта коду працює з цією підмножиною (усі мапи фільтруються за keyById).
        HashSet<long>? headRowIds = null;
        IReadOnlyList<RowState>? pageRows = null;
        var liveRows = false;
        if (rowLimit is { } limit)
        {
            head!.TotalRows = rowIds.Count;
            var ordered = Paging.TableRowOrder.Of(rowIds, table);
            head.RowsetToken = Paging.TableRowOrder.Token(ordered);

            // A label comes only from the template row (`Label` below); a dynamic row has none. The snapshot and the live row keys
            // are already here: no command. The keys are those of the rows this reader pages through, deleted ones are not among them.
            head.HasRowLabels = table.Rows.Any(r => !r.IsDeleted && !string.IsNullOrEmpty(r.LabelL10n.Get(language)) && rowIds.ContainsKey(r.RowKeyValue));
            List<Paging.TableRowOrder.Entry> page;
            if (head.Keys is { } keys)
            {
                page = [.. ordered.Where(r => keys.Contains(r.RowKey)).Take(limit)];
                head.Position = keys.Count == 1 && page.Count == 1 ? ordered.IndexOf(page[0]) : null;
            }
            else if (head.LostReferences)
            {
                var lost = (await rowStore
                    .GetOrphanedRowIdsOfTableAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct)
                    .ConfigureAwait(false)).ToHashSet();
                var places = Enumerable.Range(0, lost.Count == 0 ? 0 : ordered.Count).Where(i => lost.Contains(ordered[i].Id)).ToList();
                head.Lost = places.Count;
                head.Positions = [.. places.Take(limit)];
                page = [.. head.Positions.Select(i => ordered[i])];
            }
            else if (head.From is { } from)
            {
                page = [.. ordered.Skip(from).Take(limit)];
            }
            else
            {
                // ✎ perf-open (all1217): сторінка — рядки з ключем порядку (Ordinal, Id) ПІСЛЯ курсора (keyset), а не зсув.
                var after = head.After;
                var next = ordered.Where(r => after is null || r.Order.CompareTo(after.Value) > 0).Take(limit + 1).ToList();
                page = [.. next.Take(limit)];
                head.NextCursor = next.Count > limit && page.Count > 0 ? TableSliceCursor.Encode(page[^1].Order) : null;
            }

            rowIds = page.ToDictionary(r => r.RowKey, r => r.Id, StringComparer.Ordinal);
            headRowIds = [.. rowIds.Values];
            (pageRows, liveRows) = await PageRowStatesAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), headRowIds, ct)
                .ConfigureAwait(false);
        }

        var versions = pageRows is not null
            ? pageRows.ToDictionary(r => r.RowKey, r => r.RowVersion, StringComparer.Ordinal)
            : await rowStore.GetRowVersionsAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct)
                .ConfigureAwait(false);

        // 2. Значення — ОДИН запит на весь зріз. N+1 тут коштує бюджету
        //    1.5 с на 500×60 (tz/08 §8.2).
        //    ⚠ O3b: з періодом екземпляра — seek в одній партиції замість
        //    скану `doc.TableInstance` по всіх (1 984 → 2 читання).
        var cells = headRowIds is null
            ? await cellStore
                .ReadSliceAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct)
                .ConfigureAwait(false)
            : await cellStore
                .ReadSliceOfRowsAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), headRowIds, ct)
                .ConfigureAwait(false);

        // 3. Права — ОДИН виклик на весь зріз, не по комірці.
        // ✎ perf-doc93: перший екран — той самий `Decide` лише на свої рядки, не на весь зріз.
        // ✎ perf-open (all1217): сторінка — той самий прохід зрізу з мемо класу рядка (`SliceRowsDecisionsAsync`: запис і
        // фарбування з ОДНОГО контексту зрізу), а не
        // поштучний `Decide` на кожну адресу (`CanEditCellsAsync`: 2 000 рядків × 45 колонок = 90 тис. викликів на сторінку).
        // The whole table is asked twice, "may be edited" here and "may be coloured" below: one reading serves both.
        using var oneReading = headRowIds is null ? access.ReuseSliceContexts(rowsStayAsTheyAre: true) : null;
        var pageDecisions = headRowIds is null
            ? null
            // The rows just read as live need no second look by id; otherwise the decision service finds them itself.
            : liveRows
                ? await access.PageDecisionsAsync(
                    profile, instance, anyPeriodScope, rowIds.ToDictionary(kv => kv.Value, kv => kv.Key), ct).ConfigureAwait(false)
                : await access.SliceRowsDecisionsAsync(profile, tableInstanceId, headRowIds, ct).ConfigureAwait(false);
        var decisions = pageDecisions?.Edit
            ?? await access.CanEditSliceAsync(profile, tableInstanceId, ct).ConfigureAwait(false);

        var keyById = rowIds.ToDictionary(kv => kv.Value, kv => kv.Key);

        // ⛔ F-02 (четвертий раунд UX): колонка `Calculated` отримує число
        // методології ПОСИЛАННЯМ (`D-69`) — тут, у зрізі, з якого малює сітка.
        // Доти зріз віддавав лише введені колонки, і `EMISSION` була порожньою,
        // хоча панель результатів показувала R1 = 20. Таблиця без такої колонки
        // не робить жодного додаткового запиту.
        // The calculation rows of a "months in columns" table get theirs too. The same place serves the exported files.
        if (results is not null)
        {
            cells = (await new Calculations.ShownResults(methodologies, results, monthRouter, archivedCalculations, overlayLog)
                .ApplyAsync(documentId, instance.PeriodKey, [new Calculations.ShownTable(instance, table, rowIds, cells)], ct)
                .ConfigureAwait(false))[tableInstanceId];
        }

        // A column the template got after the approval of this month: empty here, after every number was put in and before anything looks.
        var lateCells = await Security.LateRows.CellsOfPageAsync(rowStore, table, instance, ct).ConfigureAwait(false);
        cells = lateCells.Empty(cells, rowIds);
        // Only the months whose cells of the column the reader may see.
        var approvedWithout = lateCells.Columns
            .Select(c => (c.ColumnDefId, Months: (IReadOnlyList<int>)
                [.. c.Months.Where(m => anyPeriodScope.InPeriod(new Domain.ValueObjects.PeriodKey(m)).CanReadColumn(c.ColumnDefId))]))
            .Where(c => c.Months.Count > 0)
            .ToDictionary(c => c.ColumnDefId, c => c.Months);

        var monthColumns = Calculations.MonthRowResultOverlay.MonthColumns(table);
        if (monthColumns.Count > 0)
        {
            // Сітка показує ці комірки розрахунковими (`CalculatedCell`), а не просто заблокованим рядком.
            decisions = Calculations.MonthRowResultOverlay.MarkCalculated(decisions, table, rowIds, monthColumns);
        }

        var orphans = pageRows is not null
            ? pageRows.ToDictionary(r => r.Id, r => r.IsOrphaned)
            : await rowStore.GetOrphanFlagsAsync(tableInstanceId, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct)
                .ConfigureAwait(false);

        // ⛔ Позначення одиниці РОЗВ'ЯЗУЄТЬСЯ, а не лишається порожнім.
        // Тут стояло `UnitSymbol: null` — і поле, оголошене в контракті,
        // ніколи не несло значення. Наслідок видно на кожному екрані:
        // оператор бачить «12» і не знає, кілограми це чи тонни, а вся
        // система побудована навколо того, що в кожного числа є одиниця
        // (`ФВ-16.1`). Тонни під виглядом кілограмів — помилка в тисячу
        // разів, і помічає її регулятор.
        //
        // ⚠ Довідник читається ОДИН раз на зріз і кешується сховищем:
        // запит на колонку зробив би шістдесят походів у базу там, де
        // бюджет усього зрізу — 1.5 с.
        var symbolById = detail == SliceDetail.Full
            ? (await units.GetAsync(ct).ConfigureAwait(false)).Units.Values
                .ToDictionary(u => u.Id, u => Units.UnitSymbolText.Of(u).Get(language) ?? u.Code)
            : [];

        // ⛔ Директива «правила методологій на сторінці»: оператор мав
        // дізнаватися про обов'язковий вхід методології лише ПІСЛЯ спроби
        // зберегти (`PatchCellsHandler.EnforceRequiredInputsAsync`) — жодного
        // сигналу на сітці ДО того не було. Тут той самий факт (яка версія
        // методології зараз чинна для цієї таблиці й що вона вимагає)
        // рахується для позначки в заголовку, а не для gate.
        var methodologyColumns = detail == SliceDetail.Full
            ? await RequiredByMethodologyColumnIdsAsync(
                table, documentId, instance, ct).ConfigureAwait(false)
            : MethodologyColumns.None;
        var requiredByMethodology = methodologyColumns.Required;

        // ✎ D-577 (інспектор комірки): хто пише колонку і хто читає її як обов'язковий вхід — по КОЛОНЦІ. Лише коли до
        // таблиці прив'язано методологію: два пакетні звернення (прив'язки з виходами, підписи версій), не по колонці.
        var (calculatedBy, readBy) = await ColumnMethodologiesAsync(table.Id, methodologyColumns, language, ct).ConfigureAwait(false);

        // ⛔ Директива registry-lookup / cell-style, PR B2: жива сітка досі не
        // показувала оформлення, задане автором шаблону (`ColumnDef.StyleId`)
        // — стиль долітав лише до Excel-експорту (`StyleMapper.cs`). Один
        // запит на ВЕСЬ знімок стилів версії (`IStyleCatalog.GetAsync`, уже
        // такий самий за формою, що й `units.GetAsync` вище), не по колонці:
        // шістдесят колонок не повинні коштувати шістдесяти походів у базу.
        // doc-server-paging: a page needs styles only for its rows' own style.
        var needStyles = detail == SliceDetail.Full || table.Rows.Any(r => !r.IsDeleted && r.StyleId is not null);
        var styleById = needStyles
            ? await styles.GetAsync(instance.TemplateVersionId, ct).ConfigureAwait(false)
            : new Dictionary<int, Domain.Entities.Configuration.StyleDef>();

        // ⛔ `V-14`: прихована колонка (Appearance → Hidden) приходила в зріз, і
        // сітка показувала її та давала редагувати — хоча експорт її вже
        // пропускає (`DocumentDataExporter`). Приховане не віддається тут, і
        // «видно оператору» означає одне й те саме в сітці та в книзі.
        //
        // ⛔ S6: колонка під забороною (ФВ-6.6) не віддається ЗОВСІМ — ні
        // значенням, ні описом (код, заголовок, одиниця — теж її дані), так
        // само, як прихована: сітка малює рівно ті колонки, що прийшли.
        // ⛔ UI-25 (B4): вираз формули колонки — лише коли читач бачить усі її посилання.
        // Формули беруться ОДИН раз на таблицю зі знімка (без запитів у БД).
        var columnFormulas = table.Formulas
            .Where(f => !f.IsDeleted && f.Scope == Domain.Enums.FormulaScope.Column && f.ColumnDefId is not null)
            .GroupBy(f => f.ColumnDefId!.Value)
            .ToDictionary(g => g.Key, g => g.First());

        var columns = table.Columns
            .Where(c => !c.IsDeleted && !c.IsHidden && readable.CanReadColumn(c.Id))
            .OrderBy(c => c.Ordinal)
            .Select(c => new ColumnDto(
                c.Id, c.Code, c.HeaderL10n.Get(language) ?? c.Code, c.DataType.ToString(),
                c.Ordinal, c.IsReadOnly, c.IsRequired && !lateCells.LeftOut.Contains(c.Id), c.DisplayFormat, c.DefaultValue,
                c.LookupRegistryDefId, c.UnitId, SymbolOf(symbolById, c.UnitId),
                c.Precision, c.Scale, requiredByMethodology.Contains(c.Id) && !lateCells.LeftOut.Contains(c.Id), StyleOf(styleById, c.StyleId), c.WidthPx,
                ColumnExpressionVisibility.Visible(
                    columnFormulas.GetValueOrDefault(c.Id), table, c.Id, snapshot, readable, formulaEngine),
                c.HeaderGroupId,
                c.LookupFilter,
                calculatedBy.GetValueOrDefault(c.Id),
                readBy.GetValueOrDefault(c.Id))
            {
                AddedAfterApprovalOf = approvedWithout.GetValueOrDefault(c.Id),
                IsLeftOut = lateCells.LeftOut.Contains(c.Id),
                LeavesLateRowsOut = notCounted.Count > 0 && Security.LateRows.AreLeftOutOf(c, instance.PeriodKey),
                ShowTotal = c.ShowsTotal,
                UnitColumnCode = RowUnits.UnitColumnOf(table, c, readable.CanReadColumn)?.Code,
            })
            .ToList();

        // Групи заголовків: лише ті, у піддереві яких є видима колонка; колонка без групи/з невідомою — без групи.
        var groupById = table.HeaderGroups.ToDictionary(g => g.Id);
        var visibleGroups = new HashSet<int>();
        foreach (var column in columns)
        {
            var cursor = column.HeaderGroupId;
            while (cursor is { } gid && groupById.TryGetValue(gid, out var g) && visibleGroups.Add(gid))
            {
                cursor = g.ParentGroupId;
            }
        }

        var headerGroups = table.HeaderGroups
            .Where(g => visibleGroups.Contains(g.Id))
            .OrderBy(g => g.Ordinal).ThenBy(g => g.Id)
            .Select(g => new ColumnHeaderGroupDto(
                g.Id, g.Code, g.ParentGroupId is { } p && visibleGroups.Contains(p) ? p : null,
                g.Ordinal, g.HeaderL10n.Get(language) ?? g.Code))
            .ToList();

        var columnCodeById = table.Columns.ToDictionary(c => c.Id, c => c.Code);

        // 4. Незаповнені комірки в зрізі не існують узагалі — вони не
        //    матеріалізуються (ФВ-3.8), і клієнт бере DefaultValue колонки.
        //    ⚠ Явна порожнеча — інший стан: вона матеріалізована і мусить
        //    дійти до клієнта, інакше «свідомо порожньо» перетвориться на
        //    «не заповнювали» і підставиться дефолт (R-B4). Передається як
        //    присутній ключ зі значенням null.
        //
        // ⛔ Перелік рядків будується з САМИХ РЯДКІВ, а не з комірок
        // (директива №09 `W8` п.2, `S-13`). Групування по `cells` означало, що
        // рядок без жодної комірки в зрізі не існує — тобто щойно створений
        // документ віддавав ПОРОЖНЮ фіксовану таблицю, у яку нема куди
        // вводити перше число. Порожнеча була не станом даних, а наслідком
        // способу побудови відповіді.
        //
        // ⛔ S6: значення заборонених колонок відкидаються ТУТ — після накладення
        // чисел методологій, щоб і обчислена колонка під забороною не
        // повернулась у відповідь.
        // ✎ Q-17: значення колонки з іншим власником (за прапора) читач бачить лише коли область його ролі містить
        // ПЕРІОД ВЛАСНИКА: комірка «чужого» місяця поза областю маскується, як недоступна.
        var ownerBlocked = await OwnerBlockedColumnsAsync(documentId, table, instance.PeriodKey, anyPeriodScope, ct)
            .ConfigureAwait(false);
        var mask = new SliceCellMask(keyById, columns.Select(c => (c.Id, c.Code)), ownerBlocked, lateCells);

        // ⚡ Перф зрізу (HSE401: ~10⁵ комірок): рішення «віддати колонку?» і її ключ у `RowDto.Cells` — один раз на
        // колонку, а не на комірку; групування за рядком — без LINQ GroupBy. Набір і ключі — ті самі.
        var cellKeyByColumn = new Dictionary<int, string?>();
        var cellsByRow = new Dictionary<long, List<CellRecord>>(rowIds.Count);
        foreach (var cell in cells)
        {
            var columnId = cell.Address.ColumnDefId;
            if (!cellKeyByColumn.TryGetValue(columnId, out var cellKey))
            {
                cellKey = readable.CanReadColumn(columnId) && !ownerBlocked.Contains(columnId)
                    ? columnCodeById.TryGetValue(columnId, out var code)
                        ? code
                        : columnId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : null;
                cellKeyByColumn[columnId] = cellKey;
            }

            if (cellKey is null)
            {
                continue;
            }

            if (!cellsByRow.TryGetValue(cell.Address.TableRowId, out var own))
            {
                cellsByRow[cell.Address.TableRowId] = own = [];
            }

            own.Add(cell);
        }

        // Підписи й порядок — з опису рядка шаблону (`RowDef`). Раніше тут
        // стояли `Ordinal: 0` і `Label: null` на КОЖНОМУ рядку: поля контракту
        // існували й не несли нічого, а фіксована таблиця приходила на екран
        // без назв рядків — тобто без того єдиного, за чим оператор упізнає,
        // куди він пише.
        var rowDefs = table.Rows
            .Where(r => !r.IsDeleted)
            .ToDictionary(r => r.RowKeyValue, StringComparer.Ordinal);

        // fx-table-filter-nested-groups: parent of a template row (`RowDef.ParentRowDefId`) as the parent's row key, so the
        // client nests groups (Group -> Group -> Item). From the metadata snapshot already in memory: no extra query.
        var rowKeyByDefId = new Dictionary<int, string>(rowDefs.Count);
        foreach (var def in rowDefs.Values)
        {
            rowKeyByDefId.TryAdd(def.Id, def.RowKeyValue);
        }

        // ✎ B175: дефолти рядка — тим самим сирим текстом, що `ColumnDto.DefaultValue` (Lookup — код запису), і лише
        // на колонки, які прийшли в зріз (прихована/заборонена колонка не віддає й свого дефолту).
        var visibleColumnCodes = columns.Select(c => c.Code).ToHashSet(StringComparer.Ordinal);

        var rows = rowIds
            .Select(pair => new
            {
                RowKey = pair.Key,
                RowId = pair.Value,
                Def = rowDefs.GetValueOrDefault(pair.Key),
            })
            .OrderBy(r => r.Def?.Ordinal ?? int.MaxValue)
            .ThenBy(r => r.RowId)
            .Select(r => new RowDto(
                RowKey: r.RowKey,
                Ordinal: r.Def?.Ordinal ?? 0,
                RowKind: r.Def is null ? table.RowMode.ToString() : r.Def.RowKind.ToString(),
                Label: r.Def?.LabelL10n.Get(language),
                RowVersion: versions.GetValueOrDefault(r.RowKey) ?? string.Empty,
                Cells: RowCells(cellsByRow.GetValueOrDefault(r.RowId), cellKeyByColumn),
                IsOrphaned: orphans.TryGetValue(r.RowId, out var orph) && orph,
                Style: StyleOf(styleById, r.Def?.StyleId),
                Defaults: RowDefaults(r.Def, visibleColumnCodes),
                ParentRowKey: r.Def?.ParentRowDefId is { } parentId ? rowKeyByDefId.GetValueOrDefault(parentId) : null,
                UnitId: r.Def?.UnitId)
            {
                AddedAfterApproval = notCounted.Contains(r.RowId),
            })
            .ToList();

        // 5. Компактні мапи: grid має одразу знати, що сіре і чому (заборони),
        //    і що дозволене лише з підтвердженням (`ФВ-2.16`, `#43`), — без
        //    другого запиту в обох випадках.
        // HSE401: колонки формул (обчислювані) - їхню нередагованість клієнт виводить сам з типу колонки
        // (`permissions.ts`: Formula/Calculated без запису = `CalculatedCell`; ручне значення D-461 сервер знімає ключем
        // і `formulaOverride`). Тож ключ `CalculatedCell` на КОЖНУ таку комірку (6 428 x 31 = ~200k ключів) не віддається.
        var computedColumns = columns
            .Where(c => c.DataType is nameof(Domain.Enums.CellDataType.Formula) or nameof(Domain.Enums.CellDataType.Calculated))
            .Select(c => c.Id)
            .ToHashSet();

        // ⚠ S6 (заборонена колонка не дає ключа) і `#43` (підтвердження) — у `SlicePermissionMaps`; колонка там
        // розв'язується один раз, а не на кожне з ~200k рішень.
        var (permissions, confirmations) = SlicePermissionMaps.Build(
            decisions, keyById, readable.CanReadColumn, columnCodeById, computedColumns);

        // ФВ-2.6/2.7: умовне форматування — ОДИН запит на версію й та сама
        // чиста функція, що в Excel-експорті (`ConditionalFormatEvaluator`).
        var formats = await ConditionalFormatsAsync(instance.TemplateVersionId, table.Code, [.. columns.Where(c => mask.Sees(c.Id))], rows, ct)
            .ConfigureAwait(false);

        var outOfWindow = await OutOfWindowCellsAsync(
            documentId, instance.PeriodKey, mask, ct).ConfigureAwait(false);

        var userStyles = await UserCellStylesAsync(tableInstanceId, instance.PeriodKey, keyById, mask, liveRows, ct)
            .ConfigureAwait(false);

        // ⛔ CELL-STYLE P1A: «можна фарбувати» — рішення запису `PATCH …/cell-styles` (`CanStyleSliceAsync` = те саме
        // `Decide(ignoreColumnFlags: true)`, що й `CanClearCellsAsync`), НЕ `CellPermissions`: ті враховують ознаки
        // колонки «обчислювана»/«лише читання», а для кольору вони не заважають. Лише видимі колонки (S6).
        // ✎ perf-open (all1217): перший екран / сторінка — те саме рішення фарбування лише на свої рядки, як і права вище.
        // Доти перший екран HSE401 рахував колір для всіх 6 430 рядків (~75–180 мс із ~200–380 мс запиту), а віддавав сотню.
        var styleDecisions = pageDecisions?.Style
            ?? await access.CanStyleSliceAsync(profile, tableInstanceId, ct).ConfigureAwait(false);
        var styleAccess = CellStyleAccessPolicy.Build(
            styleDecisions, keyById, columns.ToDictionary(c => c.Id, c => c.Code));

        var (formulaOverride, sourceCells) = await FormulaOverrideAsync(
                table, instance, tableInstanceId, keyById, mask, profile,
                anyPeriodScope.ProjectId, ct)
            .ConfigureAwait(false);

        // ✎ C-1 (D-475): marks of formula errors. The flag of the instance knows only its own cells; a year sheet also shows cells of other
        // months, and a wrong number next to them must not look right - one command then.
        var ownerOfComputed = formulaErrors is null || instance.SheetCopyId is not null
            ? null
            : await FormulaOverride.ComputedColumnOwners.ForAsync(
                    monthRouter, anyPeriodScope.ProjectId, table, new Domain.ValueObjects.PeriodKey(instance.PeriodKey), ct)
                .ConfigureAwait(false);
        var calcErrors = formulaErrors is not null && (instance.HasFormulaErrors || ownerOfComputed is { Count: > 0 })
            ? await CalcErrorsAsync(
                    documentId, tableInstanceId, table.Id, instance.PeriodKey, ownerOfComputed, mask, anyPeriodScope, snapshot, profile,
                    language, ct)
                .ConfigureAwait(false)
            : null;

        return new TableSliceDto(
            tableInstanceId, instance.PeriodKey, columns, rows, permissions, confirmations, formats, outOfWindow,
            userStyles, StyleOf(styleById, table.HeaderStyleId), styleAccess)
        {
            HeaderGroups = headerGroups,
            TemplateVersionId = instance.TemplateVersionId,
            FormulaOverride = formulaOverride,
            SourceCells = sourceCells,
            CalcErrors = calcErrors,
            DependentMonths = DependentMonthsOf(decisions, readable.CanReadColumn, columnCodeById),
        };
    }

    /// <summary>
    /// ✎ B79 (квіз 16.11): для підказки сірої комірки — аркуші й затверджені місяці, що замикають стовпець
    /// (<c>DependentMonthsLocked</c>); перше рішення стовпця (правило — на рівні стовпця, не рядка). Лише видимі колонки.
    /// </summary>
    internal static IReadOnlyDictionary<string, IReadOnlyList<DependentMonthsBlockDto>>? DependentMonthsOf(
        IReadOnlyDictionary<Domain.ValueObjects.CellAddress, Security.EditDecision> decisions,
        Func<int, bool> canReadColumn,
        IReadOnlyDictionary<int, string> columnCodeById)
    {
        Dictionary<string, IReadOnlyList<DependentMonthsBlockDto>>? result = null;
        foreach (var (address, decision) in decisions)
        {
            if (decision.Reason != Domain.Enums.EditDenyReason.DependentMonthsLocked
                || decision.BlockingSheets is not { Count: > 0 } sheets
                || !canReadColumn(address.ColumnDefId)
                || !columnCodeById.TryGetValue(address.ColumnDefId, out var code)
                || result?.ContainsKey(code) == true)
            {
                continue;
            }

            (result ??= new Dictionary<string, IReadOnlyList<DependentMonthsBlockDto>>(StringComparer.Ordinal))[code] =
                [.. sheets.Select(s => new DependentMonthsBlockDto(s.SheetCode, s.Months))];
        }

        return result;
    }

    /// <summary>
    /// ✎ C-1 (D-475): стан помилок формул видимих комірок зрізу; джерело «не оновлено» — лише якщо читач бачить його
    /// таблицю й колонку (S6). ОДИН запит, лише з прапорцем екземпляра.
    /// </summary>
    private async Task<IReadOnlyDictionary<string, CellCalcErrorDto>?> CalcErrorsAsync(
        long documentId, long tableInstanceId, int tableDefId, int periodKey, IReadOnlyDictionary<int, int>? owners, SliceCellMask mask,
        DocumentReadScope anyPeriod, Domain.Entities.Configuration.TemplateVersionSnapshot snapshot, AccessProfile profile, string language,
        CancellationToken ct)
    {
        // A copy left in the opened month is no longer worked out: the state of a cell is the one in the month of its number.
        var rows = owners is { Count: > 0 }
            ? [.. (await formulaErrors!.ReadTableAsync(documentId, tableDefId, [periodKey, .. owners.Values], ct).ConfigureAwait(false))
                .Where(r => r.PeriodKey == owners.GetValueOrDefault(r.ColumnDefId, periodKey))]
            : await formulaErrors!
                .ReadInstancesAsync([tableInstanceId], new Domain.ValueObjects.PeriodKey(periodKey), ct)
                .ConfigureAwait(false);
        var result = new Dictionary<string, CellCalcErrorDto>(StringComparer.Ordinal);

        // Registry searches that found nothing: their registries are read in one command after the loop, only when there are any.
        var searches = new List<(string Cell, (string Registry, string Value) Search, (int ColumnDefId, long EntryId)? Entry)>();

        // The source of a mark lies in its own period (Q-17: and its column in its own month), as in the list of calculation issues.
        var scopes = new Dictionary<int, DocumentReadScope>();
        async Task<DocumentReadScope> InAsync(int period)
        {
            if (!scopes.TryGetValue(period, out var scope))
            {
                scopes[period] = scope = await MonthOwnerReadScope
                    .InPeriodAsync(monthRouter, metadata, documentId, new Domain.ValueObjects.PeriodKey(period), anyPeriod, ct)
                    .ConfigureAwait(false);
            }

            return scope;
        }

        if (monthRouter is not null && anyPeriod.DependsOnPeriod)
        {
            // The version of every source month in one statement, not one statement per month.
            int[] sources = [.. rows
                .Where(r => r.Kind == Domain.Entities.Calculations.FormulaError.BlockedKind)
                .Select(r => r.SourcePeriodKey ?? periodKey)
                .Distinct()];
            await monthRouter.PrimeDocumentsAsync(documentId, sources, ct).ConfigureAwait(false);
        }

        foreach (var row in rows)
        {
            if ((row.PeriodKey == periodKey ? mask.KeyOf(row.TableRowId, row.ColumnDefId) : mask.KeyOf(row.RowKey, row.ColumnDefId)) is not { } cell)
            {
                continue;
            }

            FormulaErrorSourceDto? source = null;
            if (row.Kind == Domain.Entities.Calculations.FormulaError.BlockedKind
                && row.SourceTableDefId is { } sourceTableId && row.SourceColumnDefId is { } sourceColumnId
                && await InAsync(row.SourcePeriodKey ?? periodKey).ConfigureAwait(false) is var readable
                && readable.CanReadTable(sourceTableId) && readable.CanReadColumn(sourceColumnId)
                && snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == sourceTableId) is { } sourceTable
                && sourceTable.Columns.FirstOrDefault(c => c.Id == sourceColumnId) is { } sourceColumn)
            {
                source = new FormulaErrorSourceDto(
                    sourceTable.Code, row.SourceRowKey ?? string.Empty, sourceColumn.Code,
                    row.SourcePeriodKey == periodKey ? null : row.SourcePeriodKey);
            }

            result[cell] = new CellCalcErrorDto(row.Kind, row.ErrorCode, row.Since, source);
            if (registries is not null && Recalculation.FormulaErrorInputs.Search(row.InputsJson) is { } search)
            {
                // As in the list of issues: what comes from an input is shown to a reader of every input.
                var inputs = Recalculation.FormulaErrorInputs.Parse(row.InputsJson);
                var seen = true;
                foreach (var input in inputs)
                {
                    var scope = await InAsync(row.PeriodKey + input.PeriodOffset).ConfigureAwait(false);
                    seen &= scope.CanReadTable(input.TableDefId) && scope.CanReadColumn(input.ColumnDefId);
                }

                if (seen)
                {
                    searches.Add((cell, search, Recalculation.FormulaErrorInputs.EntryOf(inputs, search.Value)));
                }
            }
        }

        if (searches.Count > 0)
        {
            var texts = new Registries.RegistryMissTexts(registries);
            await texts.LoadAsync(searches.Select(s => s.Search.Registry), ct).ConfigureAwait(false);
            var shown = searches
                .Select(s => (s.Cell, s.Entry, Miss: texts.Of(s.Search, profile, anyPeriod.ProjectId, language)))
                .Where(s => s.Miss is not null)
                .ToList();
            var entries = shown.Select(s => s.Entry).OfType<(int ColumnDefId, long EntryId)>().ToHashSet();
            var names = entries.Count == 0 ? null : await formulaErrors!.LookupNamesAsync(entries, ct).ConfigureAwait(false);
            foreach (var (cell, entry, miss) in shown)
            {
                var name = entry is { } key && names is not null && names.TryGetValue(key, out var text) ? text.Get(language) : null;
                result[cell] = result[cell] with { Miss = string.IsNullOrEmpty(name) ? miss : miss! with { Value = name } };
            }
        }

        return result.Count == 0 ? null : result;
    }

    /// <summary>
    /// ✎ D-461: ручні значення замість формул і що з формул таблиці дозволяє ручне значення; <c>null</c> — у таблиці
    /// немає формул колонки/комірки (нуль звернень до бази й нуль байтів у відповіді).
    /// </summary>
    /// <remarks>
    /// ⚠ S6, нерозкриття: лише ВИДИМІ колонки (<paramref name="mask"/> — без схованих і заборонених), як і значення.
    /// Один запит позначок на зріз, лише коли в таблиці є формули колонки/комірки.
    /// <para>
    /// ✎ D-603: те саме для комірок, прив'язаних до PI: прив'язки — з кешу похідних версії (таблиця без прив'язок —
    /// нуль звернень), значення PI — ОДИН запит на екземпляр за префіксом <c>PK_CellSourceValue</c>; число звернень не
    /// залежить від кількості комірок.
    /// </para>
    /// </remarks>
    private async Task<(FormulaOverrideSliceDto? Override, IReadOnlyDictionary<string, CellSourceSliceDto>? Sources)>
        FormulaOverrideAsync(
        Domain.Entities.Configuration.TableDef table,
        TableInstanceRef instance,
        long tableInstanceId,
        Dictionary<long, string> keyById,
        SliceCellMask mask,
        AccessProfile profile,
        int projectId,
        CancellationToken ct)
    {
        var templateVersionId = instance.TemplateVersionId;
        var periodKey = instance.PeriodKey;
        var policy = FormulaOverride.FormulaOverridePolicy.For(table);
        var bindings = cellSources is null
            ? null
            : (await cellSources.ForVersionAsync(templateVersionId, ct).ConfigureAwait(false)).ForTable(table.Id);
        if (!TableQuery.ManualCellIndex.CanHoldManualValues(policy, bindings is { Count: > 0 }))
        {
            return (null, null);
        }

        var visibleCodeById = mask.CodeById;
        var computedVisible = table.Columns
            .Where(c => c.IsComputed && visibleCodeById.ContainsKey(c.Id))
            .ToList();

        var overridableColumns = computedVisible
            .Where(c => policy.ColumnFormula(c.Id)?.AllowManualOverride == true)
            .Select(c => c.Code)
            .Order(StringComparer.Ordinal)
            .ToList();

        // ✎ D-603: комірки, прив'язані до PI й видимі (колонка й рядок відповіді), з «Дозволити ручне значення».
        var rowKeys = bindings is { Count: > 0 } ? keyById.Values.ToHashSet(StringComparer.Ordinal) : null;
        var visibleBindings = bindings is { Count: > 0 }
            ? bindings.Values
                .Where(b => visibleCodeById.ContainsKey(b.ColumnDefId) && rowKeys!.Contains(b.RowKey))
                .ToList()
            : [];

        var overridableCells = policy.AllowingCells
            .Where(cell => visibleCodeById.ContainsKey(cell.ColumnDefId))
            .Select(cell => $"{cell.RowKey}:{visibleCodeById[cell.ColumnDefId]}")
            .Concat(visibleBindings
                .Where(b => b.AllowManualOverride)
                .Select(b => $"{b.RowKey}:{visibleCodeById[b.ColumnDefId]}"))
            .Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal)
            .ToList();

        // A cell kept in another month has its mark and its value of PI there. Whether the reader may see it is decided by the mask,
        // wherever they lie. A copy of a sheet keeps every cell in its own month.
        var period = new Domain.ValueObjects.PeriodKey(periodKey);
        var owners = instance.SheetCopyId is null && (formulaOverrides is not null || visibleBindings.Count > 0)
            ? await FormulaOverride.ComputedColumnOwners.ForAsync(
                    monthRouter, projectId, table, period, ct, bindings?.Values.Select(b => b.ColumnDefId).ToHashSet())
                .ConfigureAwait(false)
            : null;

        // ✎ D-603: значення PI — один запит на екземпляр, лише коли видимі прив'язки є.
        var values = visibleBindings.Count == 0
            ? null
            : visibleBindings.Exists(b => owners?.ContainsKey(b.ColumnDefId) == true)
                ? await cellSources!
                    .ReadRoutedValuesAsync(
                        instance.DocumentId, table.Id,
                        visibleBindings.ToDictionary(b => b.Id, b => owners!.GetValueOrDefault(b.ColumnDefId, periodKey)), ct)
                    .ConfigureAwait(false)
                : await cellSources!.ReadValuesAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false);

        var manual = new Dictionary<string, FormulaManualCellDto>(StringComparer.Ordinal);
        var typed = new List<string>();
        if (formulaOverrides is not null)
        {
            var columnById = table.Columns.ToDictionary(c => c.Id);

            // Marks of other months are read by the key of the row, in one command as before.
            IEnumerable<(string? RowKey, FormulaOverrideMark Mark)> marks = owners is { Count: > 0 }
                ? (await formulaOverrides
                        .ReadRoutedInstanceAsync(tableInstanceId, instance.DocumentId, table.Id, period, owners, ct)
                        .ConfigureAwait(false))
                    .Select(m => ((string?)m.RowKey, m.Mark))
                : (await formulaOverrides.ReadInstanceAsync(tableInstanceId, period, ct).ConfigureAwait(false))
                    .Select(m => (keyById.GetValueOrDefault(m.TableRowId), m));

            foreach (var (rowKey, mark) in marks)
            {
                if (mask.KeyOf(rowKey, mark.ColumnDefId) is { } key)
                {
                    var cell = new FormulaManualCellDto(mark.Reason, mark.SetByDisplayName, mark.SetAt);
                    if (mark.SourceKind == Domain.Entities.Documents.CellOverrideSourceKind.Pi)
                    {
                        var stored = mark.BindingId is { } bindingId ? values?.GetValueOrDefault(bindingId) : null;
                        cell = cell with
                        {
                            Source = FormulaManualCellDto.PiSource,
                            PiValue = stored?.Value,
                            PiFoldedAt = stored?.FoldedAt,
                        };
                    }

                    // P61: the formula is gone, the typed number can still be corrected and cleared.
                    if (policy.HasLostFormula(rowKey!, columnById[mark.ColumnDefId]) && bindings?.ContainsKey((rowKey!, mark.ColumnDefId)) != true)
                    {
                        cell = cell with { Source = FormulaManualCellDto.NoSource };
                        typed.Add(key);
                    }

                    manual[key] = cell;
                }
            }
        }

        if (typed.Count > 0)
        {
            overridableCells = [.. overridableCells.Union(typed, StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }

        // ⚠ Право — проєктне (храповик ФВ-6.8: через `PermissionCheck.IsGrantedIn`); симуляція не пише нічого.
        var canOverride = !profile.IsSimulation
                          && PermissionCheck.IsGrantedIn(profile, EditRules.OverrideFormulaPermission, projectId);

        Dictionary<string, CellSourceSliceDto>? sources = null;
        if (visibleBindings.Count > 0)
        {
            sources = new Dictionary<string, CellSourceSliceDto>(visibleBindings.Count, StringComparer.Ordinal);
            foreach (var binding in visibleBindings)
            {
                var stored = values?.GetValueOrDefault(binding.Id);
                var window = binding.Window;
                sources[$"{binding.RowKey}:{visibleCodeById[binding.ColumnDefId]}"] = new CellSourceSliceDto(
                    binding.Id,
                    binding.Aggregation.ToString(),
                    binding.IsStep,
                    new CellSourceWindowDto(
                        window.Kind.ToString(), window.StartMonthOffset, window.StartDay, window.StartHour,
                        window.EndMonthOffset, window.EndDay, window.EndHour),
                    binding.AllowManualOverride,
                    stored?.Value,
                    stored?.FoldedAt,
                    stored?.PercentGood,
                    stored?.WindowStartUtc,
                    stored?.WindowEndUtc);
            }
        }

        return (new FormulaOverrideSliceDto(canOverride, overridableColumns, overridableCells, manual), sources);
    }

    /// <summary>
    /// Користувацьке оформлення комірок зрізу (заливка, колір тексту, жирність): ключ
    /// <c>"{rowKey}:{columnCode}"</c>. ОДИН запит на зріз.
    /// </summary>
    /// <remarks>
    /// ⛔ S6, нерозкриття: лише колонки, що потрапили у відповідь (<paramref name="mask"/> —
    /// без схованих і заборонених читачеві), — оформлення схованої колонки не віддається, як і її значення.
    /// Рядок оформлення без живого рядка таблиці (сирота) сюди не доходить за побудовою запиту.
    /// </remarks>
    private async Task<IReadOnlyDictionary<string, Templates.CellFormatDto>> UserCellStylesAsync(
        long tableInstanceId,
        int periodKey,
        Dictionary<long, string> keyById,
        SliceCellMask mask,
        bool liveRowsOnly,
        CancellationToken ct)
    {
        var result = new Dictionary<string, Templates.CellFormatDto>(StringComparer.Ordinal);

        if (cellStyles is null)
        {
            return result;
        }

        var period = new Domain.ValueObjects.PeriodKey(periodKey);
        var all = liveRowsOnly
            ? await cellStyles.ReadRowsAsync(period, keyById.Keys, ct).ConfigureAwait(false)
            : await cellStyles.ReadInstanceAsync(tableInstanceId, period, ct).ConfigureAwait(false);

        foreach (var style in all)
        {
            if (mask.KeyOf(style.TableRowId, style.ColumnDefId) is { } cell)
            {
                result[cell] = new Templates.CellFormatDto(
                    style.BackgroundHex, style.ForegroundHex, style.IsBold);
            }
        }

        return result;
    }

    /// <summary>
    /// Комірки зрізу, чия остання зміна — правка поза вікном доступу
    /// (<c>ФВ-2.16</c>, <c>D-239</c>): ключі <c>"{rowKey}:{columnCode}"</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Доти значок ставився лише з відповіді <c>PATCH</c> і зникав після
    /// перезавантаження, хоча позначка лежить у <c>aud.CellChange</c>.
    ///
    /// ⚠ Журнал знає документ, а не екземпляр таблиці — чужі таблиці того самого
    /// документа відсікаються тут, за рядками зрізу (<paramref name="mask"/>).
    /// Заборонена колонка (S6) не віддається так само, як і її значення.
    /// </remarks>
    private async Task<IReadOnlyList<string>> OutOfWindowCellsAsync(
        long documentId,
        int periodKey,
        SliceCellMask mask,
        CancellationToken ct)
    {
        if (audit is null)
        {
            return [];
        }

        var cells = await audit.ReadOutOfWindowCellsAsync(documentId, periodKey, ct).ConfigureAwait(false);

        return [.. cells
            .Select(c => mask.KeyOf(c.TableRowId, c.ColumnDefId))
            .OfType<string>()
            .Order(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Результат правил умовного форматування по комірках зрізу: ключ
    /// <c>"{rowKey}:{columnCode}"</c>. Комірки без спрацювання тут немає;
    /// порожня комірка не матеріалізована, тож оцінюється як <c>null</c>
    /// (правило <c>empty</c> спрацьовує й на ній).
    /// </summary>
    private async Task<IReadOnlyDictionary<string, Templates.CellFormatDto>> ConditionalFormatsAsync(
        int templateVersionId, string tableCode, List<ColumnDto> columns, IReadOnlyList<RowDto> rows, CancellationToken ct)
    {
        var result = new Dictionary<string, Templates.CellFormatDto>(StringComparer.Ordinal);

        if (conditionalFormats is null)
        {
            return result;
        }

        // L6: правила, прив'язані до ІНШОЇ таблиці, відсікаються одразу — у версії їх можуть бути тисячі
        // (Land: ~3,8 тис. пар «колонка × рядки»), а зріз — найгарячіший запит.
        var all = (await conditionalFormats.GetAsync(templateVersionId, ct, tableCode).ConfigureAwait(false))
            .Where(r => r.TableCode is null || string.Equals(r.TableCode, tableCode, StringComparison.Ordinal))
            .ToList();

        if (all.Count == 0)
        {
            return result;
        }

        var byColumn = Templates.ConditionalFormatEvaluator.ByColumn(all);

        // ⛔ Нерозкриття: колонка-джерело правила («статус рядка») читається ЛИШЕ з видимих колонок зрізу
        // (`columns` уже без прихованих і заборонених доступом). Невидима колонка → правило не застосовується.
        var visible = columns.ToDictionary(c => c.Code, StringComparer.Ordinal);

        // Код запису довідника для колонок-джерел, що є довідниковими: у комірці лежить Id, а правило
        // порівнює КОД (як книга Excel, `ExcelExporter.WriteValue`).
        var codeByColumn = new Dictionary<string, IReadOnlyDictionary<long, string>>(StringComparer.Ordinal);
        if (registries is not null)
        {
            // LP-30: колонка-довідник, чиє ВЛАСНЕ значення порівнює текстове правило (без RefColumnCode), теж
            // читається за кодом запису; інакше «textEq REMOVED» на самій колонці-статусі порівнювало б Id.
            var needCodes = new HashSet<string>(
                all.Select(r => r.RefColumnCode).OfType<string>(), StringComparer.Ordinal);
            foreach (var column in columns)
            {
                if (Templates.ConditionalFormatEvaluator.RulesFor(byColumn, column.Code)
                        .Any(r => r.RefColumnCode is null && Templates.ConditionalFormatEvaluator.IsTextOperator(r.Operator)))
                {
                    needCodes.Add(column.Code);
                }
            }

            foreach (var reference in needCodes.Order(StringComparer.Ordinal))
            {
                if (visible.TryGetValue(reference, out var source) && source.LookupRegistryDefId is { } registryId)
                {
                    // ⛔ P-8 (аудит 2026-11-10): читаються лише записи, що СТОЯТЬ у комірках цього зрізу (≤ рядків), а не
                    // весь реєстр (до 50 000 записів з DisplayL10n; для групи дозволів — усі реєстри-члени) на кожен GET.
                    var ids = rows
                        .Select(r => r.Cells.TryGetValue(reference, out var v) ? v : null)
                        .OfType<long>()
                        .Distinct()
                        .ToList();
                    if (ids.Count == 0)
                    {
                        continue;
                    }

                    if (groups is not null)
                    {
                        await groups.EnsureFreshAsync(ct).ConfigureAwait(false);
                    }

                    // Permits PRMG: ціль-група - записи реєстрів-членів; правило порівнює КОД (номер) запису. Межа та сама,
                    // що була в `LookupTargetEntries.ListAsync`: лише записи цілі колонки — її реєстру або складу її групи
                    // (`ExpandRegistryIds`, а не `Accepts`: неактивна група нових значень не приймає, але наявні комірки
                    // й далі порівнюються за кодом).
                    var targets = groups is not null && groups.IsGroup(registryId)
                        ? groups.ExpandRegistryIds(registryId).ToHashSet()
                        : [registryId];
                    var entries = await registries.FindEntriesByIdsAsync(ids, ct).ConfigureAwait(false);
                    codeByColumn[reference] = entries
                        .Where(e => targets.Contains(e.RegistryDefId))
                        .GroupBy(e => e.Id)
                        .ToDictionary(g => g.Key, g => g.First().Code);
                }
            }
        }

        foreach (var column in columns)
        {
            var rules = Templates.ConditionalFormatEvaluator.RulesFor(byColumn, column.Code);
            if (rules.Count == 0)
            {
                continue;
            }

            foreach (var row in rows)
            {
                row.Cells.TryGetValue(column.Code, out var value);
                codeByColumn.TryGetValue(column.Code, out var ownCodes);
                value = Templates.ConditionalFormatEvaluator.WithEntryCode(value, ownCodes);

                var context = new Templates.RuleCellContext(tableCode, row.RowKey, (string code, out object? found) =>
                {
                    found = null;
                    if (!visible.ContainsKey(code))
                    {
                        return false;
                    }

                    row.Cells.TryGetValue(code, out found);

                    codeByColumn.TryGetValue(code, out var codes);
                    found = Templates.ConditionalFormatEvaluator.WithEntryCode(found, codes);

                    return true;
                });

                if (Templates.ConditionalFormatEvaluator.Evaluate(rules, value, context) is { } format)
                {
                    result[$"{row.RowKey}:{column.Code}"] = format;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// <c>ColumnDefId</c> обов'язкових вхідних колонок усіх методологій,
    /// чинних ЗАРАЗ (на кінець періоду екземпляра) для цієї таблиці.
    /// </summary>
    /// <remarks>
    /// ⚠ Вибір чинної версії — те саме правило, що й
    /// <c>PatchCellsHandler.ResolveApplicableAsync</c> (найпізніший
    /// <c>EffectiveFrom</c> ≤ дата, потім старша версія, потім більший
    /// <c>Id</c> — <see cref="MethodologyVersionKey.Currency"/>), навмисно
    /// НЕ винесене в спільний метод: там вибір — частина ворожіння правил
    /// прив'язки по КОНКРЕТНОМУ рядку (gate перед записом), тут — підсумок
    /// по ВСІЙ таблиці для заголовка (жодного рядка ще може не бути).
    /// Спільний із обома предикат зіставлення рядка — <c>MethodologyRuleMatcher</c>
    /// — тут не потрібен: зірочка в заголовку не знає про рядки взагалі
    /// (див. <see cref="ColumnDto.IsRequiredByMethodology"/>).
    ///
    /// ⚠ Немає меж періоду (`FindPeriodBoundsAsync` повернув <c>null</c>) —
    /// порожній набір, а не відмова: сітку показати треба навіть тоді, коли
    /// не вдалося визначити межі періоду, просто без позначки методології.
    ///
    /// ⛔ <b>`RD-04`.</b> Тут було <b>три запити на кожну прив'язану
    /// методологію</b> — <c>3N</c> звернень у найгарячішому читанні системи.
    /// Тепер добір чинної версії і вміст версії йдуть через
    /// <see cref="MethodologyRequiredColumnsCache"/>, і в теплому стані число
    /// звернень <b>не залежить від <c>N</c></b>: лишається рівно одне —
    /// склад прив'язок, який кешувати не можна (він і є ключем кешу).
    /// </remarks>
    private async Task<MethodologyColumns> RequiredByMethodologyColumnIdsAsync(
        Domain.Entities.Configuration.TableDef table, long documentId, TableInstanceRef instance, CancellationToken ct)
    {
        var tableDefId = table.Id;
        var templateVersionId = instance.TemplateVersionId;
        // ⚠ Цей запит лишається на кожен зріз навмисно: увімкнення чи зняття
        // прив'язки (`cfg.CalculationBinding`) мусить бути видно негайно, і
        // саме склад прив'язок входить у ключ кешу нижче.
        // R4: a column of an approved month goes by the bindings of its approval (ShownTableBindings).
        var shown = await ShownTableBindings.ReadAsync(methodologies, monthRouter, documentId, instance, table, ct).ConfigureAwait(false);
        if (shown.Groups.Count == 0)
        {
            return MethodologyColumns.None;
        }

        var bounds = await periods.FindPeriodBoundsAsync(documentId, instance.PeriodKey, ct).ConfigureAwait(false);
        if (bounds is null)
        {
            return MethodologyColumns.None with { Shown = shown };
        }

        var result = new HashSet<int>();
        var byVersion = new List<(int VersionId, IReadOnlySet<int> Columns)>();

        foreach (var group in shown.Groups)
        {
            var versionIds = await _required.CurrentVersionIdsAsync(
                tableDefId, bounds.PeriodEnd, group.MethodologyIds,
                token => CurrentVersionIdsAsync(group.MethodologyIds, bounds.PeriodEnd, token), ct)
                .ConfigureAwait(false);

            foreach (var versionId in versionIds)
            {
                // ⛔ C1: вміст версії методології — Id колонок версії-джерела; кеш ключується ще й версією шаблону
                // документа, інакше документ на клоні отримав би закешований набір Id іншої версії.
                var columns = await _required.RequiredColumnIdsAsync(
                    versionId, templateVersionId, tableDefId,
                    token => RequiredColumnIdsOfVersionAsync(versionId, templateVersionId, table, token), ct)
                    .ConfigureAwait(false);
                if (group.Columns is { } own)
                {
                    columns = columns.Where(own.Contains).ToHashSet();
                }

                result.UnionWith(columns);
                byVersion.Add((versionId, columns));
            }
        }

        return new MethodologyColumns(result, byVersion, shown);
    }

    /// <summary>✎ D-577: обов'язкові входи методологій таблиці — разом і по версіях; <see cref="Shown"/> — прив'язки, які називає заголовок.</summary>
    private sealed record MethodologyColumns(
        HashSet<int> Required, IReadOnlyList<(int VersionId, IReadOnlySet<int> Columns)> ByVersion, ShownTableBindings Shown)
    {
        public static readonly MethodologyColumns None = new([], [], ShownTableBindings.None);
    }

    /// <summary>
    /// ✎ D-577 (інспектор комірки, рішення людини): «Calculated by» — прив'язки таблиці з колонкою-виходом і кодом виходу
    /// (кроку); «Read by» — чинні версії методологій, що вимагають колонку як обов'язковий вхід. Таблиця без прив'язок —
    /// жодного звернення; інакше — рівно два пакетні (прив'язки, підписи версій), незалежно від колонок.
    /// </summary>
    private async Task<(Dictionary<int, IReadOnlyList<ColumnMethodologyDto>> CalculatedBy, Dictionary<int, IReadOnlyList<ColumnMethodologyDto>> ReadBy)>
        ColumnMethodologiesAsync(int tableDefId, MethodologyColumns columns, string language, CancellationToken ct)
    {
        var calculatedBy = new Dictionary<int, IReadOnlyList<ColumnMethodologyDto>>();
        var readBy = new Dictionary<int, IReadOnlyList<ColumnMethodologyDto>>();
        if (columns.Shown.Groups.Count == 0)
        {
            return (calculatedBy, readBy);
        }

        // ⛔ RD-04 (TableSliceMethodologyQueryCountTests): теплий зріз — лише склад прив'язок; походження колонок — з пам'яті на
        // (таблиця, версії-читачі з колонками, мова) з тим самим строком, що й вибір версій (MethodologyRequiredColumnsCache).
        var key = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"col-provenance:{tableDefId}:{language}:{string.Join(';', columns.ByVersion.Select(v => v.VersionId + "=" + string.Join(',', v.Columns.Order())))}:{columns.Shown.Key}");
        if (memory is not null
            && memory.TryGetValue(key, out (Dictionary<int, IReadOnlyList<ColumnMethodologyDto>>, Dictionary<int, IReadOnlyList<ColumnMethodologyDto>>) known))
        {
            return known;
        }

        foreach (var group in (await columns.Shown.DescribeAsync(methodologies, tableDefId, ct).ConfigureAwait(false))
                     .GroupBy(b => b.ColumnDefId))
        {
            calculatedBy[group.Key] =
            [
                .. group.Select(b => new ColumnMethodologyDto(
                    b.MethodologyCode, b.MethodologyNameL10n?.Get(language) ?? b.MethodologyCode, b.OutputCode, Required: false)),
            ];
        }

        var readers = columns.ByVersion.Where(v => v.Columns.Count > 0).ToList();
        if (readers.Count > 0)
        {
            var labels = await methodologies
                .GetVersionLabelsAsync([.. readers.Select(v => v.VersionId).Distinct()], ct).ConfigureAwait(false);
            foreach (var group in readers
                         .SelectMany(v => v.Columns.Select(c => (Column: c, Label: labels.GetValueOrDefault(v.VersionId))))
                         .Where(x => x.Label is not null)
                         .GroupBy(x => x.Column))
            {
                readBy[group.Key] =
                [
                    .. group.Select(x => new ColumnMethodologyDto(
                            x.Label!.MethodologyCode, x.Label.MethodologyNameL10n?.Get(language) ?? x.Label.MethodologyCode,
                            Step: null, Required: true))
                        .DistinctBy(m => m.MethodologyCode),
                ];
            }
        }

        memory?.Set(key, (calculatedBy, readBy), new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = MethodologyRequiredColumnsCache.ResolutionLifetime,
            Size = 1,
        });
        return (calculatedBy, readBy);
    }

    /// <summary>
    /// Версії методологій, чинні на <paramref name="periodEnd"/>.
    /// </summary>
    /// <remarks>
    /// ⚠ Кешується <b>окремо</b> від вмісту версії і з коротким терміном
    /// життя: відповідь тут змінює публікація нової версії
    /// (<c>MethodologyVersion.Publish</c>) і виведення з обігу
    /// (<c>MethodologyVersion.Deprecate</c>), не змінивши жодного байта в уже
    /// опублікованій. Плутати ці дві гарантії — значить кешувати назавжди те,
    /// що назавжди кешувати не можна.
    /// </remarks>
    private async Task<IReadOnlyList<int>> CurrentVersionIdsAsync(
        IReadOnlyList<int> methodologyIds, DateOnly periodEnd, CancellationToken ct)
    {
        var ids = new List<int>(methodologyIds.Count);

        foreach (var methodologyId in methodologyIds)
        {
            var versions = await methodologies.GetPublishedVersionsAsync(methodologyId, ct).ConfigureAwait(false);

            var version = versions
                .Where(v => v.EffectiveFrom is not null && v.EffectiveFrom <= periodEnd)
                .OrderByDescending(
                    v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id),
                    MethodologyVersionKey.Currency)
                .FirstOrDefault();

            if (version is not null)
            {
                ids.Add(version.Id);
            }
        }

        return ids;
    }

    /// <summary>
    /// Обов'язкові вхідні колонки однієї <b>опублікованої</b> версії.
    /// </summary>
    /// <remarks>
    /// ⚠ Версія без ЖОДНОГО правила прив'язки ніколи не потрапляє в gate
    /// <c>PatchCellsHandler.ResolveApplicableAsync</c> (<c>rules.Count == 0</c>
    /// → методологія пропускається цілком, незалежно від вимог) — тобто її
    /// обов'язкові входи НІКОЛИ насправді не enforced. Позначати тут колонку
    /// зірочкою за вимогою, яка ніколи не спрацює, означало б брехати
    /// операторові. Той самий предикат «застосовність», без самого зіставлення
    /// рядка (воно тут не потрібне). ✎ P-1124-1: виняток — версія-скрипт (рядки
    /// вибирає скрипт, gate перевіряє її вимоги на кожному рядку).
    ///
    /// ⛔ Порожній набір через «немає правил» кешується так само, як
    /// непорожній, і це навмисно: це теж незмінна властивість опублікованої
    /// версії, а не тимчасова відсутність відповіді.
    /// </remarks>
    private async Task<IReadOnlySet<int>> RequiredColumnIdsOfVersionAsync(
        int methodologyVersionId, int templateVersionId, Domain.Entities.Configuration.TableDef table, CancellationToken ct)
    {
        var rules = await methodologies.GetRulesAsync(methodologyVersionId, ct).ConfigureAwait(false);
        if (rules.Count == 0 && !await IsScriptVersionAsync(methodologyVersionId, ct).ConfigureAwait(false))
        {
            return new HashSet<int>();
        }

        var requiredInputs = await methodologies
            .GetRequiredInputsAsync(methodologyVersionId, ct).ConfigureAwait(false);

        // Колонки без відповідника у версії документа відкидаються: зірочки на неіснуючій колонці немає.
        // ✎ D-578 (Q3): виняток методолога Optional — не обов'язкове; решту заведених і ВИВЕДЕНІ з полів скрипта — так.
        var declared = await MethodologyKeyLocalizer.LocalizeColumnIdsAsync(
            columnMapper, templateVersionId, [.. requiredInputs.Select(i => i.ColumnDefId)], ct).ConfigureAwait(false);
        var optional = await MethodologyKeyLocalizer.LocalizeColumnIdsAsync(
            columnMapper, templateVersionId,
            [.. requiredInputs.Where(i => i.Severity == Domain.Enums.RequiredInputSeverity.Optional).Select(i => i.ColumnDefId)], ct).ConfigureAwait(false);
        var derived = await new RequiredInputs.MethodologyRequiredInputs(methodologies, columnMapper, null)
            .DerivedColumnsAsync([methodologyVersionId], table, ct).ConfigureAwait(false);

        var result = declared.Concat(derived.GetValueOrDefault(methodologyVersionId) ?? []).ToHashSet();
        result.ExceptWith(optional);
        return result;
    }

    /// <summary>
    /// ✎ P-1124-1: версія-скрипт правил відбору не має (рядки вибирає скрипт) — gate
    /// <c>PatchCellsHandler.ResolveApplicableAsync</c> перевіряє її вимоги на кожному рядку прив'язаної таблиці, тож і
    /// зірочка в заголовку для неї чесна. Читається лише для версії без правил (рідко) і кешується разом із набором.
    /// </summary>
    private async Task<bool> IsScriptVersionAsync(int methodologyVersionId, CancellationToken ct)
    {
        var methodology = await methodologies.FindByVersionAsync(methodologyVersionId, ct).ConfigureAwait(false);

        return methodology?.Versions.FirstOrDefault(v => v.Id == methodologyVersionId)?.Engine
               == Domain.Enums.MethodologyEngine.Script;
    }

    /// <summary>Позначення одиниці колонки; <c>null</c> — колонка безрозмірна.</summary>
    /// <remarks>
    /// ⚠ Невідомий у довіднику ідентифікатор дає <c>null</c>, а не порожній
    /// рядок: «одиниці немає» і «одиниця є, але ми її не знайшли» — різні
    /// стани, і другий має бути видно як відсутність підпису, а не як
    /// безрозмірну величину.
    /// </remarks>
    private static string? SymbolOf(Dictionary<int, string> symbols, int? unitId)
        => unitId is { } id && symbols.TryGetValue(id, out var code) ? code : null;

    /// <summary>
    /// ✎ B175: дефолти комірок рядка шаблону для клієнта — лише на видимі колонки зрізу; <c>null</c> — рядок без них
    /// (більшість рядків: поле не роздуває відповідь).
    /// </summary>
    internal static IReadOnlyDictionary<string, string>? RowDefaults(
        Domain.Entities.Configuration.RowDef? row, IReadOnlySet<string> visibleColumnCodes)
    {
        if (row is null || row.CellDefaults.Count == 0)
        {
            return null;
        }

        var visible = row.CellDefaults
            .Where(d => visibleColumnCodes.Contains(d.Key))
            .ToDictionary(d => d.Key, d => d.Value, StringComparer.Ordinal);
        return visible.Count == 0 ? null : visible;
    }

    /// <summary>
    /// Оформлення колонки для клієнта (директива registry-lookup /
    /// cell-style, PR B2); <c>null</c> — колонка без стилю, або стиль
    /// вилучили (посилання лишилось, запису вже нема — той самий клас
    /// «м'якого» неспівпадіння, що й <see cref="SymbolOf"/> для одиниці).
    /// </summary>
    private static CellStyleDto? StyleOf(
        IReadOnlyDictionary<int, Domain.Entities.Configuration.StyleDef> styles, int? styleId)
    {
        if (styleId is not { } id || !styles.TryGetValue(id, out var style))
        {
            return null;
        }

        return new CellStyleDto(
            style.IsBold, style.IsItalic, style.ForegroundArgb, style.BackgroundArgb,
            style.HorizontalAlign, style.VerticalAlign, style.WrapText);
    }

    /// <summary>
    /// Розгортає типізоване значення в те, що піде клієнтові.
    /// </summary>
    /// <remarks>
    /// ⛔ Розгортання ОДНЕ на всі шляхи —
    /// <c>CellValueMapping.ToRuleValue</c> (аудит 2026-09-16, §3.2). Копія цієї
    /// логіки жила тут, а друга, коротша й зламана, — у
    /// <c>TableValidation.SliceContext</c>; розійшлися вони саме на Bool/Date, і
    /// розбіжність була видима лише як «"Перевірити" каже одне, подання —
    /// інше».
    /// </remarks>
    private static Dictionary<string, object?> RowCells(List<CellRecord>? own, Dictionary<int, string?> cellKeyByColumn)
    {
        var result = new Dictionary<string, object?>(own?.Count ?? 0);
        if (own is null)
        {
            return result;
        }

        foreach (var cell in own)
        {
            // ⚠ `Add`, як і попередній `ToDictionary`: дві комірки на один ключ — дефект даних, не тиха перезапис.
            result.Add(cellKeyByColumn[cell.Address.ColumnDefId]!, Unwrap(cell.Value));
        }

        return result;
    }

    private static object? Unwrap(Domain.ValueObjects.CellValueData v)
        => Ecr.Expressions.Evaluation.CellValueMapping.ToRuleValue(v);
}
