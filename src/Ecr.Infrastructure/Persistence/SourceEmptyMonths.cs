// src/Ecr.Infrastructure/Persistence/SourceEmptyMonths.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Parsing;
using Ecr.Infrastructure.DocumentDependencies;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// land-gas-silent-zero (R3): місяці документа-споживача, пораховані на місяці потоку HSE400 БЕЗ складу (усі введені
/// значення — нулі), з рядками споживача. Лише читання: результатів, комірок і прогонів не змінює, подання не блокує.
/// </summary>
/// <remarks>
/// <para>
/// Порожній місяць — <see cref="SourceDocumentEmptyMonths"/> із того самого читання, що й склад для Land
/// (<see cref="SourceDocumentCompositionReader"/>, його кеш); стан-ворота й проєкт — джерела (<see cref="SourceLink"/>), тож за
/// <c>ApprovedOnly</c> незатверджений місяць сюди не потрапляє (його називає <c>SourceMonthNotApproved</c>). Від тексту формул
/// (<c>REGFIND</c> довідника складу чи <c>DOCVALUE</c>) ознака не залежить.
/// </para>
/// <para>
/// Рядок зачеплений, коли має актуальний результат версії методології, яка ЧИТАЄ джерело (<c>DOCVALUE</c>): прямо (текст
/// скрипта чи формули) або через колонку-міст своєї таблиці (формула колонки читає джерело, а версія — це поле), і його текст
/// палива чи потоку веде до порожнього потоку (<see cref="SourceMonthEmptyRows"/>).
/// </para>
/// <para>
/// ✎ no-hardcode PR5: «текст → потік» — з AST читачів (<see cref="SourceTableMappings"/>): записи довідника R з
/// <c>REGFIELD(REGFIND('R', …), 'F')</c>, таблиці джерела (текст уже є потоком), пари умов <c>if(x = 'текст', 'таблиця', …)</c>.
/// Неоднозначна умова — вид <see cref="ISourceIssueReader.SourceStreamAmbiguous"/>, а не здогад.
/// </para>
/// <para>
/// ⚠ Немає порожніх місяців (звичайний стан) — лише читання складу з кешу; запити рядків — сталою кількістю на весь виклик,
/// незалежно від кількості періодів.
/// The archive is the exception: two more commands for each document with an archived month (<see cref="ArchivedResultsAsync"/>). The live
/// tables are read before it, so a month brought back exactly in between has no note in that one read; the next read shows it.
/// </para>
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="graph">Граф залежностей документів.</param>
/// <param name="results">Результати прогонів (розрахункові рядки джерела).</param>
/// <param name="cache">Кеш складу; <c>null</c> — без кешу.</param>
/// <param name="mentions">b25: кеш формул версій, що читають склад; <c>null</c> — без кешу.</param>
/// <param name="monthCodes">Naming of month columns that a template does not link; <c>null</c> — the default.</param>
public sealed class SourceEmptyMonths(
    EcrDbContext db,
    IDependencyGraphProvider graph,
    ICalculationResultStore results,
    SourceDocumentCompositionCache? cache,
    FormulaMentionCache? mentions = null,
    MonthColumnCodes? monthCodes = null)
{
    private static readonly Parser Parser = new();

    /// <summary>Reads the empty months with the services of the application.</summary>
    /// <param name="sp">Service provider.</param>
    public static SourceEmptyMonths Create(IServiceProvider sp)
    {
        ArgumentNullException.ThrowIfNull(sp);
        return new SourceEmptyMonths(
            sp.GetRequiredService<EcrDbContext>(), sp.GetRequiredService<IDependencyGraphProvider>(),
            sp.GetRequiredService<ICalculationResultStore>(), sp.GetService<SourceDocumentCompositionCache>(),
            mentions: sp.GetService<FormulaMentionCache>(), monthCodes: sp.GetService<MonthColumnCodes>());
    }

    /// <summary>Порожні місяці джерела для документа за періоди.</summary>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>За періодом і місяцем; лише місяці з хоч одним зачепленим рядком.</returns>
    public async Task<IReadOnlyList<SourceEmptyMonthRow>> ListAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0
            || (await graph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies.Count == 0)
        {
            return [];
        }

        var bindings = await DocumentSourceMonthGate
            .ConsumerBindingsByPeriodAsync(db, graph, documentId, periodKeys, ct, includeAny: true).ConfigureAwait(false);
        return (await FindAsync(new() { [documentId] = bindings }, ct).ConfigureAwait(false)).GetValueOrDefault(documentId) ?? [];
    }

    private async Task<Dictionary<long, IReadOnlyList<SourceEmptyMonthRow>>> FindAsync(
        Dictionary<long, Dictionary<int, List<ConsumerBinding>>> bindings, CancellationToken ct)
    {
        var months = await EmptyMonthsAsync(bindings, ct).ConfigureAwait(false);
        if (months.Count == 0)
        {
            return [];
        }

        var rows = await ConsumerRowsAsync([.. months.Select(m => (m.DocumentId, m.PeriodKey)).Distinct()], ct).ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return [];
        }

        var texts = await MappingsAsync(
            [.. rows.SelectMany(r => r.Readers).Distinct()], [.. rows.Select(r => r.TableDefId).Distinct()], ct).ConfigureAwait(false);
        var rowsOf = rows.ToLookup(r => r.DocumentId);
        var found = new List<(EmptyMonth Month, List<SourceEmptyMonthConsumerRow> Rows, string Kind)>();
        foreach (var document in months.GroupBy(m => m.DocumentId).Where(d => rowsOf.Contains(d.Key)))
        {
            // Of the readers of this document alone: the texts another document is read by say nothing about it.
            var own = rowsOf[document.Key].ToList();
            Match([.. document], own, texts.Of(own.SelectMany(r => r.Readers).ToHashSet(), own.Select(r => r.TableDefId).ToHashSet()), found);
        }

        return (await WithSourceAsync(found, ct).ConfigureAwait(false))
            .GroupBy(r => r.DocumentId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<SourceEmptyMonthRow>)[.. g.Select(r => r.Row)]);
    }

    /// <summary>The empty months of one document that its rows read.</summary>
    private static void Match(
        List<EmptyMonth> months, List<ConsumerRow> rows, Mapping mapping,
        List<(EmptyMonth Month, List<SourceEmptyMonthConsumerRow> Rows, string Kind)> found)
    {
        foreach (var month in months)
        {
            var own = rows.Where(r => r.PeriodKey == month.PeriodKey).ToList();
            SourceMonthConsumerRow Consumer(ConsumerRow r, IReadOnlyCollection<string?> texts) => new(
                r.TableInstanceId, r.RowKey, texts, [.. r.Entered.Where(e => e.Month is null || e.Month == month.Month).Select(e => e.Value)], HasResult: true);

            // Словник довідників з AST, далі — таблиці джерела (текст уже є таблицею), далі — пари умов: перший збіг виграє.
            var identity = month.Streams.Select(s => KeyValuePair.Create(s, s)).ToList();
            var matched = SourceMonthEmptyRows.Match(
                own.Select(r => Consumer(r, r.Texts)), [.. mapping.Registered, .. identity, .. mapping.Pairs], month.Streams);

            // ⛔ Неоднозначне відображення (координатор 15.12): рядок, якого текст не привів до потоку, а читач має неоднозначну
            // умову таблиці, — окрема проблема з усіма порожніми потоками місяця, а не мовчання й не здогад.
            var done = matched.Select(m => (m.TableInstanceId, m.RowKey)).ToHashSet();
            var unsure = SourceMonthEmptyRows.Match(
                own.Where(r => !done.Contains((r.TableInstanceId, r.RowKey)) && mapping.IsAmbiguous(r))
                    .Select(r => Consumer(r, [.. month.Streams])),
                identity,
                month.Streams);

            var byKey = own.ToDictionary(r => (r.TableInstanceId, r.RowKey));
            List<SourceEmptyMonthConsumerRow> Rows(IReadOnlyList<SourceMonthEmptyRow> list) => [.. list.Select(m =>
            {
                var row = byKey[(m.TableInstanceId, m.RowKey)];
                return new SourceEmptyMonthConsumerRow(row.TableDefId, row.TableCode, row.SheetCopyId, row.RowKey, m.Streams);
            })];
            if (matched.Count > 0)
            {
                found.Add((month, Rows(matched), ISourceIssueReader.SourceMonthEmpty));
            }

            if (unsure.Count > 0)
            {
                found.Add((month, Rows(unsure), ISourceIssueReader.SourceStreamAmbiguous));
            }
        }
    }

    /// <summary>Місяці періодів, чий потік джерела порожній.</summary>
    private async Task<List<EmptyMonth>> EmptyMonthsAsync(Dictionary<long, Dictionary<int, List<ConsumerBinding>>> bindings, CancellationToken ct)
    {
        var compositions = new Dictionary<(int SourceTemplateId, int? ProjectId), IReadOnlyList<SourceDocumentEmptyMonth>>();
        var months = new List<EmptyMonth>();

        // perf-issues-year-panel-1s: only the years of the asked periods; the source documents of other years are not read.
        var asked = bindings.SelectMany(d => d.Value.Select(p => (DocumentId: d.Key, PeriodKey: p.Key, Links: p.Value))).OrderBy(p => p.PeriodKey).ToList();
        if (asked.Count == 0)
        {
            return months;
        }

        var years = (From: asked[0].PeriodKey / 100, To: asked[^1].PeriodKey / 100);
        foreach (var (documentId, periodKey, links) in asked)
        {
            foreach (var binding in links)
            {
                var key = (binding.Id, binding.SourceProjectId);
                if (!compositions.TryGetValue(key, out var empty))
                {
                    compositions[key] = empty = (await new SourceDocumentCompositionReader(db, results, binding.Link.TemplateCode, cache)
                        .ReadCompositionAsync(binding.State == DocumentSourceState.ApprovedOnly, ct, binding.SourceProjectId, years)
                        .ConfigureAwait(false)).EmptyMonths;
                }

                var year = periodKey / 100;
                foreach (var month in DocumentSourceGate.OwnedMonths(binding.PeriodKind, periodKey % 100))
                {
                    var streams = empty.Where(e => e.Year == year && e.Month == month).Select(e => e.Stream).ToList();
                    if (streams.Count > 0)
                    {
                        months.Add(new EmptyMonth(documentId, periodKey, year, month, binding, streams));
                    }
                }
            }
        }

        return months;
    }

    /// <summary>
    /// F313: the same results of the archived months, which lie in the archive; the month and what is said about it stay the same.
    /// </summary>
    /// <remarks>
    /// The archive keeps the results in compressed columns without an index. The month, the document and the runs stand in the text or in a
    /// parameter, not in a join: so the parts of other months are left out unread. Without an archived month this is one short command.
    /// Do not join it into the statement of the live results: for one month that costs the same, but for 40 months the server copies the archive
    /// into a worktable: 77,077 pages against 849 (SQL 2025).
    /// </remarks>
    private async Task<List<ResultRow>> ArchivedResultsAsync(List<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
    {
        var asked = JsonSerializer.Serialize(months.Select(m => m.PeriodKey).Distinct());
        var archived = (await db.Database.SqlQuery<int>($"""
                SELECT m.PeriodKey AS Value
                  FROM OPENJSON({asked}) AS a
                 INNER LOOP JOIN arc.CalcSnapshotPeriod AS m WITH (FORCESEEK (PK_arc_CalcSnapshotPeriod (PeriodKey))) ON m.PeriodKey = CAST(a.[value] AS int)
                """)
            .ToListAsync(ct).ConfigureAwait(false)).ToHashSet();
        var found = new List<ResultRow>();
        foreach (var document in months.Where(m => archived.Contains(m.PeriodKey)).GroupBy(m => m.DocumentId, m => m.PeriodKey))
        {
            var periods = document.Distinct().Order().ToList();
            var runs = await ArchivedCalculationSnapshotStore.SnapshotRunsAsync(db, document.Key, periods, ct).ConfigureAwait(false);
            var effective = periods
                .SelectMany(p => CurrentRunSelection.Effective([.. runs.Where(r => r.PeriodKey == p)], document.Key, p))
                .Select(r => r.Id).Distinct().ToList();
            if (effective.Count == 0)
            {
                continue;
            }

            var sql = $"""
                SELECT DISTINCT x.DocumentId, x.PeriodKey, x.TableInstanceId AS InstanceId, x.SourceRowKey AS RowKey, x.MethodologyVersionId
                  FROM arc.CalculationResult AS x
                 WHERE x.PeriodKey IN ({List(periods)}) AND x.DocumentId = @document AND x.CalculationRunId IN ({List(effective)})
                   AND x.TableInstanceId IS NOT NULL AND x.SourceRowKey IS NOT NULL
                """;
            found.AddRange(await db.Database.SqlQueryRaw<ResultRow>(sql, new SqlParameter("@document", document.Key))
                .ToListAsync(ct).ConfigureAwait(false));
        }

        return found;

        static string List<T>(IEnumerable<T> values)
            where T : IFormattable
            => string.Join(',', values.Select(v => v.ToString(null, CultureInfo.InvariantCulture)));
    }

    /// <summary>The rows with a current result in the asked months, live and archived.</summary>
    internal async Task<IReadOnlyList<ResultRow>> CurrentResultsAsync(List<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
    {
        var asked = JsonSerializer.Serialize(months.Select(m => new { d = m.DocumentId, p = m.PeriodKey }));

        // The effective runs of a month (CurrentRunSelection.Effective): its own current run, else the one of the whole project. The numbers
        // of a run are in its own month, so only runs of the asked month are looked for, each by the whole key of its index.
        var found = await db.Database.SqlQuery<ResultRow>($"""
                SELECT DISTINCT a.D AS DocumentId, a.P AS PeriodKey, x.TableInstanceId AS InstanceId, x.SourceRowKey AS RowKey, x.MethodologyVersionId
                  FROM OPENJSON({asked}) WITH (D bigint '$.d', P int '$.p') AS a
                 INNER LOOP JOIN doc.Document AS d WITH (FORCESEEK (PK_Document (Id))) ON d.Id = a.D
                 CROSS APPLY (SELECT own.Id
                                FROM calc.CalculationRun AS own WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE own.Status = N'Current' AND own.ProjectId = d.ProjectId AND own.PeriodKey = a.P AND own.DocumentId = a.D
                              UNION ALL
                              SELECT whole.Id
                                FROM calc.CalculationRun AS whole WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                               WHERE whole.Status = N'Current' AND whole.ProjectId = d.ProjectId AND whole.PeriodKey = a.P AND whole.DocumentId IS NULL
                                 AND NOT EXISTS (SELECT 1
                                                   FROM calc.CalculationRun AS own
                                                        WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                                  WHERE own.Status = N'Current' AND own.ProjectId = d.ProjectId AND own.PeriodKey = a.P
                                                    AND own.DocumentId = a.D)) AS run
                 INNER LOOP JOIN calc.CalculationResult AS x
                       WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                       ON x.PeriodKey = a.P AND x.DocumentId = a.D AND x.CalculationRunId = run.Id
                 WHERE x.TableInstanceId IS NOT NULL AND x.SourceRowKey IS NOT NULL
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        return [.. found.Union(await ArchivedResultsAsync(months, ct).ConfigureAwait(false))];
    }

    /// <summary>
    /// Рядки документа за періоди, чий актуальний результат дала версія, що читає склад: тексти рядка (у річній розкладці —
    /// з усіх екземплярів року: статичні колонки живуть у місяці-якорі) і введені числа власного екземпляра.
    /// </summary>
    private async Task<List<ConsumerRow>> ConsumerRowsAsync(List<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
    {
        var found = await CurrentResultsAsync(months, ct).ConfigureAwait(false);
        if (found.Count == 0)
        {
            return [];
        }

        var instances = JsonSerializer.Serialize(found.Select(r => (r.PeriodKey, r.InstanceId, r.DocumentId)).Distinct().Select(i => new { p = i.PeriodKey, i = i.InstanceId, d = i.DocumentId }));
        var tables = await db.Database.SqlQuery<InstanceTable>($"""
                SELECT i.Id, i.TableDefId, i.SheetCopyId, t.Code,
                       CAST(CASE WHEN v.Layout = {(int)TemplateLayout.YearWithMonthColumns} AND p.PeriodKind = {(int)PeriodKind.Monthly} THEN 1 ELSE 0 END AS bit) AS YearLayout
                  FROM OPENJSON({instances}) WITH (P int '$.p', I bigint '$.i', D bigint '$.d') AS a
                 CROSS APPLY (SELECT live.Id, live.TableDefId, live.SheetCopyId, live.DocumentId
                                FROM doc.TableInstance AS live WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))
                               WHERE live.PeriodKey = a.P AND live.Id = a.I
                              UNION ALL
                              SELECT old.Id, old.TableDefId, old.SheetCopyId, old.DocumentId
                                FROM arc.TableInstance AS old WITH (FORCESEEK (IX_arc_TableInstance_Document (DocumentId)))
                               WHERE old.DocumentId = a.D AND old.PeriodKey = a.P AND old.Id = a.I
                                 AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS live WHERE live.PeriodKey = a.P AND live.Id = a.I)) AS i
                 INNER JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                 INNER JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                 INNER JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                 INNER JOIN doc.Document AS d ON d.Id = i.DocumentId
                 INNER JOIN doc.Project AS p ON p.Id = d.ProjectId
                """)
            .ToDictionaryAsync(i => i.Id, ct).ConfigureAwait(false);
        var reads = await ReadersAsync(
                [.. found.Select(r => r.MethodologyVersionId).Distinct()],
                [.. tables.Values.Select(t => t.TableDefId).Distinct()], ct)
            .ConfigureAwait(false);
        var wanted = found
            .Where(r => tables.TryGetValue(r.InstanceId, out var t) && reads.Contains((r.MethodologyVersionId, t.TableDefId)))
            .Select(r => (r.DocumentId, r.PeriodKey, r.InstanceId, r.RowKey))
            .Distinct()
            .OrderBy(r => r.PeriodKey).ThenBy(r => r.InstanceId).ThenBy(r => r.RowKey, StringComparer.Ordinal)
            .ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        // The cells of the wanted rows alone. In the year layout of a project of months the static columns live in the first month, so all months of the year are read.
        var rows = JsonSerializer.Serialize(wanted
            .GroupBy(w => (w.DocumentId, tables[w.InstanceId].TableDefId, Year: w.PeriodKey / 100))
            .Select(g => new
            {
                d = g.Key.DocumentId,
                t = g.Key.TableDefId,
                m = tables[g.First().InstanceId].YearLayout
                    ? Enumerable.Range((g.Key.Year * 100) + 1, 12).Union(g.Select(w => w.PeriodKey))
                    : g.Select(w => w.PeriodKey).Distinct(),
                r = g.Select(w => w.RowKey).Distinct(),
            }));
        var cells = await db.Database.SqlQuery<CellRow>($"""
                SELECT a.D AS DocumentId, i.PeriodKey, i.Id AS InstanceId, i.TableDefId, i.SheetCopyId, r.RowKey, c.ValueString,
                       CAST(c.ValueRegistryEntryId AS bigint) AS ValueRegistryEntryId, col.Code AS ColumnCode, CASE WHEN c.IsCalculated = 0 THEN c.ValueNumeric END AS Entered,
                       CASE WHEN col.IsMonthColumn = 1 THEN col.MonthNumber END AS Month
                  FROM OPENJSON({rows}) WITH (D bigint '$.d', T int '$.t', Months nvarchar(max) '$.m' AS JSON, RowKeys nvarchar(max) '$.r' AS JSON) AS a
                 CROSS APPLY OPENJSON(a.Months) AS m
                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId, TableDefId)))
                       ON i.PeriodKey = CAST(m.[value] AS int) AND i.DocumentId = a.D AND i.TableDefId = a.T
                 CROSS APPLY OPENJSON(a.RowKeys) AS k
                 INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                       ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = CAST(k.[value] AS nvarchar(100)) AND r.IsDeleted = 0
                 INNER LOOP JOIN doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                       ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                 INNER LOOP JOIN cfg.ColumnDef AS col ON col.Id = c.ColumnDefId
                 WHERE c.IsEmpty = 0
                   AND (c.ValueString IS NOT NULL OR c.ValueRegistryEntryId IS NOT NULL OR (c.ValueNumeric IS NOT NULL AND c.IsCalculated = 0))
                UNION ALL
                SELECT a.D, i.PeriodKey, i.Id, i.TableDefId, i.SheetCopyId, r.RowKey, c.ValueString, CAST(c.ValueRegistryEntryId AS bigint), col.Code,
                       CASE WHEN c.IsCalculated = 0 THEN c.ValueNumeric END, CASE WHEN col.IsMonthColumn = 1 THEN col.MonthNumber END
                  FROM OPENJSON({rows}) WITH (D bigint '$.d', T int '$.t', Months nvarchar(max) '$.m' AS JSON, RowKeys nvarchar(max) '$.r' AS JSON) AS a
                 CROSS APPLY OPENJSON(a.Months) AS m
                 INNER LOOP JOIN arc.TableInstance AS i WITH (FORCESEEK (IX_arc_TableInstance_Document (DocumentId, TableDefId, PeriodKey)))
                       ON i.PeriodKey = CAST(m.[value] AS int) AND i.DocumentId = a.D AND i.TableDefId = a.T
                 CROSS APPLY OPENJSON(a.RowKeys) AS k
                 INNER LOOP JOIN arc.TableRow AS r WITH (FORCESEEK (IX_arc_TableRow_Instance (PeriodKey, TableInstanceId, RowKey)))
                       ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.RowKey = CAST(k.[value] AS nvarchar(100)) AND r.IsDeleted = 0
                 INNER LOOP JOIN arc.CellValue AS c WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId)))
                       ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                 INNER LOOP JOIN cfg.ColumnDef AS col ON col.Id = c.ColumnDefId
                 WHERE c.IsEmpty = 0
                   AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS live WHERE live.PeriodKey = i.PeriodKey AND live.Id = i.Id)
                   AND (c.ValueString IS NOT NULL OR c.ValueRegistryEntryId IS NOT NULL OR (c.ValueNumeric IS NOT NULL AND c.IsCalculated = 0))
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        var names = await NamesAsync([.. cells.Select(c => c.ValueRegistryEntryId).OfType<long>().Distinct()], ct).ConfigureAwait(false);

        // ✎ silent-zero-2 AC-2: текст палива/потоку — лише з колонок, які читає скрипт версії (T9a: Stream/TypeOfStream), а не
        // з будь-якого тексту рядка (примітка «Fuel gas» не робить рядок споживачем порожнього потоку).
        var versionsByRow = found
            .GroupBy(r => (r.PeriodKey, r.InstanceId, r.RowKey))
            .ToDictionary(g => g.Key, g => g.Select(r => r.MethodologyVersionId).Distinct().ToList());
        var restricted = await RestrictedReadColumnsAsync([.. found.Select(r => r.MethodologyVersionId).Distinct()], ct).ConfigureAwait(false);

        var byRow = cells.ToLookup(c => (c.DocumentId, c.TableDefId, c.SheetCopyId, c.RowKey));
        return
        [
            .. wanted.Select(w =>
            {
                var table = tables[w.InstanceId];
                var own = byRow[(w.DocumentId, table.TableDefId, table.SheetCopyId, w.RowKey)]
                    .Where(c => c.PeriodKey / 100 == w.PeriodKey / 100)
                    .ToList();
                var textCells = own.Where(c => c.InstanceId == w.InstanceId || table.YearLayout).ToList();
                var readers = versionsByRow[(w.PeriodKey, w.InstanceId, w.RowKey)]
                    .Where(v => reads.Contains((v, table.TableDefId))).ToList();
                if (readers.Count > 0 && readers.TrueForAll(restricted.ContainsKey))
                {
                    var allowed = readers.SelectMany(v => restricted[v]).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    var narrowed = textCells.Where(c => allowed.Contains(c.ColumnCode)).ToList();
                    if (narrowed.Count > 0)
                    {
                        // Немає тексту в прочитаних колонках — як було (будь-який текст рядка): мовчати гірше, ніж зайве попередження.
                        textCells = narrowed;
                    }
                }

                return new ConsumerRow(
                    w.DocumentId, w.PeriodKey, w.InstanceId, table.TableDefId, table.Code, table.SheetCopyId, w.RowKey, readers,
                    [
                        .. textCells
                            .SelectMany(c => c.ValueRegistryEntryId is { } entry ? names[entry] : [c.ValueString])
                            .Distinct(),
                    ],
                    [
                        // ✎ silent-zero-2 AC-3: у річній розкладці явний 0 місячної колонки може лежати лише в екземплярі-якорі
                        // (перенесений документ) — число з усіх екземплярів року; місяць відсікає ListAsync (e.Month == місяць).
                        .. own.Where(c => (c.InstanceId == w.InstanceId || table.YearLayout) && c.Entered is not null
                                          && (!table.YearLayout || c.Month is not null))
                            .Select(c => ((int?)c.Month, c.Entered!.Value)),
                    ]);
            }),
        ];
    }

    /// <summary>
    /// Версії-скрипти з ЯВНИМ переліком прочитаних полів (не «усе» і не порожній): код версії → коди колонок. Решта (формули,
    /// «читає будь-що», перелік не записано) — без обмеження.
    /// </summary>
    private async Task<Dictionary<int, HashSet<string>>> RestrictedReadColumnsAsync(List<int> versionIds, CancellationToken ct)
    {
        var rows = await db.MethodologyReadFields.AsNoTracking()
            .Where(f => versionIds.Contains(f.MethodologyVersionId)
                        && db.MethodologyVersions.Any(v => v.Id == f.MethodologyVersionId && v.Engine == MethodologyEngine.Script))
            .Select(f => new { f.MethodologyVersionId, f.FieldCode })
            .ToListAsync(ct).ConfigureAwait(false);
        return rows
            .GroupBy(f => f.MethodologyVersionId)
            .Where(g => !g.Any(f => f.FieldCode == MethodologyReadField.AllFields)
                        && g.Any(f => f.FieldCode != MethodologyReadField.RecordedMarker))
            .ToDictionary(
                g => g.Key,
                g => g.Where(f => f.FieldCode != MethodologyReadField.RecordedMarker).Select(f => f.FieldCode)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Пари (версія методології, таблиця), де версія читає склад — прямо чи через колонку-міст таблиці.</summary>
    private async Task<HashSet<(int VersionId, int TableDefId)>> ReadersAsync(
        List<int> versionIds, List<int> tableDefIds, CancellationToken ct)
    {
        // ⚠ b25: тексти формул опублікованої версії незмінні — з кешу версій (мовний LIKE по формулах таблиць коштував 0,8 с
        // і 8,8 с CPU на панель проблем).
        var docValue = SourceDocumentForms.Name.ToUpperInvariant();
        var versions = await (
                from t in db.TableDefs.AsNoTracking()
                where tableDefIds.Contains(t.Id)
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                select s.TemplateVersionId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var cached = mentions ?? new FormulaMentionCache();
        var tables = tableDefIds.ToHashSet();
        var readers = (await cached.GetAsync(db, versions, docValue, ct).ConfigureAwait(false)).Values
            .SelectMany(v => v)
            .Where(f => tables.Contains(f.TableDefId))
            .ToList();
        var mentioned = readers.Select(f => f.ColumnDefId).OfType<int>().Distinct().ToList();
        var written = db.ColumnDefs.AsNoTracking().Where(c => mentioned.Contains(c.Id));

        // A formula of a row without a column writes into the columns of its row; what a source document gives may be a text too.
        var ofRows = readers.Where(f => f.ColumnDefId is null).Select(f => f.TableDefId).Distinct().ToList();
        if (ofRows.Count > 0)
        {
            written = written.Union(db.ColumnDefs.AsNoTracking().Where(c => ofRows.Contains(c.TableDefId) && !c.IsDeleted
                && c.DataType != CellDataType.Calculated && c.DataType != CellDataType.Lookup && c.DataType != CellDataType.Unit));
        }

        var bridgeColumns = await written
            .Select(c => new { c.Id, c.TableDefId, c.Code, Month = c.IsMonthColumn ? c.MonthNumber : null })
            .ToListAsync(ct).ConfigureAwait(false);

        // months-by-data: a version reads a month column by its code or by the name whose month it holds, and the links of the template
        // say which name that is (the rule of the calculation, MonthColumnNames).
        var monthTables = bridgeColumns.Where(c => c.Month is not null).Select(c => c.TableDefId).Distinct().ToList();
        var links = monthTables.Count == 0
            ? []
            : await (
                    from link in db.MonthInputAliases.AsNoTracking()
                    join column in db.ColumnDefs.AsNoTracking() on link.ColumnDefId equals column.Id
                    where monthTables.Contains(link.TableDefId) && !column.IsDeleted
                    select new { link.TableDefId, link.Alias, link.MonthNumber, link.ColumnDefId })
                .ToListAsync(ct).ConfigureAwait(false);
        var linksOf = links.ToLookup(l => l.TableDefId, l => new MonthLink(l.Alias, l.MonthNumber, l.ColumnDefId));
        var bridges = bridgeColumns
            .GroupBy(b => b.TableDefId)
            .ToDictionary(
                g => g.Key,
                g =>
                {
                    var names = new MonthColumnNames(linksOf[g.Key], monthCodes ?? MonthColumnCodes.Default);
                    return g.SelectMany(b => names.NamesOf(b.Id, b.Code, b.Month).Append(b.Code)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                });

        var direct = (await db.MethodologyVersions.AsNoTracking()
                .Where(v => versionIds.Contains(v.Id) && v.ScriptText != null
                            && EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), MethodologyRegistryEdges.BinaryCollation).Contains(docValue))
                .Select(v => v.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var scripts = (await db.MethodologyVersions.AsNoTracking()
                .Where(v => versionIds.Contains(v.Id) && v.Engine == MethodologyEngine.Script)
                .Select(v => v.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        var fields = (await db.MethodologyReadFields.AsNoTracking()
                .Where(f => versionIds.Contains(f.MethodologyVersionId))
                .Select(f => new { f.MethodologyVersionId, f.FieldCode })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(f => f.MethodologyVersionId, f => f.FieldCode);
        var formulas = (await db.MethodologyFormulas.AsNoTracking()
                .Where(f => versionIds.Contains(f.MethodologyVersionId))
                .Select(f => new { f.MethodologyVersionId, f.Expression, f.ArgumentsCsv })
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(f => f.MethodologyVersionId);

        // Версія-скрипт читає скрипт, інша — формули (формули скрипта лишаються в базі, але не рахуються).
        bool Reads(int versionId, HashSet<string> columns)
        {
            if (scripts.Contains(versionId))
            {
                // Перелік полів не записано чи «читає будь-що» — консервативно читач (як інші споживачі D-568).
                var own = fields[versionId].ToList();
                return own.Count == 0 || own.Contains(MethodologyReadField.AllFields) || own.Exists(columns.Contains);
            }

            return formulas[versionId]
                .SelectMany(f => (f.ArgumentsCsv ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .Any(a => a.StartsWith('@') && columns.Contains(a[1..]));
        }

        bool ReadsDirectly(int versionId)
            => scripts.Contains(versionId)
                ? direct.Contains(versionId)
                : formulas[versionId].Any(f => SourceDocumentForms.MayUse(f.Expression));

        return
        [
            .. versionIds.SelectMany(v => tableDefIds
                .Where(t => ReadsDirectly(v) || (bridges.TryGetValue(t, out var columns) && Reads(v, columns)))
                .Select(t => (v, t))),
        ];
    }

    /// <summary>
    /// The texts a Lookup cell can be known by: the entry's name as the pages show it (every language), its code, and its text
    /// values - whatever code the registry gives its name field (no fixed field code). So an entry without a value in that field
    /// (made after the field was retired) is still matched by its name or code.
    /// </summary>
    private async Task<ILookup<long, string?>> NamesAsync(List<long> entryIds, CancellationToken ct)
    {
        var entries = entryIds.Count == 0
            ? []
            : await db.RegistryEntries.AsNoTracking()
                .Where(e => entryIds.Contains(e.Id))
                .Select(e => new
                {
                    e.Id,
                    e.Code,
                    e.DisplayL10n,
                    Values = db.RegistryValues.Where(v => v.RegistryEntryId == e.Id && v.ValueString != null)
                        .Select(v => v.ValueString).ToList(),
                })
                .ToListAsync(ct).ConfigureAwait(false);

        return entries
            .SelectMany(
                e => e.DisplayL10n.Values.Values.Append(e.Code).Concat(e.Values),
                (e, text) => (e.Id, Text: (string?)text))
            .ToLookup(x => x.Id, x => x.Text);
    }

    /// <summary>
    /// ✎ no-hardcode PR5: відображення «текст → таблиця джерела» з AST читачів рядків — скриптів і формул версій методологій та
    /// формул шаблону таблиць рядків (<see cref="SourceTableMappings"/>); довідник R — його записи: ключ → поле F.
    /// </summary>
    private async Task<Mappings> MappingsAsync(List<int> versionIds, List<int> tableDefIds, CancellationToken ct)
    {
        var docValue = SourceDocumentForms.Name.ToUpperInvariant();
        var byVersion = new Dictionary<int, SourceTableMapping>();
        var scripts = await db.MethodologyVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id) && v.Engine == MethodologyEngine.Script && v.ScriptText != null
                        && EF.Functions.Collate(EcrDbContext.SqlUpper(v.ScriptText), MethodologyRegistryEdges.BinaryCollation).Contains(docValue))
            .Select(v => new { v.Id, v.ScriptText, v.NumericMode, v.Level, v.MethodologyId })
            .ToListAsync(ct).ConfigureAwait(false);
        var methodologyIds = scripts.Select(v => v.MethodologyId).Distinct().ToList();
        var libraries = (await db.Methodologies.AsNoTracking()
                .Where(m => methodologyIds.Contains(m.Id) && m.Kind == MethodologyKind.Library)
                .Select(m => m.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        foreach (var v in scripts)
        {
            byVersion[v.Id] = SourceTableMappings.Of(Ecr.Scripting.ScriptCompiler.Compile(
                    v.ScriptText!,
                    new Ecr.Scripting.ScriptCompileOptions(v.NumericMode, libraries.Contains(v.MethodologyId), IsModuleLevel: v.Level == CalculationLevel.Module))
                .Script?.SourceCalls ?? []);
        }

        var formulas = await db.MethodologyFormulas.AsNoTracking()
            .Where(f => versionIds.Contains(f.MethodologyVersionId) && f.Expression.Contains(SourceDocumentForms.Name)
                        && db.MethodologyVersions.Any(v => v.Id == f.MethodologyVersionId && v.Engine != MethodologyEngine.Script))
            .Select(f => new { f.MethodologyVersionId, f.Expression })
            .ToListAsync(ct).ConfigureAwait(false);
        foreach (var group in formulas.GroupBy(f => f.MethodologyVersionId))
        {
            byVersion[group.Key] = SourceTableMappings.Of(
                group.Select(f => Parser.Parse(f.Expression, ExpressionDialect.Methodology).Expression?.Root));
        }

        var templateVersions = await (
                from t in db.TableDefs.AsNoTracking()
                where tableDefIds.Contains(t.Id)
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                select s.TemplateVersionId)
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var tables = tableDefIds.ToHashSet();
        var byTable = (await (mentions ?? new FormulaMentionCache()).GetAsync(db, templateVersions, docValue, ct).ConfigureAwait(false)).Values
            .SelectMany(v => v)
            .Where(f => tables.Contains(f.TableDefId))
            .GroupBy(f => f.TableDefId)
            .ToDictionary(g => g.Key, g => SourceTableMappings.Of(g.Select(f => Parser.Parse(f.Expression, f.Dialect).Expression?.Root)));

        var codes = byVersion.Values.Concat(byTable.Values).SelectMany(m => m.Registries).Select(r => r.Registry)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var values = codes.Count == 0
            ? []
            : await (
                    from d in db.RegistryDefs.AsNoTracking()
                    where codes.Contains(d.Code)
                    join e in db.RegistryEntries.AsNoTracking() on d.Id equals e.RegistryDefId
                    where !e.IsDeleted && e.IsActive
                    join v in db.RegistryValues.AsNoTracking() on e.Id equals v.RegistryEntryId
                    where v.ValueString != null
                    join f in db.RegistryFieldDefs.AsNoTracking() on v.RegistryFieldDefId equals f.Id
                    select new { Registry = d.Code, EntryId = e.Id, Field = f.Code, f.IsKey, v.ValueString })
                .ToListAsync(ct).ConfigureAwait(false);

        return new Mappings(byVersion, byTable, [.. values.Select(v => new RegistryText(v.Registry, v.EntryId, v.Field, v.IsKey, v.ValueString!))]);
    }

    /// <summary>Документ-джерело кожного місяця — той, який обрав завантажувач (найбільший id за рік).</summary>
    private async Task<List<(long DocumentId, SourceEmptyMonthRow Row)>> WithSourceAsync(
        List<(EmptyMonth Month, List<SourceEmptyMonthConsumerRow> Rows, string Kind)> found, CancellationToken ct)
    {
        var chosen = new Dictionary<(int SourceTemplateId, int? ProjectId, int Year), long?>();
        var store = new DocumentSourceStore(db, graph);
        foreach (var (month, _, _) in found)
        {
            var key = (month.Binding.Id, month.Binding.SourceProjectId, month.Year);
            if (!chosen.ContainsKey(key))
            {
                var tableIds = await SourceLinks.TableIdsAsync(db, month.Binding.Link.SourceTemplateId, ct).ConfigureAwait(false);
                chosen[key] = (await store.ChosenSourceDocumentAsync(tableIds, month.Year, ct, month.Binding.SourceProjectId).ConfigureAwait(false))?.DocumentId;
            }
        }

        var ids = chosen.Values.OfType<long>().Distinct().ToList();
        var facts = await (
                from d in db.Documents.AsNoTracking()
                where ids.Contains(d.Id)
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new { d.Id, p.Code, d.BusinessKey, p.PeriodKind })
            .ToDictionaryAsync(d => d.Id, ct).ConfigureAwait(false);

        return
        [
            .. found
                .Select(f => (f.Month, f.Rows, f.Kind, Source: chosen[(f.Month.Binding.Id, f.Month.Binding.SourceProjectId, f.Month.Year)]))
                .Where(f => f.Source is { } id && facts.ContainsKey(id))
                .Select(f => (f.Month.DocumentId, new SourceEmptyMonthRow(
                    f.Month.PeriodKey, f.Month.Month, (f.Month.Year * 100) + f.Month.Month, f.Source!.Value,
                    facts[f.Source.Value].Code, facts[f.Source.Value].BusinessKey, f.Rows, f.Kind)
                {
                    SourcePeriodKind = facts[f.Source.Value].PeriodKind,
                })),
        ];
    }

    private sealed record EmptyMonth(long DocumentId, int PeriodKey, int Year, int Month, ConsumerBinding Binding, IReadOnlyList<string> Streams);

    /// <summary>A row with a result of a methodology version.</summary>
    internal sealed record ResultRow(long DocumentId, int PeriodKey, long InstanceId, string RowKey, int MethodologyVersionId);

    /// <summary>The table of an instance.</summary>
    private sealed record InstanceTable(long Id, int TableDefId, long? SheetCopyId, string Code, bool YearLayout);

    /// <summary>A text or an entered number of a row.</summary>
    private sealed record CellRow(
        long DocumentId, int PeriodKey, long InstanceId, int TableDefId, long? SheetCopyId, string RowKey, string? ValueString,
        long? ValueRegistryEntryId, string ColumnCode, decimal? Entered, byte? Month);

    /// <summary>A text value of an entry of a registry the readers look a table up in.</summary>
    private sealed record RegistryText(string Registry, long EntryId, string Field, bool IsKey, string Value);

    private sealed record ConsumerRow(
        long DocumentId, int PeriodKey, long TableInstanceId, int TableDefId, string TableCode, long? SheetCopyId, string RowKey, IReadOnlyList<int> Readers,
        IReadOnlyList<string?> Texts, IReadOnlyList<(int? Month, decimal Value)> Entered);

    /// <summary>What the texts of the readers say, for any number of documents.</summary>
    private sealed record Mappings(
        Dictionary<int, SourceTableMapping> Versions, Dictionary<int, SourceTableMapping> Tables, IReadOnlyList<RegistryText> RegistryTexts)
    {
        /// <summary>What the readers of one document say.</summary>
        public Mapping Of(HashSet<int> versionIds, HashSet<int> tableDefIds)
        {
            var registryTexts = RegistryTexts;
            var byVersion = Versions.Where(v => versionIds.Contains(v.Key)).ToList();
            var byTable = Tables.Where(t => tableDefIds.Contains(t.Key)).ToList();
            var all = byVersion.OrderBy(v => v.Key).Select(v => v.Value).Concat(byTable.OrderBy(t => t.Key).Select(t => t.Value)).ToList();
            var registries = all.SelectMany(m => m.Registries)
                .DistinctBy(r => (r.Registry.ToUpperInvariant(), r.Field.ToUpperInvariant()))
                .ToList();

            // Текст = значення єдиного ключового поля запису (REGFIND шукає за ключем); складений ключ — неоднозначно.
            var registered = new List<KeyValuePair<string, string>>();
            var unkeyed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var registry in registries)
            {
                var own = registryTexts.Where(v => string.Equals(v.Registry, registry.Registry, StringComparison.OrdinalIgnoreCase)).ToList();
                if (own.Where(v => v.IsKey).Select(v => v.Field).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
                {
                    unkeyed.Add(registry.Registry);
                    continue;
                }

                registered.AddRange(
                    from entry in own.GroupBy(v => v.EntryId).OrderBy(g => g.Key)
                    from key in entry.Where(v => v.IsKey)
                    from table in entry.Where(v => string.Equals(v.Field, registry.Field, StringComparison.OrdinalIgnoreCase))
                    select KeyValuePair.Create(key.Value, table.Value));
            }

            bool Ambiguous(SourceTableMapping m) => m.Ambiguous || m.Registries.Any(r => unkeyed.Contains(r.Registry));
            return new Mapping(
                registered,
                [.. all.SelectMany(m => m.Pairs)],
                [.. byVersion.Where(v => Ambiguous(v.Value)).Select(v => v.Key)],
                [.. byTable.Where(t => Ambiguous(t.Value)).Select(t => t.Key)]);
        }
    }

    /// <summary>Відображення з AST: записи довідників, пари умов, версії й таблиці з неоднозначною умовою.</summary>
    private sealed record Mapping(
        IReadOnlyList<KeyValuePair<string, string>> Registered,
        IReadOnlyList<KeyValuePair<string, string>> Pairs,
        HashSet<int> AmbiguousVersions,
        HashSet<int> AmbiguousTables)
    {
        public bool IsAmbiguous(ConsumerRow row)
            => AmbiguousTables.Contains(row.TableDefId) || row.Readers.Any(AmbiguousVersions.Contains);
    }

    /// <summary>Завантажувач довідників, якого читання складу не кличе.</summary>
    private sealed class NoRegistries : IRegistrySnapshotLoader
    {
        public static readonly NoRegistries Instance = new();

        public Task<IRegistrySnapshot> LoadAsync(
            IReadOnlyCollection<int> registryDefIds, DateOnly businessDate, DateTime? registryAsOfUtc, CancellationToken ct)
            => throw new NotSupportedException();

        public Task<IRegistrySnapshotSource> LoadSourceAsync(
            IReadOnlyCollection<int> registryDefIds, DateTime? registryAsOfUtc, CancellationToken ct)
            => throw new NotSupportedException();
    }
}
