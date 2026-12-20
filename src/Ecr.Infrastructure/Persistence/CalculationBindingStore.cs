// src/Ecr.Infrastructure/Persistence/CalculationBindingStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Реалізація <see cref="ICalculationBindingStore"/> над <see cref="EcrDbContext"/>.
/// </summary>
public sealed class CalculationBindingStore(EcrDbContext db) : ICalculationBindingStore
{
    /// <summary>Стеля вибірки: прив'язок на методологію — десятки, не тисячі.</summary>
    /// <remarks>
    /// Та сама межа й з тієї ж причини, що в решті сховищ: помилка в даних без
    /// неї виглядала б як повільність, а не як помилка.
    /// </remarks>
    private const int MaxBindings = 5_000;

    /// <summary>
    /// ✎ calc-speedup-2 AC-2: стеля РІЗНИХ пар «вихід × масштаб» на методологію. Більше — відмова, а не мовчазне
    /// обрізання. Задається лише тестом.
    /// </summary>
    internal int OutputScalePairsCap { get; init; } = MaxBindings;

    /// <summary>
    /// ✎ D-571: стеля імен аргументів (колонки + псевдоніми місяців) живих таблиць прив'язок: шаблон Land — 83 таблиці, річні до
    /// ~600 колонок, тобто до ~50 тис. імен; запас удвічі.
    /// </summary>
    private const int MaxColumnNames = 100_000;

    /// <summary>
    /// ✎ DESIGN-calc-speedup P1: мітка SQL-команди довідників lookup-колонок (поодинокої й пакетної) — за нею стелю
    /// «≤ 1 на задачу» міряють тести й DMV (<c>sys.dm_exec_query_stats</c>).
    /// </summary>
    public const string LookupRegistryIdsTag = "ECR calc: lookup registry ids";

    /// <summary>✎ DESIGN-calc-speedup P1: мітка SQL-команди масштабів виходів (поодинокої й пакетної).</summary>
    public const string OutputScalesTag = "ECR calc: output scales";

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Відстежувана навмисно: саме цей рядок повторний <c>PUT</c> змінює на
    /// місці, і <c>AsNoTracking</c> зробив би зміну нікуди не збереженою — а
    /// «створити наново» змінило б <c>Id</c>, на який уже посилаються.
    /// </remarks>
    public async Task<CalculationBinding?> FindAsync(
        int columnDefId, int methodologyId, string outputCode, CancellationToken ct)
        => await db.CalculationBindings
            .FirstOrDefaultAsync(
                b => b.ColumnDefId == columnDefId
                     && b.MethodologyId == methodologyId
                     && b.OutputCode == outputCode,
                ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalculationBinding>> ListAsync(
        int methodologyId, CancellationToken ct)
        => await db.CalculationBindings
            .AsNoTracking()
            .Where(b => b.MethodologyId == methodologyId)
            .OrderBy(b => b.ColumnDefId)
            .ThenBy(b => b.OutputCode)
            .Take(MaxBindings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Видалена колонка не годиться: прив'язка на неї має <c>TableDefId</c>,
    /// але значення нікуди покласти — <c>GetTableSliceHandler</c> м'яко видалених
    /// колонок не віддає.
    /// </remarks>
    public async Task<BoundColumnRef?> FindColumnAsync(int columnDefId, CancellationToken ct)
        => await db.ColumnDefs
            .AsNoTracking()
            .Where(c => c.Id == columnDefId && !c.IsDeleted)
            .Select(c => new BoundColumnRef(c.TableDefId, c.Code, c.DataType, c.HeaderL10n))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, BoundTableName>> ListTableNamesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return new Dictionary<int, BoundTableName>();
        }

        var rows = await db.TableDefs
            .AsNoTracking()
            .Where(t => tableDefIds.Contains(t.Id))
            .OrderBy(t => t.Id)
            .Select(t => new { t.Id, t.Code, t.NameL10n })
            .Take(MaxBindings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.ToDictionary(r => r.Id, r => new BoundTableName(r.Code, r.NameL10n));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, Domain.ValueObjects.LocalizedText>> ListColumnNamesAsync(
        IReadOnlyCollection<int> tableDefIds, IReadOnlyCollection<string> columnCodes, CancellationToken ct)
    {
        var result = new Dictionary<string, Domain.ValueObjects.LocalizedText>(StringComparer.OrdinalIgnoreCase);
        if (tableDefIds.Count == 0 || columnCodes.Count == 0)
        {
            return result;
        }

        var tables = tableDefIds.Distinct().ToArray();
        var codes = columnCodes.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var rows = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => tables.Contains(c.TableDefId) && codes.Contains(c.Code) && !c.IsDeleted)
            .OrderByDescending(c => c.TableDefId)
            .Select(c => new { c.Code, c.HeaderL10n })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Новіша таблиця (більший Id) — першою: її назва перемагає.
        foreach (var row in rows)
        {
            result.TryAdd(row.Code, row.HeaderL10n);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<string, string>> ListLookupRegistryCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        var rows = await (
                from column in db.ColumnDefs.AsNoTracking()
                where tableDefIds.Contains(column.TableDefId) && !column.IsDeleted && column.LookupRegistryDefId != null
                join registry in db.RegistryDefs.AsNoTracking() on column.LookupRegistryDefId equals registry.Id
                select new { ColumnCode = column.Code, RegistryCode = registry.Code })
            .OrderBy(r => r.ColumnCode)
            .ThenBy(r => r.RegistryCode)
            .Take(MaxBindings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.ColumnCode, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(r => r.RegistryCode).Distinct(StringComparer.OrdinalIgnoreCase).Count() == 1)
            .ToDictionary(g => g.Key, g => g.First().RegistryCode, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc />
    /// <remarks>
    /// «Остання опублікована» — за <c>PublishedAt</c> (далі <c>Id</c>), а не за рядком <c>Version</c>
    /// («1.0.10.0» &lt; «1.0.9.0» лексикографічно) і не за <c>Id</c> самим: клон-чернетка, створена раніше, може
    /// опублікуватися пізніше.
    /// </remarks>
    public async Task<IReadOnlyList<int>> ListLiveTableDefIdsAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return [];
        }

        var rows = await (
                from table in db.TableDefs.AsNoTracking()
                where tableDefIds.Contains(table.Id)
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join version in db.TemplateVersions.AsNoTracking() on sheet.TemplateVersionId equals version.Id
                orderby table.Id
                select new { TableDefId = table.Id, VersionId = version.Id, version.TemplateId })
            .Take(MaxBindings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var templateIds = rows.Select(r => r.TemplateId).Distinct().ToList();
        var published = await db.TemplateVersions
            .AsNoTracking()
            .Where(v => templateIds.Contains(v.TemplateId) && v.Status == TemplateVersionStatus.Published)
            .Select(v => new { v.Id, v.TemplateId, v.PublishedAt })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var latestByTemplate = published
            .GroupBy(v => v.TemplateId)
            .ToDictionary(
                g => g.Key,
                g => g.OrderByDescending(v => v.PublishedAt).ThenByDescending(v => v.Id).First().Id);

        var result = new List<int>();
        foreach (var group in rows.GroupBy(r => r.TemplateId))
        {
            var onLive = latestByTemplate.TryGetValue(group.Key, out var liveVersionId)
                ? group.Where(r => r.VersionId == liveVersionId).ToList()
                : [];

            result.AddRange((onLive.Count > 0 ? onLive : [.. group]).Select(r => r.TableDefId));
        }

        result.Sort();
        return result.Distinct().ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<string>>> ListColumnCodesAsync(
        IReadOnlyCollection<int> tableDefIds, CancellationToken ct)
    {
        if (tableDefIds.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<string>>();
        }

        // ✎ D-571: стеля — на імена ЖИВИХ таблиць прив'язок; дев'ять річних таблиць Land по 590 колонок уже більші за 5 000, і
        // обрізаний перелік давав хибне 0438 на справжніх колонках.
        var rows = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => tableDefIds.Contains(c.TableDefId) && !c.IsDeleted)
            .OrderBy(c => c.TableDefId)
            .ThenBy(c => c.Ordinal)
            .ThenBy(c => c.Id)
            .Select(c => new { c.TableDefId, c.Code })
            .Take(MaxColumnNames)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // ✎ D-571: псевдонім місяця (cfg.MonthInputAlias, LAND-YEAR L2a) — теж ім'я аргументу таблиці: CalculationInputBuilder
        // додає його до аргументів рядка (WithAliases). Без нього звірка 0438 відмовляла публікацію методологій річного шаблону.
        var aliases = await db.MonthInputAliases
            .AsNoTracking()
            .Where(a => tableDefIds.Contains(a.TableDefId))
            .Select(a => new { a.TableDefId, Code = a.Alias })
            .Distinct()
            .OrderBy(a => a.TableDefId)
            .ThenBy(a => a.Code)
            .Take(MaxColumnNames)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Concat(aliases)
            .GroupBy(r => r.TableDefId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g.Select(r => r.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ З'єднання йде через <c>ColumnDef → TableDef → SheetDef</c>, бо
    /// <c>cfg.CalculationBinding</c> власного <c>TemplateVersionId</c> не має.
    /// Вибірка за самим <c>TableDefId</c> прив'язки була б коротшою і хибною:
    /// адреса значення — колонка, і саме її належність версії питають.
    /// </remarks>
    public async Task<IReadOnlySet<int>> ListBoundColumnIdsAsync(
        int templateVersionId, CancellationToken ct)
    {
        var ids = await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                join table in db.TableDefs.AsNoTracking()
                    on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking()
                    on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                select column.Id)
            .Distinct()
            .OrderBy(id => id)
            .Take(MaxBindings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return ids.ToHashSet();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<UnpublishedMethodologyBinding>> ListBindingsToUnpublishedMethodologiesAsync(
        int templateVersionId, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                join table in db.TableDefs.AsNoTracking()
                    on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking()
                    on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                join methodology in db.Methodologies.AsNoTracking()
                    on binding.MethodologyId equals methodology.Id
                where !db.MethodologyVersions.Any(v => v.MethodologyId == binding.MethodologyId
                                                       && v.Status == TemplateVersionStatus.Published)
                orderby methodology.Code, table.Code, column.Code, binding.OutputCode
                select new UnpublishedMethodologyBinding(
                    methodology.Id, methodology.Code, table.Code, column.Code, binding.OutputCode))
            .Take(MaxBindings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ✎ calc-speedup-2 AC-2: читаються РІЗНІ пари «вихід × масштаб», а не рядки прив'язок. Рядки обрізались на
    /// <c>TOP(5000)</c> за <c>Id</c>, і масштаб виходу міг мовчки зникнути (на Land методологія 17 має 5 796 активних
    /// рядків і лише 18 пар, тож відмова за рядками зупинила б її розрахунок).
    /// </remarks>
    /// <exception cref="InvalidOperationException">Різних пар більше за стелю.</exception>
    public async Task<IReadOnlyDictionary<string, byte?>> ListOutputScalesAsync(
        int methodologyId, CancellationToken ct)
    {
        var rows = await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.MethodologyId == methodologyId && binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                select new { binding.OutputCode, column.Scale })
            .Distinct()
            .OrderBy(r => r.OutputCode).ThenBy(r => r.Scale)
            .Take(OutputScalePairsCap + 1)
            .TagWith(OutputScalesTag)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count > OutputScalePairsCap)
        {
            throw TooManyOutputScales(methodologyId);
        }

        // ⚠ Порівняння кодів — без урахування регістру: `MethodologyOutput.Code`
        // і `CalculationBinding.OutputCode` — це той самий `EcrCode`, який
        // СУБД зіставляє за своїм collation, а .NET за замовчуванням — ні.
        // Ordinal тут означав би «прив'язки немає» на різниці в одній літері.
        return rows
            .GroupBy(r => r.OutputCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,

                // Колонка без масштабу просить усі знаки — вона й перемагає.
                g => g.Any(r => r.Scale is null) ? (byte?)null : g.Max(r => r.Scale),
                StringComparer.OrdinalIgnoreCase);
    }

    private InvalidOperationException TooManyOutputScales(int methodologyId)
        => new($"Методологія {methodologyId}: різних пар «вихід × масштаб» більше за {OutputScalePairsCap} — "
               + "масштаби виходів не обрізаються мовчки.");

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListLookupRegistryIdsAsync(int methodologyId, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.MethodologyId == methodologyId
                join target in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals target.Id
                join column in db.ColumnDefs.AsNoTracking()
                    on target.TableDefId equals column.TableDefId
                where !column.IsDeleted && column.LookupRegistryDefId != null
                select column.LookupRegistryDefId!.Value)
            .Distinct()
            .OrderBy(id => id)
            .TagWith(LookupRegistryIdsTag)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Семантика поодинокого виклику без звуження: усі прив'язки методології (і неактивні, D-556), усі версії шаблону,
    /// таблиця цільової колонки → її lookup-колонки, не видалені. Спершу DISTINCT (методологія, таблиця), потім колонки —
    /// так розгортання тисяч прив'язок однієї методології не множиться на колонки таблиці (замір DESIGN-calc-speedup §3.3:
    /// 45 поодиноких викликів 11,7 с → один пакет 0,74 с, той самий результат).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListLookupRegistryIdsForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (methodologyIds.Count == 0)
        {
            return new Dictionary<int, IReadOnlyList<int>>();
        }

        var ids = methodologyIds.Distinct().ToList();
        var tables = (
                from binding in db.CalculationBindings.AsNoTracking()
                where ids.Contains(binding.MethodologyId)
                join target in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals target.Id
                select new { binding.MethodologyId, target.TableDefId })
            .Distinct();

        var rows = await (
                from table in tables
                join column in db.ColumnDefs.AsNoTracking()
                    on table.TableDefId equals column.TableDefId
                where !column.IsDeleted && column.LookupRegistryDefId != null
                select new { table.MethodologyId, RegistryId = column.LookupRegistryDefId!.Value })
            .Distinct()
            .TagWith(LookupRegistryIdsTag + " (batch)")
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.MethodologyId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<int>)[.. g.Select(r => r.RegistryId).Distinct().Order()]);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ calc-speedup-2 AC-2: ті самі РІЗНІ пари, що й поодинокий виклик, і та сама стеля на КОЖНУ методологію. Пакет бере
    /// на рядок більше за <c>стеля × кількість</c>: якщо він повний, щонайменше одна методологія понад стелю.
    /// </remarks>
    /// <exception cref="InvalidOperationException">Різних пар якоїсь методології більше за стелю.</exception>
    public async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<string, byte?>>> ListOutputScalesForMethodologiesAsync(
        IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        var ids = methodologyIds.Distinct().Order().ToList();
        var result = new Dictionary<int, IReadOnlyDictionary<string, byte?>>();
        if (ids.Count == 0)
        {
            return result;
        }

        var ceiling = (OutputScalePairsCap * ids.Count) + 1;
        var rows = await (
                from binding in db.CalculationBindings.AsNoTracking()
                where ids.Contains(binding.MethodologyId) && binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                select new { binding.MethodologyId, binding.OutputCode, column.Scale })
            .Distinct()
            .OrderBy(r => r.MethodologyId).ThenBy(r => r.OutputCode).ThenBy(r => r.Scale)
            .Take(ceiling)
            .TagWith(OutputScalesTag + " (batch)")
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var methodology in rows.GroupBy(r => r.MethodologyId))
        {
            if (methodology.Count() > OutputScalePairsCap)
            {
                throw TooManyOutputScales(methodology.Key);
            }

            result[methodology.Key] = methodology
                .GroupBy(r => r.OutputCode, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(
                    g => g.Key,

                    // Колонка без масштабу просить усі знаки — вона й перемагає (як у поодинокому виклику).
                    g => g.Any(r => r.Scale is null) ? (byte?)null : g.Max(r => r.Scale),
                    StringComparer.OrdinalIgnoreCase);
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActiveColumnBinding>> ListActiveBindingsAsync(
        int templateVersionId, CancellationToken ct)
        => await (
                from binding in db.CalculationBindings.AsNoTracking()
                where binding.IsActive
                join column in db.ColumnDefs.AsNoTracking()
                    on binding.ColumnDefId equals column.Id
                where !column.IsDeleted
                join table in db.TableDefs.AsNoTracking()
                    on column.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking()
                    on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId
                join methodology in db.Methodologies.AsNoTracking()
                    on binding.MethodologyId equals methodology.Id
                orderby binding.Id
                select new ActiveColumnBinding(
                    column.Id, table.Code, column.Code, methodology.Code, binding.OutputCode, binding.MatchJson,
                    db.MethodologyVersions.Any(v => v.MethodologyId == binding.MethodologyId
                                                    && v.Status == TemplateVersionStatus.Published
                                                    && (db.MethodologyRules.Any(r => r.MethodologyVersionId == v.Id && r.IsActive)
                                                        || db.MethodologyCategoryRules.Any(r => r.MethodologyVersionId == v.Id)))))
            .Take(MaxBindings)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <summary>Ceiling of the library import chain walked by <see cref="ListBoundDocumentPeriodsAsync"/> (a cycle stops it too).</summary>
    internal const int MaxImportHops = 10;

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Methodologies: this one plus every methodology whose version imports it, transitively (a library reaches the
    /// documents through its importers' bindings) — one query per import hop.
    /// </para>
    /// <para>
    /// Periods: every period of the document that has any table instance, in a year in which the document has an instance
    /// of a bound table. A year-layout table (months in columns) may live only on the year anchor while its month columns
    /// are computed by period m — so the bound table's own instance periods are not enough. One query.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<BoundDocumentPeriod>> ListBoundDocumentPeriodsAsync(
        int methodologyId, DateOnly endFrom, DateOnly? endBefore, CancellationToken ct)
    {
        var methodologyIds = new HashSet<int> { methodologyId };
        var frontier = new List<int> { methodologyId };
        for (var hop = 0; hop < MaxImportHops && frontier.Count > 0; hop++)
        {
            var current = frontier;
            var importers = await (
                    from import in db.MethodologyImports.AsNoTracking()
                    where current.Contains(import.ImportedMethodologyId)
                    join version in db.MethodologyVersions.AsNoTracking() on import.MethodologyVersionId equals version.Id
                    select version.MethodologyId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            frontier = [.. importers.Where(methodologyIds.Add)];
        }

        var ids = methodologyIds.ToList();
        var boundYears =
            from instance in db.TableInstances.AsNoTracking()
            where db.CalculationBindings.Any(b => b.IsActive && ids.Contains(b.MethodologyId) && b.TableDefId == instance.TableDefId)
            select new { instance.DocumentId, Year = instance.PeriodKeyValue / 100 };

        var rows = await (
                from instance in db.TableInstances.AsNoTracking()
                where boundYears.Any(y => y.DocumentId == instance.DocumentId && y.Year == instance.PeriodKeyValue / 100)
                join document in db.Documents.AsNoTracking() on instance.DocumentId equals document.Id
                join period in db.Periods.AsNoTracking()
                    on new { document.ProjectId, instance.PeriodKeyValue } equals new { period.ProjectId, period.PeriodKeyValue }
                where period.PeriodEnd >= endFrom && (endBefore == null || period.PeriodEnd < endBefore)
                select new { instance.DocumentId, instance.PeriodKeyValue, period.PeriodEnd })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows
            .OrderBy(r => r.DocumentId).ThenBy(r => r.PeriodKeyValue)
            .Select(r => new BoundDocumentPeriod(r.DocumentId, r.PeriodKeyValue, r.PeriodEnd))];
    }

    /// <inheritdoc />
    public void Add(CalculationBinding binding) => db.CalculationBindings.Add(binding);
}
