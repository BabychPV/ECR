// src/Ecr.Application/Templates/MixedUnitFormulas.cs
using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Templates;

/// <summary>
/// F264: formulas that combine or compare amounts of rows with different units (tonnes to kilograms), as they are. The unit of a row is found by
/// <see cref="RowUnits"/>; the check of units refuses only what the columns say by themselves.
/// </summary>
/// <remarks>
/// A warning and not a refusal: a template that could be published before still can be. A factor may be a conversion made by hand, so an
/// amount that is multiplied or divided is not looked at, and <c>CONVERT</c> is the answer to the warning. A computed column without a unit
/// of its own may hold such a result: it is looked at only when its formula shows that it keeps the unit of the row.
/// </remarks>
public static class MixedUnitFormulas
{
    /// <summary>Finds the formulas, one line for each table and set of units.</summary>
    /// <param name="version">Template version with its structure.</param>
    /// <param name="formulaEngine">Parser of the formulas.</param>
    /// <param name="catalogue">Units by code.</param>
    /// <returns>The lines in the order of the sheets and tables; empty - nothing to say.</returns>
    public static IReadOnlyList<MixedUnitsDto> Find(TemplateVersion version, IFormulaEngine formulaEngine, UnitCatalogSnapshot catalogue)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);
        ArgumentNullException.ThrowIfNull(catalogue);

        // Most templates have no unit in their rows: their formulas are not parsed once more.
        if (!PublishChecks.LiveTables(version.Sheets).Any(t => t.Columns.Any(c => c is { IsDeleted: false, DataType: CellDataType.Unit })
                                                               || t.Rows.Any(r => r is { IsDeleted: false, UnitId: not null })))
        {
            return [];
        }

        var structure = PublishChecks.Snapshot(version);
        var tables = PublishChecks.LiveTables(version.Sheets).ToDictionary(t => t.Id);
        var names = catalogue.Units.Values.DistinctBy(u => u.Id).ToDictionary(u => u.Id);
        var kept = new KeptUnits(structure, formulaEngine);
        var found = new List<MixedUnitsDto>();
        foreach (var sheet in version.Sheets.Where(s => !s.IsDeleted).OrderBy(s => s.Ordinal))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted).OrderBy(t => t.Ordinal))
            {
                var mixed = new List<(LocalizedText Name, int[] Units, bool Chosen)>();
                foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
                {
                    if (NameOf(table, formula) is { } name
                        && formulaEngine.Parse(formula.Expression, formula.Dialect).Expression is { } parsed
                        && new Walk(structure, tables, kept, table, formula).Of(parsed.Root) is { } units)
                    {
                        mixed.Add((name, units.Known, units.Chosen));
                    }
                }

                found.AddRange(mixed
                    .GroupBy(m => (Units: string.Join(',', m.Units), m.Chosen))
                    .Select(g => new MixedUnitsDto(
                        sheet.NameL10n, table.NameL10n,
                        [.. g.Take(TemplateConnectionPlan.MaxNames).Select(m => m.Name)], g.Count(),
                        [.. g.First().Units.Select(id => UnitName(id, names))], g.Key.Chosen)));
            }
        }

        return found;
    }

    /// <summary>The column the formula fills; a formula of a whole row has the name of the row.</summary>
    private static LocalizedText? NameOf(TableDef table, FormulaDef formula)
        => table.Columns.FirstOrDefault(c => c.Id == formula.ColumnDefId)?.HeaderL10n
           ?? table.Rows.FirstOrDefault(r => r.Id == formula.RowDefId)?.LabelL10n;

    private static LocalizedText UnitName(int id, Dictionary<int, UnitRef> names)
        => names.TryGetValue(id, out var unit)
            ? unit.SymbolL10n is { Count: > 0 } symbol ? new LocalizedText(symbol) : Same(unit.Code)
            : Same(id.ToString(CultureInfo.InvariantCulture));

    private static LocalizedText Same(string text) => new(new Dictionary<string, string> { ["en"] = text });

    /// <summary>The walk over one formula.</summary>
    private sealed class Walk(
        TemplateVersionSnapshot structure, Dictionary<int, TableDef> tables, KeptUnits kept, TableDef own, FormulaDef formula)
    {
        private static readonly RangeExpander Ranges = new();

        private readonly SortedSet<int> _known = [];
        private readonly List<ExpressionDiagnostic> _tooDeep = [];
        private bool _chosen;
        private bool _mixed;

        /// <summary>The different units the formula combines; <c>null</c> - it combines none.</summary>
        public (int[] Known, bool Chosen)? Of(AstNode root)
        {
            Settle(Visit(root));
            return _mixed ? ([.. _known], _chosen) : null;
        }

        /// <summary>The amounts whose own numbers reach the result of the node, and whether the node has combined them.</summary>
        private Amounts Visit(AstNode node)
        {
            // An expression too deep for the stack is refused by the checks of the publication.
            if (!TraversalStackGuard.TryEnter(node, _tooDeep))
            {
                return Amounts.None;
            }

            switch (node)
            {
                case CellReferenceNode reference:
                    return Column(reference) is { } column && tables.TryGetValue(column.TableDefId, out var table)
                        ? new Amounts([(table, column, reference.Row)], false, reference.Row is RowSelector.Range or RowSelector.Predicate)
                        : Amounts.None;

                case UnaryNode unary:
                    return Visit(unary.Operand);

                case BinaryNode { Operator: BinaryOperator.Add or BinaryOperator.Subtract } sum:
                    return Combined([sum.Left, sum.Right]);

                case BinaryNode
                {
                    Operator: BinaryOperator.Equal or BinaryOperator.NotEqual or BinaryOperator.Greater or BinaryOperator.GreaterOrEqual
                        or BinaryOperator.Less or BinaryOperator.LessOrEqual
                } compared:
                    Settle(Combined([compared.Left, compared.Right]));
                    return Amounts.None;

                case BinaryNode other:
                    return Separate([other.Left, other.Right]);

                case ConditionalNode conditional:
                    Settle(Visit(conditional.Condition));
                    return Either([conditional.WhenTrue, conditional.WhenFalse]);

                case FunctionNode function:
                    return Function(function);

                default:
                    return Amounts.None;
            }
        }

        private Amounts Function(FunctionNode node)
        {
            var arguments = node.Arguments;
            switch (node.Name.ToUpperInvariant())
            {
                case "SUM" or "AVERAGE" or "MIN" or "MAX":
                    return Combined(arguments);

                // The numbers added stand in the last argument; the first one is compared, unless it is the only range.
                case "SUMIF" when arguments.Count > 0:
                    Separate(arguments.Count > 2 ? [arguments[0], arguments[1]] : [.. arguments.Skip(1)]);
                    return Combined([arguments.Count > 2 ? arguments[^1] : arguments[0]]);

                case "ROUND" or "ABS" when arguments.Count > 0:
                    Separate([.. arguments.Skip(1)]);
                    return Visit(arguments[0]);

                case "IF" when arguments.Count == 3:
                    Separate([arguments[0]]);
                    return Either([arguments[1], arguments[2]]);

                case "IFERROR":
                    return Either(arguments);

                default:
                    return Separate(arguments);
            }
        }

        private Amounts Combined(IReadOnlyList<AstNode> nodes)
        {
            var parts = nodes.Select(Visit).Where(p => p.Terms.Count > 0).ToList();
            return new Amounts([.. parts.SelectMany(p => p.Terms)], parts.Count > 1 || parts.Exists(p => p.Combined || p.Many), false);
        }

        /// <summary>One of the values is the result, so they are not combined with each other.</summary>
        private Amounts Either(IReadOnlyList<AstNode> nodes)
        {
            var parts = nodes.Select(Visit).ToList();
            parts.ForEach(Settle);
            return new Amounts([.. parts.SelectMany(p => p.Terms)], false, parts.Exists(p => p.Many));
        }

        /// <summary>The result is a number of another kind: nothing of the amounts goes on.</summary>
        private Amounts Separate(IReadOnlyList<AstNode> nodes)
        {
            foreach (var node in nodes)
            {
                Settle(Visit(node));
            }

            return Amounts.None;
        }

        /// <summary>Compares the units of the amounts that were combined.</summary>
        private void Settle(Amounts amounts)
        {
            // Units that stand in the columns alone are the matter of UnitChecker, which refuses them.
            if (!amounts.Combined || amounts.Terms.TrueForAll(t => t.Column.UnitId is not null))
            {
                return;
            }

            var terms = amounts.Terms.ConvertAll(t => (t.Table, t.Column, Rows: RowsOf(t.Table, t.Row),
                Unit: RowUnits.UnitColumnOf(t.Table, t.Column, static _ => true)));

            // A formula of a column stands in every row, and "the same row" is another one each time.
            var ownRow = own.Rows.FirstOrDefault(r => r.Id == formula.RowDefId)?.RowKeyValue;
            IReadOnlyList<string> ownRows = ownRow is null && terms.Exists(t => t.Rows is null)
                ? [.. own.Rows.Where(r => !r.IsDeleted).Select(r => r.RowKeyValue).DefaultIfEmpty(string.Empty)]
                : [ownRow ?? string.Empty];
            foreach (var row in ownRows)
            {
                var known = new HashSet<int>();
                var chosen = new HashSet<(int Column, string Row)>();
                foreach (var (table, column, rows, unitColumn) in terms)
                {
                    if (column.UnitId is { } unitOfColumn)
                    {
                        known.Add(unitOfColumn);
                    }
                    else if (unitColumn is null)
                    {
                        known.UnionWith((rows ?? [row])
                            .Select(key => structure.RowsByKey.GetValueOrDefault((table.Id, key))?.UnitId)
                            .Where(unit => unit is not null)
                            .Select(unit => unit!.Value));
                    }
                    else if (UsualUnit(unitColumn) is { } usual)
                    {
                        known.Add(usual);
                    }
                    else
                    {
                        chosen.UnionWith((rows ?? [row]).Select(key => (unitColumn.Id, key)));
                    }
                }

                if (known.Count + chosen.Count > 1)
                {
                    _mixed = true;
                    _chosen |= chosen.Count > 0;
                    _known.UnionWith(known);
                }
            }
        }

        /// <summary>The unit every row has until a person chooses another one; a template row has no default of its own for a unit.</summary>
        private static int? UsualUnit(ColumnDef unitColumn)
            => string.IsNullOrWhiteSpace(unitColumn.DefaultValue) ? null : ColumnDefaultValues.Parse(unitColumn)?.ValueUnitId;

        /// <summary>The rows of a reference; <c>null</c> - the row of the formula.</summary>
        private static IReadOnlyList<string>? RowsOf(TableDef table, RowSelector selector)
            => selector switch
            {
                RowSelector.Current => null,
                RowSelector.Single single => [single.RowKey],
                RowSelector.Range range => Ranges.Expand(table, range.FromRowKey, range.ToRowKey),

                // Which rows fit is known only in a document; a table without template rows gets them there, any number of them.
                _ => table.Rows.Any(r => !r.IsDeleted)
                    ? [.. table.Rows.Where(r => !r.IsDeleted).Select(r => r.RowKeyValue)]
                    : [string.Empty, "*"],
            };

        /// <summary>The amounts of a reference: a column with numbers whose unit is known or is that of the row.</summary>
        private ColumnDef? Column(CellReferenceNode reference)
        {
            var column = reference.ColumnSelector is "{Month}" or "{Period}"
                ? own.Columns.FirstOrDefault(c => c.Id == formula.ColumnDefId)
                : SnapshotReferences.Column(structure, reference, own.Id);
            return column is not null && IsNumber(column) && tables.TryGetValue(column.TableDefId, out var table)
                   && (column.UnitId is not null || kept.Has(table, column))
                ? column
                : null;
        }
    }

    private static bool IsNumber(ColumnDef column)
        => column.DataType is CellDataType.Int or CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated;

    /// <summary>
    /// Which columns without a unit of their own hold amounts in the unit of the row: those a person fills, and the computed ones whose formula
    /// only copies, adds or rounds such amounts of the same row.
    /// </summary>
    private sealed class KeptUnits(TemplateVersionSnapshot structure, IFormulaEngine formulaEngine)
    {
        private readonly Dictionary<int, bool> _known = [];
        private readonly List<ExpressionDiagnostic> _tooDeep = [];

        public bool Has(TableDef table, ColumnDef column)
        {
            if (_known.TryGetValue(column.Id, out var known))
            {
                return known;
            }

            // A column that reads itself shows nothing.
            _known[column.Id] = false;
            var formulas = table.Formulas
                .Where(f => !f.IsDeleted && f.Scope == FormulaScope.Column && f.ColumnDefId == column.Id)
                .ToList();
            var computed = column.DataType is CellDataType.Formula or CellDataType.Calculated;
            return _known[column.Id] = formulas.Count == 0
                ? !computed
                : formulas.TrueForAll(f => formulaEngine.Parse(f.Expression, f.Dialect).Expression is { } parsed && Keeps(parsed.Root, table, column));
        }

        private bool Keeps(AstNode node, TableDef table, ColumnDef column)
            => TraversalStackGuard.TryEnter(node, _tooDeep) && node switch
            {
                CellReferenceNode { Row: RowSelector.Current } reference
                    => SnapshotReferences.Column(structure, reference, table.Id) is { UnitId: null } read
                       && read.TableDefId == table.Id && IsNumber(read)
                       && RowUnits.UnitColumnOf(table, read, static _ => true)?.Id == RowUnits.UnitColumnOf(table, column, static _ => true)?.Id
                       && Has(table, read),
                UnaryNode unary => Keeps(unary.Operand, table, column),
                BinaryNode { Operator: BinaryOperator.Add or BinaryOperator.Subtract } sum
                    => Keeps(sum.Left, table, column) && Keeps(sum.Right, table, column),
                FunctionNode { Arguments.Count: > 0 } function => function.Name.ToUpperInvariant() switch
                {
                    "SUM" => function.Arguments.All(a => Keeps(a, table, column)),
                    "ROUND" or "ABS" => Keeps(function.Arguments[0], table, column),
                    _ => false,
                },
                _ => false,
            };
    }

    /// <param name="Terms">The amounts.</param>
    /// <param name="Combined">They have been put together already.</param>
    /// <param name="Many">One of them stands for many rows, so SUM and its like put them together.</param>
    private sealed record Amounts(List<(TableDef Table, ColumnDef Column, RowSelector Row)> Terms, bool Combined, bool Many)
    {
        public static Amounts None { get; } = new([], false, false);
    }
}
