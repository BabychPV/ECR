using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents.VersionMigration;

/// <summary>
/// What the recalculation after a move to a year template can change in the columns all months share: from a column to the columns
/// calculated from it, to the end and across sheets.
/// </summary>
/// <remarks>
/// <para>
/// Which shared column is a total says <see cref="SharedNumberKinds"/>, the same answer the calculation goes by. A total changes with every
/// open month anyway, also where an approved month shows it (owner, 22.12), so it never counts, and nothing is followed through it. Totals
/// that a change reaches through the open months are only named (<see cref="TotalsReached"/>).
/// </para>
/// <para>
/// A methodology is followed by the TABLES it reads, not by columns, therefore its outputs are never taken for totals and count as
/// soon as anything in such a table changes. Strict on purpose: nobody knows the number before the recalculation.
/// </para>
/// <para>Not followed: registries, the header and other documents. A move doesn't change them.</para>
/// </remarks>
internal sealed class SharedColumnGraph
{
    private const byte Cell = 0;
    private const byte OtherPeriod = 3;
    private const byte FixedPeriod = 5;

    private readonly Dictionary<int, SharedColumn> _columns = [];
    private readonly Dictionary<int, (int SheetDefId, string Path)> _tables = [];

    /// <summary>Column → what is calculated from it; a methodology is a node with its id negated.</summary>
    private readonly Dictionary<int, HashSet<int>> _readers = [];

    private readonly SharedNumberKinds _kinds;
    private readonly HashSet<int> _writtenByYear = [];
    private readonly GeneralInputDependents _readerSheets;

    /// <param name="target">The version the documents move to.</param>
    /// <param name="dependencies">Its formula dependencies.</param>
    /// <param name="methodologies">How methodologies read its tables; <c>null</c> - it has no shared column of a methodology.</param>
    public SharedColumnGraph(
        TemplateVersionSnapshot target, IReadOnlyList<FormulaDependency> dependencies, SharedColumnMethodologies? methodologies)
    {
        _kinds = SharedNumberKinds.Of(target, dependencies);
        var tables = new Dictionary<int, TableDef>();
        var targetsOfFormula = new Dictionary<int, (int SheetDefId, List<int> Columns)>();
        foreach (var sheet in target.Sheets.Where(s => !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted))
            {
                var live = table.Columns.Where(c => !c.IsDeleted).ToList();
                tables[table.Id] = table;
                _tables[table.Id] = (sheet.Id, $"{sheet.Code}.{table.Code}");
                foreach (var column in live)
                {
                    _columns[column.Id] = new SharedColumn(sheet.Id, table.Id, $"{sheet.Code}.{table.Code}.{column.Code}", column.IsMonthColumn);
                }

                var byId = live.ToDictionary(c => c.Id);
                foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
                {
                    List<int> targets = [.. VersionMigrationPlanner.TargetColumnsOf(formula, byId).Select(c => c.Id)];
                    targetsOfFormula[formula.Id] = (sheet.Id, targets);
                    if (AnnualPeriodRule.IsKeptOnce(table.LayoutKind))
                    {
                        _writtenByYear.UnionWith(targets.Where(c => !byId[c].IsMonthColumn));
                    }
                }
            }
        }

        var read = new List<(FormulaDependency Dependency, int ReaderSheetDefId)>();
        foreach (var dependency in dependencies)
        {
            if (dependency.DependsOnKind is not (Cell or OtherPeriod or FixedPeriod)
                || dependency.TableDefId is not { } tableId || !tables.TryGetValue(tableId, out var tableRead)
                || dependency.FormulaDefId is not { } formulaId || !targetsOfFormula.TryGetValue(formulaId, out var formula))
            {
                continue;
            }

            read.Add((dependency, formula.SheetDefId));

            foreach (var source in SharedNumberKinds.ColumnsRead(dependency, tableRead))
            {
                foreach (var column in formula.Columns)
                {
                    Add(source, column);
                }
            }
        }

        _readerSheets = GeneralInputDependents.From(read);

        AddMethodologies(target, methodologies);
    }

    /// <summary>The column of the target version; <c>null</c> - not a live one.</summary>
    public SharedColumn? Find(int columnDefId) => _columns.GetValueOrDefault(columnDefId);

    /// <summary>The sheet and the path of a live table of the target version.</summary>
    public (int SheetDefId, string Path)? FindTable(int tableDefId) => _tables.TryGetValue(tableDefId, out var table) ? table : null;

    /// <summary>Kind of the number in a shared column.</summary>
    public SharedNumberKind KindOf(int columnDefId) => _kinds.KindOfColumn(columnDefId);

    /// <summary>Whether the value is a total of the year.</summary>
    public bool IsTotal(int columnDefId) => KindOf(columnDefId) == SharedNumberKind.Total;

    /// <summary>Whether the formulas of the column write only rows that belong to months (<see cref="RowMonthLocks"/>).</summary>
    public bool WritesOnlyRowsOfMonths(int columnDefId) => _kinds.WritesOnlyRowsOfMonths(columnDefId);

    /// <summary>
    /// Whether a formula writes the column while any month of the year is open (<see cref="SheetWriteRule.WritesYear"/>). A static table, and
    /// a column with a result of a methodology, follow the state of the first month.
    /// </summary>
    public bool IsWrittenByYear(int columnDefId) => _writtenByYear.Contains(columnDefId);

    /// <summary>Sheets with a formula that reads the column directly (rule of B79 for a shared entered value).</summary>
    public IReadOnlySet<int> ReaderSheets(int columnDefId)
        => _columns.TryGetValue(columnDefId, out var column) ? _readerSheets.ReaderSheets(column.TableDefId, columnDefId) : new HashSet<int>();

    /// <summary>
    /// Shared columns and the other sheets that read them with <paramref name="late"/> columns alone. An approval of such a sheet is older
    /// than all its readers, so it never covered the value they read (<see cref="ReaderSheets"/> protects what it did cover).
    /// </summary>
    /// <param name="late">Columns added after the approvals.</param>
    public IEnumerable<(int ColumnDefId, int SheetDefId)> ReadByLateAlone(IReadOnlySet<int> late)
    {
        foreach (var (source, readers) in _readers)
        {
            if (late.Contains(source) || !_columns.TryGetValue(source, out var column) || column.IsMonth || !readers.Any(late.Contains))
            {
                continue;
            }

            var sheets = ReaderSheets(source);
            foreach (var sheet in readers.Where(r => r > 0).GroupBy(r => _columns[r].SheetDefId))
            {
                if (sheet.Key != column.SheetDefId && sheets.Contains(sheet.Key) && sheet.All(late.Contains))
                {
                    yield return (source, sheet.Key);
                }
            }
        }
    }

    /// <summary>
    /// Shared columns, no totals, that the recalculation writes anew when <paramref name="sources"/> change; the sources themselves
    /// are not in the result. A column nobody writes stops the way.
    /// </summary>
    /// <param name="sources">Columns with another value.</param>
    /// <param name="isWritten">Whether the recalculation writes a column.</param>
    public IReadOnlyCollection<int> Downstream(IEnumerable<int> sources, Func<int, bool> isWritten)
        => [.. Reach(sources, node => node < 0 || (_columns.TryGetValue(node, out var c) && !c.IsMonth && !IsTotal(node) && isWritten(node)))
            .Where(node => node > 0)];

    /// <summary>Totals of the year that change with <paramref name="sources"/>, also through the calculated columns of the open months.</summary>
    /// <param name="sources">Columns with another value.</param>
    /// <param name="isWritten">Whether the recalculation writes a shared column.</param>
    public IReadOnlyCollection<int> TotalsReached(IEnumerable<int> sources, Func<int, bool> isWritten)
        => [.. Reach(sources, node => node < 0 || (_columns.TryGetValue(node, out var c) && (c.IsMonth || isWritten(node)))).Where(node => node > 0 && IsTotal(node))];

    private void Add(int source, int reader)
    {
        if (!_readers.TryGetValue(source, out var readers))
        {
            _readers[source] = readers = [];
        }

        readers.Add(reader);
    }

    private HashSet<int> Reach(IEnumerable<int> sources, Func<int, bool> follow)
    {
        var reached = new HashSet<int>();
        var queue = new Queue<int>(sources);
        while (queue.TryDequeue(out var node))
        {
            foreach (var reader in _readers.GetValueOrDefault(node) ?? [])
            {
                if (follow(reader) && reached.Add(reader))
                {
                    queue.Enqueue(reader);
                }
            }
        }

        return reached;
    }

    private void AddMethodologies(TemplateVersionSnapshot target, SharedColumnMethodologies? methodologies)
    {
        if (methodologies is null)
        {
            return;
        }

        var readersOfTable = methodologies.Readers.ToLookup(r => r.TableCode, r => r.MethodologyId, StringComparer.OrdinalIgnoreCase);
        foreach (var table in target.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted))
        {
            foreach (var column in table.Columns.Where(c => !c.IsDeleted && !c.IsMonthColumn))
            {
                foreach (var methodology in readersOfTable[table.Code])
                {
                    Add(column.Id, -methodology);
                }
            }
        }

        foreach (var edge in methodologies.Edges)
        {
            Add(-edge.ToMethodologyId, -edge.FromMethodologyId);
        }

        foreach (var (column, methodology) in methodologies.Outputs.Where(o => _columns.ContainsKey(o.ColumnDefId)))
        {
            Add(-methodology, column);
        }
    }
}

/// <summary>A column of the target version.</summary>
/// <param name="SheetDefId">Its sheet.</param>
/// <param name="TableDefId">Its table.</param>
/// <param name="Path"><c>SHEET.TABLE.COLUMN</c>.</param>
/// <param name="IsMonth">It belongs to one month.</param>
internal sealed record SharedColumn(int SheetDefId, int TableDefId, string Path, bool IsMonth);

/// <summary>How methodologies connect the columns of the target version.</summary>
/// <param name="Readers">Methodologies by the tables they read.</param>
/// <param name="Edges">Methodologies that read results of others.</param>
/// <param name="Outputs">Columns that show an output of a methodology.</param>
internal sealed record SharedColumnMethodologies(
    IReadOnlyList<ReadTableReader> Readers, IReadOnlyList<MethodologyEdge> Edges,
    IReadOnlyList<(int ColumnDefId, int MethodologyId)> Outputs);
