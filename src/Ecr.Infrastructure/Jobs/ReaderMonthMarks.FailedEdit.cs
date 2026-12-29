// src/Ecr.Infrastructure/Jobs/ReaderMonthMarks.FailedEdit.cs
using Ecr.Application.Recalculation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Services;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The formulas of an edit were not worked out: which months would have read them. The months of the formulas themselves are in
/// <c>ReaderMonthMarks.LostFormulas.cs</c>.
/// </summary>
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

    /// <summary>What the scripts of other months would have read, collected over the edited months and the months calculated from them.</summary>
    private sealed class Spoiled
    {
        /// <summary>The setting keeps columns of the document once a year (<see cref="SharedMonthColumns.RoutedAsync"/>).</summary>
        public bool Routed { get; init; }

        /// <summary>The project goes by months (<see cref="MethodologyReaders.ByMonths"/>).</summary>
        public bool ByMonths { get; init; }

        public ChangedNames AnyMonth { get; } = new();

        /// <summary>By the month they are later than.</summary>
        public SortedDictionary<int, ChangedNames> LaterThan { get; } = [];

        /// <summary>By the month whose own scripts read them.</summary>
        public SortedDictionary<int, ChangedNames> OfMonth { get; } = [];

        public Dictionary<int, List<Edge>> Edges { get; } = [];

        public static ChangedNames In(SortedDictionary<int, ChangedNames> months, int month)
        {
            if (!months.TryGetValue(month, out var names))
            {
                months[month] = names = new ChangedNames();
            }

            return names;
        }
    }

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
    /// <param name="sources">Months that were put off, each with a column of another month it is calculated from: nothing in their own journal says so.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task OnEditFailedAsync(
        long documentId, IReadOnlyCollection<(int PeriodKey, int ColumnDefId)> edited,
        IReadOnlyCollection<(int PeriodKey, CrossPeriodSource Source)> sources, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edited);
        ArgumentNullException.ThrowIfNull(sources);
        if (metadata is null || documentId == 0)
        {
            return;
        }

        foreach (var year in edited.Select(e => e.PeriodKey / 100).Union(sources.Select(s => s.PeriodKey / 100)).Order().ToList())
        {
            var ofEdit = edited.Where(e => e.PeriodKey / 100 == year).Distinct().ToList();
            await MarkFormulasAsync(documentId, year, ofEdit, [.. sources.Where(s => s.PeriodKey / 100 == year).Distinct()], ct)
                .ConfigureAwait(false);
            var readers = await ReadersAsync(documentId, year, ct).ConfigureAwait(false);
            if (readers.IsEmpty)
            {
                continue;
            }

            var pass = new EditPass([.. ofEdit.Select(e => e.PeriodKey)]);
            var spoiled = new Spoiled
            {
                Routed = (await SharedMonthColumns.RoutedAsync(router, [documentId], ct).ConfigureAwait(false)).Count > 0,
                ByMonths = readers.ByMonths,
            };
            if (ofEdit.Count > 0)
            {
                await SpoilAsync(pass, spoiled, pass.Months.Min(), [.. ofEdit.Select(e => e.ColumnDefId).Distinct()], null, ct).ConfigureAwait(false);
            }

            foreach (var reader in sources.Where(s => s.PeriodKey / 100 == year).ToLookup(s => s.PeriodKey, s => s.Source))
            {
                await SpoilAsync(pass, spoiled, reader.Key, [.. reader.Select(s => s.ColumnDefId).Distinct()], [.. reader.Distinct()], ct)
                    .ConfigureAwait(false);
            }

            var marked = new HashSet<(int, int)>();
            var last = (year * 100) + 99;
            await MarkAsync(documentId, (year * 100) + 1, last, readers, spoiled.AnyMonth, pass.Months, ct, marked).ConfigureAwait(false);
            await MarkByTablesAsync(documentId, year, readers, [new ColumnChange(spoiled.AnyMonth, [])], pass.Months, marked, ct).ConfigureAwait(false);
            foreach (var (month, names) in spoiled.LaterThan)
            {
                await MarkAsync(documentId, month + 1, last, readers, names, pass.Months, ct, marked).ConfigureAwait(false);
            }

            foreach (var (month, names) in spoiled.OfMonth)
            {
                await MarkAsync(documentId, month, month, readers, names, pass.Months, ct, marked).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Adds what the formulas would have written, seen from <paramref name="month"/>.</summary>
    /// <param name="pass">The edit.</param>
    /// <param name="spoiled">What is collected.</param>
    /// <param name="month">The edited month (the first of them), or the month calculated from <paramref name="sources"/>.</param>
    /// <param name="columnIds">Edited columns, or the columns of the sources.</param>
    /// <param name="sources"><c>null</c> - the month was edited, its own journal says that it is out of date.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task SpoilAsync(
        EditPass pass, Spoiled spoiled, int month, HashSet<int> columnIds, List<CrossPeriodSource>? sources, CancellationToken ct)
    {
        var versions = await VersionsOfAsync(pass, columnIds, ct).ConfigureAwait(false);
        foreach (var ofVersion in versions.Where(v => columnIds.Contains(v.Key)).ToLookup(v => v.Value, v => v.Key))
        {
            var snapshot = await metadata!.GetAsync(ofVersion.Key, ct).ConfigureAwait(false);
            var ofYearVersion = spoiled.ByMonths && layouts?.IsYearVersion(ofVersion.Key) == true;
            if (!spoiled.Edges.TryGetValue(ofVersion.Key, out var edges))
            {
                spoiled.Edges[ofVersion.Key] = edges = await EdgesAsync(ofVersion.Key, ct).ConfigureAwait(false);
            }

            var first = sources is null
                ? ofVersion.Select(id => (id, Spread.SameMonth, false))
                : WrittenFrom(sources.Where(s => ofVersion.Contains(s.ColumnDefId)), month % 100, edges, snapshot)
                    .Select(id => (id, Spread.SameMonth, true));
            foreach (var (columnId, spread, written) in Reach(first, edges, snapshot, IsReadByEveryMonth))
            {
                if (!snapshot.ColumnsById.TryGetValue(columnId, out var column))
                {
                    continue;
                }

                var shared = SharedMonthColumns.IsShared(router, ofYearVersion, spoiled.Routed, snapshot, column);
                if (shared && !column.IsMonthColumn)
                {
                    if (written)
                    {
                        spoiled.AnyMonth.AddCode(snapshot, column); // Written by a person: marked with the edit.
                    }

                    continue;
                }

                var names = MonthColumnNames.Of(snapshot, column.TableDefId).NamesOf(column);
                if (shared)
                {
                    spoiled.AnyMonth.AddMonth(snapshot, column, byTable: false);
                    if (written && column.MonthNumber is { } number)
                    {
                        Add(Spoiled.In(spoiled.OfMonth, (month / 100 * 100) + number));
                    }

                    continue;
                }

                if (spread != Spread.SameMonth)
                {
                    Add(spread == Spread.LaterMonths ? Spoiled.In(spoiled.LaterThan, month) : spoiled.AnyMonth);
                }
                else if (sources is not null)
                {
                    Add(Spoiled.In(spoiled.OfMonth, month));
                }

                void Add(ChangedNames to)
                {
                    to.AddCode(snapshot, column);
                    to.Codes.UnionWith(names);
                }
            }

            // A page per month and a column that the setting keeps once a year: each month has a formula of its own that reads it. In a year layout what
            // the formula writes is kept once too.
            bool IsReadByEveryMonth(int columnId)
                => !ofYearVersion && snapshot.ColumnsById.TryGetValue(columnId, out var typed)
                   && SharedMonthColumns.IsShared(router, ofYearVersion: false, spoiled.Routed, snapshot, typed);
        }
    }

    /// <summary>The columns that the formulas of a month calculate from the sources: the rule of <see cref="CrossPeriodReaders"/>.</summary>
    private static HashSet<int> WrittenFrom(
        IEnumerable<CrossPeriodSource> sources, int reader, List<Edge> edges, TemplateVersionSnapshot snapshot)
    {
        var columnsOfTable = ColumnsOfTable(snapshot);
        return
        [
            .. from source in sources
               from edge in edges
               where edge.ReadTableDefId == source.TableDefId
                     && (edge.ReadColumnDefId is null || edge.ReadColumnDefId == source.ColumnDefId)
                     && (source.OwnerInput
                         ? CrossPeriodReaders.ReadsKeptOncePerYear(edge.Kind, edge.PeriodOffset, reader, source.SourceSequence)
                         : (edge.Kind == OtherPeriod && edge.PeriodOffset is { } offset && offset != 0 && reader + offset == source.SourceSequence)
                           || (edge.Kind == FixedPeriod && edge.PeriodOffset == source.SourceSequence && reader != source.SourceSequence))
               from written in WrittenBy(edge, columnsOfTable)
               select written,
        ];
    }

    private static ILookup<int, int> ColumnsOfTable(TemplateVersionSnapshot snapshot)
        => snapshot.ColumnsById.Values.Where(c => !c.IsDeleted).ToLookup(c => c.TableDefId, c => c.Id);

    private static IEnumerable<int> WrittenBy(Edge edge, ILookup<int, int> columnsOfTable)
        => edge.WrittenColumnDefId is { } one ? [one] : columnsOfTable[edge.WrittenTableDefId];

    /// <summary>The first columns and every column that is calculated from them, directly or through others.</summary>
    /// <param name="first">The first columns; not written - typed by a person.</param>
    /// <param name="edges">What the formulas read.</param>
    /// <param name="snapshot">Version of the columns.</param>
    /// <param name="isReadByEveryMonth">Whether the formulas of every month read a typed column from the month that keeps it.</param>
    private static List<(int ColumnDefId, Spread Spread, bool Written)> Reach(
        IEnumerable<(int ColumnDefId, Spread Spread, bool Written)> first, List<Edge> edges, TemplateVersionSnapshot snapshot,
        Func<int, bool> isReadByEveryMonth)
    {
        var columnsOfTable = ColumnsOfTable(snapshot);
        var ofColumn = edges.ToLookup(e => e.ReadColumnDefId);
        var ofTable = edges.Where(e => e.ReadColumnDefId is null).ToLookup(e => e.ReadTableDefId);
        var reached = first.ToList();
        var seen = new HashSet<(int, Spread)>();
        for (var next = 0; next < reached.Count; next++)
        {
            var (columnId, spread, isWritten) = reached[next];
            var ofEveryMonth = !isWritten && isReadByEveryMonth(columnId);
            var wholeTable = snapshot.ColumnsById.TryGetValue(columnId, out var column) ? ofTable[column.TableDefId] : [];
            foreach (var edge in ofColumn[columnId].Concat(wholeTable))
            {
                var of = ofEveryMonth ? Spread.AnyMonth : SpreadOf(edge, spread);
                foreach (var written in WrittenBy(edge, columnsOfTable))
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
