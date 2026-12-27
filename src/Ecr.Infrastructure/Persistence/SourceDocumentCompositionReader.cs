using Ecr.Application.Ports;
using Ecr.Application.Registries;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Склад газу документів шаблону-джерела (HSE400): комірки вводу — з <c>doc.CellValue</c>, розрахункові рядки
/// <c>F_&lt;X&gt;</c> — з актуального прогону (<see cref="ICalculationResultStore.ReadCurrentAsync"/>).
/// </summary>
/// <remarks>
/// ✎ P4: доти — завантажувач знімка довідників, що підміняв рядки <c>LAND_HSE400_COMPOSITION</c>; шар підміни знято, читання
/// те саме. Кілька документів шаблону за рік — документ із найбільшим ідентифікатором у межах проєкту.
///
/// ✎ PERF-11 (аудит 21.11): склад документів (читання комірок усіх періодів + результати актуальних прогонів) не
/// перечитується кожним прогоном doc×місяць Land. <c>cache</c> (один на процес; <c>null</c> — без кешу) тримає
/// останній підрахований склад під ВІДБИТКОМ УСЬОГО, від чого він залежить (<see cref="SourceDocumentCompositionCache"/>): обрані
/// екземпляри, версії їхніх рядків (<c>doc.TableRow.RowVersion</c> піднімає кожен запис комірки), опис рядків і колонок,
/// актуальні прогони документів (звідси розрахункові <c>F_&lt;X&gt;</c>) і затверджені місяці. Відбиток рахується на КОЖНОМУ
/// виклику дешевими запитами (без читання комірок), тож правка джерела дає інший відбиток і склад читається наново —
/// застарілого значення кеш не віддає за побудовою.
///
/// perf-recalc-source-scan: a job that writes none of the source documents reads the instance list, the stamp and the composition
/// once (<see cref="CalculationJobCache"/>); a change of the source during such a job is used by the next one, and the state
/// recorded at the start (<c>SourceStateJson</c>) shows the months as out of date. Approved months are read on every call.
///
/// Стан-ворота <see cref="DocumentSourceState.ApprovedOnly"/> лишає з документа лише затверджені місяці (A2, варіант (a):
/// місяць без затвердження — без рядків). За <see cref="DocumentSourceState.Any"/> запиту станів немає.
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="results">Актуальні результати розрахунку.</param>
/// <param name="templateCode">Код шаблону-джерела.</param>
/// <param name="cache">Кеш складу (один на процес); <c>null</c> — без кешу.</param>
/// <param name="logger">Журнал.</param>
public sealed class SourceDocumentCompositionReader(
    EcrDbContext db,
    ICalculationResultStore results,
    string templateCode,
    SourceDocumentCompositionCache? cache = null,
    ILogger<SourceDocumentCompositionReader>? logger = null)
{
    /// <summary>Склад із документів HSE400 (через кеш, якщо він заданий).</summary>
    /// <param name="approvedOnly">Стан-ворота зв'язки: лише затверджені місяці.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="projectId">
    /// ✎ hse400-direct-ref P1 (P-1130-HSE400-PROJ, AC-10): лише документи ЦЬОГО проєкту — фільтр ДО вибору документа року
    /// (<see cref="SourceDocumentReader"/>); <c>null</c> — усі проєкти (знімок довідника до P4).
    /// </param>
    /// <param name="yearRange">Only the source documents of these years, both ends included; <c>null</c> - all years.</param>
    internal async Task<(IReadOnlyList<SourceDocumentCompositionRow> Rows, IReadOnlyCollection<int> Years)> ReadDocumentsAsync(
        bool approvedOnly, CancellationToken ct, int? projectId = null, (int From, int To)? yearRange = null)
    {
        var composition = await ReadCompositionAsync(approvedOnly, ct, projectId, yearRange).ConfigureAwait(false);
        return (composition.Rows, composition.Years);
    }

    /// <summary>Те саме читання разом із місяцями потоків без складу (✎ land-gas-silent-zero); рядки складу ті самі.</summary>
    /// <param name="approvedOnly">Стан-ворота зв'язки: лише затверджені місяці.</param>
    /// <param name="ct">Скасування.</param>
    /// <param name="projectId">Проєкт документа-джерела; <c>null</c> - усі.</param>
    /// <param name="yearRange">
    /// perf-issues-year-panel-1s: only the source documents of these years, both ends included (the Issues panel, a recalculation: the year of
    /// its month); <c>null</c> - all years. Part of the cache scope: different ranges do not push each other out.
    /// </param>
    internal async Task<SourceDocumentComposition> ReadCompositionAsync(
        bool approvedOnly, CancellationToken ct, int? projectId = null, (int From, int To)? yearRange = null)
    {
        var scope = CacheScope(projectId) + (yearRange is { } range ? $"|y{range.From}-{range.To}" : string.Empty);

        // ✎ no-hardcode PR4: таблиці джерела — ті, що DOCVALUE може читати (SourceLinks.ReadableTableIds: місяці в колонках), а не
        // список кодів потоків; потік = код таблиці.
        // ✎ debts-1216-perf: опис шаблону (таблиці, місячні колонки, рядки, формули/прив'язки) у межах ОДНІЄЇ задачі перерахунку
        // не змінюється, а склад читається на кожну прив'язку × місяць (річний HSE400 — 12–14 разів) — раз на задачу (PerJobAsync).
        // perf-issues-year-panel-1s: from the source template down by seeks (TemplateVersion, SheetDef, TableDef, ColumnDef). As an EF query
        // over SourceLinks.ReadableTableIds it scanned the tables and month columns of every template. The rule is the same one
        // (a table with a month column); a test compares the two.
        var allTables = await PerJobAsync($"source-composition:tables:{templateCode}", () => db.Database.SqlQuery<SourceTable>($"""
                SELECT t.Id AS TemplateId, d.Id, d.Code, v.Layout, d.ZeroInputMonthGivesZeroResults
                  FROM cfg.Template AS t
                 INNER LOOP JOIN cfg.TemplateVersion AS v WITH (FORCESEEK) ON v.TemplateId = t.Id
                 INNER LOOP JOIN cfg.SheetDef AS s WITH (FORCESEEK) ON s.TemplateVersionId = v.Id
                 INNER LOOP JOIN cfg.TableDef AS d WITH (FORCESEEK) ON d.SheetDefId = s.Id
                 WHERE t.Code = {templateCode} AND s.IsDeleted = 0 AND d.IsDeleted = 0
                   AND EXISTS (SELECT 1 FROM cfg.ColumnDef AS c WITH (FORCESEEK)
                                WHERE c.TableDefId = d.Id AND c.IsDeleted = 0 AND c.IsMonthColumn = 1 AND c.MonthNumber IS NOT NULL)
                """).ToListAsync(ct), ct).ConfigureAwait(false);

        var streamByTable = new Dictionary<int, string>();
        var yearLayoutTables = new HashSet<int>();

        // integ-source-doc-reader-generic: tables whose all-zero input month gives zero results (TableDef data, not a rule for
        // every source template).
        var zeroMonthTables = new HashSet<int>();
        foreach (var table in allTables)
        {
            streamByTable[table.Id] = table.Code;
            if (table.ZeroInputMonthGivesZeroResults)
            {
                zeroMonthTables.Add(table.Id);
            }

            if (table.Layout == (byte)TemplateLayout.YearWithMonthColumns)
            {
                yearLayoutTables.Add(table.Id);
            }
        }

        if (streamByTable.Count == 0)
        {
            if (logger is not null)
            {
                LogNoReadableTable(logger, templateCode, null);
            }

            return new SourceDocumentComposition([], [], []);
        }

        var tableIds = streamByTable.Keys.ToList();

        // ⛔ Документ проєкту золотих тестів (Project.ExcludeFromSources, no-hardcode-templates PR6) — синтетичний ввід: без цього
        // виключення «найбільший Id за рік» узяв би його, щойно робочий документ створено раніше за золотий.
        // A month that lies in the archive has no live instance: its tables are taken from there, so the choice of the year's document and its
        // numbers stay what they were before the year was moved.
        async Task<List<SourceInstance>> InstancesAsync()
        {
            var live = await LiveInstancesAsync().ConfigureAwait(false);
            var archived = await ArchivedSourceDocuments.InstancesAsync(db, tableIds, projectId, yearRange, ct).ConfigureAwait(false);
            if (archived.Count == 0)
            {
                return live;
            }

            // Of a year that is being given back, a part may be live already: until the end its months are the archive's.
            var archivedMonths = archived.Select(a => (a.DocumentId, a.PeriodKey)).ToHashSet();
            return
            [
                .. live.Where(i => !archivedMonths.Contains((i.DocumentId, i.PeriodKeyValue))),
                .. archived
                    .Select(a => new SourceInstance(a.Id, a.DocumentId, a.TableDefId, a.PeriodKey, a.Monthly, a)),
            ];
        }

        Task<List<SourceInstance>> LiveInstancesAsync() => yearRange is { } wanted ? InstancesOfYearsAsync(wanted) : (
                from i in db.TableInstances.AsNoTracking()
                where tableIds.Contains(i.TableDefId) && i.SheetCopyId == null
                join doc in db.Documents.AsNoTracking() on i.DocumentId equals doc.Id
                join project in db.Projects.AsNoTracking() on doc.ProjectId equals project.Id
                where !project.ExcludeFromSources
                where projectId == null || doc.ProjectId == projectId
                select new SourceInstance(i.Id, i.DocumentId, i.TableDefId, i.PeriodKeyValue, project.PeriodKind == PeriodKind.Monthly, null))
            .ToListAsync(ct);

        // The same list for a range of years, by key (PeriodKey, DocumentId), for the documents of the source template
        // (IX_Document_Template): a document gets its template when it is created and keeps it. No template named (the main template of
        // the project) - the document is asked too. The periods are those of the instances, not of the project calendar: nothing in the
        // schema ties the two. Months 1-12 are seeks; the second branch finds any other key of the years (normally none). The hints
        // keep the order: otherwise every document of the project is read.
        async Task<List<SourceInstance>> InstancesOfYearsAsync((int From, int To) years)
        {
            var templateId = allTables[0].TemplateId;
            var all = Enumerable.Range(years.From, years.To - years.From + 1).ToList();
            var months = System.Text.Json.JsonSerializer.Serialize(all.SelectMany(y => Enumerable.Range(1, 12).Select(m => (y * 100) + m)));
            var gaps = System.Text.Json.JsonSerializer.Serialize(
                all.SelectMany(y => new[] { new[] { y * 100, y * 100 }, new[] { (y * 100) + 13, (y * 100) + 99 } }));

            // The index of the templates does not hold the project: for one project each document of the template in the others would be looked up.
            var ofDocuments = projectId is null ? "INDEX (IX_Document_Template), FORCESEEK" : "FORCESEEK (UQ_Document (ProjectId))";
            var ofProject = projectId is null ? string.Empty : "AND d.ProjectId = {4}";
            var read = await db.Database.SqlQuery<LiveInstance>(System.Runtime.CompilerServices.FormattableStringFactory.Create($$"""
                    WITH src AS (SELECT d.Id, CAST(CASE WHEN p.PeriodKind = {0} THEN 1 ELSE 0 END AS bit) AS Monthly
                                   FROM doc.Document AS d WITH ({{ofDocuments}})
                                  INNER LOOP JOIN doc.Project AS p ON p.Id = d.ProjectId
                                  WHERE (d.TemplateId = {1} OR d.TemplateId IS NULL)
                                    {{ofProject}} AND p.ExcludeFromSources = 0)
                    SELECT i.Id, i.DocumentId, i.TableDefId, i.PeriodKey AS PeriodKeyValue, src.Monthly
                      FROM src
                     CROSS JOIN OPENJSON({2}) WITH (PeriodKey int '$') AS k
                     INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                           ON i.PeriodKey = k.PeriodKey AND i.DocumentId = src.Id
                     WHERE i.SheetCopyId IS NULL
                    UNION ALL
                    SELECT i.Id, i.DocumentId, i.TableDefId, i.PeriodKey, src.Monthly
                      FROM src
                     CROSS JOIN OPENJSON({3}) WITH (Lo int '$[0]', Hi int '$[1]') AS g
                     INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey)))
                           ON i.PeriodKey >= g.Lo AND i.PeriodKey <= g.Hi AND i.DocumentId = src.Id
                     WHERE i.SheetCopyId IS NULL
                    """, (byte)PeriodKind.Monthly, templateId, months, gaps, projectId)).ToListAsync(ct).ConfigureAwait(false);
            return [.. read.Where(i => streamByTable.ContainsKey(i.TableDefId))
                .Select(i => new SourceInstance(i.Id, i.DocumentId, i.TableDefId, i.PeriodKeyValue, i.Monthly, null))];
        }

        // perf-recalc-source-scan, part 2: this list is a scan of doc.TableInstance; a job that writes NONE of the listed documents reads
        // it once (25 times per month before), by the same rule as the row stamp below. All documents are checked, not only the
        // chosen ones: an older document of the source template may become the chosen one of another year by the job's own write.
        // No documents at all - nothing shows whose they would be, so the list is read again. A foreign change (a new or excluded
        // document) is seen by the next job or after ForgetForeignData: the source state recorded at the start names the document.
        var job = CalculationJobCache.Current;
        List<SourceInstance> instances;
        var foreign = false;
        if (job is null)
        {
            instances = await InstancesAsync().ConfigureAwait(false);
        }
        else
        {
            var readNow = false;
            instances = await job.GetOrAddAsync(
                $"{scope}|source-composition:instances:g{job.ForeignGeneration}",
                () =>
                {
                    readNow = true;
                    return InstancesAsync();
                },
                ct).ConfigureAwait(false);
            foreign = instances.Count > 0 && !instances.Exists(i => job.MayWrite(i.DocumentId))
                && (yearRange is null || !await IsSourceDocumentAsync(job.WritesDocument!.Value).ConfigureAwait(false));
            if (!foreign && !readNow)
            {
                instances = await InstancesAsync().ConfigureAwait(false);
            }
        }

        // The list of some years does not show a source document of the job that has only other years so far, though the job may write it into these.
        Task<bool> IsSourceDocumentAsync(long documentId) => PerJobAsync($"source-composition:own:{documentId}", async () =>
        {
            var own = await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => new { d.TemplateId })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            return own is not null
                && (own.TemplateId is { } template
                    ? template == allTables[0].TemplateId
                    : await db.TableInstances.AsNoTracking()
                        .AnyAsync(i => i.DocumentId == documentId && i.SheetCopyId == null && tableIds.Contains(i.TableDefId), ct).ConfigureAwait(false));
        }, ct);

        if (instances.Count == 0)
        {
            return new SourceDocumentComposition([], [], []);
        }

        var documentByYear = instances
            .GroupBy(i => i.PeriodKeyValue / 100)
            .ToDictionary(g => g.Key, g => g.Max(i => i.DocumentId));
        var chosen = instances.Where(i => documentByYear[i.PeriodKeyValue / 100] == i.DocumentId).ToList();
        var archivedTables = chosen.Where(i => i.Archived is not null).Select(i => i.Archived!).ToList();
        var instanceIds = chosen.Where(i => i.Archived is null).Select(i => i.Id).ToList();
        var periodKeys = chosen.Where(i => i.Archived is null).Select(i => i.PeriodKeyValue).Distinct().ToList();
        var chosenTableIds = chosen.Select(i => i.TableDefId).Distinct().ToList();

        var tablesKey = string.Join(',', chosenTableIds.Order());
        var monthColumns = await PerJobAsync($"source-composition:months:{tablesKey}", () => db.ColumnDefs.AsNoTracking()
            .Where(c => chosenTableIds.Contains(c.TableDefId) && c.IsMonthColumn && !c.IsDeleted && c.MonthNumber != null)
            .Select(c => new { c.Id, c.TableDefId, c.Code, Month = c.MonthNumber!.Value })
            .ToListAsync(ct), ct).ConfigureAwait(false);
        var monthByColumn = monthColumns.ToDictionary(c => c.Id, c => (int)c.Month);
        var monthByCode = monthColumns
            .GroupBy(c => c.TableDefId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(c => c.Code, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(x => x.Key, x => (int)x.First().Month, StringComparer.OrdinalIgnoreCase));
        var monthColumnIds = monthByColumn.Keys.ToList();

        var rowDefs = await PerJobAsync($"source-composition:rows:{tablesKey}", () => db.RowDefs.AsNoTracking()
            .Where(r => chosenTableIds.Contains(r.TableDefId) && !r.IsDeleted)
            .Select(r => new { r.TableDefId, r.RowKeyValue, r.Ordinal, r.ExportName, r.ExportAliasesJson, r.CalculationRole })
            .ToListAsync(ct), ct).ConfigureAwait(false);

        // ✎ no-hardcode PR11: розрахункові рядки — роль рядка в даних шаблону (RowDef.CalculationRole), не префікс і не IsReadOnly.
        var calculatedKeys = rowDefs
            .Where(r => r.CalculationRole != Domain.Enums.RowCalculationRole.None)
            .GroupBy(r => r.TableDefId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.RowKeyValue).ToHashSet(StringComparer.OrdinalIgnoreCase));
        bool IsCalculated(int tableDefId, string rowKey)
            => calculatedKeys.TryGetValue(tableDefId, out var keys) && keys.Contains(rowKey);
        var ordinals = rowDefs
            .GroupBy(r => r.TableDefId)
            .ToDictionary(
                g => g.Key,
                g => g.GroupBy(r => r.RowKeyValue, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(x => x.Key, x => x.Min(r => r.Ordinal), StringComparer.OrdinalIgnoreCase));

        // B80 A2: за ApprovedOnly — один запит станів погодження обраних документів; місяць без затвердження
        // (ніколи або після Reopen) не дає ні вводу, ні F_, ні нульового паритету. За Any запиту немає.
        // ✎ PERF-11: рахується ДО читання комірок — затверджені місяці входять у відбиток кешу.
        var approved = approvedOnly
            ? await DocumentSourceGate.ApprovedMonthsAsync(
                db, [.. chosen.Select(i => i.DocumentId)], chosenTableIds, ct).ConfigureAwait(false)
            : null;

        // ✎ PERF-11: актуальні прогони обраних документів — звідси розрахункові F_<X>; той самий вибір, що в
        // `ICalculationResultStore.ReadCurrentAsync` (`CurrentRunSelection`). Новий актуальний прогін = інша множина Id.
        // The months whose calculated numbers the archive holds are not among them: there the live results are deleted.
        var documentPeriods = chosen.Where(i => i.Archived is not { HasSnapshot: true })
            .Select(i => (i.DocumentId, i.PeriodKeyValue)).Distinct().ToList();
        string? fingerprint = null;

        // ⛔ M2 (рев'ю PERF-11): комірки, які пишуть шляхи БЕЗ піднімання версії рядка — перерахунок формул документа
        // (`TouchedRowIds: []`, D14-07) і прив'язка до дозволів, — відбитком рядків не видно. Тому там, де таблиці складу
        // мають формулу чи прив'язку до дозволу, кеш НЕ вмикається зовсім (читання, як до PERF-11). На справжній HSE400
        // їх немає (вхід + розрахункові F_ з прогонів), тож кеш працює; поява формули вимикає його без ручних дій.
        // Комірковий агрегат замість застороги не взято: на Land він коштує стільки ж, скільки саме читання (0,84 с CPU).
        // Months in the archive need no row stamp and have no such writers: the last completed move or return stands for their numbers.
        var cacheable = cache is not null
            && (instanceIds.Count == 0 || !await PerJobAsync($"source-composition:unstamped-writers:{tablesKey}", async () =>
                await db.FormulaDefs.AsNoTracking()
                    .AnyAsync(f => chosenTableIds.Contains(f.TableDefId) && !f.IsDeleted, ct).ConfigureAwait(false)
                || await db.PermitSheetBindings.AsNoTracking()
                    .AnyAsync(b => chosenTableIds.Contains(b.SheetTableDefId), ct).ConfigureAwait(false), ct).ConfigureAwait(false));
        if (cacheable)
        {
            // Штамп рядків обраних екземплярів: кількість, найбільший RowVersion І СУМА версій. ⛔ H1 (рев'ю): версію
            // видає UPDATE на початку транзакції запису, а комітяться транзакції в іншому порядку (RCSI): T1 узяла 100 і
            // ще не закомітила, T2 узяла 101 і закомітила — кількість і максимум після коміту T1 ті самі. Сума ж
            // (порядок-незалежна) міняється на кожному закоміченому оновленні рядка (нова версія ≠ стара). Один прохід по
            // рядках без їх читання в пам'ять; списки — JSON-параметрами (`OPENJSON`, як в інших місцях проєкту).
            // ✎ F213: pairs of month and table and a seek for each. With two separate lists the server took the stamp from every row of the database, also with
            // fresh statistics: 521 pages beside 50,000 rows of others and 2,085 beside 200,000, now 16. The price is 2 to 3 pages for each own row (the
            // version is not in the index): 1,200 own rows 2,580 pages beside 20,000 rows and not 238, in a shorter time (7 and 49 ms).
            var instancesJson = System.Text.Json.JsonSerializer.Serialize(
                chosen.Where(i => i.Archived is null).Select(i => new[] { i.PeriodKeyValue, i.Id }));
            async Task<(RowStamp Stamp, List<(long DocumentId, int PeriodKey, long RunId)> Runs)> StampAsync()
            {
                var rowStampRead = instanceIds.Count == 0 ? new RowStamp(0, null, null) : await db.Database.SqlQuery<RowStamp>($"""
                        SELECT COUNT_BIG(*) AS Cnt, MAX(r.RowVersion) AS MaxVersion,
                               SUM(CAST(CAST(r.RowVersion AS bigint) AS decimal(38, 0))) AS SumVersion
                        FROM (SELECT DISTINCT j.PeriodKey, j.TableInstanceId
                                FROM OPENJSON({instancesJson}) WITH (PeriodKey int '$[0]', TableInstanceId bigint '$[1]') AS j) AS k
                        INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (IX_TableRow_Live (PeriodKey, TableInstanceId)))
                                ON r.PeriodKey = k.PeriodKey AND r.TableInstanceId = k.TableInstanceId
                        WHERE r.IsDeleted = 0
                        """).FirstAsync(ct).ConfigureAwait(false);

                var runsRead = new List<(long DocumentId, int PeriodKey, long RunId)>();
                foreach (var documentId in documentPeriods.Select(d => d.DocumentId).Distinct())
                {
                    var runs = await CurrentRunSelection.RunsOfDocumentAsync(db, documentId, ct).ConfigureAwait(false);
                    foreach (var period in documentPeriods.Where(d => d.DocumentId == documentId).Select(d => d.PeriodKeyValue))
                    {
                        runsRead.AddRange(
                            CurrentRunSelection.Effective(runs, documentId, period).Select(r => (documentId, period, r.Id)));
                    }
                }

                return (rowStampRead, runsRead);
            }

            // ✎ integ-recalc-stamp: the row stamp and the current runs of the source - once per job, if the job does NOT write any of the chosen
            // documents (a consumer's document job: doc 96 read them 18 times per press). A job of the source document (or one that
            // writes unknown things) - every time, as before: it changes these rows itself. A foreign write in the middle of a job is seen by the next job:
            // the consumer records the source state at start (SourceStateJson), so the next press will recalculate it.
            var (stamp, currentRuns) = job is not null && foreign
                ? await job.GetOrAddAsync(
                        $"{scope}|source-composition:stamp:g{job.ForeignGeneration}:{approvedOnly}|{instancesJson}", StampAsync, ct)
                    .ConfigureAwait(false)
                : await StampAsync().ConfigureAwait(false);
            var rowCount = stamp.Cnt;
            var rowStamp = stamp.MaxVersion;
            var rowSum = stamp.SumVersion ?? 0m;

            fingerprint = SourceDocumentCompositionCache.Fingerprint(
                approvedOnly,
                chosen.Select(i => (i.Id, i.DocumentId, i.TableDefId, i.PeriodKeyValue)),
                rowCount,
                rowStamp ?? [],
                rowSum,
                streamByTable.ToDictionary(t => t.Key, t => zeroMonthTables.Contains(t.Key) ? $"{t.Value}|zero-month" : t.Value),
                rowDefs.Select(r => (r.TableDefId, r.RowKeyValue, r.Ordinal, ExportOf(r.ExportName, r.ExportAliasesJson))),
                monthColumns.Select(c => (c.Id, c.TableDefId, c.Code, (int)c.Month)),
                currentRuns,
                archivedTables.Select(a => (a.Id, a.ArchiveRunId, a.HasSnapshot)),
                approved?.Select(a => (a.DocumentId, a.TableDefId, a.Year, a.Month)) ?? []);

            // The same fingerprint means the same composition: the job keeps it (no re-read when other jobs push it out of the process
            // cache), and parallel branches of the job wait for one read.
            return job is not null && foreign
                ? await job.GetOrAddAsync($"{scope}|source-composition:value:{fingerprint}", CachedAsync, ct).ConfigureAwait(false)
                : await CachedAsync().ConfigureAwait(false);
        }

        return await ComposeAsync().ConfigureAwait(false);

        async Task<SourceDocumentComposition> CachedAsync()
        {
            if (cache!.TryGet(scope, fingerprint!, out var hit))
            {
                return hit;
            }

            var composition = await ComposeAsync().ConfigureAwait(false);
            cache.Set(scope, fingerprint!, composition);
            return composition;
        }

        async Task<SourceDocumentComposition> ComposeAsync()
        {
            var tableRows = instanceIds.Count == 0 ? [] : await db.TableRows.AsNoTracking()
                .Where(r => periodKeys.Contains(r.PeriodKeyValue) && instanceIds.Contains(r.TableInstanceId) && !r.IsDeleted)
                .Select(r => new SourceRow(r.Id, r.PeriodKeyValue, r.TableInstanceId, r.RowKeyValue))
                .ToListAsync(ct).ConfigureAwait(false);
            List<SourceRow> archivedRows = archivedTables.Count == 0
                ? []
                : [.. (await ArchivedSourceDocuments.RowsAsync(db, archivedTables, ct).ConfigureAwait(false))
                    .Select(r => new SourceRow(r.Id, r.PeriodKey, r.TableInstanceId, r.RowKey))];
            var rowById = tableRows.Concat(archivedRows).ToDictionary(r => r.Id);

            // ✎ perf-cellvalue-cross-doc-scan (P1): cells of the CHOSEN instances' rows only, by a seek on the key
            // (PeriodKey, TableRowId). Before, the filter was only period x table x column: the cells of EVERY document using the same
            // tables (other projects, older documents) were read and dropped in memory, and there is no TableDefId index - a scan of
            // doc.CellValue (16.8 M rows on the live copy, a month step 78-255 s). Lists go as one JSON parameter each (OPENJSON, as
            // the stamp above): no 2100-parameter ceiling, a stable query text; LOOP JOIN - the row list outside, a PK seek inside.
            List<CellRead> cells = [];
            if (tableRows.Count > 0 && monthColumnIds.Count > 0)
            {
                var rowsJson = System.Text.Json.JsonSerializer.Serialize(tableRows.Select(r => new[] { (long)r.PeriodKeyValue, r.Id }));
                var columnsJson = System.Text.Json.JsonSerializer.Serialize(monthColumnIds);
                cells = await db.Database.SqlQuery<CellRead>($"""
                        SELECT c.TableRowId, c.ColumnDefId, c.ValueNumeric AS Value
                        FROM OPENJSON({rowsJson}) WITH (PeriodKey int '$[0]', TableRowId bigint '$[1]') AS r
                        INNER LOOP JOIN [doc].[CellValue] AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.TableRowId
                        WHERE c.ColumnDefId IN (SELECT CAST([value] AS int) FROM OPENJSON({columnsJson}))
                          AND c.ValueNumeric IS NOT NULL
                          AND c.IsEmpty = 0
                        """).ToListAsync(ct).ConfigureAwait(false);
            }

            if (archivedRows.Count > 0 && monthColumnIds.Count > 0)
            {
                cells.AddRange((await ArchivedSourceDocuments.CellsAsync(db, archivedTables, monthColumnIds, ct).ConfigureAwait(false))
                    .Select(c => new CellRead(c.TableRowId, c.ColumnDefId, c.Value)));
            }

            var instanceById = chosen.ToDictionary(i => i.Id);
            var found = new List<(int Year, int TableDefId, int Ordinal, SourceDocumentCell Cell, long InstanceId)>();

            bool Passes(long documentId, int tableDefId, int year, int month)
                => approved is null || approved.Contains((documentId, tableDefId, year, month));

            // Місяць таблиці, де введено хоч щось і ВСЕ введене — нуль: (рік, таблиця, місяць) → усі нулі?
            var inputMonths = new Dictionary<(int Year, int TableDefId, int Month), bool>();

            int OrdinalOf(int tableDefId, string rowKey)
                => ordinals.TryGetValue(tableDefId, out var byKey) && byKey.TryGetValue(rowKey, out var ordinal)
                    ? ordinal
                    : int.MaxValue;

            foreach (var cell in cells)
            {
                if (!rowById.TryGetValue(cell.TableRowId, out var row)
                    || IsCalculated(instanceById[row.TableInstanceId].TableDefId, row.RowKeyValue))
                {
                    continue;
                }

                var instance = instanceById[row.TableInstanceId];
                var year = instance.PeriodKeyValue / 100;
                if (!Passes(instance.DocumentId, instance.TableDefId, year, monthByColumn[cell.ColumnDefId]))
                {
                    continue;
                }

                var inputMonth = (year, instance.TableDefId, monthByColumn[cell.ColumnDefId]);
                inputMonths[inputMonth] = (!inputMonths.TryGetValue(inputMonth, out var allZero) || allZero) && cell.Value == 0m;
                found.Add((year, instance.TableDefId, OrdinalOf(instance.TableDefId, row.RowKeyValue), new SourceDocumentCell(
                    year, monthByColumn[cell.ColumnDefId], streamByTable[instance.TableDefId], row.RowKeyValue, cell.Value),
                    instance.Id));
            }

            // Розрахункові рядки F_<X>: числа актуального прогону, колонка місяця — у коді виходу.
            foreach (var document in documentPeriods)
            {
                var current = await results.ReadCurrentAsync(document.DocumentId, document.PeriodKeyValue, ct)
                    .ConfigureAwait(false);
                foreach (var result in current)
                {
                    AddCalculated(result.TableInstanceId, result.SourceRowKey, result.OutputCode, result.Value);
                }
            }

            // The same numbers of the months in the archive: the move took them out of the live results.
            var snapshotTables = archivedTables.Where(a => a.HasSnapshot).ToList();
            if (snapshotTables.Count > 0)
            {
                foreach (var result in await ArchivedSourceDocuments.ResultsAsync(db, snapshotTables, ct).ConfigureAwait(false))
                {
                    AddCalculated(result.TableInstanceId, result.RowKey, result.OutputCode, result.Value);
                }
            }

            void AddCalculated(long? tableInstanceId, string? sourceRowKey, string outputCode, decimal value)
            {
                if (sourceRowKey is not { } rowKey
                    || tableInstanceId is not { } instanceId
                    || !instanceById.TryGetValue(instanceId, out var instance)
                    || !IsCalculated(instance.TableDefId, rowKey)
                    || !monthByCode.TryGetValue(instance.TableDefId, out var months)
                    || !months.TryGetValue(outputCode, out var month))
                {
                    return;
                }

                var year = instance.PeriodKeyValue / 100;
                if (Passes(instance.DocumentId, instance.TableDefId, year, month))
                {
                    found.Add((year, instance.TableDefId, OrdinalOf(instance.TableDefId, rowKey), new SourceDocumentCell(
                        year, month, streamByTable[instance.TableDefId], rowKey, value, IsCalculated: true), instance.Id));
                }
            }

            // ⚠ Паритет зі старою системою: на місяці, де весь ввід таблиці — нулі, стара система рахувала й зберігала 0
            // (довідник LAND_HSE400_COMPOSITION має там нулі), а модуль місячних колонок гасить ділення на 0 і не пише
            // результат — Land отримував би #N/A замість 0 і губив результати (scratch 11.11: 84 результати Land за
            // FG_HMB M09). Тому порожній F_ такого місяця — 0. Місяць із ненульовим вводом не чіпаємо: там порожній F_ —
            // справжня відсутність (стара система: continue).
            var calculatedFound = found
                .Where(f => f.Cell.IsCalculated)
                .Select(f => (f.Year, f.TableDefId, f.Cell.Month, Key: f.Cell.RowKey.ToUpperInvariant()))
                .ToHashSet();
            foreach (var ((year, tableDefId, month), allZero) in inputMonths)
            {
                if (!allZero || !zeroMonthTables.Contains(tableDefId))
                {
                    continue;
                }

                foreach (var rowKey in rowDefs
                             .Where(r => r.TableDefId == tableDefId && r.CalculationRole != Domain.Enums.RowCalculationRole.None)
                             .Select(r => r.RowKeyValue)
                             .Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!calculatedFound.Contains((year, tableDefId, month, rowKey.ToUpperInvariant())))
                    {
                        found.Add((year, tableDefId, OrdinalOf(tableDefId, rowKey),
                            new SourceDocumentCell(year, month, streamByTable[tableDefId], rowKey, 0m, IsCalculated: true), 0L));
                    }
                }
            }

            // ✎ b14 document-move P1 (H1/H3): у місячному проєкті версії «рік + місячні колонки» місяць m має ВЛАСНИКА —
            // екземпляр періоду рік·100+m (Q-17). Значення власника перемагає копію в іншому екземплярі (січнева копія
            // перенесеного річного документа, F_ старого «всі місяці» прогону) — незалежно від порядку рядків SQL. Інший
            // екземпляр — лише коли власник не має значення; різні значення одного рівня — значення немає (як
            // MonthRowResultOverlay), а не «перше». Власник береться з уже обраних екземплярів — жодного зайвого запиту.
            var entered = found;
            found = OwnerFirst(found, chosen.Where(i => i.Monthly)
                .ToDictionary(i => (i.TableDefId, i.PeriodKeyValue), i => i.Id), yearLayoutTables);

            // ✎ land-gas-silent-zero: місяці потоків, де все введене — нулі (після вибору власника місяця); рядків складу не змінює.
            // Місяць, де копії показника суперечать (OwnerFirst лишив його без значення), не «порожній»: хоч одна копія не нуль.
            var kept = found.Select(InputKeyOf).ToHashSet();
            var conflicted = entered
                .Where(f => !f.Cell.IsCalculated && !kept.Contains(InputKeyOf(f)))
                .Select(f => new SourceDocumentEmptyMonth(f.Year, f.Cell.Month, f.Cell.Stream))
                .ToHashSet();
            var emptyMonths = SourceDocumentEmptyMonths.Find(found.Where(f => zeroMonthTables.Contains(f.TableDefId)).Select(f => f.Cell))
                .Where(m => !conflicted.Contains(m)).ToList();

            // ✎ no-hardcode-templates PR2: імена показників — з ДАНИХ рядків шаблону (RowDef.ExportName/ExportAliases), однаково
            // для будь-якого шаблону-джерела; склад рядків — версії шаблону документа цього року.
            var exportRows = rowDefs
                .GroupBy(r => r.TableDefId)
                .ToDictionary(
                    g => g.Key,
                    g => (IReadOnlyList<SourceExportRow>)g.OrderBy(r => r.Ordinal)
                        .Select(r => SourceExportNames.Row(r.RowKeyValue, r.ExportName, r.ExportAliasesJson))
                        .ToList());
            var rows = new List<SourceDocumentCompositionRow>();
            foreach (var group in found
                         .GroupBy(f => (f.Year, f.TableDefId, f.Cell.Month))
                         .OrderBy(g => g.Key.Year).ThenBy(g => g.Key.TableDefId).ThenBy(g => g.Key.Month))
            {
                if (group.Key.Month is < 1 or > 12 || !exportRows.TryGetValue(group.Key.TableDefId, out var exportTable))
                {
                    continue;
                }

                var values = new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
                // The database gives the rows in any order: of two pages of a year the earliest one counts, as in OwnerFirst.
                foreach (var f in group.OrderBy(f => f.Ordinal)
                             .ThenBy(f => instanceById.TryGetValue(f.InstanceId, out var page) ? page.PeriodKeyValue : int.MaxValue)
                             .ThenBy(f => f.InstanceId))
                {
                    values.TryAdd(f.Cell.RowKey, f.Cell.Value);
                }

                var stream = streamByTable[group.Key.TableDefId];
                rows.AddRange(SourceExportNames.Resolve(exportTable, values)
                    .Select(x => new SourceDocumentCompositionRow(group.Key.Year, group.Key.Month, stream, x.Key, x.Value)));
            }

            IReadOnlyCollection<int> years = [.. documentByYear.Keys];
            return new SourceDocumentComposition(rows, years, emptyMonths);
        }
    }

    /// <summary>Назва для розрахунків і запасні імена рядка — у відбиток кешу (зміна назви дає новий склад).</summary>
    private static string ExportOf(string? exportName, string? aliasesJson) => $"{exportName ?? "<key>"}|{aliasesJson}";

    /// <summary>Показник місяця таблиці — ключ, за яким <see cref="OwnerFirst"/> обирає одне значення.</summary>
    private static (int Year, int TableDefId, string RowKey, int Month) InputKeyOf(
        (int Year, int TableDefId, int Ordinal, SourceDocumentCell Cell, long InstanceId) found)
        => (found.Year, found.TableDefId, found.Cell.RowKey.ToUpperInvariant(), found.Cell.Month);

    /// <summary>
    /// ✎ b14 P1: на кожен (рік, таблиця, рядок, місяць) лишає значення ВЛАСНИКА місяця, інакше — інших екземплярів;
    /// різні значення одного рівня — без значення (попередження в журнал). Порядок решти записів не змінюється.
    /// </summary>
    /// <param name="found">Знайдені значення з екземпляром-джерелом (0 — синтетичний нуль паритету).</param>
    /// <param name="owners">
    /// (таблиця, період) → екземпляр для таблиць, де правило діє (місячний проєкт);
    /// таблиці поза ним — як до P1 (перше значення).
    /// </param>
    /// <param name="yearLayoutTables">
    /// F217: tables of a yearly layout; there two other pages that disagree give no value. With a page for each month the first one is taken, as
    /// before, so that no number disappears: that of the earliest month, then of the lowest page, whatever the order of <paramref name="found"/>.
    /// </param>
    internal List<(int Year, int TableDefId, int Ordinal, SourceDocumentCell Cell, long InstanceId)> OwnerFirst(
        List<(int Year, int TableDefId, int Ordinal, SourceDocumentCell Cell, long InstanceId)> found,
        IReadOnlyDictionary<(int TableDefId, int PeriodKeyValue), long> owners,
        IReadOnlySet<int> yearLayoutTables)
    {
        if (owners.Count == 0)
        {
            return found;
        }

        var routedTables = owners.Keys.Select(k => k.TableDefId).ToHashSet();
        var periodOf = owners.ToDictionary(o => o.Value, o => o.Key.PeriodKeyValue);
        var keep = new HashSet<int>();
        var groups = found
            .Select((f, index) => (f, index))
            .Where(x => routedTables.Contains(x.f.TableDefId))
            .GroupBy(x => (x.f.Year, x.f.TableDefId, Key: x.f.Cell.RowKey.ToUpperInvariant(), x.f.Cell.Month));
        foreach (var group in groups)
        {
            var ownerId = owners.TryGetValue((group.Key.TableDefId, (group.Key.Year * 100) + group.Key.Month), out var id)
                ? id
                : -1;
            var tier = group.Where(x => x.f.InstanceId == ownerId).ToList();
            if (tier.Count == 0)
            {
                tier = [.. group];
            }

            if (yearLayoutTables.Contains(group.Key.TableDefId) && tier.Exists(x => x.f.Cell.Value != tier[0].f.Cell.Value))
            {
                if (logger is not null)
                {
                    LogOwnerConflict(logger, group.Key.TableDefId, tier[0].f.Cell.RowKey, group.Key.Year, group.Key.Month, null);
                }

                continue;
            }

            keep.Add(tier
                .OrderBy(x => periodOf.GetValueOrDefault(x.f.InstanceId, int.MaxValue))
                .ThenBy(x => x.f.InstanceId)
                .First().index);
        }

        return [.. found.Where((f, index) => !routedTables.Contains(f.TableDefId) || keep.Contains(index))];
    }

    private static readonly Action<ILogger, int, string, int, int, Exception?> LogOwnerConflict =
        LoggerMessage.Define<int, string, int, int>(
            LogLevel.Warning,
            new EventId(4001, "Hse400OwnerConflict"),
            "Склад джерела: різні значення одного рівня власника для таблиці {TableDefId}, рядок {RowKey}, {Year}-{Month}; значення не взято.");

    /// <summary>
    /// ✎ debts-1216-perf: опис шаблону — з кешу задачі перерахунку (<see cref="CalculationJobCache"/>), поза задачею — читання як
    /// доти. Data (instances, row versions, runs, cells) does NOT go here: the job may change it, so it is kept by the job only when
    /// the job writes none of the source documents (see <see cref="ReadCompositionAsync"/>); approvals are never kept.
    /// </summary>
    /// <remarks>✎ огляд #1284 LOW: кожна гілка чекає зі своїм <paramref name="ct"/> — скасована гілка не валить інших.</remarks>
    private Task<T> PerJobAsync<T>(string key, Func<Task<T>> load, CancellationToken ct)
        => CalculationJobCache.Current is { } job
            ? job.GetOrAddAsync($"{CacheScope(projectId: null)}|{key}", load, ct)
            : load();

    /// <summary>Штамп рядків (<c>COUNT</c>, <c>MAX</c> і сума версій) для відбитка кешу.</summary>
    private sealed record RowStamp(long Cnt, byte[]? MaxVersion, decimal? SumVersion);

    /// <summary>A readable table of the source template.</summary>
    private sealed record SourceTable(int TemplateId, int Id, string Code, byte Layout, bool ZeroInputMonthGivesZeroResults);

    /// <summary>An original instance of a source table; <c>Monthly</c> - its project has month periods.</summary>
    /// <summary>A table of a source; <c>Archived</c> - where it lies in the archive, <c>null</c> - the live tables.</summary>
    private sealed record SourceInstance(
        long Id, long DocumentId, int TableDefId, int PeriodKeyValue, bool Monthly, ArchivedSourceDocuments.Instance? Archived);

    private sealed record SourceRow(long Id, int PeriodKeyValue, long TableInstanceId, string RowKeyValue);

    private sealed record LiveInstance(long Id, long DocumentId, int TableDefId, int PeriodKeyValue, bool Monthly);

    /// <summary>A month cell of a chosen instance's row (composition read).</summary>
    private sealed record CellRead(long TableRowId, int ColumnDefId, decimal Value);

    /// <summary>
    /// Область кешу: сервер + база + шаблон + довідник (інша база чи зв'язка не ділять запису) + ✎ hse400-direct-ref P1:
    /// проєкт читача (склад різних проєктів не змішується).
    /// </summary>
    private string CacheScope(int? projectId)
    {
        var connection = db.Database.GetDbConnection();
        var who = projectId is { } project ? $"p{project}" : "all";
        return $"{connection.DataSource}|{connection.Database}|{templateCode}|{who}";
    }

    private static readonly Action<ILogger, string, Exception?> LogNoReadableTable =
        LoggerMessage.Define<string>(
            LogLevel.Warning,
            new EventId(4002, "SourceWithoutMonthTables"),
            "Source template {TemplateCode} has no table with month columns: nothing can be read from its documents.");
}
