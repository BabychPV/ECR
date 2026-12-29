using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Templates;

/// <summary>
/// Reads of a methodology's result by a template formula or by a table relation that sums. Both take the cells as they are stored, and a
/// result is not stored there: the grid lays it over the cell. A sum gave 0, an expression gave nothing, and nobody was told, so such a read
/// is refused.
/// </summary>
/// <remarks>
/// A result is a column of the type <see cref="CellDataType.Calculated"/>, or a month column in a calculated row
/// (<see cref="MonthColumnCalculatedRows"/>). Rules of validation may read results (<see cref="ExpressionScope.IsRule"/>).
/// One object serves all formulas of a version: it keeps the index of the tables.
/// </remarks>
/// <param name="structure">Structure of the version.</param>
/// <param name="ownFormulas">
/// Formulas of rows and cells that the structure does not hold (an import): table, row and column, no column - the whole row.
/// </param>
public sealed class MethodologyResultReads(
    TemplateVersionSnapshot structure, IReadOnlySet<(int TableDefId, string RowKey, int? ColumnDefId)>? ownFormulas = null)
{
    /// <summary>Text key: the column is a methodology's result.</summary>
    public const string ColumnKey = "expr.ref.methodologyResultColumn";

    /// <summary>Text key: the row is a methodology's result in the month columns.</summary>
    public const string RowKey = "expr.ref.methodologyResultRow";

    /// <summary>Text key: a relation that sums reads a methodology's result.</summary>
    public const string RelationKey = "err.ECR-TMPL-0422.relationReadsMethodologyResult";

    private readonly ReferenceResolver _resolver = new(structure);
    private readonly RangeExpander _ranges = new();
    private readonly Dictionary<int, TableDef> _tables = structure.Sheets
        .SelectMany(s => s.Tables).DistinctBy(t => t.Id).ToDictionary(t => t.Id);

    private readonly Dictionary<int, IReadOnlySet<string>> _calculatedRows = [];

    /// <summary>One finding for each reference that reads a result.</summary>
    /// <param name="root">Parsed expression.</param>
    /// <param name="site">Place of the formula; without a table nothing is checked.</param>
    public IReadOnlyList<ExpressionDiagnostic> Find(AstNode root, ExpressionSite site) => Find(root, site, ofRule: false);

    /// <summary>What a rule of validation reads of results: it is checked in every row, whatever formula the row has.</summary>
    /// <param name="root">Parsed expression.</param>
    /// <param name="tableDefId">Table of the rule.</param>
    /// <param name="columnDefId">Column of the rule.</param>
    internal IReadOnlyList<ExpressionDiagnostic> FindForRule(AstNode root, int tableDefId, int? columnDefId)
        => Find(root, new ExpressionSite(tableDefId, null, columnDefId), ofRule: true);

    private IReadOnlyList<ExpressionDiagnostic> Find(AstNode root, ExpressionSite site, bool ofRule)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (site.TableDefId is not { } ownTable)
        {
            return [];
        }

        var found = new List<ExpressionDiagnostic>();
        var pending = new Stack<(AstNode Node, int TableDefId, string? RowKey)>();
        pending.Push((root, ownTable, site.RowKey));
        while (pending.TryPop(out var item))
        {
            var (node, tableDefId, rowKey) = item;
            if (node is CellReferenceNode cell)
            {
                // What does not resolve has a finding of its own already.
                if (_resolver.Resolve(cell, tableDefId, rowKey, null, site.ColumnDefId) is { } target)
                {
                    Read(cell, target, rowKey, ofRule ? null : site, found);
                    if (cell.Row is RowSelector.Predicate predicate)
                    {
                        // The names in a condition are columns of the table that is read.
                        pending.Push((predicate.Condition, target.TableDefId, null));
                    }
                }

                continue;
            }

            foreach (var child in Children(node))
            {
                pending.Push((child, tableDefId, rowKey));
            }
        }

        return [.. found.OrderBy(d => d.Position)];
    }

    /// <summary>What a relation that sums reads from the results of a methodology; <c>null</c> - nothing.</summary>
    /// <param name="code">Code of the relation.</param>
    /// <param name="kind">Kind; only <see cref="TableRelationKind.Rollup"/> writes a sum of stored cells.</param>
    /// <param name="matchJson">Keys.</param>
    /// <param name="mapJson">Columns.</param>
    /// <param name="source">Table that is summed.</param>
    /// <param name="target">Table that takes the sum.</param>
    public static ExpressionDiagnostic? OfRelation(
        string code, TableRelationKind kind, string? matchJson, string? mapJson, TableDef? source, TableDef? target)
    {
        if (kind != TableRelationKind.Rollup)
        {
            return null;
        }

        var reads = new List<(TableDef? Table, string Column)>();
        if (RelationSpecParser.ParseRollup(mapJson).Value is { } rollup)
        {
            reads.Add((source, rollup.SourceColumn));
        }

        foreach (var key in RelationSpecParser.ParseMatch(matchJson).Value?.Keys ?? [])
        {
            reads.Add((source, key.Source));
            reads.Add((target, key.Target));
        }

        foreach (var (table, name) in reads)
        {
            var column = table?.Columns.FirstOrDefault(c => !c.IsDeleted && string.Equals(c.Code, name, StringComparison.Ordinal));
            if (column is null || !IsResult(table!, column))
            {
                continue;
            }

            return new ExpressionDiagnostic(
                ErrorCodes.TemplateInvalid,
                $"Relation {code}: a methodology fills column \"{column.Code}\" of table \"{table!.Code}\", and a relation that sums does not "
                + "see its results. Do this sum in the methodology.",
                0,
                1,
                RelationKey,
                new Dictionary<string, string> { ["relationCode"] = code, ["column"] = column.Code, ["table"] = table.Code });
        }

        return null;
    }

    /// <summary>The same for the active relations of a version.</summary>
    /// <param name="version">Version being published.</param>
    /// <param name="relations">Its relations.</param>
    public static IReadOnlyList<ExpressionDiagnostic> OfRelations(TemplateVersion version, IReadOnlyList<TableRelationDef> relations)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(relations);
        if (relations.Count == 0)
        {
            return [];
        }

        var tables = PublishChecks.LiveTables(version.Sheets).ToDictionary(t => t.Id);
        return
        [
            .. relations.Where(r => r.IsActive)
                .Select(r => OfRelation(
                    r.Code, r.RelationKind, r.MatchJson, r.MapJson,
                    tables.GetValueOrDefault(r.SourceTableDefId), tables.GetValueOrDefault(r.TargetTableDefId)))
                .OfType<ExpressionDiagnostic>(),
        ];
    }

    private void Read(CellReferenceNode cell, ResolvedReference target, string? rowKey, ExpressionSite? formula, List<ExpressionDiagnostic> found)
    {
        if (!structure.ColumnsById.TryGetValue(target.ColumnDefId, out var column) || !_tables.TryGetValue(target.TableDefId, out var table))
        {
            return;
        }

        if (column.DataType == CellDataType.Calculated)
        {
            found.Add(new ExpressionDiagnostic(
                ErrorCodes.TemplateInvalid,
                $"A methodology fills column \"{column.Code}\" of table \"{table.Code}\", and a template formula does not see its results: "
                + "a sum would be 0. Do this calculation in the methodology.",
                cell.Position,
                1,
                ColumnKey,
                new Dictionary<string, string> { ["column"] = column.Code, ["table"] = table.Code }));
            return;
        }

        if (!IsMonth(column) || CalculatedRowsOf(table) is not { Count: > 0 } calculated)
        {
            return;
        }

        var row = cell.Row switch
        {
            RowSelector.Single single => calculated.Contains(single.RowKey) ? single.RowKey : null,
            RowSelector.Range range => _ranges.Expand(table, range.FromRowKey, range.ToRowKey).FirstOrDefault(calculated.Contains),
            RowSelector.Current when rowKey is not null => calculated.Contains(rowKey) ? rowKey : null,

            // A formula of the column gives the number of every row that has no formula of its own.
            RowSelector.Current when formula is { } own && table.Id == own.TableDefId
                => calculated.Order(StringComparer.Ordinal).FirstOrDefault(key => !HasOwnFormula(table, key, own.ColumnDefId)),

            // A condition is not worked out here and may choose any row; a rule is checked in every row.
            _ => calculated.Order(StringComparer.Ordinal).First(),
        };
        if (row is null)
        {
            return;
        }

        found.Add(new ExpressionDiagnostic(
            ErrorCodes.TemplateInvalid,
            $"A methodology fills row \"{row}\" of table \"{table.Code}\" in column \"{column.Code}\", and a template formula does not see its "
            + "results: a sum would be 0. Do this calculation in the methodology, or give the formula only to rows without such results.",
            cell.Position,
            1,
            RowKey,
            new Dictionary<string, string> { ["row"] = row, ["column"] = column.Code, ["table"] = table.Code }));
    }

    private bool HasOwnFormula(TableDef table, string rowKey, int? columnDefId)
        => ownFormulas?.Contains((table.Id, rowKey, columnDefId)) == true
           || ownFormulas?.Contains((table.Id, rowKey, null)) == true
           || table.Formulas.Any(f => f is { IsDeleted: false, RowDefId: not null }
                                      && Recalculation.FormulaOutputs.Produces(f, table, rowKey, columnDefId));

    private IReadOnlySet<string> CalculatedRowsOf(TableDef table)
    {
        if (!_calculatedRows.TryGetValue(table.Id, out var rows))
        {
            _calculatedRows[table.Id] = rows = MonthColumnCalculatedRows.KeysOf(table);
        }

        return rows;
    }

    /// <summary>Whether a methodology fills the column, or some of its month cells.</summary>
    /// <param name="table">Table of the column.</param>
    /// <param name="column">Column.</param>
    internal static bool IsResult(TableDef table, ColumnDef column)
        => !column.IsDeleted
           && (column.DataType == CellDataType.Calculated || (IsMonth(column) && MonthColumnCalculatedRows.KeysOf(table).Count > 0));

    /// <summary>The same columns the results are laid over (<see cref="MonthRowResultOverlay.MonthColumns"/>).</summary>
    private static bool IsMonth(ColumnDef column) => column is { IsMonthColumn: true, MonthNumber: >= 1 and <= 12 };

    private static IEnumerable<AstNode> Children(AstNode node)
        => node switch
        {
            UnaryNode unary => [unary.Operand],
            BinaryNode binary => [binary.Left, binary.Right],
            ConditionalNode conditional => [conditional.Condition, conditional.WhenTrue, conditional.WhenFalse],
            FunctionNode function => function.Arguments,
            _ => [],
        };
}
