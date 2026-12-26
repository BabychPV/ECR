using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Workflow;

/// <summary>
/// V-2/V-3 (аудит 2026-11): зріз подання адресує аркуш і колонки ВЕРСІЇ, на якій його зняли (перенос проєкту зрізів
/// не чіпає — це доказ). Читачі, що порівнюють зріз із живими даними чи межами читання, перекладають Id на версію
/// документа за кодами «аркуш → таблиця → колонка» — та сама ідентичність, що в <c>VersionMigrationPlanner</c>.
/// </summary>
public static class SubmissionSnapshotTranslation
{
    /// <summary>Аркуш версії <paramref name="to"/> з тим самим кодом; <c>null</c> — такого аркуша немає.</summary>
    /// <param name="sheetDefId">Аркуш у версії <paramref name="from"/>.</param>
    /// <param name="from">Версія, на якій знято зріз.</param>
    /// <param name="to">Версія документа (ціль перекладу).</param>
    public static int? Sheet(int sheetDefId, TemplateVersionSnapshot from, TemplateVersionSnapshot to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.TemplateVersionId == to.TemplateVersionId)
        {
            return sheetDefId;
        }

        var code = from.Sheets.FirstOrDefault(s => s.Id == sheetDefId)?.Code;
        return code is null ? null : to.Sheets.FirstOrDefault(s => !s.IsDeleted && s.Code == code)?.Id;
    }

    /// <summary>Columns of <paramref name="to"/> that <paramref name="from"/> has too, by the path of the codes.</summary>
    /// <param name="from">Version the snapshot was taken in.</param>
    /// <param name="to">Version of the document.</param>
    public static IReadOnlySet<int> Counterparts(TemplateVersionSnapshot from, TemplateVersionSnapshot to)
    {
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        return CodeMap(from, to).Values.ToHashSet();
    }

    /// <summary>Комірки з колонками версії <paramref name="to"/>; колонка без відповідника лишається як є.</summary>
    /// <param name="cells">Комірки зрізу (колонки версії <paramref name="from"/>).</param>
    /// <param name="from">Версія, на якій знято зріз.</param>
    /// <param name="to">Версія документа (ціль перекладу).</param>
    public static IReadOnlyList<SubmissionPayloadCell> Cells(
        IReadOnlyList<SubmissionPayloadCell> cells, TemplateVersionSnapshot from, TemplateVersionSnapshot to)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.TemplateVersionId == to.TemplateVersionId || cells.Count == 0)
        {
            return cells;
        }

        var map = CodeMap(from, to);
        return [.. cells.Select(c => map.TryGetValue(c.Column, out var id) ? c with { Column = id } : c)];
    }

    /// <summary>
    /// ✎ B72: як <see cref="Cells"/>, а колонки без відповідника за кодами шукаються ще й за збереженими перейменуваннями
    /// (<c>cfg.ColumnRename</c>, R-2) — таблиця, перейменована мапою переносу (<c>tableRenames</c>), лишається тією самою.
    /// </summary>
    /// <param name="cells">Комірки зрізу (колонки версії <paramref name="from"/>).</param>
    /// <param name="from">Версія, на якій знято зріз.</param>
    /// <param name="to">Версія документа (ціль перекладу).</param>
    /// <param name="paths">Родовід колонок; <c>null</c> — лише коди (як <see cref="Cells"/>).</param>
    /// <param name="documentId">✎ B127: документ зрізу — родовід лише з перейменувань його проєкту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Окремої мапи таблиць у схемі немає: перейменування таблиці зберігається парами ВСІХ її колонок. Кандидати — колонки
    /// цільової версії; їхній родовід (<see cref="IColumnPathMapper.LineageAsync"/>, транзитивно через версії) дає Id версії зрізу.
    /// Price: one command for a snapshot of another version, two when the project has renames.
    /// </remarks>
    public static async Task<IReadOnlyList<SubmissionPayloadCell>> CellsAsync(
        IReadOnlyList<SubmissionPayloadCell> cells,
        TemplateVersionSnapshot from,
        TemplateVersionSnapshot to,
        IColumnPathMapper? paths,
        long? documentId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(cells);
        ArgumentNullException.ThrowIfNull(from);
        ArgumentNullException.ThrowIfNull(to);
        if (from.TemplateVersionId == to.TemplateVersionId || cells.Count == 0)
        {
            return cells;
        }

        var map = CodeMap(from, to);
        if (paths is not null)
        {
            // ⛔ F183: asked also when every column is found by its code. A code that was given up may stand on a new column, and the number would be
            // shown there. Candidates: the columns of the sheets of the snapshot, and everywhere those no column has by its code.
            var columns = cells.Select(c => c.Column).ToHashSet();
            var sheets = from.Sheets
                .Where(s => s.Tables.Any(t => t.Columns.Any(c => columns.Contains(c.Id))))
                .Select(s => s.Code)
                .ToHashSet(StringComparer.Ordinal);
            var occupied = map.Values.ToHashSet();
            var candidates = Paths(to, liveOnly: true)
                .Where(p => sheets.Contains(p.Key.Sheet) || !occupied.Contains(p.Value))
                .Select(p => p.Value)
                .Order()
                .ToList();
            if (candidates.Count > 0)
            {
                // Джерела — УСІ колонки версії зрізу (а не лише ті, що є в зрізі): однозначність
                // пари не залежить від того, які комірки випадково потрапили в зріз.
                var sources = from.Sheets.SelectMany(s => s.Tables).SelectMany(t => t.Columns).Select(c => c.Id).ToHashSet();
                var lineage = await paths.LineageAsync(candidates, documentId, ct).ConfigureAwait(false);

                // Same code, another column. Where the lineage names several, among them the one of the code, the code decides.
                foreach (var source in map
                             .Where(p => lineage.TryGetValue(p.Value, out var ids) && !ids.Contains(p.Key))
                             .Select(p => p.Key)
                             .ToList())
                {
                    map.Remove(source);
                }

                foreach (var (source, candidate) in UnambiguousPairs(candidates, lineage, sources))
                {
                    map[source] = candidate;
                }
            }
        }

        return [.. cells.Select(c => map.TryGetValue(c.Column, out var id) ? c with { Column = id } : c)];
    }

    /// <summary>
    /// ✎ B72 (D1): лише ОДНОЗНАЧНІ пари «джерело → кандидат»: у кандидата рівно одне джерело серед
    /// <paramref name="sources"/>, і це джерело — у родоводі рівно одного кандидата.
    /// </summary>
    /// <remarks>
    /// ⛔ Родовід документа після B127 бере пари лише його проєкту (<c>cfg.ColumnRenameProject</c>), але застарілі
    /// глобальні пари (записані до B127, <c>IsLegacyGlobal</c>) — від будь-якого проєкту: проєкт A міг перенести
    /// <c>a → z</c>, а проєкт B тієї самої пари версій — <c>b → z</c>. Тоді в <c>z</c> два джерела, і будь-який вибір —
    /// вигадка (або дві комірки зрізу на одній адресі, або значення відкинутої колонки під чужим кодом). Неоднозначне
    /// лишається неперекладеним — як до B72 (порівняння покаже це «зміною», а не хибними даними).
    /// </remarks>
    private static IEnumerable<(int Source, int Candidate)> UnambiguousPairs(
        IReadOnlyList<int> candidates,
        IReadOnlyDictionary<int, IReadOnlyList<int>> lineage,
        IReadOnlySet<int> sources)
    {
        var sourcesOf = candidates.Distinct().ToDictionary(
            c => c,
            c => (lineage.GetValueOrDefault(c) ?? []).Where(sources.Contains).Distinct().ToList());
        var candidatesOf = sourcesOf
            .SelectMany(p => p.Value.Select(s => (Source: s, Candidate: p.Key)))
            .GroupBy(p => p.Source)
            .ToDictionary(g => g.Key, g => g.Count());

        return sourcesOf
            .Where(p => p.Value.Count == 1 && candidatesOf[p.Value[0]] == 1)
            .Select(p => (p.Value[0], p.Key))
            .OrderBy(p => p.Item1);
    }

    /// <summary>Колонка версії <paramref name="from"/> → колонка версії <paramref name="to"/> з тим самим шляхом кодів.</summary>
    private static Dictionary<int, int> CodeMap(TemplateVersionSnapshot from, TemplateVersionSnapshot to)
    {
        var target = Paths(to, liveOnly: true);
        var map = new Dictionary<int, int>();
        foreach (var sheet in from.Sheets)
        {
            foreach (var table in sheet.Tables)
            {
                foreach (var column in table.Columns)
                {
                    if (target.TryGetValue((sheet.Code, table.Code, column.Code), out var id))
                    {
                        map[column.Id] = id;
                    }
                }
            }
        }

        return map;
    }

    /// <summary>Шлях «аркуш → таблиця → колонка» кожної колонки версії; <paramref name="liveOnly"/> — без вилучених.</summary>
    private static Dictionary<(string Sheet, string Table, string Column), int> Paths(TemplateVersionSnapshot version, bool liveOnly)
    {
        var result = new Dictionary<(string Sheet, string Table, string Column), int>();
        foreach (var sheet in version.Sheets.Where(s => !liveOnly || !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => !liveOnly || !t.IsDeleted))
            {
                foreach (var column in table.Columns.Where(c => !liveOnly || !c.IsDeleted))
                {
                    result[(sheet.Code, table.Code, column.Code)] = column.Id;
                }
            }
        }

        return result;
    }
}
