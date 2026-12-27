// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LostFormulas.cs
using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-missed-month-looks-current: the formulas of an edit were not worked out, so the sheets that hold them are out of date, in each month
/// where a formula would have been calculated.
/// </summary>
/// <remarks>
/// An edit works its formulas out without a run, so nothing said that they are old: the journal of the month counts only against a run, and a
/// document with formulas only has none. The mark (<see cref="CellChangeOrigins.FormulasNotWorkedOut"/>) needs no run and no methodology.
/// It is taken away by a run that starts later, and only by a run: the job of the next edit works out the rows of its own edit, not those
/// that were lost. That job asks for the run (<see cref="EditAutoRecalculation.OnLostFormulasAsync"/>).
/// <para>
/// F216: a calculation of one sheet alone leaves the same behind. The formulas of the other sheets that read its new numbers are not worked out
/// (<see cref="OnSheetCalculatedAloneAsync"/>).
/// </para>
/// </remarks>
public sealed partial class ReaderMonthMarks
{
    private sealed record SheetOfMonth(int PeriodKey, int SheetDefId);

    /// <param name="DocumentId">Document; <c>null</c> - there is no such table instance.</param>
    /// <param name="Months">The months with commas between them; <c>null</c> - none.</param>
    private sealed record LostOfDocument(long? DocumentId, string? Months);

    /// <summary>
    /// The document of an edit, and its months from the first to the last whose formulas were lost and that no run has calculated since. One
    /// command: the job of an edit has to ask for the document anyway, so an edit without a mark pays one seek and no command for the answer.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="tableInstanceId">Table instance of the edit; 0 - the document is given.</param>
    /// <param name="periodKey">Month of the table instance.</param>
    /// <param name="documentId">Document, if there is no table instance.</param>
    /// <param name="first">First month.</param>
    /// <param name="last">Last month.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<(long DocumentId, IReadOnlySet<int> Lost)> LostFormulasOfEditAsync(
        EcrDbContext db, long tableInstanceId, int periodKey, long documentId, int first, int last, CancellationToken ct)
    {
        var found = await db.Database
            .SqlQuery<LostOfDocument>(FormattableStringFactory.Create(
                $$"""
                SELECT d.Id AS DocumentId,
                       -- FOR XML PATH glues the months: the oldest server is 2016 (D-101).
                       (SELECT CONCAT(N',', lost.PeriodKey)
                          FROM (SELECT DISTINCT m.PeriodKey
                                  FROM {{LostFormulas("d.Id")}}) AS lost
                           FOR XML PATH(N'')) AS Months
                  FROM (SELECT IIF({4} = 0, {0}, (SELECT i.DocumentId FROM doc.TableInstance AS i WHERE i.Id = {4} AND i.PeriodKey = {5})) AS Id) AS d
                """,
                documentId, first, last, CellChangeOrigins.FormulasNotWorkedOut, tableInstanceId, periodKey))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return (
            found[0].DocumentId ?? 0,
            (found[0].Months ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(m => int.Parse(m, CultureInfo.InvariantCulture)).ToHashSet());
    }

    /// <summary>The marks <c>m</c> of a document in the months 1 to 2 that count: no run has started since. Parameter 3 is the origin.</summary>
    private static string LostFormulas(string document = "{0}") => $$"""
        aud.RowChange AS m WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey)))
                 WHERE m.DocumentId = {{document}} AND m.PeriodKey BETWEEN {1} AND {2} AND m.Origin = {3}
                   AND {{StaleFormulaRegistries.NoRunSince(
                       "m", "(SELECT pd.ProjectId FROM doc.Document AS pd WHERE pd.Id = m.DocumentId)", "m.DocumentId", "m.PeriodKey")}}
        """;

    /// <summary>Marks the sheets of the formulas that the lost job would have worked out in the year, each in its month.</summary>
    private async Task MarkFormulasAsync(
        long documentId, int year, List<(int PeriodKey, int ColumnDefId)> edited, List<(int PeriodKey, CrossPeriodSource Source)> sources,
        CancellationToken ct)
    {
        var sheets = await SheetsBehindAsync(documentId, year, edited, sources, alone: null, ct).ConfigureAwait(false);
        if (sheets.Count == 0)
        {
            return;
        }

        sheets.ExceptWith(await MarkedFormulasAsync(documentId, (year * 100) + 1, (year * 100) + 99, ct).ConfigureAwait(false));
        await MarkBehindAsync(documentId, sheets, at: null, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// F216: one sheet was calculated alone and its formulas have other numbers now. The sheets whose formulas read them, directly or through others, hold
    /// what they read before: they are marked, until a run that calculates them. Call it in the transaction of the numbers, if they have one.
    /// </summary>
    /// <remarks>
    /// Another month is marked only if it comes later and the run is a step of a year. The numbers a month reads of a later one, and after a run of one month
    /// of any other, are worked out by the job that <see cref="CrossPeriodFanOut"/> asks for. That job is no run and would leave the mark there for good.
    /// The sheet itself is not marked: it has its numbers, and in a later month it is calculated by its own step of the year. An approved sheet is marked
    /// as well: its number stays, and the run of the document that ends the mark says whether it would be another one today. One question for a month
    /// of the run, however many cells it wrote; none if no number changed.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Month of the run.</param>
    /// <param name="sheetDefId">The sheet.</param>
    /// <param name="columnDefIds">Columns of formulas with other numbers.</param>
    /// <param name="laterMonths">Nobody asks for the later months that read the numbers (<see cref="RecalculationJob.WakesLaterReaders"/> is false).</param>
    /// <param name="year">The year in memory the run is a step of; <c>null</c> - it has a start of its own.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task OnSheetCalculatedAloneAsync(
        long documentId, int periodKey, int sheetDefId, IReadOnlyCollection<int> columnDefIds, bool laterMonths, YearInMemory? year, CancellationToken ct)
    {
        if (metadata is null || columnDefIds.Count == 0)
        {
            return;
        }

        var sheets = await SheetsBehindAsync(
                documentId, periodKey / 100, [.. columnDefIds.Select(c => (periodKey, c))], sources: [], sheetDefId, ct)
            .ConfigureAwait(false);
        sheets.RemoveWhere(s => s.PeriodKey < periodKey || (s.PeriodKey > periodKey && !laterMonths));

        // A month of a year in memory that has not had its turn: its run started before now, so the mark has to be older (YearInMemory).
        foreach (var part in sheets.GroupBy(s => year?.Done.Contains(s.PeriodKey) == false).ToList())
        {
            await MarkBehindAsync(documentId, [.. part], at: part.Key ? year?.Before : null, ct).ConfigureAwait(false);
        }
    }

    private async Task MarkBehindAsync(long documentId, HashSet<SheetOfMonth> sheets, DateTime? at, CancellationToken ct)
    {
        if (sheets.Count > 0)
        {
            await OutOfDateMarks
                .MarkAsync(
                    db, clock, projectId: 0, // Asked only for an origin that needs a run.
                    [.. sheets.Select(s => new OutOfDateMarks.SheetMonth(documentId, s.PeriodKey, s.SheetDefId))],
                    CellChangeOrigins.FormulasNotWorkedOut, ct, at: at)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The sheets with a formula that <see cref="LostTablesAsync"/> finds, by month.</summary>
    private async Task<HashSet<SheetOfMonth>> SheetsBehindAsync(
        long documentId, int year, List<(int PeriodKey, int ColumnDefId)> edited, List<(int PeriodKey, CrossPeriodSource Source)> sources,
        int? alone, CancellationToken ct)
    {
        var months = await MonthsOfDocument.ReadAsync(db, documentId, year, ct).ConfigureAwait(false);
        if (months.Count == 0)
        {
            return [];
        }

        var versionOf = months.GroupBy(m => m.PeriodKey).ToDictionary(g => g.Key, g => g.Max(m => m.TemplateVersionId));
        var lost = await LostTablesAsync(documentId, versionOf, months[0].IsMonth, edited, sources, alone, ct).ConfigureAwait(false);
        if (lost.Count == 0)
        {
            return [];
        }

        var tables = lost.Select(l => l.TableDefId).ToHashSet();
        var sheetOf = await db.TableDefs
            .AsNoTracking()
            .Where(t => tables.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.SheetDefId, ct)
            .ConfigureAwait(false);
        return [.. lost.Where(l => sheetOf.ContainsKey(l.TableDefId)).Select(l => new SheetOfMonth(l.PeriodKey, sheetOf[l.TableDefId]))];
    }

    /// <summary>
    /// The sheets that have the mark already: a formula that fails for good would write one with every edit. ⛔ Not while a calculation runs: it
    /// may have read the values of before this edit, and the mark that is older than its start goes with it. Nor a mark older than the submission
    /// of the sheet: the submission has calculated it, so the approval has to see the new loss.
    /// </summary>
    /// <remarks>
    /// A submission that is not committed yet shows only by its lock of the sheet or of a copy, which it holds from before its reading to its end. The locks
    /// are looked at first and the states in the next statement: a submission that ends between the two is seen by one of them. Nobody waits. An approval or
    /// a return holds the lock too: one mark too many then. Price: one look at a lock for a marked sheet and each of its copies.
    /// </remarks>
    private Task<List<SheetOfMonth>> MarkedFormulasAsync(long documentId, int from, int to, CancellationToken ct)
        => db.Database
            .SqlQuery<SheetOfMonth>(FormattableStringFactory.Create(
                $$"""
                SET NOCOUNT ON;
                DECLARE @found TABLE (PeriodKey int NOT NULL, SheetDefId int NOT NULL, ChangedAt datetime2(3) NOT NULL, IsHeld bit NOT NULL,
                                      PRIMARY KEY (PeriodKey, SheetDefId));
                INSERT INTO @found (PeriodKey, SheetDefId, ChangedAt, IsHeld)
                SELECT f.PeriodKey, f.SheetDefId, f.ChangedAt,
                       CASE WHEN EXISTS (
                            SELECT 1
                              FROM (SELECT CAST(NULL AS bigint) AS CopyId
                                     UNION ALL
                                    SELECT c.Id FROM doc.DocumentSheet AS c
                                      JOIN cfg.SheetDef AS named ON named.Id = c.SheetDefId
                                      JOIN cfg.SheetDef AS sheet ON sheet.Id = f.SheetDefId AND sheet.Code = named.Code
                                     WHERE c.DocumentId = {0} AND c.CopyOfId IS NOT NULL) AS o
                             WHERE APPLOCK_TEST(N'public', {{SheetEditGate.ResourceSql("{0}", "f.SheetDefId", "f.PeriodKey", "o.CopyId")}},
                                                N'Shared', N'Session') = 0) THEN 1 ELSE 0 END
                  FROM (SELECT m.PeriodKey, t.SheetDefId, MAX(m.ChangedAt) AS ChangedAt
                          FROM (SELECT m.PeriodKey, m.TableDefId, m.ChangedAt
                                  FROM {{LostFormulas()}}) AS m
                          JOIN cfg.TableDef AS t ON t.Id = m.TableDefId
                         GROUP BY m.PeriodKey, t.SheetDefId) AS f;

                SELECT found.PeriodKey AS PeriodKey, found.SheetDefId AS SheetDefId
                  FROM @found AS found
                 WHERE found.IsHeld = 0
                   AND NOT EXISTS (SELECT 1 FROM itg.JobProgress AS w
                                    WHERE w.State = 'Running' AND w.JobCode = {4} AND (w.DocumentId = {0} OR w.DocumentId IS NULL))
                   AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS st
                                    WHERE st.DocumentId = {0} AND st.PeriodKey = found.PeriodKey AND st.SheetDefId = found.SheetDefId
                                      AND st.SubmittedAt > found.ChangedAt)
                """,
                documentId, from, to, CellChangeOrigins.FormulasNotWorkedOut, typeof(IRecalculationJob).FullName!))
            .ToListAsync(ct);

    /// <summary>What the formulas of a template version read.</summary>
    private sealed record Graph(TemplateVersionSnapshot Snapshot, bool OfYear, List<Edge> Edges)
    {
        public ILookup<int, int> ColumnsOfTable { get; } = ReaderMonthMarks.ColumnsOfTable(Snapshot);

        public ILookup<int?, Edge> OfColumn { get; } = Edges.ToLookup(e => e.ReadColumnDefId);

        public ILookup<int, Edge> OfTable { get; } = Edges.Where(e => e.ReadColumnDefId is null).ToLookup(e => e.ReadTableDefId);
    }

    /// <summary>The tables with a formula that is calculated from the edit, directly or through others, by month.</summary>
    /// <remarks>
    /// F-c, F184: after a move "from month" the months of a year stand on two versions. Each month is calculated by the formulas of its own one, whichever
    /// version the column it reads is of, and its mark names a table that it has.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="versionOf">Template version of each month that has tables.</param>
    /// <param name="byMonths">The project goes by months; in any other every period keeps all its numbers, whatever the layout.</param>
    /// <param name="edited">Edited cells: month they are kept under, column.</param>
    /// <param name="sources">Months that were put off, each with a column of another month it is calculated from.</param>
    /// <param name="alone">
    /// The sheet that was calculated alone: the columns are its formulas with a new number, not cells typed by a person, and the way does not go on through
    /// it. Another month is behind only if it reads one of them itself: what it reads of a sheet that is behind here is asked when that sheet is calculated,
    /// and its number may stay as it is. <c>null</c> - an edit.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<HashSet<(int PeriodKey, int TableDefId)>> LostTablesAsync(
        long documentId, Dictionary<int, int> versionOf, bool byMonths, List<(int PeriodKey, int ColumnDefId)> edited,
        List<(int PeriodKey, CrossPeriodSource Source)> sources, int? alone, CancellationToken ct)
    {
        var months = versionOf.Keys.ToHashSet();
        var columns = edited.Select(e => e.ColumnDefId).Concat(sources.Select(s => s.Source.ColumnDefId)).ToHashSet();
        var versions = await VersionsOfAsync(new EditPass([]), columns, ct).ConfigureAwait(false);
        var graphs = new SortedDictionary<int, Graph>();
        foreach (var id in versions.Values.Union(versionOf.Values).Order().ToList())
        {
            graphs[id] = new Graph(
                await metadata!.GetAsync(id, ct).ConfigureAwait(false), byMonths && layouts?.IsYearVersion(id) == true, await EdgesAsync(id, ct).ConfigureAwait(false));
        }

        // Asked only for a document that stands, or whose edit was made, on two versions.
        var renames = await VersionCounterpart
            .RenamesAsync(graphs.Count > 1 ? new ColumnRenameMap(db) : null, documentId, ct)
            .ConfigureAwait(false);
        var counterparts = new Dictionary<(int From, int TableDefId, int To), VersionCounterpart?>();

        var calculated = graphs.Values
            .SelectMany(g => g.Snapshot.Sheets).Where(s => s.Id == alone).SelectMany(s => s.Tables).Select(t => t.Id).ToHashSet();

        // F180: an edited column that is kept once a year is read by the formulas of every month, as CrossPeriodReaders.ReadsRoutedInput says it.
        var routed = (await SharedMonthColumns.RoutedAsync(router, [documentId], ct).ConfigureAwait(false)).Contains(documentId);
        var tables = new HashSet<(int, int)>();
        var written = new HashSet<(int Month, int ColumnDefId)>();
        var next = new Queue<(int Month, int Version, int ColumnDefId, bool Typed)>(
            edited.Where(e => versions.ContainsKey(e.ColumnDefId)).Select(e => (e.PeriodKey, versions[e.ColumnDefId], e.ColumnDefId, true)));
        foreach (var reader in sources.Where(s => versions.ContainsKey(s.Source.ColumnDefId)).ToLookup(s => s.PeriodKey, s => s.Source))
        {
            foreach (var ofVersion in reader.ToLookup(s => versionOf.GetValueOrDefault(reader.Key, versions[s.ColumnDefId])))
            {
                var there = ofVersion
                    .Select(s => In(versions[s.ColumnDefId], s.ColumnDefId, ofVersion.Key) is { } at
                        ? s with { TableDefId = at.TableDefId, ColumnDefId = at.ColumnDefId }
                        : (CrossPeriodSource?)null)
                    .OfType<CrossPeriodSource>()
                    .ToList();
                foreach (var columnId in WrittenFrom(there, reader.Key % 100, graphs[ofVersion.Key].Edges, graphs[ofVersion.Key].Snapshot))
                {
                    Write(reader.Key, ofVersion.Key, columnId);
                }
            }
        }

        while (next.TryDequeue(out var read))
        {
            foreach (var (version, graph) in graphs)
            {
                if (In(read.Version, read.ColumnDefId, version) is not { } at)
                {
                    continue;
                }

                var ofEveryMonth = alone is null && read.Typed && !graph.OfYear
                    && SharedMonthColumns.IsShared(router, ofYearVersion: false, routed, graph.Snapshot, graph.Snapshot.ColumnsById[at.ColumnDefId]);
                foreach (var edge in graph.OfColumn[at.ColumnDefId].Concat(graph.OfTable[at.TableDefId]))
                {
                    HashSet<int> readers = graph.OfYear ? [read.Month]
                        : ofEveryMonth && edge is { Kind: SameCell, PeriodOffset: null or 0 } ? months
                        : ofEveryMonth ? [.. months.Where(m => CrossPeriodReaders.ReadsKeptOncePerYear(edge.Kind, edge.PeriodOffset, m % 100, read.Month % 100))]
                        : MonthsOf(edge, read.Month, months);
                    foreach (var month in readers)
                    {
                        if (alone is not null && !read.Typed && month != read.Month)
                        {
                            continue;
                        }

                        // A month that has no table of its own is taken for one of the version that was edited.
                        if (versionOf.GetValueOrDefault(month, read.Version) != version)
                        {
                            continue;
                        }

                        foreach (var columnId in WrittenBy(edge, graph.ColumnsOfTable))
                        {
                            Write(month, version, columnId);
                        }
                    }
                }
            }
        }

        return tables;

        void Write(int month, int version, int columnId)
        {
            var graph = graphs[version];
            if (!graph.Snapshot.ColumnsById.TryGetValue(columnId, out var column) || calculated.Contains(column.TableDefId))
            {
                return;
            }

            // A year page keeps a month column under its own month and everything else under the first one.
            var kept = !graph.OfYear ? month
                : column is { IsMonthColumn: true, MonthNumber: { } number } ? (month / 100 * 100) + number
                : months.Min();
            if (written.Add((kept, columnId)))
            {
                tables.Add((kept, column.TableDefId));
                next.Enqueue((kept, version, columnId, false));
            }
        }

        // The same column in another version, with its table; null - it has none there.
        (int TableDefId, int ColumnDefId)? In(int from, int columnId, int to)
        {
            if (!graphs[from].Snapshot.ColumnsById.TryGetValue(columnId, out var column))
            {
                return null;
            }

            if (from == to)
            {
                return (column.TableDefId, columnId);
            }

            var key = (from, column.TableDefId, to);
            if (!counterparts.TryGetValue(key, out var counterpart))
            {
                counterparts[key] = counterpart = VersionCounterpart.Of(graphs[from].Snapshot, column.TableDefId, graphs[to].Snapshot, renames);
            }

            return counterpart is not null && counterpart.Columns.TryGetValue(columnId, out var other) ? (counterpart.TableDefId, other) : null;
        }
    }

    /// <summary>The months whose formulas read the month <paramref name="read"/> through the edge (the rule of <see cref="CrossPeriodReaders"/>).</summary>
    private static HashSet<int> MonthsOf(Edge edge, int read, HashSet<int> months)
        => edge switch
        {
            { Kind: FixedPeriod } => edge.PeriodOffset == read % 100 ? months : [],
            { PeriodOffset: { } offset } when offset != 0 => months.Contains(read - offset) ? [read - offset] : [],
            _ => [read],
        };
}
