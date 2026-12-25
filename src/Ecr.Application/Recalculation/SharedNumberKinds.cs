using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Recalculation;

/// <summary>What a formula of a number that all months of a year share is made of.</summary>
internal enum SharedNumberKind
{
    /// <summary>The formula writes no shared number.</summary>
    None = 0,

    /// <summary>
    /// A total: it reads more than one month of the year, and everything else it reads is itself a total or a constant. It changes with every
    /// open month, also where an approved month shows it (owner, 22.12).
    /// </summary>
    Total = 1,

    /// <summary>
    /// It reads a month too, but is no total: one month alone, or the months and something else (a rate, a registry). It follows the open months
    /// as long as everything else in it is what it was at the approval.
    /// </summary>
    OfMonths = 2,

    /// <summary>It reads no month: nothing in an open month is a reason to change it.</summary>
    Shared = 3,
}

/// <summary>A shared cell a formula reads.</summary>
/// <param name="TableDefId">Table.</param>
/// <param name="ColumnDefId">Column.</param>
/// <param name="RowKey">Row; <c>null</c> - the row of the formula's own cell, or any row.</param>
/// <param name="OwnRow">The row of the formula's own cell.</param>
internal readonly record struct SharedRead(int TableDefId, int ColumnDefId, string? RowKey, bool OwnRow);

/// <summary>Everything but months that a number of months is made of, also through other numbers of months.</summary>
/// <param name="Cells">Shared cells: typed, collected, or calculated from shared ones alone.</param>
/// <param name="RegistryFormulas">The formulas that read a registry.</param>
/// <param name="Unknown">It reads something whose changes nobody records for this document: another document, another year.</param>
internal sealed record SharedInputs(IReadOnlyList<SharedRead> Cells, IReadOnlySet<int> RegistryFormulas, bool Unknown);

/// <summary>
/// The three kinds of formulas of a shared number (<see cref="SharedNumberKind"/>). The one place of this question: the calculation and the
/// check before a move to another version both ask here.
/// </summary>
/// <remarks>
/// <para>
/// A month is a column of a month or a row of a month (<see cref="RowMonths"/>); one month in two tables is one month. A row condition counts
/// by the columns it names, not by the whole table.
/// </para>
/// <para>
/// A header field is no month, so it makes a number "of months" and not a total. But it never counts as changed: nobody can write the header
/// while a month is approved.
/// </para>
/// </remarks>
internal sealed class SharedNumberKinds
{
    /// <summary>One result for each cached list of dependencies: it goes when the version leaves the cache.</summary>
    private static readonly ConditionalWeakTable<IReadOnlyList<FormulaDependency>, SharedNumberKinds> Known = [];

    private static readonly Parser Parser = new();

    private readonly Dictionary<int, TableDef> _tables;
    private readonly Dictionary<int, Node> _formulas = [];
    private readonly Dictionary<int, List<Node>> _writersOfColumn = [];
    private readonly HashSet<int> _wholeColumns = [];
    private readonly HashSet<int> _columnsOfMonthRows = [];
    private readonly ConcurrentDictionary<int, SharedInputs> _inputs = new();

    private SharedNumberKinds(TemplateVersionSnapshot version, IReadOnlyList<FormulaDependency> dependencies)
    {
        _tables = version.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToDictionary(t => t.Id);
        foreach (var table in _tables.Values)
        {
            foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
            {
                AddFormula(version, table, formula);
            }
        }

        foreach (var dependency in dependencies)
        {
            if (dependency.FormulaDefId is { } id && _formulas.TryGetValue(id, out var node))
            {
                AddRead(version, node, dependency);
            }
        }

        FindKinds();
    }

    /// <summary>The kinds of a version.</summary>
    /// <param name="version">Version.</param>
    /// <param name="dependencies">Dependencies of its formulas.</param>
    public static SharedNumberKinds Of(TemplateVersionSnapshot version, IReadOnlyList<FormulaDependency> dependencies)
        => Known.TryGetValue(dependencies, out var known) && known.BelongsTo(version)
            ? known
            : Remember(version, dependencies);

    /// <summary>The kind of a formula.</summary>
    /// <param name="formulaDefId">Formula.</param>
    public SharedNumberKind Kind(int formulaDefId) => _formulas.TryGetValue(formulaDefId, out var node) ? node.Kind : SharedNumberKind.None;

    /// <summary>The kind of a shared column: the strictest one of the formulas that write it, <see cref="SharedNumberKind.None"/> - no formula.</summary>
    /// <param name="columnDefId">Column.</param>
    public SharedNumberKind KindOfColumn(int columnDefId)
        => _writersOfColumn.TryGetValue(columnDefId, out var writers) ? writers.Max(w => w.Kind) : SharedNumberKind.None;

    /// <summary>Whether formulas write into the column, but only into rows that belong to months.</summary>
    /// <param name="columnDefId">Column.</param>
    public bool WritesOnlyRowsOfMonths(int columnDefId) => _columnsOfMonthRows.Contains(columnDefId) && !_writersOfColumn.ContainsKey(columnDefId);

    /// <summary>What a number of months is made of beside the months.</summary>
    /// <param name="formulaDefId">Formula of the kind <see cref="SharedNumberKind.OfMonths"/>.</param>
    public SharedInputs InputsOf(int formulaDefId) => _inputs.GetOrAdd(formulaDefId, id => FindInputs(_formulas[id]));

    /// <summary>The columns of its table a dependency reads.</summary>
    /// <param name="dependency">Dependency.</param>
    /// <param name="table">Its table.</param>
    /// <remarks>
    /// The columns of a row condition stand only in its text. A text that names another table, or a column nobody finds, may mean any column.
    /// </remarks>
    public static IReadOnlyCollection<int> ColumnsRead(FormulaDependency dependency, TableDef table)
    {
        ArgumentNullException.ThrowIfNull(dependency);
        ArgumentNullException.ThrowIfNull(table);

        if (dependency.ColumnDefId is { } column && !dependency.ReadsWholeTable())
        {
            return [column];
        }

        if (dependency.ColumnDefId is { } read && ConditionColumns(dependency.FilterJson, table) is { } named)
        {
            named.Add(read);
            return named;
        }

        return [.. table.Columns.Where(c => !c.IsDeleted).Select(c => c.Id)];
    }

    private static SharedNumberKinds Remember(TemplateVersionSnapshot version, IReadOnlyList<FormulaDependency> dependencies)
    {
        var kinds = new SharedNumberKinds(version, dependencies);
        Known.AddOrUpdate(dependencies, kinds);
        return kinds;
    }

    /// <summary>The same tables: an edit of the presentation makes another snapshot over the same dependencies.</summary>
    private bool BelongsTo(TemplateVersionSnapshot version)
        => version.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted)
            .All(t => _tables.TryGetValue(t.Id, out var known) && ReferenceEquals(known, t));

    private void AddFormula(TemplateVersionSnapshot version, TableDef table, FormulaDef formula)
    {
        var row = formula.Scope == FormulaScope.Column || formula.RowDefId is not { } rowId
            ? null
            : table.Rows.FirstOrDefault(r => r.Id == rowId)?.RowKeyValue;
        List<int> columns = formula.ColumnDefId is { } single
            ? [.. table.Columns.Where(c => c.Id == single && !c.IsDeleted && !c.IsMonthColumn).Select(c => c.Id)]
            : [.. table.Columns.Where(c => !c.IsDeleted && !c.IsMonthColumn && c.DataType != CellDataType.Calculated).Select(c => c.Id)];
        if (row is not null
                ? RowMonths.Of(version, table.Id, row) is not null
                : table.Rows.Any(r => !r.IsDeleted) && !table.AllowsDynamicRows
                  && table.Rows.Where(r => !r.IsDeleted).All(r => RowMonths.Of(version, table.Id, r.RowKeyValue) is not null))
        {
            _columnsOfMonthRows.UnionWith(columns);
            return;     // every cell it writes belongs to a month
        }

        if (columns.Count == 0)
        {
            return;
        }

        var node = new Node(formula.Id, table.Id, row) { ReadsRegistry = MayReadRegistry(formula), Kind = SharedNumberKind.Shared };
        node.ReadsMore = node.ReadsRegistry;
        _formulas[formula.Id] = node;
        foreach (var column in columns)
        {
            if (!_writersOfColumn.TryGetValue(column, out var writers))
            {
                _writersOfColumn[column] = writers = [];
            }

            writers.Add(node);
            if (row is null)
            {
                _wholeColumns.Add(column);
            }
        }
    }

    private void AddRead(TemplateVersionSnapshot version, Node node, FormulaDependency dependency)
    {
        switch (dependency.DependsOnKind)
        {
            case DependencyExtractor.KindHeader:
                node.ReadsMore = true;
                return;

            case DependencyExtractor.KindRegistry:
                node.ReadsMore = true;
                node.ReadsRegistry = true;
                break;

            case DependencyExtractor.KindCell:
            case DependencyExtractor.KindCrossPeriodAbsolute:
                break;

            default:
                node.ReadsMore = true;
                node.Unknown = true;
                return;
        }

        if (dependency.TableDefId is not { } tableId)
        {
            // A registry named by its code has no cell; any other read without a table is one nobody can follow.
            node.ReadsMore = true;
            node.Unknown |= dependency.DependsOnKind != DependencyExtractor.KindRegistry;
            return;
        }

        if (!_tables.TryGetValue(tableId, out var table))
        {
            return;
        }

        if (dependency.DependsOnKind == DependencyExtractor.KindCrossPeriodAbsolute && !Security.AnnualPeriodRule.IsKeptOnce(table.LayoutKind))
        {
            node.ReadsMore = true;
            node.Unknown = true;
            return;
        }

        var ownRow = dependency.RowKey is null && dependency.FilterJson is null && tableId == node.TableDefId;
        var rowKey = dependency.RowKey ?? (ownRow ? node.RowKey : null);
        var rows = rowKey is not null || ownRow
            ? []
            : table.Rows.Where(r => !r.IsDeleted).Select(r => RowMonths.Of(version, tableId, r.RowKeyValue)).ToList();
        var byId = table.Columns.ToDictionary(c => c.Id);
        foreach (var column in ColumnsRead(dependency, table).Select(byId.GetValueOrDefault).OfType<ColumnDef>().Where(c => !c.IsDeleted))
        {
            if (column.IsMonthColumn)
            {
                node.Months.Add(column.MonthNumber ?? -column.Id);
                continue;
            }

            if (rowKey is not null && RowMonths.Of(version, tableId, rowKey) is { } monthOfRow)
            {
                node.Months.Add(monthOfRow);
                continue;
            }

            node.Months.UnionWith(rows.OfType<byte>().Select(m => (int)m));
            if (rows.Count > 0 && rows.TrueForAll(m => m is not null) && !table.AllowsDynamicRows)
            {
                continue;
            }

            node.Reads.Add(new SharedRead(tableId, column.Id, rowKey, ownRow && rowKey is null));
            node.Unknown |= column.DataType == CellDataType.Calculated;     // no formula reads such a result today; if one does, nobody knows since when
        }
    }

    /// <summary>The formulas that write a cell, and whether a person or a source may write it instead.</summary>
    private (IEnumerable<Node> Writers, bool Entered) SourceOf(SharedRead read)
    {
        if (!_writersOfColumn.TryGetValue(read.ColumnDefId, out var writers))
        {
            return ([], true);
        }

        var whole = _wholeColumns.Contains(read.ColumnDefId);
        if (read.RowKey is null)
        {
            return (writers, !whole);
        }

        var here = writers.Where(w => w.RowKey is null || w.RowKey == read.RowKey).ToList();
        return (here, here.Count == 0);
    }

    private void FindKinds()
    {
        foreach (var node in _formulas.Values)
        {
            foreach (var read in node.Reads)
            {
                var (writers, entered) = SourceOf(read);
                node.ReadsMore |= entered;
                node.Sources.UnionWith(writers.Where(w => w != node));
            }
        }

        // Which formulas reach a month at all.
        var readers = _formulas.Values.SelectMany(n => n.Sources.Select(s => (Source: s, Reader: n))).ToLookup(e => e.Source, e => e.Reader);
        var queue = new Queue<Node>(_formulas.Values.Where(n => n.Months.Count > 0));
        var reached = queue.ToHashSet();
        while (queue.TryDequeue(out var node))
        {
            foreach (var reader in readers[node])
            {
                if (reached.Add(reader))
                {
                    queue.Enqueue(reader);
                }
            }
        }

        // A total until something in it proves otherwise; then the ones that read it are none either.
        var totals = reached.Where(n => !n.ReadsMore && !n.Unknown).ToHashSet();
        var doubted = new Queue<Node>(totals);
        while (doubted.TryDequeue(out var node))
        {
            if (totals.Contains(node)
                && (!node.Sources.All(totals.Contains) || (node.Months.Count < 2 && node.Sources.Count == 0)))
            {
                totals.Remove(node);
                foreach (var reader in readers[node])
                {
                    doubted.Enqueue(reader);
                }
            }
        }

        foreach (var node in reached)
        {
            node.Kind = totals.Contains(node) ? SharedNumberKind.Total : SharedNumberKind.OfMonths;
        }
    }

    private SharedInputs FindInputs(Node formula)
    {
        var cells = new HashSet<SharedRead>();
        var registries = new HashSet<int>();
        var unknown = false;
        var seen = new HashSet<(int, string?, bool)>();
        var queue = new Queue<(Node Node, string? RowKey, bool OwnRow)>([(formula, formula.RowKey, formula.RowKey is null)]);
        while (queue.TryDequeue(out var at))
        {
            if (!seen.Add((at.Node.FormulaDefId, at.RowKey, at.OwnRow)))
            {
                continue;
            }

            unknown |= at.Node.Unknown;
            if (at.Node.ReadsRegistry)
            {
                registries.Add(at.Node.FormulaDefId);
            }

            foreach (var direct in at.Node.Reads)
            {
                // The row of a cell this number reads is not always the row of the number.
                var read = direct.OwnRow ? direct with { RowKey = at.RowKey, OwnRow = at.OwnRow } : direct;
                var (writers, entered) = SourceOf(read);
                var changesByItself = entered;
                foreach (var writer in writers)
                {
                    changesByItself |= writer.Kind == SharedNumberKind.Shared;
                    if (writer.Kind == SharedNumberKind.OfMonths)
                    {
                        queue.Enqueue((writer, writer.RowKey ?? read.RowKey, writer.RowKey is null && read.OwnRow));
                    }
                }

                if (changesByItself)
                {
                    cells.Add(read);
                }
            }
        }

        return new SharedInputs([.. cells], registries, unknown);
    }

    private static HashSet<int>? ConditionColumns(string? filterJson, TableDef table)
    {
        if (filterJson is null)
        {
            return null;
        }

        string? text;
        try
        {
            using var json = JsonDocument.Parse(filterJson);
            text = json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("where", out var where)
                ? where.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }

        if (text is null || Parser.Parse(text, ExpressionDialect.Template).Expression is not { } parsed)
        {
            return null;
        }

        var columns = new HashSet<int>();
        foreach (var node in Nodes(parsed.Root))
        {
            switch (node)
            {
                case CellReferenceNode { SheetCode: null, TableCode: null, Row: RowSelector.Current } cell
                    when table.Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, cell.ColumnSelector, StringComparison.OrdinalIgnoreCase)) is { } column:
                    columns.Add(column.Id);
                    break;

                case CellReferenceNode or SymbolReferenceNode or RowFieldNode or ThisNode:
                    return null;

                default:
                    break;
            }
        }

        return columns;
    }

    /// <summary>
    /// Whether the text names a function that reads registries. ⛔ Not by the dependencies alone: a registry named by its code is recorded in
    /// <c>cfg.RegistryUse</c>, and older versions have no dependency for it.
    /// </summary>
    private static bool MayReadRegistry(FormulaDef formula)
        => (formula.Expression.Contains("REG", StringComparison.OrdinalIgnoreCase)
            || formula.Expression.Contains("SUBSTANCE", StringComparison.OrdinalIgnoreCase))
           && (Parser.Parse(formula.Expression, formula.Dialect).Expression is not { } parsed
               || Nodes(parsed.Root).Any(n => n is FunctionNode f
                   && (f.Name.StartsWith("REG", StringComparison.OrdinalIgnoreCase) || f.Name.Equals("SUBSTANCE", StringComparison.OrdinalIgnoreCase))));

    private static IEnumerable<AstNode> Nodes(AstNode root)
    {
        var pending = new Stack<AstNode>([root]);
        while (pending.TryPop(out var node))
        {
            yield return node;
            IEnumerable<AstNode> inner = node switch
            {
                UnaryNode unary => [unary.Operand],
                BinaryNode binary => [binary.Left, binary.Right],
                ConditionalNode choice => [choice.Condition, choice.WhenTrue, choice.WhenFalse],
                FunctionNode function => function.Arguments,
                _ => [],
            };
            foreach (var next in inner)
            {
                pending.Push(next);
            }
        }
    }

    private sealed class Node(int formulaDefId, int tableDefId, string? rowKey)
    {
        public int FormulaDefId { get; } = formulaDefId;

        public int TableDefId { get; } = tableDefId;

        /// <summary>The row the formula stands in; <c>null</c> - it writes a whole column.</summary>
        public string? RowKey { get; } = rowKey;

        public SharedNumberKind Kind { get; set; }

        public HashSet<int> Months { get; } = [];

        public HashSet<SharedRead> Reads { get; } = [];

        public HashSet<Node> Sources { get; } = [];

        /// <summary>It reads something that is neither a month nor a number of another formula.</summary>
        public bool ReadsMore { get; set; }

        public bool ReadsRegistry { get; set; }

        public bool Unknown { get; set; }
    }
}
