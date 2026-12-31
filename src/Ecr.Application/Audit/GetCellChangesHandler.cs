using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Audit;

/// <summary>
/// Історія змін комірок. Право <c>Security.ViewAudit</c> — або
/// <c>Document.View</c>, коли запит адресує РІВНО ОДНУ комірку (D15-16).
/// </summary>
/// <remarks>
/// ⛔ НФ-8.9.6 / D-247: порт віддає і гарячий журнал, і архів аудиту (рядок з архіву —
/// <see cref="CellChangeView.FromArchive"/>). Обробник про архів НЕ знає навмисно: право, вікно, грант на
/// документ і межі читання (S6, R-11, D-214) йдуть у <see cref="CellChangeFilter"/> і діють на обидві таблиці
/// однаково — окремого «архівного» шляху з власною, слабшою перевіркою тут немає й бути не повинно.
/// </remarks>
public sealed class GetCellChangesHandler(
    IAuditReader audit,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    TimeProvider? clock = null,
    IMonthColumnRouter? monthRouter = null,
    IMetadataCache? metadata = null,
    IColumnPathMapper? columns = null,
    // ✎ DOCUX (огляд UI 27.11): назви записів довідника для довідникових колонок (LookupValueLabels).
    IRegistryStore? registries = null,
    // ✎ DOCUX (b19): номер рядка на екрані (CellChangeRowPositions) — у порядку зрізу, не `doc.TableRow.Ordinal`.
    IRowStore? rows = null,
    IPeriodStore? periods = null,
    IOwnerStandInQuery? standIns = null)
{
    /// <summary>Право, без якого ЗАГАЛЬНИЙ журнал не віддається.</summary>
    public const string Permission = "Security.ViewAudit";

    /// <summary>
    /// Право, якого достатньо для історії ОДНІЄЇ комірки (D15-16).
    /// </summary>
    /// <remarks>
    /// ⛔ Два рівні доступу в одній дії — рішення, а не недогляд.
    /// <c>Security.ViewAudit</c> — централізоване комплаєнс-право (Q-177):
    /// воно дає наскрізний журнал по ВСІХ проєктах, і роздавати його кожному
    /// операторові заради вкладки History в інспекторі комірки означало б
    /// віддати разом із нею весь журнал системи. Натомість питання «що було з
    /// ЦИМ числом» — це питання про документ, який людина й так бачить, тож
    /// поріг для нього — <c>Document.View</c> плюс той самий грант на проєкт,
    /// що й для читання зрізу.
    ///
    /// ⚠ Межа проходить за <see cref="CellChangeFilter.IsSingleCell"/>, тобто
    /// за ПОВНОЮ адресою комірки. Послабити її до «є documentId» означало б
    /// віддати власникові <c>Document.View</c> увесь журнал документа — це вже
    /// не історія комірки, а журнал аудиту з іншим порогом.
    /// </remarks>
    public const string CellHistoryPermission = "Document.View";

    /// <summary>
    /// Максимальна ширина вікна.
    /// </summary>
    /// <remarks>
    /// ⚠ Обмеження згори, а не лише знизу. Вікно «за десять років» формально
    /// задане, але читає всі партиції — і одна така кнопка в UI кладе базу
    /// в найгірший момент. 92 дні — квартал із запасом: більше за реальний
    /// запит аудитора, менше за одну партицію-рік.
    /// </remarks>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(92);

    /// <summary>
    /// Максимальна ширина вікна для історії ОДНІЄЇ комірки — 13 місяців.
    /// </summary>
    /// <remarks>
    /// ⚠ Ширше за <see cref="MaxWindow"/> НАВМИСНО і без суперечності з нею.
    /// Стеля в 92 дні захищає від запиту «весь журнал за рік», який читає
    /// мільйони рядків; запит за однією коміркою обмежений не вікном, а
    /// адресою: комірку правлять одиниці разів на рік. 13 місяців — рівно те,
    /// що питає людина («а торік у цьому місяці?»), 92 дні на це не вистачає.
    ///
    /// ⚠ 396 днів, а не «13 × 30»: місяці різної довжини, і рік плюс місяць у
    /// найдовшому розкладі — 396 діб.
    /// </remarks>
    public static readonly TimeSpan MaxCellWindow = TimeSpan.FromDays(396);

    /// <summary>Максимальна довжина пошукового рядка <c>q</c> (UI-38, C3).</summary>
    public const int MaxQueryLength = 100;

    /// <summary>Повертає сторінку змін.</summary>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ <c>TotalCount</c> (UI-38, C4) — кількість змін, які читач ВИДИТЬ: у вікні, за фільтром і за межами
    /// читання (S6, R-11). Сума по прихованих колонках, таблицях і аркушах у число не входить так само, як
    /// їхні рядки не входять у сторінку: інакше різниця між загальним числом і довжиною видимого була б
    /// оракулом «там щось приховано».
    ///
    /// ⚠ Лише на ПЕРШІЙ сторінці (<c>Cursor == null</c>): на наступних <c>TotalCount</c> — <c>null</c>, агрегат
    /// по вікну не рахується повторно. Число не змінюється між сторінками, тож клієнт бере його з першої.
    /// </remarks>
    public async Task<PagedResult<CellChangeView>> HandleAsync(
        CellChangeFilter filter, CursorRequest page, CancellationToken ct)
        => (await ReadAsync(filter, page, ct).ConfigureAwait(false)).Page;

    /// <summary><see cref="HandleAsync"/> that also says whether the list may lack entries.</summary>
    /// <param name="filter">Window and filters.</param>
    /// <param name="page">Page.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<CellChangePage> PageAsync(CellChangeFilter filter, CursorRequest page, CancellationToken ct)
    {
        var (found, mayMiss) = await ReadAsync(filter, page, ct).ConfigureAwait(false);
        return new CellChangePage(found.Items, found.NextCursor, found.TotalCount, mayMiss);
    }

    private async Task<(PagedResult<CellChangeView> Page, bool MayMiss)> ReadAsync(
        CellChangeFilter filter, CursorRequest page, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);

        filter = Normalize(filter);

        // UI-38 (P3): сума по вікну лічиться ЛИШЕ на першій сторінці (курсора немає); далі `TotalCount` — `null`,
        // а порт підрахунку не викликається: кожна наступна сторінка не повторює агрегат по всьому вікну.
        var firstPage = page.Cursor is null;
        var (readable, empty, authorized) = await AuthorizeAsync(filter, page, ct).ConfigureAwait(false);
        filter = authorized;
        if (!empty)
        {
            // ✎ fx-admin-polish-2 (AC-3): автор в адресі — ключ, а не номер; невідомий ключ — порожня видача.
            (filter, empty) = await ResolveAuthorKeyAsync(filter, ct).ConfigureAwait(false);
        }

        if (empty)
        {
            return (new PagedResult<CellChangeView>([], null, firstPage ? 0 : null), false);
        }

        // ⛔ R-11: видимі колонки йдуть у запит — TOP, курсор і nextCursor рахуються вже по видимих.
        // V-4: разом з їхніми Id у версіях шаблону до переносу проєкту.
        IReadOnlySet<int>? visibleSet;
        bool mayMiss;
        (filter, visibleSet, _, mayMiss) = await WithVisibleLineageAsync3(filter, readable, ct).ConfigureAwait(false);

        // Q-17: історія комірки, якою володіє інший екземпляр (не-місячна колонка — якір року), читається там,
        // куди PATCH її пише (`RouteForeignOwnersAsync`). Лише звужує: межі читання вище вже застосовані.
        (filter, empty) = await RouteToOwnerPeriodAsync(filter, readable, ct).ConfigureAwait(false);
        if (empty)
        {
            return (new PagedResult<CellChangeView>([], null, firstPage ? 0 : null), false);
        }

        // Q-17 (LAND-YEAR G2): журнал документа за період (перелік і CSV-експорт) — разом зі змінами колонок, що лежать
        // у періоді-власнику. Лише звужує: видимі колонки вище + межа D-214 власника.
        filter = await AddOwnerPeriodColumnsAsync(filter, readable, ct).ConfigureAwait(false);

        var result = await audit.ReadCellChangesAsync(filter, page, ct).ConfigureAwait(false);
        int? total = null;
        if (firstPage)
        {
            var counts = await audit.CountCellChangesByColumnAsync(filter, TodayStart(), ct).ConfigureAwait(false);
            total = (int)Math.Min(
                counts.Where(c => visibleSet is null || visibleSet.Contains(c.ColumnDefId)).Sum(c => c.Total), int.MaxValue);
        }

        // ⚠ Страхувальний другий рубіж: основний відсів уже в SQL (VisibleColumnIds), тож тут нічого не
        // відкидається; фільтр лишено на випадок читача порту, що фільтр не застосував.
        // V-4: той самий набір, що пішов у SQL (видимі + їхній родовід), а не лише колонки поточної версії.
        var shown = visibleSet is null
            ? result.Items
            : [.. result.Items.Where(c => visibleSet.Contains(c.ColumnDefId)
                && (filter.MonthColumns is not { } months || months.Any(m => m.Holds(c.PeriodKey, c.ColumnDefId))))];

        // ✎ DOCUX: довідникова комірка — назвою запису поруч із id (одне пакетне звернення на сторінку).
        var labelled = await LookupValueLabels.WithLabelsAsync(shown, registries, ct).ConfigureAwait(false);
        labelled = await CellChangeRowPositions.WithScreenPositionsAsync(labelled, rows, metadata, ct).ConfigureAwait(false);

        var kinds = await PeriodKindNames.OfAsync(periods, labelled.Select(c => c.DocumentId), ct).ConfigureAwait(false);
        labelled = [.. labelled.Select(c => c with { PeriodKind = kinds.GetValueOrDefault(c.DocumentId) })];
        labelled = await CellChangeStandIns.WithOwnersAsync(labelled, standIns, ct).ConfigureAwait(false);

        return (result with { Items = labelled, TotalCount = total }, mayMiss);
    }

    /// <summary>Підсумок журналу за вікном (UI-38, C2): ті самі права, вікно й видимість, що й у <see cref="HandleAsync"/>.</summary>
    /// <param name="filter">Вікно й звуження журналу.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Рахується лише видиме читачу (S6, R-11): лічильники приходять із порту в розрізі колонки, і суми
    /// з прихованих колонок, таблиць і аркушів у відповідь не потрапляють.
    /// </remarks>
    public async Task<CellChangeSummaryView> SummaryAsync(CellChangeFilter filter, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        filter = Normalize(filter);
        var (readable, empty, authorized) = await AuthorizeAsync(filter, page: null, ct).ConfigureAwait(false);
        filter = authorized;
        if (empty)
        {
            return new CellChangeSummaryView(0, 0, 0, 0);
        }

        IReadOnlySet<int>? visibleSet;
        (filter, visibleSet) = await WithVisibleLineageAsync(filter, readable, ct).ConfigureAwait(false);

        (filter, empty) = await RouteToOwnerPeriodAsync(filter, readable, ct).ConfigureAwait(false);
        if (empty)
        {
            return new CellChangeSummaryView(0, 0, 0, 0);
        }

        filter = await AddOwnerPeriodColumnsAsync(filter, readable, ct).ConfigureAwait(false);

        var counts = await audit.CountCellChangesByColumnAsync(filter, TodayStart(), ct).ConfigureAwait(false);
        var seen = counts.Where(c => visibleSet is null || visibleSet.Contains(c.ColumnDefId)).ToList();

        return new CellChangeSummaryView(
            seen.Sum(c => c.Total), seen.Sum(c => c.Today), seen.Sum(c => c.ByImport), seen.Sum(c => c.ByRecalculation));
    }

    /// <summary>
    /// ✎ AC-8: колонки документа, які змінювали у вікні, — варіанти фільтра «Column» незалежно від завантажених сторінок
    /// журналу. Ті самі право, вікно, грант на документ і межі читання (S6, R-11, V-4), що й у <see cref="HandleAsync"/>.
    /// </summary>
    /// <param name="from">Початок вікна в UTC, включно.</param>
    /// <param name="to">Кінець вікна в UTC, виключно.</param>
    /// <param name="documentId">Документ; без нього — порожньо (наскрізного переліку колонок немає).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Прихована колонка (своя заборона, таблиці чи аркуша) у переліку відсутня — підпис забороненої таблиці був би
    /// оракулом «там щось змінювали». Відсів — у SQL (<see cref="CellChangeFilter.VisibleColumnIds"/>) і другим рубежем тут.
    /// </remarks>
    public async Task<IReadOnlyList<CellChangeColumnView>> ChangedColumnsAsync(
        DateTime from, DateTime to, long? documentId, CancellationToken ct)
    {
        var filter = new CellChangeFilter(from, to, documentId);
        var (readable, empty, authorized) = await AuthorizeAsync(filter, page: null, ct).ConfigureAwait(false);
        filter = authorized;
        if (empty || readable is null)
        {
            return [];
        }

        IReadOnlySet<int>? visibleSet;
        IReadOnlyDictionary<int, IReadOnlyList<int>>? lineages;
        (filter, visibleSet, lineages, _) = await WithVisibleLineageAsync3(filter, readable, ct).ConfigureAwait(false);

        var columns = await audit.ReadChangedColumnsAsync(filter, ct).ConfigureAwait(false);
        var shown = visibleSet is null ? columns : [.. columns.Where(c => visibleSet.Contains(c.ColumnDefId))];

        // ✎ AC-14: після переносу проєкту зміни до переносу лежать на Id старої версії шаблону — та сама колонка
        // двічі. Родовід уже порахований для меж читання (без другого запиту): один пункт на логічну колонку.
        return CollapseByLineage(shown, LineageGroups(lineages), lineages?.Keys.ToHashSet());
    }

    /// <summary>
    /// ✎ AC-14: одна колонка на родовід — серед колонок групи лишається колонка ПОТОЧНОЇ версії документа (<paramref name="current"/>),
    /// а як зміни є лише на старих Id — найбільший Id: її підпис актуальний, а фільтр за її Id
    /// <see cref="WithVisibleLineageAsync"/> розгортає на всю групу.
    /// </summary>
    /// <remarks>
    /// ⛔ Групи беруться ЛИШЕ з родоводів видимих колонок (див. <see cref="WithVisibleLineageAsync"/>): прихована колонка
    /// з переліком не зливається і не виказує себе. Без родоводу (<c>null</c>) перелік не змінюється.
    /// </remarks>
    internal static IReadOnlyList<CellChangeColumnView> CollapseByLineage(
        IReadOnlyList<CellChangeColumnView> columns, IReadOnlyDictionary<int, int>? groupOf, IReadOnlySet<int>? current)
    {
        if (groupOf is null || columns.Count == 0)
        {
            return columns;
        }

        var currentOf = current is null
            ? new Dictionary<int, int>()
            : current.Where(groupOf.ContainsKey).GroupBy(c => groupOf[c]).ToDictionary(g => g.Key, g => g.Min());

        return
        [
            .. columns
                .GroupBy(c => groupOf.TryGetValue(c.ColumnDefId, out var g) ? g : -c.ColumnDefId - 1)
                .Select(g =>
                {
                    // Пункт несе Id колонки ПОТОЧНОЇ версії (її читає межа читання й розгортає родовід), навіть коли зміни
                    // є лише на старих Id; підпис — з найновішого рядка групи.
                    var label = g.OrderByDescending(c => current?.Contains(c.ColumnDefId) == true).ThenByDescending(c => c.ColumnDefId).First();
                    return currentOf.TryGetValue(g.Key, out var now) && now != label.ColumnDefId ? label with { ColumnDefId = now } : label;
                })
                .OrderBy(c => c.ColumnDefId),
        ];
    }

    /// <summary>
    /// Id колонки → ключ групи (найменший Id серед пов'язаних родоводами). Родоводи, що перетинаються (ланцюг
    /// перейменувань), зливаються.
    /// </summary>
    internal static IReadOnlyDictionary<int, int>? LineageGroups(IReadOnlyDictionary<int, IReadOnlyList<int>>? lineages)
    {
        if (lineages is null)
        {
            return null;
        }

        var parent = new Dictionary<int, int>();
        int Find(int x)
        {
            parent.TryAdd(x, x);
            while (parent[x] != x)
            {
                parent[x] = parent[parent[x]];
                x = parent[x];
            }

            return x;
        }

        foreach (var (key, members) in lineages)
        {
            foreach (var member in members.Append(key))
            {
                var (a, b) = (Find(key), Find(member));
                if (a != b)
                {
                    parent[Math.Max(a, b)] = Math.Min(a, b);
                }
            }
        }

        return parent.Keys.ToDictionary(k => k, Find);
    }

    /// <summary>
    /// Пошуковий рядок: обрізані пробіли, порожній — це не фільтр (очищене поле), довший за межу — обрізається.
    /// </summary>
    /// <remarks>
    /// ⚠ Обрізання, а не відмова: нового коду помилки заради поля пошуку не заводимо, а 100 знаків із запасом
    /// перекривають бізнес-ключ (до 64), ключ рядка (до 100) і код колонки.
    /// </remarks>
    private static CellChangeFilter Normalize(CellChangeFilter filter)
    {
        var query = filter.Query?.Trim();
        if (string.IsNullOrEmpty(query))
        {
            return filter.Query is null ? filter : filter with { Query = null };
        }

        return query.Length > MaxQueryLength ? filter with { Query = query[..MaxQueryLength] } : filter with { Query = query };
    }

    private DateTime TodayStart() => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.Date;

    /// <summary>
    /// R-11 + V-4: межі читання в запит — видимі колонки поточної версії документа РАЗОМ з Id тих самих колонок у
    /// версіях шаблону до переносу проєкту (<see cref="IColumnPathMapper.LineageAsync"/>), бо <c>aud.CellChange</c>
    /// незмінний і лишається на старих Id.
    /// </summary>
    /// <returns>Фільтр із межами і той самий набір для страхувального відсіву; <c>null</c> — меж немає (наскрізний журнал).</returns>
    /// <remarks>
    /// <para>
    /// ⛔ Родовід розширюється ЛИШЕ від колонок, які читач БАЧИТЬ у поточній версії: колонка під Deny свого
    /// родоводу не дає, тож її правки до переносу так само приховані, як і після. Колонка з тим самим кодом в іншій
    /// таблиці чи аркуші в родовід не входить (шлях «аркуш → таблиця → колонка», а не код).
    /// </para>
    /// <para>
    /// Історія ОДНІЄЇ комірки (інспектор, найчастіший запит): родовід лише її колонки (її видимість уже перевірена в
    /// <see cref="AuthorizeAsync"/>), а не всіх видимих колонок документа; <see cref="CellChangeFilter.ColumnLineage"/>
    /// перетворює рівність <c>ColumnDefId</c> на <c>IN</c> по родоводу.
    /// </para>
    /// </remarks>
    private async Task<(CellChangeFilter Filter, IReadOnlySet<int>? Visible)> WithVisibleLineageAsync(
        CellChangeFilter filter, ReaderLimits? readable, CancellationToken ct)
    {
        var (widened, visible, _, _) = await WithVisibleLineageAsync3(filter, readable, ct).ConfigureAwait(false);
        return (widened, visible);
    }

    /// <summary>
    /// Як <see cref="WithVisibleLineageAsync"/>, плюс родоводи видимих колонок (для згортання переліку, ✎ AC-14).
    /// Фільтр за ОДНІЄЮ колонкою документа (без рядка) теж розгортається на її родовід: пункт «Column» — це логічна
    /// колонка, а зміни до переносу проєкту лежать на Id старої версії.
    /// <c>MayMiss</c>: of some id of a former version the moves of the project leave it open whether it is one of the columns asked for, and the filter
    /// has it for none of them.
    /// </summary>
    private async Task<(
        CellChangeFilter Filter, IReadOnlySet<int>? Visible, IReadOnlyDictionary<int, IReadOnlyList<int>>? Lineages, bool MayMiss)>
        WithVisibleLineageAsync3(CellChangeFilter filter, ReaderLimits? readable, CancellationToken ct)
    {
        if (readable is null)
        {
            // Наскрізний журнал без документа (Security.ViewAudit, Q-177): меж читання немає, адреси комірки теж.
            return (filter, null, null, false);
        }

        if (columns is null)
        {
            var plain = readable.VisibleColumnIds();
            return (filter with { VisibleColumnIds = plain, MonthColumns = readable.MonthColumns(plain, null) }, plain.ToHashSet(), null, false);
        }

        if (filter.IsSingleCell)
        {
            var cell = filter.ColumnDefId!.Value;
            var (certain, open) = await columns.LineageWithDoubtAsync([cell], filter.DocumentId, ct).ConfigureAwait(false);
            var same = certain.GetValueOrDefault(cell) ?? [cell];
            IReadOnlyList<int> lineage = [.. same.Where(readable.MayShowColumn)];
            var own = lineage.ToHashSet();
            var months = readable.MonthColumns([cell], new Dictionary<int, IReadOnlyList<int>> { [cell] = lineage });
            return (filter with { VisibleColumnIds = lineage, ColumnLineage = lineage, MonthColumns = months }, own, null, MayMiss([cell], open, same.ToHashSet(), readable.MayShowColumn));
        }

        var visible = readable.VisibleColumnIds();
        if (visible.Count == 0)
        {
            return (filter with { VisibleColumnIds = visible }, new HashSet<int>(), null, false);
        }

        var (lineages, inDoubt) = await columns.LineageWithDoubtAsync(visible, filter.DocumentId, ct).ConfigureAwait(false);
        IReadOnlyList<int> known = [.. visible.Concat(lineages.Values.SelectMany(v => v)).Distinct().Order()];
        IReadOnlyList<int> widened = [.. known.Where(readable.MayShowColumn)];
        var result = filter with { VisibleColumnIds = widened, MonthColumns = readable.MonthColumns(visible, lineages) };
        var shown = widened.ToHashSet();
        IReadOnlyList<int> asked = visible;
        var listed = known.ToHashSet();

        // ✎ AC-14: «Column» = логічна колонка. Група — з родоводів ВИДИМИХ колонок, тож прихованих вона не додає.
        if (filter.ColumnDefId is { } picked && LineageGroups(lineages) is { } groups && groups.TryGetValue(picked, out var group))
        {
            IReadOnlyList<int> members = [.. groups.Where(p => p.Value == group).Select(p => p.Key).Order()];
            (asked, listed) = (members, members.ToHashSet());
            if (members.Count > 1)
            {
                result = result with { ColumnLineage = [.. members.Where(shown.Contains)] };
            }
        }

        return (result, shown, lineages, MayMiss(asked, inDoubt, listed, readable.MayShowColumn));
    }

    /// <summary>Whether something of a former version may be missing in the answer; what the reader may not be shown is not told of.</summary>
    /// <param name="asked">Columns of the answer.</param>
    /// <param name="inDoubt">Column → those of which it is not certain that they are the same one.</param>
    /// <param name="listed">What the answer has.</param>
    /// <param name="mayShow">Whether a change under the column may be shown to the reader.</param>
    internal static bool MayMiss(
        IEnumerable<int> asked, IReadOnlyDictionary<int, IReadOnlyList<int>> inDoubt, HashSet<int> listed, Func<int, bool> mayShow)
        => asked.Any(c => inDoubt.GetValueOrDefault(c) is { } open && open.Any(id => !listed.Contains(id) && mayShow(id)));

    /// <summary>
    /// Q-17: історія ОДНІЄЇ комірки таблиці «місяці в колонках», переглянутої в періоді, що не володіє колонкою, —
    /// з періоду ВЛАСНИКА (введений не-місячний стовпець — якір року; місячний <c>m</c> — період <c>m</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⛔ Дефект 12.11 (doc 96, T3_00, LTD-A01): правку не-місячної колонки з жовтня PATCH пише в екземпляр-якір
    /// (<c>PatchCellsHandler.RouteForeignOwnersAsync</c>), тож <c>aud.CellChange.PeriodKey = 202601</c>, а History
    /// питала 202610 і казала «історії немає». Власника дає ТОЙ САМИЙ <see cref="IMonthColumnRouter.OwnerPeriodAsync"/>,
    /// що й запис: другого правила власності тут немає. Рядок власника — той самий <c>RowKey</c> (журнал зберігає
    /// ключ, а не <c>TableRow.Id</c>), тож змінюється лише період фільтра.
    /// </para>
    /// <para>
    /// ⛔ Лише ЗВУЖУЄ доступ: межі читання логічної адреси (документ, Deny колонки) уже застосовані викликачем, а тут
    /// додається межа періоду власника (D-214), як у зрізі й вивантаженні (<c>OwnerScopeMask</c>): чий період читач не
    /// бачить — порожньо, а не 403 (не виказує, що щось приховано).
    /// </para>
    /// <para>
    /// Маршрутизація вимкнена, не одна комірка, без періоду, таблиця поза Q-17 або власник — сам період перегляду: фільтр
    /// без змін і без звернень до бази.
    /// </para>
    /// </remarks>
    private async Task<(CellChangeFilter Filter, bool Empty)> RouteToOwnerPeriodAsync(
        CellChangeFilter filter, ReaderLimits? readable, CancellationToken ct)
    {
        if (monthRouter is not { Enabled: true } || metadata is null || !filter.IsSingleCell
            || filter.PeriodKey is not { } viewedKey || filter.DocumentId is not { } documentId
            || filter.ColumnDefId is not { } columnId)
        {
            return (filter, false);
        }

        var viewed = new PeriodKey(viewedKey);
        if (!viewed.IsValid)
        {
            return (filter, false);
        }

        var document = await monthRouter.GetDocumentAsync(documentId, viewed, ct).ConfigureAwait(false);
        if (document is null)
        {
            return (filter, false);
        }

        var snapshot = await metadata.GetAsync(document.TemplateVersionId, ct).ConfigureAwait(false);
        if (!snapshot.ColumnsById.TryGetValue(columnId, out var column))
        {
            return (filter, false);
        }

        var table = snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId);
        if (table is null || !monthRouter.AppliesToTable(table))
        {
            return (filter, false);
        }

        var owner = await monthRouter.OwnerPeriodAsync(document, table, column, viewed, ct).ConfigureAwait(false);
        if (owner == viewed)
        {
            return (filter, false);
        }

        if (readable is not null && !readable.Scope.InPeriod(owner).CanReadColumn(columnId))
        {
            return (filter, true);
        }

        // The columns of other versions as well are asked in the month of the owner.
        var there = readable?.Scope.InPeriod(owner);
        IReadOnlyList<int>? Seen(IReadOnlyList<int>? ids) => there is null || ids is null ? ids : [.. ids.Where(there.MayShowColumn)];
        return (filter with
        {
            PeriodKey = owner.Value, VisibleColumnIds = Seen(filter.VisibleColumnIds), ColumnLineage = Seen(filter.ColumnLineage),
        }, false);
    }

    /// <summary>
    /// Q-17 (LAND-YEAR G2): журнал ДОКУМЕНТА за період перегляду (не одна комірка: перелік /audit і CSV-експорт) —
    /// плюс зміни колонок таблиць «місяці в колонках», які PATCH пише в період-ВЛАСНИК.
    /// </summary>
    /// <remarks>
    /// <para>
    /// ⛔ Дефект того ж класу, що History комірки (44b9f4ddc): експорт 202610 фільтрував <c>aud.CellChange.PeriodKey =
    /// 202610</c>, а правка не-місячної колонки з жовтня лежить у якорі 202601 — у файлі її не було. Фільтр періоду
    /// стає «202610 АБО (власник, колонка)» тим самим запитом (<see cref="CellChangeFilter.OwnerPeriodColumns"/>).
    /// </para>
    /// <para>
    /// ⛔ Лише ЗВУЖУЄ: колонки — з уже застосованих видимих (<see cref="CellChangeFilter.VisibleColumnIds"/>), плюс межа
    /// D-214 періоду-власника. Подія експорту пише ЗАПИТАНИЙ період: обробник експорту бере його з власного фільтра,
    /// а не з цього, розширеного.
    /// </para>
    /// <para>
    /// V-4: колонки кожної пари — разом з їхнім родоводом версій шаблону (<see cref="IColumnPathMapper.LineageAsync"/>),
    /// звуженим до тих самих видимих; один додатковий запит, лише коли пари є.
    /// </para>
    /// <para>
    /// Одна комірка (її веде <see cref="RouteToOwnerPeriodAsync"/>), без документа, без періоду, маршрутизація вимкнена
    /// або чужих колонок немає — фільтр без змін і без звернень до бази (за вимкненого роутера).
    /// </para>
    /// </remarks>
    private async Task<CellChangeFilter> AddOwnerPeriodColumnsAsync(
        CellChangeFilter filter, ReaderLimits? readable, CancellationToken ct)
    {
        if (filter.IsSingleCell || readable is null || filter.PeriodKey is not { } viewedKey
            || filter.DocumentId is not { } documentId || filter.VisibleColumnIds is not { } visible)
        {
            return filter;
        }

        var owners = await OwnerPeriodColumns
            .CollectAsync(
                monthRouter, metadata, readable.Scope, documentId, new PeriodKey(viewedKey), visible, ct,
                onlyColumnId: filter.ColumnDefId)
            .ConfigureAwait(false);

        if (owners is null)
        {
            return filter;
        }

        // V-4 × Q-17: правки колонки-власника до переносу проєкту лежать у тому самому періоді-власнику, але на Id старої
        // версії шаблону. Пара (власник, колонка) несе й родовід колонки — так само, як `VisibleColumnIds` вище; родовід
        // розширюється лише від колонок, що вже пройшли межі логічної адреси й D-214 власника, і не виходить за видимі.
        if (columns is not null)
        {
            var allowed = visible as IReadOnlySet<int> ?? visible.ToHashSet();
            var lineages = await columns
                .LineageAsync([.. owners.SelectMany(o => o.ColumnDefIds).Distinct()], documentId, ct)
                .ConfigureAwait(false);
            owners =
            [
                .. owners.Select(o => o with
                {
                    ColumnDefIds =
                    [
                        .. o.ColumnDefIds
                            .SelectMany(c => lineages.GetValueOrDefault(c) ?? [c])
                            .Where(allowed.Contains)
                            .Where(readable.Scope.InPeriod(new PeriodKey(o.PeriodKey)).MayShowColumn)
                            .Distinct()
                            .Order(),
                    ],
                }),
            ];
        }

        return filter with { OwnerPeriodColumns = owners };
    }

    /// <summary>Ключ автора (<see cref="CellChangeFilter.AuthorKey"/>) → <c>ChangedByUserId</c>; невідомий ключ — «порожньо».</summary>
    private async Task<(CellChangeFilter Filter, bool Empty)> ResolveAuthorKeyAsync(CellChangeFilter filter, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(filter.AuthorKey))
        {
            return (filter, false);
        }

        // Системний автор (0) і анонімна спроба входу (-1) — не користувачі `sec.User`, тож мають власні ключі.
        switch (filter.AuthorKey)
        {
            case "system":
                return (filter with { ChangedByUserId = 0, AuthorKey = null }, false);
            case "anonymous":
                return (filter with { ChangedByUserId = -1, AuthorKey = null }, false);
        }

        var authors = await audit.ReadAuditAuthorsAsync(ct).ConfigureAwait(false);
        var match = authors.FirstOrDefault(a => string.Equals(a.Key, filter.AuthorKey, StringComparison.Ordinal));
        return match is null
            ? (filter, true)
            : (filter with { ChangedByUserId = match.UserId, AuthorKey = null }, false);
    }

    /// <summary>
    /// Право, вікно й доступ до документа; повертає межі читання документа (<c>null</c> — наскрізний
    /// журнал без <c>documentId</c>) і ознаку «порожньо» (колонка адреси прихована).
    /// </summary>
    private async Task<(ReaderLimits? Readable, bool Empty, CellChangeFilter Filter)> AuthorizeAsync(
        CellChangeFilter filter, CursorRequest? page, CancellationToken ct)
    {
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // ⛔ ДВА РІВНІ ДОСТУПУ в одній дії (D15-16). Без цієї гілки вкладка
        // History в інспекторі комірки була б порожньою для всіх, крім
        // аудиторів: `Security.ViewAudit` має мізерна частка ролей.
        var single = filter.IsSingleCell;
        if (!PermissionCheck.IsGranted(profile, Permission) && !(single && profile.HasInAnyProject(CellHistoryPermission)))
        {
            // ⚠ Називається право, якого бракує САМЕ ДЛЯ ЦЬОГО запиту: сказати
            // власникові `Document.View` «потрібне Security.ViewAudit» на
            // запиті історії комірки означало б відправити адміністратора
            // видавати комплаєнс-право заради вкладки в інспекторі.
            var required = single ? CellHistoryPermission : Permission;

            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Permission {required} required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.permission",
                    ["permission"] = required,
                });
        }

        // ⛔ `RowKey` унікальний у межах екземпляра таблиці, а не системи:
        // «R1» є в кожному документі. Без `documentId` такий запит зібрав би
        // рядки з чужих документів і виглядав би як відповідь — тому це
        // відмова, а не мовчазне ігнорування фільтра.
        if (filter.IsCellAddressWithoutDocument)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Адреса комірки (rowKey/columnDefId) без documentId не є адресою.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.auditCellNeedsDocument" });
        }

        var from = filter.From;
        var to = filter.To;

        // ⛔ Родина REQ, а не CELL: суб'єкт відмови — ПАРАМЕТР ЗАПИТУ, а не
        // комірка документа. З `ECR-CELL-0422` відмова журналу аудиту
        // приходила клієнтові в обробник помилок сітки, якої на цьому екрані
        // немає взагалі (`P-25`, рядок 1).
        if (to <= from)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid, "The audit window end must be later than its start.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.auditWindowOrder" });
        }

        var maxWindow = single ? MaxCellWindow : MaxWindow;
        if (to - from > maxWindow)
        {
            var maxDays = maxWindow.TotalDays.ToString("F0", System.Globalization.CultureInfo.InvariantCulture);
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Вікно аудиту ширше за {maxDays} днів: запит пішов би по всіх партиціях.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.auditWindowTooWide",
                    ["maxDays"] = maxDays,
                });
        }

        if (page is { IsValid: false })
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid, $"Page size is outside 1..{CursorRequest.MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.pageSizeOutOfRange",
                    ["max"] = CursorRequest.MaxLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⛔ Грант на проєкт (Q-177, аудит фази 2) — лише коли `documentId`
        // ЗАДАНО. Без нього запит іде по ВСІХ документах/проєктах — і це
        // НАВМИСНО, підтверджено рішенням людини: `Security.ViewAudit` —
        // централізоване/комплаєнс-право поза межами проєктів, не «бачить
        // лише свої проєкти». Звузити цей випадок до гранта означало б
        // зламати саме призначення права. Доведено сценарієм
        // `DataEntryScenarios.Журнал_аудиту_без_documentId_наскрізний_за_призначенням`:
        // `stranger` без ЖОДНОГО гранта, лише з `Security.ViewAudit`,
        // отримує `200` на запит без `documentId`.
        //
        // Тут — вужчий і однозначний випадок: КОНКРЕТНИЙ `documentId` мусить
        // належати проєкту, на який запитувач має грант, так само як для
        // читання самого документа.
        //
        // ⚠ Для історії ОДНІЄЇ комірки ця сама перевірка — не додаткова, а
        // ЄДИНА ресурсна: право `Document.View` каже «ця людина взагалі
        // працює з документами», грант каже — з якими.
        if (filter.DocumentId is { } id)
        {
            var read = await access.CanReadDocumentAsync(profile, id, ct).ConfigureAwait(false);
            if (!read.IsAllowed)
            {
                throw new AccessDeniedException(
                    "ECR-AUTH-0403", $"No access to document {id}: {read.Reason}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-AUTH-0403.noDocumentAccess",
                        ["documentId"] = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        ["reason"] = read.Reason.ToString(),
                    });
            }

            // ⛔ ФВ-6.14: історія комірки за `Document.View` (а не за глобальним
            // `Security.ViewAudit`) — лише в проєкті, де це право є.
            //
            // ⚠ ПОРЯДОК: спершу право (немає — 403, журнал не читається
            // взагалі), лише ПОТІМ межі читання S6. Навпаки — і запит без права
            // на прихованій колонці отримав би «порожньо» замість 403, тобто
            // відповідь залежала б від заборони, а не від права.
            //
            // The right is that of the document, as in the grid and in the journal of a sheet: from a role in the project, or for a
            // participant (D-443) from the grant in this very document. What of it is shown is decided by the limits below.
            if (!PermissionCheck.IsGranted(profile, Permission)
                && await access.DocumentProjectIdAsync(id, ct).ConfigureAwait(false) is { } projectId)
            {
                await Documents.DocumentVisibility
                    .RequireInDocumentAsync(access, profile, id, projectId, CellHistoryPermission, ct).ConfigureAwait(false);
            }

            // ⛔ S6 (ФВ-6.6): історія комірки віддає СТАРІ й НОВІ значення —
            // ті самі числа, що й зріз, тож і межа та сама. Колонка під
            // забороною (своєю, таблиці чи аркуша) — порожня історія, як у
            // комірки, яку ніхто не правив: 404 чи 403 тут сказали б, що
            // колонка існує й щось приховано.
            // The limits are those of the asked month, as in the grid; without a month - of each month of a change.
            var readable = new ReaderLimits(await access.ReadScopeAsync(profile, id, ct).ConfigureAwait(false), filter.PeriodKey);

            if (filter.ColumnDefId is { } column && !readable.CanReadColumn(column))
            {
                // ✎ AC-14: Id колонки до переносу проєкту (закладка, старий пункт) — це та сама колонка поточної версії.
                // Читач її бачить, лише якщо БАЧИТЬ колонку поточної версії того самого родоводу; Id поза родоводом
                // видимих колонок і закрита колонка — як і раніше «порожньо».
                var current = await ResolveCurrentColumnAsync(readable, column, filter.DocumentId, ct).ConfigureAwait(false);
                return current is { } resolved
                    ? (readable, false, filter with { ColumnDefId = resolved })
                    : (null, true, filter);
            }

            return (readable, false, filter);
        }

        // ⚠ Без `documentId` — наскрізний журнал для `Security.ViewAudit` поза
        // межами проєктів (рішення людини, Q-177); межі читання S6 тут не
        // застосовуються так само, як не застосовується грант на проєкт.
        return (null, false, filter);
    }

    /// <summary>Колонка поточної версії документа, яку читач бачить і яка в родоводі <paramref name="column"/>; інакше <c>null</c>.</summary>
    private async Task<int?> ResolveCurrentColumnAsync(ReaderLimits readable, int column, long? documentId, CancellationToken ct)
    {
        if (columns is null)
        {
            return null;
        }

        var lineage = (await columns.LineageAsync([column], documentId, ct).ConfigureAwait(false)).GetValueOrDefault(column);
        return lineage?.Where(id => id != column && readable.CanReadColumn(id)).Cast<int?>().FirstOrDefault();
    }

    /// <summary>What the reader sees of the document in the months of one request.</summary>
    private sealed class ReaderLimits
    {
        private readonly IReadOnlyList<(int From, int To, DocumentReadScope Scope)> _spans;

        /// <param name="scope">Limits without a period.</param>
        /// <param name="periodKey">Month of the request; <c>null</c> - none, then the limits are asked month by month.</param>
        public ReaderLimits(DocumentReadScope scope, int? periodKey)
        {
            Scope = periodKey is { } key && new PeriodKey(key).IsValid ? scope.InPeriod(new PeriodKey(key)) : scope;
            _spans = periodKey is null ? scope.MonthSpans() : [(0, int.MaxValue, Scope)];
        }

        /// <summary>Limits of the month of the request, or without a period.</summary>
        public DocumentReadScope Scope { get; }

        /// <summary>Whether the reader sees the column in a month of the request.</summary>
        public bool CanReadColumn(int columnDefId) => _spans.Any(s => s.Scope.CanReadColumn(columnDefId));

        /// <summary>Whether a change under a column of the lineage may be shown in a month of the request (<see cref="DocumentReadScope.MayShowColumn"/>).</summary>
        public bool MayShowColumn(int columnDefId) => _spans.Any(s => s.Scope.MayShowColumn(columnDefId));

        /// <summary>The columns the reader sees in at least one month of the request.</summary>
        public IReadOnlyList<int> VisibleColumnIds()
            => _spans.Count == 1
                ? _spans[0].Scope.VisibleColumnIds()
                : [.. _spans.SelectMany(s => s.Scope.VisibleColumnIds()).Distinct().Order()];

        /// <summary>The visible columns month by month; <c>null</c> - the same in every month, or the request is for one.</summary>
        /// <param name="columns">Columns the request is about.</param>
        /// <param name="lineages">The same columns in other template versions.</param>
        public IReadOnlyList<CellChangeMonthColumns>? MonthColumns(
            IReadOnlyList<int> columns, IReadOnlyDictionary<int, IReadOnlyList<int>>? lineages)
        {
            if (_spans.Count == 1)
            {
                return null;
            }

            var groups = _spans
                .Select(s => (Span: (s.From, s.To), Seen: Seen(s.Scope)))
                .GroupBy(s => string.Join(',', s.Seen), StringComparer.Ordinal)
                .ToList();
            return groups.Count == 1
                ? null
                :
                [
                    .. groups.Select(g => (Spans: g.Select(s => s.Span).ToList(), g.First().Seen))
                        .Where(g => g.Seen.Length > 0)
                        .Select(g => new CellChangeMonthColumns(g.Spans, g.Seen)),
                ];

            int[] Seen(DocumentReadScope month)
            {
                var own = columns.Where(month.CanReadColumn).ToList();
                return [.. own.Concat(own.SelectMany(c => lineages?.GetValueOrDefault(c) ?? [])).Distinct().Where(month.MayShowColumn).Order()];
            }
        }
    }
}
