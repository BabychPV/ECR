using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Templates;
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
    /// A total: a value made of more than one month of the year, or of other totals, and of nothing else (see the remarks of
    /// <see cref="SharedNumberKinds"/>). It changes with every open month, also where an approved month shows it (owner, 22.12).
    /// </summary>
    Total = 1,

    /// <summary>
    /// It reads a month too, but is no total: one month alone, the months and something else (a rate, a registry), or a choice between numbers.
    /// It follows the open months as long as everything else in it is what it was at the approval.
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
/// <param name="CalculatedColumns">Those of their columns a formula without a month writes: a number of the calculation is a change there.</param>
/// <param name="ManualCells">Calculated from months, but a person may type a value over it: only that value is a change.</param>
/// <param name="RegistryFormulas">The formulas that read a registry.</param>
/// <param name="Sheets">The sheets of the formulas that take part, this one included.</param>
/// <param name="FarSheets">A formula of another sheet that takes part reads one of a third sheet, or of this one again.</param>
/// <param name="Unknown">It reads something whose changes nobody records for this document: another document, another year.</param>
internal sealed record SharedInputs(
    IReadOnlyList<SharedRead> Cells, IReadOnlySet<int> CalculatedColumns, IReadOnlyList<SharedRead> ManualCells, IReadOnlySet<int> RegistryFormulas,
    IReadOnlySet<int> Sheets, bool FarSheets, bool Unknown);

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
/// ⛔ A total is a value MADE of months, by its text. This is the whole list: months and totals added or subtracted, with a minus, times or divided
/// by a constant, divided by each other (an average, a share), rounded, converted, and the functions of <see cref="FunctionsOfTotals"/> over such
/// values. Then a constant only scales the months. Everything that is not in the list is "of months", so a function added later is too. In a choice
/// or a comparison a constant can be the number itself, as in <c>IF([TOTAL] > 0, 500, 0)</c>, and another formula would be another approved number
/// without any month. A number of months still follows the open ones; only a move that changes its formula is refused.
/// </para>
/// <para>
/// A column that several formulas write has the strictest of their kinds: one total beside one shared cell is judged as shared in the check of
/// a move, which refuses a move too many and never allows one too many. The calculation asks for each formula by itself.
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

    /// <summary>
    /// Functions whose result is a total when their first argument is made of months. <c>true</c> - all arguments have to be; otherwise the rest are
    /// constants. ⛔ Only functions that can't give back a constant of their own.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, bool> FunctionsOfTotals = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase)
    {
        ["SUM"] = true,
        ["AVERAGE"] = true,
        ["COUNT"] = true,
        ["MIN"] = true,
        ["MAX"] = true,
        ["ROUND"] = false,
        ["CONVERT"] = false,
    };

    private static readonly Parser Parser = new();

    private readonly Dictionary<int, TableDef> _tables;
    private readonly Dictionary<int, Node> _formulas = [];
    private readonly Dictionary<int, List<Node>> _writersOfColumn = [];
    private readonly HashSet<int> _wholeColumns = [];
    private readonly HashSet<int> _columnsOfMonthRows = [];
    private readonly HashSet<int> _tablesOfMonthRows = [];
    private readonly ConcurrentDictionary<int, SharedInputs> _inputs = new();

    private SharedNumberKinds(TemplateVersionSnapshot version, IReadOnlyList<FormulaDependency> dependencies)
    {
        _tables = version.Sheets.Where(s => !s.IsDeleted).SelectMany(s => s.Tables).Where(t => !t.IsDeleted).ToDictionary(t => t.Id);
        foreach (var table in _tables.Values)
        {
            if (HasOnlyRowsOfMonths(version, table))
            {
                _tablesOfMonthRows.Add(table.Id);
            }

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

    /// <summary>Whether a value of the column is a total: formulas write it, and each of them makes a total.</summary>
    /// <param name="columnDefId">Column.</param>
    /// <param name="rowKey">Row; <c>null</c> - every row has to be one.</param>
    public bool IsTotal(int columnDefId, string? rowKey)
    {
        if (rowKey is null && _columnsOfMonthRows.Contains(columnDefId))
        {
            return false;   // Some rows belong to months.
        }

        var (writers, entered) = SourceOf(new SharedRead(0, columnDefId, rowKey, OwnRow: false));
        return !entered && writers.All(w => w.Kind == SharedNumberKind.Total);
    }

    /// <summary>Whether a person may type a value over what a formula writes into the column.</summary>
    /// <param name="columnDefId">Column.</param>
    /// <param name="rowKey">Row; <c>null</c> - any.</param>
    public bool MayBeTyped(int columnDefId, string? rowKey)
        => SourceOf(new SharedRead(0, columnDefId, rowKey, OwnRow: false)).Writers.Any(w => w.TakesManualValue);

    /// <summary>Whether formulas write into the column, but only into rows that belong to months.</summary>
    /// <param name="columnDefId">Column.</param>
    public bool WritesOnlyRowsOfMonths(int columnDefId) => _columnsOfMonthRows.Contains(columnDefId) && !_writersOfColumn.ContainsKey(columnDefId);

    /// <summary>
    /// Whether a rollup is made of months or totals and of nothing else, by the list the formulas go by. Then it follows the open months like them. Rows
    /// that are matched by a key are chosen by a shared value, so such a rollup is none.
    /// </summary>
    /// <param name="relation">Rollup.</param>
    public bool IsMadeOfMonths(RollupRelation relation)
    {
        ArgumentNullException.ThrowIfNull(relation);

        return relation.Match.Keys.Count == 0
               && FunctionsOfTotals.ContainsKey(FunctionOf(relation.Rollup.Aggregate))
               && _tables.TryGetValue(relation.SourceTableDefId, out var table)
               && table.Columns.FirstOrDefault(c => !c.IsDeleted && c.Code == relation.Rollup.SourceColumn) is { } source
               && (source.IsMonthColumn
                   || _tablesOfMonthRows.Contains(table.Id)
                   || (_wholeColumns.Contains(source.Id) && _writersOfColumn[source.Id].TrueForAll(w => w is { Kind: SharedNumberKind.Total, TakesManualValue: false })));
    }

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

    private static bool HasOnlyRowsOfMonths(TemplateVersionSnapshot version, TableDef table)
        => table.Rows.Any(r => !r.IsDeleted) && !table.AllowsDynamicRows
           && table.Rows.Where(r => !r.IsDeleted).All(r => RowMonths.Of(version, table.Id, r.RowKeyValue) is not null);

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
                : _tablesOfMonthRows.Contains(table.Id))
        {
            _columnsOfMonthRows.UnionWith(columns);
            return;     // every cell it writes belongs to a month
        }

        if (columns.Count == 0)
        {
            return;
        }

        var node = new Node(formula, table, row) { ReadsRegistry = MayReadRegistry(formula), Kind = SharedNumberKind.Shared };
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
                var others = writers.Where(w => w != node).ToList();
                node.ReadsMore |= entered || others.Exists(w => w.TakesManualValue);
                node.Sources.UnionWith(others);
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
        var totals = reached.Where(n => !n.ReadsMore && !n.Unknown && IsMadeOfMonths(n.Formula)).ToHashSet();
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
        var (cells, manual) = (new HashSet<SharedRead>(), new HashSet<SharedRead>());
        var (calculated, sheets) = (new HashSet<int>(), new HashSet<int>());
        var registries = new HashSet<int>();
        var (unknown, far) = (false, false);
        var seen = new HashSet<(int, string?, bool)>();
        var queue = new Queue<(Node Node, string? RowKey, bool OwnRow)>([(formula, formula.RowKey, formula.RowKey is null)]);
        while (queue.TryDequeue(out var at))
        {
            if (!seen.Add((at.Node.FormulaDefId, at.RowKey, at.OwnRow)))
            {
                continue;
            }

            unknown |= at.Node.Unknown;
            sheets.Add(at.Node.SheetDefId);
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
                    if (writer.Kind == SharedNumberKind.Shared)
                    {
                        changesByItself = true;
                        calculated.Add(read.ColumnDefId);
                    }
                    else if (writer.TakesManualValue && writer != at.Node)
                    {
                        manual.Add(read);
                    }

                    if (writer.Kind == SharedNumberKind.OfMonths)
                    {
                        far |= at.Node.SheetDefId != formula.SheetDefId && writer.SheetDefId != at.Node.SheetDefId;
                        queue.Enqueue((writer, writer.RowKey ?? read.RowKey, writer.RowKey is null && read.OwnRow));
                    }
                }

                if (changesByItself)
                {
                    cells.Add(read);
                }
            }
        }

        return new SharedInputs([.. cells], calculated, [.. manual], registries, sheets, far, unknown);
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

    /// <summary>Whether the text only puts months together, so that no constant in it can be the number itself.</summary>
    private static bool IsMadeOfMonths(FormulaDef formula)
        => Parser.Parse(formula.Expression, formula.Dialect).Expression is { } parsed && IsMadeOfMonths(parsed.Root);

    private static bool IsMadeOfMonths(AstNode node)
    {
        // Too deep to be looked through: then it is no total, and the number of an approved month stays.
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            return false;
        }

        return node switch
        {
            // What the cells are is told by the dependencies.
            CellReferenceNode => true,
            UnaryNode { Operator: UnaryOperator.Negate or UnaryOperator.Plus } unary => IsMadeOfMonths(unary.Operand),
            BinaryNode { Operator: BinaryOperator.Add or BinaryOperator.Subtract } sum => IsMadeOfMonths(sum.Left) && IsMadeOfMonths(sum.Right),
            BinaryNode { Operator: BinaryOperator.Multiply } product => (IsMadeOfMonths(product.Left) && IsConstant(product.Right))
                                                                        || (IsConstant(product.Left) && IsMadeOfMonths(product.Right)),
            BinaryNode { Operator: BinaryOperator.Divide } quotient => IsMadeOfMonths(quotient.Left)
                                                                       && (IsConstant(quotient.Right) || IsMadeOfMonths(quotient.Right)),
            FunctionNode { Arguments.Count: > 0 } function => FunctionsOfTotals.TryGetValue(function.Name, out var ofAll)
                                                              && IsMadeOfMonths(function.Arguments[0])
                                                              && function.Arguments.Skip(1).All(ofAll ? IsMadeOfMonths : IsConstant),
            _ => false,
        };
    }

    private static string FunctionOf(RollupAggregate aggregate)
        => aggregate switch
        {
            RollupAggregate.Sum => "SUM",
            RollupAggregate.Avg => "AVERAGE",
            RollupAggregate.Min => "MIN",
            RollupAggregate.Max => "MAX",
            RollupAggregate.Count => "COUNT",
            _ => string.Empty,
        };

    private static bool IsConstant(AstNode node)
        => RuntimeHelpers.TryEnsureSufficientExecutionStack() && node switch
        {
            LiteralNode or PeriodPropertyNode => true,
            UnaryNode unary => IsConstant(unary.Operand),
            BinaryNode binary => IsConstant(binary.Left) && IsConstant(binary.Right),
            _ => false,
        };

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

    private sealed class Node(FormulaDef formula, TableDef table, string? rowKey)
    {
        public FormulaDef Formula { get; } = formula;

        public int FormulaDefId => Formula.Id;

        /// <summary>A person may type a value over the number.</summary>
        public bool TakesManualValue => Formula.AllowManualOverride;

        public int TableDefId { get; } = table.Id;

        public int SheetDefId { get; } = table.SheetDefId;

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
