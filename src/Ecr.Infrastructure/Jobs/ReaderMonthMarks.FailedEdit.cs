// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.FailedEdit.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>The formulas of an edit were not worked out: which months would have read them.</summary>
public sealed partial class ReaderMonthMarks
{
    private const byte SameCell = 0;
    private const byte OtherPeriod = 3;
    private const byte FixedPeriod = 5;

    /// <summary>In which months a formula would have written, seen from the edited one.</summary>
    private enum Spread
    {
        SameMonth,
        LaterMonths,
        AnyMonth,
    }

    /// <summary>A formula reads a column (<c>null</c> - any column of the table) and writes one (<c>null</c> - a whole row of the table).</summary>
    private sealed record Edge(
        int ReadTableDefId, int? ReadColumnDefId, byte Kind, short? PeriodOffset, int WrittenTableDefId, int? WrittenColumnDefId);

    /// <summary>
    /// Marks the months that read the edited month columns, and those that read what the formulas of the edit would have written. The numbers
    /// of the formulas are the old ones, the edited month shows that by its own journal and the others by nothing.
    /// </summary>
    /// <remarks>
    /// Wider than after a success: a formula counts as soon as one of its inputs does, nobody knows whether its number would have changed.
    /// A month that is marked in vain is recalculated once; one that is not marked is submitted with a wrong number.
    /// </remarks>
    /// <param name="documentId">Document.</param>
    /// <param name="edited">Edited cells: month they are kept under, column.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task OnEditFailedAsync(
        long documentId, IReadOnlyCollection<(int PeriodKey, int ColumnDefId)> edited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edited);
        if (metadata is null || documentId == 0)
        {
            return;
        }

        foreach (var ofYear in edited.Distinct().GroupBy(e => e.PeriodKey / 100).ToList())
        {
            var readers = await ReadersAsync(documentId, ofYear.Key, ct).ConfigureAwait(false);
            if (readers.IsEmpty)
            {
                continue;
            }

            var pass = new EditPass([.. ofYear.Select(e => e.PeriodKey)]);
            var versions = await VersionsOfAsync(pass, ofYear.Select(e => e.ColumnDefId), ct).ConfigureAwait(false);
            var anyMonth = new ChangedNames();
            var laterMonths = new ChangedNames();
            foreach (var ofVersion in versions.ToLookup(v => v.Value, v => v.Key))
            {
                var snapshot = await metadata.GetAsync(ofVersion.Key, ct).ConfigureAwait(false);
                var ofYearVersion = layouts?.IsYearVersion(ofVersion.Key) == true;
                var edges = await EdgesAsync(ofVersion.Key, ct).ConfigureAwait(false);
                foreach (var (columnId, spread, written) in Reach(ofVersion, edges, snapshot))
                {
                    if (!snapshot.ColumnsById.TryGetValue(columnId, out var column))
                    {
                        continue;
                    }

                    if (ofYearVersion && !column.IsMonthColumn)
                    {
                        if (written)
                        {
                            anyMonth.AddCode(snapshot, column); // Written by a person: marked with the edit.
                        }

                        continue;
                    }

                    var names = MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column);
                    if (ofYearVersion)
                    {
                        anyMonth.MonthBases.UnionWith(names);
                    }

                    if (spread != Spread.SameMonth)
                    {
                        var months = spread == Spread.LaterMonths ? laterMonths : anyMonth;
                        months.AddCode(snapshot, column);
                        months.Codes.UnionWith(names);
                    }
                }
            }

            var last = (ofYear.Key * 100) + 99;
            await MarkAsync(documentId, (ofYear.Key * 100) + 1, last, readers, anyMonth, pass.Months, ct).ConfigureAwait(false);
            await MarkAsync(documentId, pass.Months.Min() + 1, last, readers, laterMonths, pass.Months, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The edited columns and every column that is calculated from them, directly or through others.</summary>
    private static List<(int ColumnDefId, Spread Spread, bool Written)> Reach(
        IEnumerable<int> edited, List<Edge> edges, TemplateVersionSnapshot snapshot)
    {
        var columnsOfTable = snapshot.ColumnsById.Values.Where(c => !c.IsDeleted).ToLookup(c => c.TableDefId, c => c.Id);
        var ofColumn = edges.ToLookup(e => e.ReadColumnDefId);
        var ofTable = edges.Where(e => e.ReadColumnDefId is null).ToLookup(e => e.ReadTableDefId);
        var reached = edited.Select(id => (ColumnDefId: id, Spread: Spread.SameMonth, Written: false)).ToList();
        var seen = new HashSet<(int, Spread)>();
        for (var next = 0; next < reached.Count; next++)
        {
            var (columnId, spread, _) = reached[next];
            var wholeTable = snapshot.ColumnsById.TryGetValue(columnId, out var column) ? ofTable[column.TableDefId] : [];
            foreach (var edge in ofColumn[columnId].Concat(wholeTable))
            {
                var of = SpreadOf(edge, spread);
                foreach (var written in edge.WrittenColumnDefId is { } one ? [one] : columnsOfTable[edge.WrittenTableDefId])
                {
                    if (seen.Add((written, of)))
                    {
                        reached.Add((written, of, true));
                    }
                }
            }
        }

        return reached;
    }

    private static Spread SpreadOf(Edge edge, Spread read)
        => edge.Kind == FixedPeriod || edge.PeriodOffset > 0 ? Spread.AnyMonth
            : edge.PeriodOffset < 0 && read == Spread.SameMonth ? Spread.LaterMonths
            : read;

    /// <summary>What the formulas of the version read. Not remembered: only a failed edit asks.</summary>
    private async Task<List<Edge>> EdgesAsync(int templateVersionId, CancellationToken ct)
        => await (
                from dependency in db.FormulaDependencies.AsNoTracking()
                join formula in db.FormulaDefs.AsNoTracking() on dependency.FormulaDefId equals formula.Id
                join table in db.TableDefs.AsNoTracking() on formula.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                where sheet.TemplateVersionId == templateVersionId && !formula.IsDeleted && dependency.TableDefId != null
                      && (dependency.DependsOnKind == SameCell || dependency.DependsOnKind == OtherPeriod
                          || dependency.DependsOnKind == FixedPeriod)
                select new Edge(
                    dependency.TableDefId!.Value,

                    // A predicate may stand on any column of its table (the rule of GeneralInputDependents).
                    dependency.RowKey == null && dependency.FilterJson != null ? null : dependency.ColumnDefId,
                    dependency.DependsOnKind, dependency.PeriodOffset, formula.TableDefId, formula.ColumnDefId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
