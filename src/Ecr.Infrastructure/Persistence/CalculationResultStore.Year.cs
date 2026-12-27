using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Reading the facts of the "Calculation results - all months of the year" overview (<see cref="ICalculationYearReader"/>).</summary>
/// <remarks>
/// ⛔ The set of queries does not depend on the number of rows and months: number keys (an aggregate on
/// <c>IX_CalculationResult_DocRun (PeriodKey, DocumentId, CalculationRunId, Kind, TableInstanceId)</c> over ≤ 12 partitions;
/// key CRY01) - one per set of
/// runs, numbers - one per set of runs, formula cells, rows and captions - one each, registries and versions - one
/// each. Every query to partitioned tables carries <c>PeriodKey IN (…)</c> on the leading table; nested seeks
/// (instance rows, row cells) - by PeriodKey equality with the leading row.
/// <para>
/// ⚠ Measurements (CalculationYearPerfTests, 20 tables × 1 000 rows × 12 months): materializing ~840 thousand facts (numbers,
/// formulas, rows, captions) took 4.4-4.6 s of the ~5.8 s response. So the summary (<see cref="CalculationYearReadRequest.Aggregate"/>)
/// asks SQL only for the month mask per output, without rows and captions, and the table page
/// (<see cref="CalculationYearReadRequest.SliceResults"/>) reads only its own instances.
/// </para>
/// <para>
/// ✎ project-window §10.4 (P6): archived periods (<c>itg.ArchiveRun</c>) read rows, captions and formula cells from
/// <c>arc.TableRow</c>/<c>arc.CellValue</c>/<c>arc.TableInstance</c>, and periods with a snapshot marker - the snapshot runs and numbers
/// (<c>arc.CalcSnapshotRun</c>, <c>arc.CalculationResult</c>); the archive state of the periods is one query
/// (<see cref="ArchivedCalculationSnapshotStore.PeriodStatesAsync"/>). Read-only on <c>arc.*</c>.
/// </para>
/// </remarks>
public sealed partial class CalculationResultStore : ICalculationYearReader
{
    /// <inheritdoc />
    /// <remarks>
    /// ⛔ D-560 (cleanup of displaced runs right after the switch): runs and numbers are read by SEVERAL queries;
    /// between them a switch + cleanup could leave the overview an incomplete set of numbers. So the current runs
    /// are re-read AFTER the read: they matched - the facts are consistent; not - a retry (up to <see cref="ReadAttempts"/>), as in
    /// <see cref="ReadCurrentCoreAsync"/>.
    /// </remarks>
    public async Task<CalculationYearFacts> ReadYearAsync(CalculationYearReadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.PeriodKeys.Count == 0)
        {
            return CalculationYearFacts.Empty;
        }

        var facts = CalculationYearFacts.Empty;
        for (var attempt = 1; attempt <= ReadAttempts; attempt++)
        {
            var current = await CurrentRunsOfDocumentAsync(request.DocumentId, ct).ConfigureAwait(false);
            facts = await ReadYearOnceAsync(request, current, ct).ConfigureAwait(false);
            var after = await CurrentRunsOfDocumentAsync(request.DocumentId, ct).ConfigureAwait(false);
            if (SameRunIds(current, after))
            {
                break;
            }
        }

        return facts;
    }

    /// <summary>Whether it is the same set of current runs (the order does not matter).</summary>
    private static bool SameRunIds(IEnumerable<CurrentRunRow> before, IEnumerable<CurrentRunRow> after)
        => before.Select(r => r.Id).Order().SequenceEqual(after.Select(r => r.Id).Order());

    private async Task<CalculationYearFacts> ReadYearOnceAsync(
        CalculationYearReadRequest request, List<CurrentRunRow> current, CancellationToken ct)
    {
        var documentId = request.DocumentId;
        var keys = request.PeriodKeys.Distinct().Order().ToList();

        // ✎ P6: archived periods and periods with a snapshot - one query; snapshot runs - only when there is a snapshot.
        var (archived, snapshotKeys) = await ArchivedCalculationSnapshotStore.PeriodStatesAsync(db, keys, ct).ConfigureAwait(false);
        var snapshotRuns = snapshotKeys.Count == 0
            ? []
            : await ArchivedCalculationSnapshotStore.SnapshotRunsAsync(db, documentId, snapshotKeys, ct).ConfigureAwait(false);

        // The run of each period - by the same rule as ReadCurrentAsync; a number row belongs to a period only when
        // its run is in the set of exactly this period (a project run of another period is not counted here).
        // ✎ P6: a period with a snapshot - the snapshot runs (by the same rule), not the live ones.
        var runsOfMonth = keys.ToDictionary(k => k, k => (snapshotKeys.Contains(k)
                ? EffectiveRuns([.. snapshotRuns.Where(r => r.PeriodKey == k)], documentId, k)
                : EffectiveRuns(current, documentId, k)).ToList());
        var effective = runsOfMonth.ToDictionary(m => m.Key, m => m.Value.Select(r => r.Id).ToHashSet());

        // F182: the pairs themselves, so one query for all live months and one for those with a snapshot. The set of a month holds the runs
        // of the other months too, but a run writes its numbers under its own period (WriteResultsAsync), so only a run without a period is
        // asked about in every month: 12 seeks for 12 runs of a year, not 144.
        var limit = Ceiling * keys.Count;
        var groups = runsOfMonth
            .SelectMany(m => m.Value.Where(r => r.PeriodKey is null || r.PeriodKey == m.Key).Select(r => (PeriodKey: m.Key, RunId: r.Id)))
            .GroupBy(pair => snapshotKeys.Contains(pair.PeriodKey))
            .Select(g => new RunGroup([.. g.Distinct()], g.Key))
            .ToList();

        // CRY03: the numeric part of the summary (keys, outputs aggregate, numbers without an instance) - from the cache if the current runs
        // and the document instances are the same. The page and the export (values) read live.
        YearResultsEntry? cached = null;
        string? cacheKey = null;
        if (request.Aggregate && yearCache is not null)
        {
            cacheKey = await YearResultsKeyAsync(documentId, keys, effective, ct).ConfigureAwait(false);
            cached = yearCache.Get(cacheKey);
        }

        // 1. Number keys of the WHOLE document (aggregate, without values): the month's run, the ceiling and the narrowing for a narrow reader
        //    do not depend on which table the query reads.
        var keyRows = cached?.Keys ?? await KeyRowsAsync(documentId, groups, ct).ConfigureAwait(false);

        // ⛔ The ceiling counts only rows (period, run of this period) - as before, before reading values.
        // Numbers for the cells of given tables (the grid, a file): only those tables, each by itself as in ReadCurrentMatchingAsync.
        // Otherwise the results of the other tables of a large document would refuse its grid and its file.
        if (request is { SliceResults: true, IncludeFormulaCells: false })
        {
            var asked = request.TableInstanceIds.ToHashSet();
            if (keyRows.Where(k => k.TableInstanceId is not { } id || asked.Contains(id)).GroupBy(k => k.PeriodKey)
                .Any(m => AnyTableOver(Ceiling, m.Select(k => (k.TableInstanceId, (long)k.Count)))))
            {
                ThrowIfOverCeiling(long.MaxValue, Ceiling, documentId, keys[0]);
            }
        }
        else
        {
            ThrowIfOverCeiling(keyRows.Sum(k => (long)k.Count), limit, documentId, keys[0]);
        }

        if (request.Aggregate && cached is null)
        {
            var (lines, legacyRows) = await LoadAggregateResultsAsync(documentId, groups, ct).ConfigureAwait(false);
            cached = new YearResultsEntry(keyRows, lines, legacyRows);
            if (cacheKey is not null)
            {
                yearCache!.Set(cacheKey, cached);
            }
        }

        var runs = RunsOf(keyRows, [.. current, .. snapshotRuns]);
        var resultKeys = keyRows
            .Select(k => new YearResultKey(k.PeriodKey, k.TableInstanceId, k.MethodologyVersionId, k.OutputCode))
            .Distinct()
            .ToList();

        var instanceIds = request.TableInstanceIds.Distinct().ToList();
        // CRY04: the summary - month masks without expansion (the builder expands itself); Results - only numbers without an instance.
        var resultMonths = request.Aggregate ? AggregateResultMonths(cached!, instanceIds) : [];
        var results = request.Aggregate
            ? [.. cached!.Legacy.OrderBy(r => r.PeriodKey)]
            : await ResultValuesAsync(documentId, groups, request.SliceResults ? instanceIds : null, ct).ConfigureAwait(false);

        var formulaCells = new List<YearFormulaCell>();
        var formulaMonths = new List<YearFormulaCellMonths>();
        var rows = new List<YearRow>();
        var labelCells = new List<YearLabelCell>();
        if (instanceIds.Count > 0)
        {
            if (!request.IncludeFormulaCells)
            {
                // Methodology numbers only: no read of doc.CellValue for the formula cells.
            }
            else if (request.Aggregate)
            {
                formulaMonths = await AggregateFormulaCellsAsync(documentId, keys, archived, instanceIds, limit, ct).ConfigureAwait(false);
            }
            else
            {
                formulaCells = await FormulaCellValuesAsync(documentId, keys, archived, instanceIds, limit, ct).ConfigureAwait(false);
            }

            if (request.IncludeRows)
            {
                rows = await ReadRowsCoreAsync(keys, archived, instanceIds, ct).ConfigureAwait(false);
            }

            if (request.LabelColumnIds.Count > 0)
            {
                foreach (var (part, archive) in Parts(keys, archived))
                {
                    // ⚠ "ColumnDefId + 0": the column is a residual filter, not part of the seek. Otherwise the column list (one
                    // per table) multiplied the seeks per row: DMV - 10.6 million reads and 6.5 s for 240 thousand overview rows for the export.
                    // F182: the columns stay in the text. They are a part of the template, not of the document, so the number of texts
                    // is that of the tables; as a table they cost a lookup for each cell (2.2 million reads instead of 0.8).
                    // ✎ P6: archived periods - the same captions from arc.TableRow/arc.CellValue.
                    var t = Tables(archive);
                    var sql = $"""
                        {InstanceTable}SELECT row.PeriodKey, row.TableInstanceId, row.RowKey, c.ColumnDefId, c.ValueString,
                               CAST(c.ValueRegistryEntryId AS bigint) AS EntryId, c.ValueNumeric
                          FROM {RowsFrom(t.LiveRows, t.Join)}
                         {t.Join} {t.Cells}
                            ON c.PeriodKey = row.PeriodKey AND c.TableRowId = row.Id
                         WHERE c.ColumnDefId + 0 IN ({List(request.LabelColumnIds.Distinct().Order())})
                           AND c.IsEmpty = 0
                        """;
                    labelCells.AddRange((await db.Database.SqlQueryRaw<LabelCellRow>(sql, InstanceParameters(part, instanceIds)).ToListAsync(ct).ConfigureAwait(false))
                        .Select(c => new YearLabelCell(c.PeriodKey, c.TableInstanceId, c.RowKey, c.ColumnDefId, c.ValueString, c.EntryId, c.ValueNumeric)));
                }
            }
        }

        var entryIds = results.Where(r => r.SubstanceEntryId is not null).Select(r => r.SubstanceEntryId!.Value)
            .Concat(resultMonths.Where(r => r.SubstanceEntryId is not null).Select(r => r.SubstanceEntryId!.Value))
            .Concat(labelCells.Where(c => c.EntryId is not null).Select(c => c.EntryId!.Value))
            .Distinct()
            .ToList();
        var entries = entryIds.Count == 0
            ? []
            : await db.RegistryEntries
                .AsNoTracking()
                .Where(e => entryIds.Contains(e.Id))
                .Select(e => new { e.Id, e.Code, e.DisplayL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false);

        var versionIds = results.Select(r => r.MethodologyVersionId).Concat(resultMonths.Select(r => r.MethodologyVersionId)).Distinct().ToList();
        var versions = versionIds.Count == 0
            ? []
            : await (
                    from version in db.MethodologyVersions.AsNoTracking()
                    where versionIds.Contains(version.Id)
                    join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
                    select new YearMethodologyVersion(
                        version.Id, methodology.Id, methodology.Code, methodology.NameL10n, version.Version))
                .ToListAsync(ct)
                .ConfigureAwait(false);

        return new CalculationYearFacts(
            runs,
            resultKeys,
            results,
            formulaCells,
            rows,
            labelCells,
            [.. entries.Select(e => new YearEntry(e.Id, e.Code, e.DisplayL10n))],
            versions)
        {
            ResultMonths = resultMonths,
            FormulaCellMonths = formulaMonths,
        };
    }

    /// <inheritdoc />
    /// <remarks>✎ P6: archived periods - rows from <c>arc.TableRow</c> (archive state - one query).</remarks>
    public async Task<IReadOnlyList<YearRow>> ReadRowsAsync(
        IReadOnlyList<int> periodKeys, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        ArgumentNullException.ThrowIfNull(tableInstanceIds);
        if (periodKeys.Count == 0 || tableInstanceIds.Count == 0)
        {
            return [];
        }

        var keys = periodKeys.Distinct().ToList();
        var (archived, _) = await ArchivedCalculationSnapshotStore.PeriodStatesAsync(db, keys, ct).ConfigureAwait(false);
        return await ReadRowsCoreAsync(keys, archived, [.. tableInstanceIds.Distinct()], ct).ConfigureAwait(false);
    }

    private async Task<List<YearRow>> ReadRowsCoreAsync(
        List<int> keys, HashSet<int> archived, List<long> instanceIds, CancellationToken ct)
    {
        var rows = new List<YearRow>();
        foreach (var (part, archive) in Parts(keys, archived))
        {
            var t = Tables(archive);
            var sql = $"""
                {InstanceTable}SELECT row.TableInstanceId, row.RowKey, row.RowDefId, row.Ordinal
                  FROM {RowsFrom(t.Rows, t.Join)}
                """;
            rows.AddRange(await db.Database.SqlQueryRaw<YearRow>(sql, InstanceParameters(part, instanceIds)).ToListAsync(ct).ConfigureAwait(false));
        }

        return rows;
    }

    /// <summary>
    /// ✎ P6: the request periods, split into hot and archived (<c>itg.ArchiveRun</c>); an empty part produces no query.
    /// A year is moved as a whole, so in practice there is one part.
    /// </summary>
    private static IEnumerable<(List<int> Keys, bool Archive)> Parts(List<int> keys, HashSet<int> archived)
    {
        var live = keys.Where(k => !archived.Contains(k)).ToList();
        if (live.Count > 0)
        {
            yield return (live, false);
        }

        var cold = keys.Where(archived.Contains).ToList();
        if (cold.Count > 0)
        {
            yield return (cold, true);
        }
    }

    /// <summary>
    /// ✎ P6: row/cell/instance tables for a part of the request. Hot - with seek hints (CRY01); archive -
    /// columnstore <c>arc.*</c> without seek indexes (so without seek hints, and HASH instead of LOOP).
    /// </summary>
    private static (string Rows, string LiveRows, string Cells, string Instances, string Join) Tables(bool archive)
        => archive
            ? ("arc.TableRow AS row", "arc.TableRow AS row", "arc.CellValue AS c", "arc.TableInstance AS ti", "INNER HASH JOIN")
            : ($"doc.TableRow AS row {RowSeek}", $"doc.TableRow AS row {LiveRowSeek}", $"doc.CellValue AS c {CellSeek}",
               $"doc.TableInstance AS ti {InstanceSeek}", "INNER LOOP JOIN");

    /// <summary>
    /// The (period, run) pairs of the current runs for a group of months; <paramref name="Snapshot"/> - snapshot runs and numbers
    /// (<c>arc.CalculationResult</c>), otherwise - the live <c>calc.CalculationResult</c>.
    /// </summary>
    private sealed record RunGroup(List<(int PeriodKey, long RunId)> Pairs, bool Snapshot);

    /// <summary>✎ P6: the numbers table of a group - live (with the CRY01 seek) or a snapshot (columnstore, without hints).</summary>
    private static string ResultsOf(RunGroup group)
        => group.Snapshot ? "arc.CalculationResult AS r" : $"calc.CalculationResult AS r {ResultSeek}";

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Before that the overview builder called <c>IRowStore.GetTableInstancesAsync</c> for each of the 12 months: 12 hot seeks
    /// and one more <c>arc.TableInstance</c> for each month without instances (future months of the year) - up to 23 round trips
    /// per summary and page. Here - one: hot instances of all periods by a <c>UQ_TableInstance</c> seek and
    /// archive ones only for periods where there are no hot ones (<c>NOT EXISTS</c>) - the same F-13 rule as in
    /// <c>RowStore</c>, applied to each period separately. Order - as in per-item reading.
    /// The approved months are read first, in the same command, as in <c>RowStore</c>: asked beside the tables, the server may ask for each of them.
    /// </remarks>
    public async Task<IReadOnlyList<TableInstanceRef>> ReadTableInstancesAsync(
        long documentId, IReadOnlyList<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0)
        {
            return [];
        }

        var keys = List(periodKeys.Distinct().Order());

        // ✎ B74 P2: the version - directly from the scales of the document's TEMPLATE (without the nested UDF doc.fn_VersionOf, R1: +10.6 ms without
        // inlining); a NULL TemplateId (a row of an old build before the repair) - the same call as before (the main template).
        var sql = $"""
            DECLARE @approved TABLE (PeriodKey int NOT NULL PRIMARY KEY);
            INSERT @approved (PeriodKey)
            SELECT DISTINCT a.PeriodKey FROM wf.ApprovalState AS a
             WHERE a.DocumentId = @documentId AND a.PeriodKey IN ({keys}) AND a.SheetCopyId IS NULL AND a.Status = @status;

            SELECT x.TableInstanceId, x.DocumentId, x.TableDefId,
                   CASE WHEN d.TemplateId IS NULL THEN doc.fn_VersionOf(d.ProjectId, x.PeriodKey)
                        ELSE doc.fn_TemplateVersionOf(d.ProjectId, d.TemplateId, x.PeriodKey) END AS TemplateVersionId,
                   x.PeriodKey, x.SheetCopyId,
                   x.HasFormulaErrors,
                   d.ProjectId, d.CreatedByUserId AS DocumentOwnerUserId, CAST(NULL AS bit) AS HasLateColumns, x.HasApprovedSheet
              FROM (SELECT ti.Id AS TableInstanceId, ti.DocumentId, ti.TableDefId, ti.PeriodKey, ti.SheetCopyId,
                           -- ✎ C-1: той самий прапорець, що й у RowStore (EXISTS у calc.FormulaError).
                           CAST(CASE WHEN EXISTS (SELECT 1
                                                    FROM calc.FormulaError AS fe
                                                   WHERE fe.PeriodKey = ti.PeriodKey AND fe.TableInstanceId = ti.Id)
                                     THEN 1 ELSE 0 END AS bit) AS HasFormulaErrors,
                           CAST(CASE WHEN EXISTS (SELECT 1 FROM @approved AS ap WHERE ap.PeriodKey = ti.PeriodKey)
                                     THEN 1 ELSE 0 END AS bit) AS HasApprovedSheet
                      FROM doc.TableInstance AS ti {InstanceSeek}
                     WHERE ti.PeriodKey IN ({keys}) AND ti.DocumentId = @documentId
                    UNION ALL
                    -- ✎ C-1: архівний період стану помилок формул не має (як ArchiveAwareCellReader).
                    SELECT a.Id, a.DocumentId, a.TableDefId, a.PeriodKey, a.SheetCopyId, CAST(0 AS bit), CAST(NULL AS bit)
                      FROM arc.TableInstance AS a
                     WHERE a.PeriodKey IN ({keys}) AND a.DocumentId = @documentId
                       AND NOT EXISTS (SELECT 1
                                         FROM doc.TableInstance AS h {InstanceSeek}
                                        WHERE h.PeriodKey = a.PeriodKey AND h.DocumentId = @documentId)) AS x
             INNER JOIN doc.Document AS d ON d.Id = x.DocumentId
             ORDER BY x.PeriodKey, x.SheetCopyId, x.TableInstanceId
            """;
        return await db.Database
            .SqlQueryRaw<TableInstanceRef>(
                sql,
                new SqlParameter("@documentId", documentId),
                new SqlParameter("@status", System.Data.SqlDbType.TinyInt) { Value = (byte)Domain.Enums.DocumentStatus.Approved })
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Predicate of instance rows: <c>PeriodKey IN (…)</c> (partitions) and <c>TableInstanceId IN (…)</c> - together with
    /// <see cref="RowSeek"/> this is a seek on <c>UQ_TableRow_Key</c> (PeriodKey, TableInstanceId), not a scan of the rows of
    /// ALL documents of the partition.
    /// </summary>
    /// <remarks>
    /// ⚠ Measurements (CalculationYearPerfTests, DMV): without a hint the optimizer chose a clustered index scan (the rows
    /// lack <c>Ordinal</c>/values in the nonclustered index), and with a bare <c>FORCESEEK</c> - a seek by PeriodKey only; in
    /// both cases the page of ONE table read all 240 thousand rows of the document (3 216 pages), and on a live database also the
    /// rows of another 95 documents. The list is server-side integers (periods, instances from the database), so it goes as text.
    /// </remarks>
    /// <summary>Row seek by (PeriodKey, TableInstanceId) - <c>UQ_TableRow_Key</c> (the name from the InitialCreate migration).</summary>
    /// <remarks>
    /// ⚠ Exactly <c>FORCESEEK, INDEX(…)</c>, not <c>FORCESEEK (index (columns))</c>: the second form on a partitioned
    /// index with a list in the predicate gives Msg 8622 "could not produce a query plan" (verified on the test database).
    /// </remarks>
    private const string RowSeek = "WITH (FORCESEEK, INDEX(UQ_TableRow_Key))";

    /// <summary>
    /// Seek of the row cells by (PeriodKey, TableRowId) - <c>PK_CellValue</c>. ⚠ Without <c>c.PeriodKey IN (…)</c>: the cell's period
    /// is set by equality with the row (the outer query carries <c>IN</c>), and a list in the predicate turned the seek into 12
    /// seeks per row (DMV: 10 million reads for 240 thousand rows).
    /// </summary>
    private const string CellSeek = "WITH (FORCESEEK, INDEX(PK_CellValue))";

    /// <summary>Seek of the document instances by (PeriodKey, DocumentId) - <c>UQ_TableInstance</c>.</summary>
    private const string InstanceSeek = "WITH (FORCESEEK, INDEX(UQ_TableInstance))";

    /// <summary>
    /// Seek of LIVE rows by (PeriodKey, TableInstanceId) - <c>IX_TableRow_Live</c> (B-18): <c>RowKey</c> in INCLUDE,
    /// <c>Id</c> is the cluster key, filter <c>IsDeleted = 0</c>. The query must carry <c>row.IsDeleted = 0</c> as a literal.
    /// </summary>
    /// <remarks>
    /// ⚠ CRY01, measurements: <see cref="RowSeek"/> (<c>UQ_TableRow_Key</c>) has no <c>IsDeleted</c>, and every row paid a key
    /// lookup - 498 thousand reads of <c>doc.TableRow</c> in a summary of 240 thousand rows versus 2.7 thousand here. For reading with
    /// <c>RowDefId</c>/<c>Ordinal</c> (<c>ReadRowsAsync</c> of instance rows) <see cref="RowSeek"/> remains: neither is in the live index.
    /// </remarks>
    private const string LiveRowSeek = "WITH (FORCESEEK, INDEX(IX_TableRow_Live))";

    /// <summary>
    /// Seek of numbers by (PeriodKey, DocumentId, CalculationRunId, Kind, TableInstanceId) - <c>IX_CalculationResult_DocRun</c>
    /// (key CRY01, <c>07-partition-tables.sql</c>).
    /// </summary>
    private const string ResultSeek = "WITH (FORCESEEK, INDEX(IX_CalculationResult_DocRun))";

    /// <summary>
    /// F182: the (period, run) pairs of a group, read once from the parameter <c>@pairs</c> into a small table with
    /// a primary key. It is the first part of the SAME command.
    /// </summary>
    /// <remarks>
    /// ⛔ No id in the query text. Every recalculation makes a new run id, so a text with ids was a new text for each job: EF compiled
    /// the query again, kept it in its cache (about 24 generated methods for each), and SQL Server compiled a new plan as well.
    /// ⛔ And no <c>IN</c> over the parameters: the pairs DRIVE the read by a forced LOOP join, so the seek by (PeriodKey, DocumentId,
    /// CalculationRunId, Kind) stays whatever the estimate says. A direct join with <c>OPENJSON</c> kept the seek too, but its guess of
    /// the number of pairs (2,500 for two lists of ids) asked for 376 MB of memory on a document with 240 thousand numbers; the table asks for 22 MB.
    /// </remarks>
    private const string RunTable = """
        DECLARE @k TABLE (PeriodKey int NOT NULL, RunId bigint NOT NULL, PRIMARY KEY (PeriodKey, RunId));
        INSERT INTO @k (PeriodKey, RunId)
        SELECT PeriodKey, RunId FROM OPENJSON(@pairs) WITH (PeriodKey int '$.p', RunId bigint '$.r');

        """;

    /// <summary>
    /// The outputs of the document in the runs of the group, after <see cref="RunTable"/>. The archive has no seek index: there the
    /// small table is the build side of a HASH join, also with an estimate of one row.
    /// </summary>
    /// <remarks>
    /// The archive holds every archived year in one columnstore without partitions. No list of months in the text is needed for it: the HASH
    /// join hands the months of its small table to the scan, which skips the row groups of the other years by them. Measured at compatibility
    /// level 130 with three archived years (36 row groups): 12 read and 24 skipped, with the months in the text as well as without them.
    /// </remarks>
    private static string OutputsFrom(RunGroup group)
        => $"""
            @k AS k
             {(group.Snapshot ? "INNER HASH JOIN" : "INNER LOOP JOIN")} {ResultsOf(group)}
                ON r.PeriodKey = k.PeriodKey AND r.DocumentId = @documentId AND r.CalculationRunId = k.RunId
               AND r.Kind = {((int)CalculationResultKind.Output).ToString(CultureInfo.InvariantCulture)}
            """;

    private static object[] RunParameters(long documentId, RunGroup group)
        => [
            new SqlParameter("@documentId", documentId),
            Json("@pairs", string.Join(',', group.Pairs.Select(pair => string.Create(
                CultureInfo.InvariantCulture, $"{{\"p\":{pair.PeriodKey},\"r\":{pair.RunId}}}")))),
        ];

    /// <summary>A list of ids as ONE parameter; always <c>nvarchar(max)</c>, or each length would have a plan of its own.</summary>
    private static SqlParameter Json(string name, string list)
        => new(name, System.Data.SqlDbType.NVarChar, -1) { Value = $"[{list}]" };

    /// <summary>
    /// F182: the (period, instance) pairs of a request as a small table with a primary key, like <see cref="RunTable"/>: the text does
    /// not change with the document.
    /// </summary>
    private const string InstanceTable = """
        DECLARE @t TABLE (PeriodKey int NOT NULL, InstanceId bigint NOT NULL, PRIMARY KEY (PeriodKey, InstanceId));
        INSERT INTO @t (PeriodKey, InstanceId)
        SELECT p.[value], i.[value] FROM OPENJSON(@periods) AS p CROSS JOIN OPENJSON(@instances) AS i;

        """;

    /// <summary>The live rows of the instances (<paramref name="rows"/> is a table of <see cref="Tables"/>), after <see cref="InstanceTable"/>.</summary>
    private static string RowsFrom(string rows, string join)
        => $"""
            @t AS t
             {join} {rows}
                ON row.PeriodKey = t.PeriodKey AND row.TableInstanceId = t.InstanceId AND row.IsDeleted = 0
            """;

    private static object[] InstanceParameters(List<int> keys, List<long> instanceIds)
        => [Json("@periods", List(keys.Distinct())), Json("@instances", List(instanceIds.Distinct()))];

    /// <summary>The month's run that really gave the document numbers: a document one before a project one, newer before older.</summary>
    private static List<YearRun> RunsOf(List<YearKeyRow> keyRows, List<CurrentRunRow> current)
        => [.. keyRows
            .GroupBy(r => r.PeriodKey)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var ids = g.Select(r => r.CalculationRunId).ToHashSet();
                var run = current.Where(c => ids.Contains(c.Id))
                    .OrderByDescending(c => c.DocumentId is not null)
                    .ThenByDescending(c => c.Id)
                    .First();
                return new YearRun(g.Key, run.Id, Utc(run.FinishedAt));
            })];

    /// <summary>
    /// Methodology numbers with values (the overview for export or a table page); <c>slice</c> - the instances of the page's table
    /// (plus numbers without an instance), <c>null</c> - the whole document.
    /// </summary>
    private async Task<List<YearResult>> ResultValuesAsync(
        long documentId, List<RunGroup> groups, List<long>? slice, CancellationToken ct)
    {
        // ⚠ CRY01: raw SQL, not LINQ - EF's parameterized lists gave a seek by PeriodKey only (see the keys above).
        // Page: the (period, run) pairs drive a LOOP seek by the DocRun key down to Kind and TableInstanceId - only the
        // numbers of the page's instances are read (synthetic: 3 671 → 768 reads), not all numbers of the document for the year.
        // ⛔ F182: two branches (without an instance; one seek for each instance), not "IS NULL OR EXISTS": that one read every number of
        // the document and looked into the table of instances for each of them (481 thousand reads instead of 4 thousand).
        const string Projection = """
            r.PeriodKey, r.MethodologyVersionId, r.TableInstanceId, r.SourceRowKey, r.OutputCode,
                   CAST(r.SubstanceEntryId AS bigint) AS SubstanceEntryId, r.UnitId, r.Value
            """;
        var kept = new List<YearResult>();
        foreach (var group in groups)
        {
            var sql = slice is null
                ? $"""
                    {RunTable}SELECT {Projection}
                      FROM {OutputsFrom(group)}
                     ORDER BY r.PeriodKey, r.Id
                    """
                : $"""
                    {RunTable}DECLARE @i TABLE (Id bigint NOT NULL PRIMARY KEY);
                    INSERT INTO @i (Id) SELECT [value] FROM OPENJSON(@instances);

                    SELECT x.PeriodKey, x.MethodologyVersionId, x.TableInstanceId, x.SourceRowKey, x.OutputCode, x.SubstanceEntryId, x.UnitId, x.Value
                      FROM (SELECT {Projection}, r.Id
                              FROM {OutputsFrom(group)} AND r.TableInstanceId IS NULL
                            UNION ALL
                            SELECT {Projection}, r.Id
                              FROM @i AS i CROSS JOIN {OutputsFrom(group)} AND r.TableInstanceId = i.Id) AS x
                     ORDER BY x.PeriodKey, x.Id
                    """;
            object[] parameters = slice is null
                ? RunParameters(documentId, group)
                : [.. RunParameters(documentId, group), Json("@instances", List(slice.Distinct()))];
            kept.AddRange(await db.Database
                .SqlQueryRaw<YearResult>(sql, parameters)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        // A month wholly belongs to one group, so a stable ordering by month preserves the Id order inside.
        return [.. kept.OrderBy(r => r.PeriodKey)];
    }

    /// <summary>
    /// Number keys of the document (aggregate, without values). ⚠ Raw SQL driven by <see cref="RunTable"/>, not LINQ: EF's parameterized
    /// <c>IN (@p…)</c> gave a seek by PeriodKey only over ALL partitions, with DocumentId as a residual filter (CRY01).
    /// </summary>
    /// <remarks>
    /// HASH GROUP: the server takes the runs for one row and gives memory for a small sort, which then writes all numbers of a large
    /// document to tempdb. There are few keys, so a hash table of them fits. Nobody relies on the order of the keys.
    /// </remarks>
    private async Task<List<YearKeyRow>> KeyRowsAsync(
        long documentId, List<RunGroup> groups, CancellationToken ct)
    {
        var keyRows = new List<YearKeyRow>();
        foreach (var group in groups)
        {
            var sql = $"""
                {RunTable}SELECT r.PeriodKey, r.CalculationRunId, r.TableInstanceId, r.MethodologyVersionId, r.OutputCode, COUNT(*) AS Count
                  FROM {OutputsFrom(group)}
                 GROUP BY r.PeriodKey, r.CalculationRunId, r.TableInstanceId, r.MethodologyVersionId, r.OutputCode
                OPTION (HASH GROUP)
                """;
            keyRows.AddRange(await db.Database
                .SqlQueryRaw<YearKeyRow>(sql, RunParameters(documentId, group))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return keyRows;
    }

    /// <summary>
    /// Cache entry key of <see cref="CalculationYearResultsCache"/> (CRY03): the document, the periods, the current runs of EACH period
    /// and the fingerprint of the document instances for those periods (PeriodKey, Id, TableDefId, SheetCopyId).
    /// </summary>
    /// <remarks>
    /// ⛔ What the numeric part of the summary depends on: the <c>calc.CalculationResult</c> rows of the current runs (unchanged
    /// after the run became current - new numbers come from a new run with a new Id) and the join with
    /// <c>doc.TableInstance</c> (group = table + sheet copy; the list of known instances). A version transfer changes the instance's
    /// TableDefId, the composition of sheets - the instances; both are in the fingerprint. The fingerprint is one
    /// <c>UQ_TableInstance</c> seek (hundreds of rows), SHA-256 instead of kilobytes of key text.
    /// </remarks>
    private async Task<string> YearResultsKeyAsync(
        long documentId, List<int> keys, Dictionary<int, HashSet<long>> effective, CancellationToken ct)
    {
        var sql = $"""
            SELECT ti.PeriodKey, ti.Id, ti.TableDefId, ti.SheetCopyId
              FROM doc.TableInstance AS ti {InstanceSeek}
             WHERE ti.PeriodKey IN ({List(keys)}) AND ti.DocumentId = @documentId
            """;
        var instances = await db.Database
            .SqlQueryRaw<InstanceFingerprintRow>(sql, new SqlParameter("@documentId", documentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var text = new System.Text.StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $"d{documentId}");
        foreach (var key in keys)
        {
            text.Append(CultureInfo.InvariantCulture, $"|p{key}:{string.Join(',', effective[key].Order())}");
        }

        foreach (var i in instances.OrderBy(i => i.PeriodKey).ThenBy(i => i.Id))
        {
            text.Append(CultureInfo.InvariantCulture, $"|i{i.PeriodKey}.{i.Id}.{i.TableDefId}.{i.SheetCopyId}");
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
        return "cry:" + documentId.ToString(CultureInfo.InvariantCulture) + ":" + Convert.ToHexString(hash);
    }

    /// <summary>
    /// Summary: methodology numbers grouped in SQL to the table output (definition + sheet copy) with a month mask, and
    /// numbers without an instance (before D-401) - raw: their owner depends on the month. Without narrowing and without the reader's
    /// instance list - this is what is cached (CRY03).
    /// </summary>
    private async Task<(List<AggregateResultRow> Lines, List<YearResult> Legacy)> LoadAggregateResultsAsync(
        long documentId, List<RunGroup> groups, CancellationToken ct)
    {
        var lines = new List<AggregateResultRow>();
        var legacy = new List<YearResult>();
        foreach (var group in groups)
        {
            // The instances of the document in these periods are the build side of a HASH join: with a free join and an estimate of one pair
            // (SQL Server before 2019) the plan read them all again for each number (961 thousand reads instead of 1.1 thousand). The document
            // is a part of the seek: by the period alone the instances of ALL documents were read.
            // HASH GROUP as for the keys: a sort of all numbers in a small memory writes them to tempdb several times.
            var instances = group.Snapshot
                ? "INNER HASH JOIN arc.TableInstance AS i"
                : $"INNER LOOP JOIN doc.TableInstance AS i {InstanceSeek}";
            var sql = $"""
                {RunTable}SELECT MIN(r.TableInstanceId) AS TableInstanceId, r.MethodologyVersionId, r.SourceRowKey, r.OutputCode,
                       CAST(r.SubstanceEntryId AS bigint) AS SubstanceEntryId, r.UnitId,
                       {MonthMask("r.PeriodKey")} AS Months
                  FROM (SELECT i.PeriodKey, i.Id, i.TableDefId, i.SheetCopyId
                          FROM (SELECT DISTINCT PeriodKey FROM @k) AS p
                         {instances} ON i.PeriodKey = p.PeriodKey AND i.DocumentId = @documentId) AS ti
                 RIGHT HASH JOIN
                       (SELECT r.PeriodKey, r.TableInstanceId, r.MethodologyVersionId, r.SourceRowKey, r.OutputCode, r.SubstanceEntryId, r.UnitId
                          FROM {OutputsFrom(group)} AND r.TableInstanceId IS NOT NULL) AS r
                    ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                 GROUP BY ti.TableDefId, ti.SheetCopyId, r.MethodologyVersionId, r.SourceRowKey, r.OutputCode,
                          r.SubstanceEntryId, r.UnitId
                OPTION (HASH GROUP)
                """;
            lines.AddRange(await db.Database
                .SqlQueryRaw<AggregateResultRow>(sql, RunParameters(documentId, group))
                .ToListAsync(ct)
                .ConfigureAwait(false));

            // Numbers without an instance: a seek by the DocRun key down to TableInstanceId IS NULL (CRY01), like the keys above.
            var legacySql = $"""
                {RunTable}SELECT r.PeriodKey, r.MethodologyVersionId, r.TableInstanceId, r.SourceRowKey, r.OutputCode,
                       CAST(r.SubstanceEntryId AS bigint) AS SubstanceEntryId, r.UnitId, CAST(0 AS decimal(34,16)) AS Value
                  FROM {OutputsFrom(group)} AND r.TableInstanceId IS NULL
                """;
            legacy.AddRange(await db.Database
                .SqlQueryRaw<YearResult>(legacySql, RunParameters(documentId, group))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        return (lines, legacy);
    }

    /// <summary>
    /// The summary aggregate - outputs with a month mask, merged by (representative instance, version, row, output, substance,
    /// unit) in order of first appearance; an instance outside the query list (deleted) is <c>-1</c>, as in the raw read:
    /// the table is not set. Live, not cached: depends on the query's instance list.
    /// </summary>
    private static List<YearResultMonths> AggregateResultMonths(YearResultsEntry entry, List<long> instanceIds)
    {
        var lines = new Dictionary<(long Instance, int Version, string? Row, string Output, long? Substance, int Unit), int>();
        foreach (var row in entry.Lines)
        {
            var key = (row.TableInstanceId, row.MethodologyVersionId, row.SourceRowKey, row.OutputCode, row.SubstanceEntryId, row.UnitId);
            lines[key] = lines.GetValueOrDefault(key) | row.Months;
        }

        var known = instanceIds.ToHashSet();
        return [.. lines.Select(kv => new YearResultMonths(
            kv.Value, kv.Key.Version, known.Contains(kv.Key.Instance) ? kv.Key.Instance : -1, kv.Key.Row, kv.Key.Output,
            kv.Key.Substance, kv.Key.Unit))];
    }

    /// <summary>Calculated formula cells of the template with values (page instances or the whole document).</summary>
    private async Task<List<YearFormulaCell>> FormulaCellValuesAsync(
        long documentId, List<int> keys, HashSet<int> archived, List<long> instanceIds, int limit, CancellationToken ct)
    {
        var cells = new List<FormulaCellRow>();
        foreach (var (part, archive) in Parts(keys, archived))
        {
            var t = Tables(archive);
        // ⚠ Rows - by a seek over instances, cells - by a seek on (PeriodKey, TableRowId) of each row: the cost depends on
        // the size of the table (document), not of the whole partition. IsCalculated is in the predicate but not in the index key -
        // a row reads all its cells (see 02-contracts.md, "Calculation results for the year", on the filtered index).
        // Rows - IX_TableRow_Live (CRY01): without a key lookup for IsDeleted on each row.
            var sql = $"""
                {InstanceTable}SELECT TOP (@limit) row.PeriodKey, row.TableInstanceId, row.RowKey, c.ColumnDefId, c.ValueNumeric
                  FROM {RowsFrom(t.LiveRows, t.Join)}
                 {t.Join} {t.Cells}
                    ON c.PeriodKey = row.PeriodKey AND c.TableRowId = row.Id
                 WHERE c.IsCalculated = 1 AND c.IsEmpty = 0 AND c.ValueNumeric IS NOT NULL
                """;
            object[] parameters = [new SqlParameter("@limit", limit + 1), .. InstanceParameters(part, instanceIds)];
            cells.AddRange(await db.Database.SqlQueryRaw<FormulaCellRow>(sql, parameters).ToListAsync(ct).ConfigureAwait(false));
        }

        ThrowIfOverCeiling(cells.Count, limit, documentId, keys[0]);
        return cells.ConvertAll(c => new YearFormulaCell(c.PeriodKey, c.TableInstanceId, c.RowKey, c.ColumnDefId, c.ValueNumeric));
    }

    /// <summary>Summary: formula cells grouped in SQL to (table, row, column) with a month mask.</summary>
    private async Task<List<YearFormulaCellMonths>> AggregateFormulaCellsAsync(
        long documentId, List<int> keys, HashSet<int> archived, List<long> instanceIds, int limit, CancellationToken ct)
    {
        var rows = new List<AggregateFormulaRow>();
        foreach (var (part, archive) in Parts(keys, archived))
        {
            var t = Tables(archive);
        // ⚠ CRY01, measurements (synthetic 20 × 1 000 × 12): rows - IX_TableRow_Live, not UQ_TableRow_Key, because the latter has no
        // IsDeleted and each of the 240 thousand rows paid a key lookup - doc.TableRow reads 498 thousand → 2.7 thousand. Cells are
        // still a seek in PK_CellValue per row (513 thousand reads): a filtered index by IsCalculated is a separate decision
        // (write cost of calculated cells +21-25 %, CRY01 measurements).
            var sql = $"""
                SELECT MIN(ti.Id) AS TableInstanceId, row.RowKey, c.ColumnDefId,
                       {MonthMask("c.PeriodKey")} AS Months,
                       COUNT_BIG(*) AS Cells
                  FROM {t.Instances}
                 {t.Join} {t.LiveRows}
                    ON row.PeriodKey = ti.PeriodKey AND row.TableInstanceId = ti.Id
                 {t.Join} {t.Cells}
                    ON c.PeriodKey = row.PeriodKey AND c.TableRowId = row.Id
                 WHERE ti.PeriodKey IN ({List(part)})
                   AND ti.DocumentId = @documentId
                   AND row.IsDeleted = 0
                   AND c.IsCalculated = 1 AND c.IsEmpty = 0 AND c.ValueNumeric IS NOT NULL
                 GROUP BY ti.TableDefId, ti.SheetCopyId, row.RowKey, c.ColumnDefId
                """;
            // ⚠ Without the instance list in the query text: the optimizer placed OPENJSON in a semi-join AFTER the join with
            // cells (JSON parsing per cell - 1.8-2.0 s versus ~0.5 s). The document's instances for the year are anyway
            // all its instances of these periods; groups outside the builder's list (instance ceiling) are dropped here.
            rows.AddRange(await db.Database
                .SqlQueryRaw<AggregateFormulaRow>(sql, new SqlParameter("@documentId", documentId))
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        ThrowIfOverCeiling(rows.Sum(r => r.Cells), limit, documentId, keys[0]);

        var known = instanceIds.ToHashSet();
        return [.. rows.Where(r => known.Contains(r.TableInstanceId))
            .Select(r => new YearFormulaCellMonths(r.Months, r.TableInstanceId, r.RowKey, r.ColumnDefId))];
    }

    /// <summary>
    /// Month mask of the group: the month bit is <c>MAX(CASE …)</c> for each of the 12 months. Not <c>SUM(DISTINCT POWER(…))</c>:
    /// a DISTINCT aggregate forced SQL to sort every group (measurements: ~1 s CPU for 240 thousand numbers).
    /// </summary>
    private static string MonthMask(string periodKey)
        => "(" + string.Join(" + ", Enumerable.Range(1, 12).Select(m =>
            $"MAX(CASE WHEN {periodKey} % 100 = {m.ToString(CultureInfo.InvariantCulture)} THEN {(1 << (m - 1)).ToString(CultureInfo.InvariantCulture)} ELSE 0 END)")) + ")";

    private static string List(IEnumerable<int> values) => string.Join(',', values.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    private static string List(IEnumerable<long> values) => string.Join(',', values.Select(v => v.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Entry of <see cref="CalculationYearResultsCache"/>: raw (before narrowing) numeric facts of the document summary.</summary>
    internal sealed record YearResultsEntry(List<YearKeyRow> Keys, List<AggregateResultRow> Lines, List<YearResult> Legacy)
    {
        /// <summary>Entry size for the cache ceiling - the number of fact rows.</summary>
        public long Size => (long)Keys.Count + Lines.Count + Legacy.Count;
    }

    /// <summary>Document instance for the cache key fingerprint.</summary>
    private sealed record InstanceFingerprintRow(int PeriodKey, long Id, int TableDefId, long? SheetCopyId);

    /// <summary>Number key (aggregate).</summary>
    internal sealed record YearKeyRow(
        int PeriodKey, long CalculationRunId, long? TableInstanceId, int MethodologyVersionId, string OutputCode, int Count);

    /// <summary>Methodology output with a month mask (summary aggregate).</summary>
    internal sealed record AggregateResultRow(
        long TableInstanceId, int MethodologyVersionId, string? SourceRowKey, string OutputCode, long? SubstanceEntryId,
        int UnitId, int Months);

    /// <summary>Value of a caption column (query projection).</summary>
    private sealed record LabelCellRow(
        int PeriodKey, long TableInstanceId, string RowKey, int ColumnDefId, string? ValueString, long? EntryId, decimal? ValueNumeric);

    /// <summary>Calculated formula cell (query projection).</summary>
    private sealed record FormulaCellRow(int PeriodKey, long TableInstanceId, string RowKey, int ColumnDefId, decimal ValueNumeric);

    /// <summary>Formula cell with a month mask (summary aggregate).</summary>
    private sealed record AggregateFormulaRow(long TableInstanceId, string RowKey, int ColumnDefId, int Months, long Cells);

    private static DateTime? Utc(DateTime? value)
        => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;

    /// <summary>Above the ceiling - a refusal with the same code as reading a single period (D2-05), not a truncation.</summary>
    private static void ThrowIfOverCeiling(long count, int limit, long documentId, int periodKey)
    {
        if (count <= limit)
        {
            return;
        }

        throw new BusinessRuleException(
            "ECR-CALC-0422",
            $"Чисел документа {documentId} за рік більше за {limit}: показати їх частково означало б показати хибні суми.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-CALC-0422.resultsTooLarge",
                ["documentId"] = documentId,
                ["periodKey"] = periodKey,
                ["max"] = limit,
            });
    }
}
