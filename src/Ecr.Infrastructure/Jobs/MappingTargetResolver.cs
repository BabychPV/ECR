// src/Ecr.Infrastructure/Jobs/MappingTargetResolver.cs
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Пара «таблиця відображення збору → та сама таблиця в ІНШІЙ версії того самого шаблону» (B2, знахідка 16).
/// </summary>
/// <remarks>
/// Клас, а не запис: EF перекладає доступ до властивостей лише для проєкції з ініціалізатором членів, і саме так пару
/// можна з'єднувати далі в тому самому SQL.
/// </remarks>
public sealed class TableCorrespondence
{
    /// <summary>Таблиця, на яку вказує відображення (<c>EntityFieldMap</c>/<c>SourceEventMap</c>/<c>RowWindowMap</c>).</summary>
    public int MapTableDefId { get; init; }

    /// <summary>Та сама таблиця в іншій версії шаблону (за шляхом «аркуш → таблиця» або парою перейменування).</summary>
    public int TableDefId { get; init; }

    /// <summary>Версія шаблону таблиці відображення.</summary>
    public int MapVersionId { get; init; }
}

/// <summary>Колонка-ціль у версії екземпляра.</summary>
/// <param name="ColumnDefId">Колонка таблиці екземпляра.</param>
/// <param name="Code">Її код (звіти патчера адресують комірку <c>ключ:код</c>).</param>
public readonly record struct ResolvedColumn(int ColumnDefId, string Code);

/// <summary>
/// B2 (знахідка 16, B-3): ціль відображення збору для екземпляра таблиці СТАРОГО періоду після переносу «з місяця X».
/// </summary>
/// <remarks>
/// ⛔ Предмет. Перенос «з місяця X» переписує відображення збору (<c>ext.EntityFieldMap</c>, <c>SourceEventMap</c>/
/// <c>SourceEventFieldMap</c>, <c>RowWindowMap</c>) на колонки НОВОЇ версії для всіх періодів, а екземпляри таблиць
/// періодів &lt; X лишаються на старій. Відображення не має періоду, тож дані не переписуються назад (рішення B-read):
/// для екземпляра старого періоду ціль = колонка версії ЦЬОГО екземпляра з тим самим шляхом
/// (<see cref="IColumnPathMapper.MapToVersionAsync"/>), а для перейменованої колонки — з родоводу перейменувань
/// (<see cref="IColumnPathMapper.LineageAsync"/>, лише пари проєкту документа, B127).
/// <para>
/// ⚠ Два рівні. Пошук «які екземпляри старих періодів — адресати» — у самому SQL задач через <see cref="Correspondences"/>
/// і умову шкали (нижче; жодного додаткового звернення на звичайному шляху). Переклад колонок — тут, і лише для
/// екземпляра, чия таблиця НЕ є таблицею відображення: однакова версія — старий шлях без жодного звернення до цього класу.
/// </para>
/// <para>
/// ⛔ Умова шкали (у кожному запиті-адресаті): <c>db.ProjectTemplateVersions.Any(v =&gt; v.ProjectId == проєкт документа
/// &amp;&amp; v.TemplateVersionId == версія таблиці відображення &amp;&amp; v.FromPeriodKey &gt; період екземпляра)</c> — версія
/// відображення в шкалі проєкту починається ПІЗНІШЕ за період, тобто період «до X». Саме це відрізняє перенесений
/// «з місяця» проєкт від проєкту, що ніколи не переносився й живе на старій версії (відображення глобальні,
/// <c>D-1b P3</c>): без такого рядка шкали екземпляр не адресат, і поведінка без переносу не змінюється.
/// </para>
/// <para>
/// ⚠ Колонки, якої у версії екземпляра немає (додана новою версією), у результаті НЕМАЄ — викликач пропускає її без
/// помилки й лічить/журналює пропуск. Результат кешується на прогін за (колонка, таблиця екземпляра).
/// </para>
/// </remarks>
public sealed class MappingTargetResolver(EcrDbContext db)
{
    private readonly ColumnPathMapper _mapper = new(db);
    private readonly Dictionary<(int Column, int Table, long? Document), ResolvedColumn?> _cache = [];
    private readonly Dictionary<int, TableColumns> _tables = [];

    /// <summary>Скільки звернень до бази зробив цей екземпляр (для тестів «старий шлях без звернень»).</summary>
    internal int Lookups { get; private set; }

    /// <summary>
    /// Пари «таблиця відображення → та сама таблиця в іншій версії шаблону»: за шляхом (код аркуша + код таблиці, як
    /// <c>ColumnPathMapper.LineageSql</c>) і за парами <c>cfg.ColumnRename</c> (перейменування таблиці при переносі
    /// збережене як пари колонок: ціль — таблиця колонки <c>To</c>, стара — таблиця колонки <c>From</c>).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <remarks>
    /// Складається в запит викликача (одна команда); усі з'єднання — пошуки за <c>UQ_SheetDef (TemplateVersionId, Code)</c>,
    /// <c>UQ_TableDef (SheetDefId, Code)</c> і <c>IX_ColumnRename_To</c>. Тотожна пара (та сама таблиця) сюди не входить.
    /// ⚠ Перейменування тут — без меж проєкту: зайва пара дає лише задачу, у якій переклад колонок (з межами проєкту) нічого
    /// не знайде; пропуску адресата вона не дає.
    /// </remarks>
    public static IQueryable<TableCorrespondence> Correspondences(EcrDbContext db)
    {
        ArgumentNullException.ThrowIfNull(db);

        var byPath =
            from mt in db.TableDefs.AsNoTracking()
            join ms in db.SheetDefs.AsNoTracking() on mt.SheetDefId equals ms.Id
            join mv in db.TemplateVersions.AsNoTracking() on ms.TemplateVersionId equals mv.Id
            join ov in db.TemplateVersions.AsNoTracking() on mv.TemplateId equals ov.TemplateId
            where ov.Id != mv.Id
            join os in db.SheetDefs.AsNoTracking() on new { V = ov.Id, ms.Code } equals new { V = os.TemplateVersionId, os.Code }
            join ot in db.TableDefs.AsNoTracking() on new { S = os.Id, mt.Code } equals new { S = ot.SheetDefId, ot.Code }
            select new TableCorrespondence { MapTableDefId = mt.Id, TableDefId = ot.Id, MapVersionId = mv.Id };

        var byRename =
            from r in db.ColumnRenames.AsNoTracking()
            join tc in db.ColumnDefs.AsNoTracking() on r.ToColumnDefId equals tc.Id
            join fc in db.ColumnDefs.AsNoTracking() on r.FromColumnDefId equals fc.Id
            where fc.TableDefId != tc.TableDefId
            join mt in db.TableDefs.AsNoTracking() on tc.TableDefId equals mt.Id
            join ms in db.SheetDefs.AsNoTracking() on mt.SheetDefId equals ms.Id
            select new TableCorrespondence { MapTableDefId = tc.TableDefId, TableDefId = fc.TableDefId, MapVersionId = ms.TemplateVersionId };

        return byPath.Concat(byRename);
    }

    /// <summary>Колонки таблиці <paramref name="tableDefId"/> для колонок відображення (будь-якої версії шаблону).</summary>
    /// <param name="columnIds">Колонки відображення.</param>
    /// <param name="tableDefId">Таблиця екземпляра (версія періоду).</param>
    /// <param name="documentId">Документ — перейменування лише його проєкту (B127); <c>null</c> — усі пари шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Колонка відображення → колонка таблиці екземпляра; без відповідника — відсутня в результаті.</returns>
    public async Task<IReadOnlyDictionary<int, ResolvedColumn>> MapColumnsAsync(
        IReadOnlyCollection<int> columnIds, int tableDefId, long? documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(columnIds);

        var wanted = columnIds.Distinct().ToList();
        var missing = wanted.Where(id => !_cache.ContainsKey((id, tableDefId, documentId))).ToList();
        if (missing.Count > 0)
        {
            await ResolveAsync(missing, tableDefId, documentId, ct).ConfigureAwait(false);
        }

        var result = new Dictionary<int, ResolvedColumn>();
        foreach (var id in wanted)
        {
            if (_cache[(id, tableDefId, documentId)] is { } resolved)
            {
                result[id] = resolved;
            }
        }

        return result;
    }

    private async Task ResolveAsync(List<int> missing, int tableDefId, long? documentId, CancellationToken ct)
    {
        var table = await TableAsync(tableDefId, ct).ConfigureAwait(false);

        void Put(int source, int? target)
            => _cache[(source, tableDefId, documentId)] =
                target is { } id && table.Columns.TryGetValue(id, out var code) ? new ResolvedColumn(id, code) : null;

        // Колонка самої таблиці екземпляра — вона сама (відображення вже на цій версії).
        var rest = new List<int>();
        foreach (var id in missing)
        {
            if (table.Columns.ContainsKey(id))
            {
                Put(id, id);
            }
            else
            {
                rest.Add(id);
            }
        }

        if (rest.Count == 0 || table.VersionId is not { } versionId)
        {
            rest.ForEach(id => Put(id, null));
            return;
        }

        // ⛔ F183: the lineage first. It knows the same path and the renames the project of the document has applied; a code that was given up may stand on a
        // new column, and the same path alone would write the number of the source into that one.
        Lookups++;
        var lineage = (await _mapper.LineageInDoubtAsync(rest, documentId, ct).ConfigureAwait(false)).ByColumn;
        var open = new List<int>();
        foreach (var id in rest)
        {
            var linked = lineage[id].Linked.Where(table.Columns.ContainsKey).ToList();
            Put(id, linked.Count == 1 ? linked[0] : null);
            if (documentId is null || linked.Count > 1 || lineage[id].Doubtful.Any(table.Columns.ContainsKey))
            {
                open.Add(id);
            }
        }

        if (open.Count == 0)
        {
            return;
        }

        // In doubt the same path decides, unless the renames prove that it is another column. Without a document nothing is proven: the renames are of all
        // projects.
        Lookups++;
        var byPath = await _mapper.MapToVersionAsync(open, versionId, ct).ConfigureAwait(false);
        foreach (var id in open)
        {
            if (byPath.TryGetValue(id, out var local) && table.Columns.ContainsKey(local)
                && (documentId is null || lineage[id].Linked.Contains(local) || lineage[id].Doubtful.Contains(local)))
            {
                Put(id, local);
            }
        }
    }

    /// <summary>
    /// Every column of a table that may be one of these for some project: by the path and by the renames of all projects together. For those who watch
    /// columns and do not write.
    /// </summary>
    /// <param name="columnIds">Columns, of any version of the template.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<HashSet<int>> ColumnsOfAnyProjectAsync(IReadOnlyCollection<int> columnIds, int tableDefId, CancellationToken ct)
    {
        var table = await TableAsync(tableDefId, ct).ConfigureAwait(false);
        Lookups++;
        var lineage = (await _mapper.LineageInDoubtAsync(columnIds, documentId: null, ct).ConfigureAwait(false)).ByColumn;
        var result = lineage.Values.SelectMany(l => l.Linked.Concat(l.Doubtful)).ToHashSet();
        if (table.VersionId is { } versionId)
        {
            Lookups++;
            result.UnionWith((await _mapper.MapToVersionAsync(columnIds, versionId, ct).ConfigureAwait(false)).Values);
        }

        result.IntersectWith(table.Columns.Keys);
        return result;
    }

    private async Task<TableColumns> TableAsync(int tableDefId, CancellationToken ct)
    {
        if (_tables.TryGetValue(tableDefId, out var known))
        {
            return known;
        }

        Lookups++;
        var columns = await db.ColumnDefs
            .AsNoTracking()
            .Where(c => c.TableDefId == tableDefId && !c.IsDeleted)
            .Select(c => new { c.Id, c.Code })
            .ToDictionaryAsync(c => c.Id, c => c.Code, ct)
            .ConfigureAwait(false);

        Lookups++;
        var versions = await _mapper.GetTemplateVersionsOfTablesAsync([tableDefId], ct).ConfigureAwait(false);

        var table = new TableColumns(versions.TryGetValue(tableDefId, out var version) ? version : null, columns);
        _tables[tableDefId] = table;
        return table;
    }

    private sealed record TableColumns(int? VersionId, Dictionary<int, string> Columns);
}
