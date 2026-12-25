// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.LostFormulas.cs
using System.Runtime.CompilerServices;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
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
/// that were lost. That job asks for the run (<see cref="FormulaRecalculationJob"/>, <see cref="LostFormulaMonthsAsync"/>).
/// </remarks>
public sealed partial class ReaderMonthMarks
{
    private sealed record SheetOfMonth(int PeriodKey, int SheetDefId);

    /// <summary>Months of the document, from the first to the last, whose formulas were lost and that no run has calculated since. One seek.</summary>
    /// <param name="db">Context.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="first">First month.</param>
    /// <param name="last">Last month.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static Task<List<int>> LostFormulaMonthsAsync(EcrDbContext db, long documentId, int first, int last, CancellationToken ct)
        => db.Database
            .SqlQuery<int>(FormattableStringFactory.Create(
                $$"""
                SELECT DISTINCT m.PeriodKey AS Value
                  FROM {{LostFormulas}}
                """,
                documentId, first, last, CellChangeOrigins.FormulasNotWorkedOut))
            .ToListAsync(ct);

    /// <summary>The marks <c>m</c> of document 0 in the months 1 to 2 that count: no run has started since. Parameter 3 is the origin.</summary>
    private static readonly string LostFormulas = $$"""
        aud.RowChange AS m WITH (FORCESEEK (IX_RowChange_Document (DocumentId, PeriodKey)))
                 WHERE m.DocumentId = {0} AND m.PeriodKey BETWEEN {1} AND {2} AND m.Origin = {3}
                   AND {{StaleFormulaRegistries.NoRunSince(
                       "m", "(SELECT pd.ProjectId FROM doc.Document AS pd WHERE pd.Id = m.DocumentId)", "m.DocumentId", "m.PeriodKey")}}
        """;

    /// <summary>Marks the sheets of the formulas that the lost job would have worked out in the year, each in its month.</summary>
    private async Task MarkFormulasAsync(
        long documentId, int year, List<(int PeriodKey, int ColumnDefId)> edited, List<(int PeriodKey, CrossPeriodSource Source)> sources,
        CancellationToken ct)
    {
        var (from, to) = ((year * 100) + 1, (year * 100) + 99);
        var months = await db.TableInstances
            .AsNoTracking()
            .Where(i => i.DocumentId == documentId && i.PeriodKeyValue >= from && i.PeriodKeyValue <= to)
            .Select(i => i.PeriodKeyValue)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (months.Count == 0)
        {
            return;
        }

        var lost = await LostTablesAsync([.. months], edited, sources, ct).ConfigureAwait(false);
        if (lost.Count == 0)
        {
            return;
        }

        var tables = lost.Select(l => l.TableDefId).ToHashSet();
        var sheetOf = await db.TableDefs
            .AsNoTracking()
            .Where(t => tables.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => t.SheetDefId, ct)
            .ConfigureAwait(false);
        var sheets = lost.Where(l => sheetOf.ContainsKey(l.TableDefId)).Select(l => new SheetOfMonth(l.PeriodKey, sheetOf[l.TableDefId])).ToHashSet();
        sheets.ExceptWith(await MarkedFormulasAsync(documentId, from, to, ct).ConfigureAwait(false));
        if (sheets.Count > 0)
        {
            await OutOfDateMarks
                .MarkAsync(
                    db, clock, projectId: 0, // Asked only for an origin that needs a run.
                    [.. sheets.Select(s => new OutOfDateMarks.SheetMonth(documentId, s.PeriodKey, s.SheetDefId))],
                    CellChangeOrigins.FormulasNotWorkedOut, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The sheets that have the mark already: a formula that fails for good would write one with every edit. ⛔ Not while a calculation runs: it
    /// may have read the values of before this edit, and the mark that is older than its start goes with it.
    /// </summary>
    private Task<List<SheetOfMonth>> MarkedFormulasAsync(long documentId, int from, int to, CancellationToken ct)
        => db.Database
            .SqlQuery<SheetOfMonth>(FormattableStringFactory.Create(
                $$"""
                SELECT DISTINCT found.PeriodKey AS PeriodKey, t.SheetDefId AS SheetDefId
                  FROM (SELECT m.PeriodKey, m.TableDefId
                          FROM {{LostFormulas}}) AS found
                  JOIN cfg.TableDef AS t ON t.Id = found.TableDefId
                 WHERE NOT EXISTS (SELECT 1 FROM itg.JobProgress AS w
                                    WHERE w.State = 'Running' AND w.JobCode = {4} AND (w.DocumentId = {0} OR w.DocumentId IS NULL))
                """,
                documentId, from, to, CellChangeOrigins.FormulasNotWorkedOut, typeof(IRecalculationJob).FullName!))
            .ToListAsync(ct);

    /// <summary>The tables with a formula that is calculated from the edit, directly or through others, by month.</summary>
    private async Task<HashSet<(int PeriodKey, int TableDefId)>> LostTablesAsync(
        HashSet<int> months, List<(int PeriodKey, int ColumnDefId)> edited, List<(int PeriodKey, CrossPeriodSource Source)> sources,
        CancellationToken ct)
    {
        var tables = new HashSet<(int, int)>();
        var columns = edited.Select(e => e.ColumnDefId).Concat(sources.Select(s => s.Source.ColumnDefId)).ToHashSet();
        var versions = await VersionsOfAsync(new EditPass([]), columns, ct).ConfigureAwait(false);
        foreach (var ofVersion in versions.ToLookup(v => v.Value, v => v.Key))
        {
            var snapshot = await metadata!.GetAsync(ofVersion.Key, ct).ConfigureAwait(false);
            var edges = await EdgesAsync(ofVersion.Key, ct).ConfigureAwait(false);
            var columnsOfTable = ColumnsOfTable(snapshot);
            var ofColumn = edges.ToLookup(e => e.ReadColumnDefId);
            var ofTable = edges.Where(e => e.ReadColumnDefId is null).ToLookup(e => e.ReadTableDefId);
            var ofYearVersion = layouts?.IsYearVersion(ofVersion.Key) == true;
            var written = new HashSet<(int Month, int ColumnDefId)>();
            var next = new Queue<(int Month, int ColumnDefId)>(edited.Where(e => ofVersion.Contains(e.ColumnDefId)));
            foreach (var reader in sources.Where(s => ofVersion.Contains(s.Source.ColumnDefId)).ToLookup(s => s.PeriodKey, s => s.Source))
            {
                foreach (var columnId in WrittenFrom(reader, reader.Key % 100, edges, snapshot))
                {
                    Write(reader.Key, columnId);
                }
            }

            while (next.TryDequeue(out var read))
            {
                var wholeTable = snapshot.ColumnsById.TryGetValue(read.ColumnDefId, out var column) ? ofTable[column.TableDefId] : [];
                foreach (var edge in ofColumn[read.ColumnDefId].Concat(wholeTable))
                {
                    foreach (var month in ofYearVersion ? [read.Month] : MonthsOf(edge, read.Month, months))
                    {
                        foreach (var columnId in WrittenBy(edge, columnsOfTable))
                        {
                            Write(month, columnId);
                        }
                    }
                }
            }

            void Write(int month, int columnId)
            {
                if (!snapshot.ColumnsById.TryGetValue(columnId, out var column))
                {
                    return;
                }

                // A year page keeps a month column under its own month and everything else under the first one.
                var kept = !ofYearVersion ? month
                    : column is { IsMonthColumn: true, MonthNumber: { } number } ? (month / 100 * 100) + number
                    : months.Min();
                if (written.Add((kept, columnId)))
                {
                    tables.Add((kept, column.TableDefId));
                    next.Enqueue((kept, columnId));
                }
            }
        }

        return tables;
    }

    /// <summary>The months whose formulas read the month <paramref name="read"/> through the edge (the rule of <see cref="CrossPeriodReaders"/>).</summary>
    private static IEnumerable<int> MonthsOf(Edge edge, int read, HashSet<int> months)
        => edge switch
        {
            { Kind: FixedPeriod } => edge.PeriodOffset == read % 100 ? months : [],
            { PeriodOffset: { } offset } when offset != 0 => months.Contains(read - offset) ? [read - offset] : [],
            _ => [read],
        };
}
