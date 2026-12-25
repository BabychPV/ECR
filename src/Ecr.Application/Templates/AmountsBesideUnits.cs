// src/Ecr.Application/Templates/AmountsBesideUnits.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Templates;

/// <summary>
/// fx-unit-check-neighbour: sums over an amount whose unit is chosen in each row, in the column beside it. The numbers are added as they
/// are, tonnes to kilograms.
/// </summary>
/// <remarks>
/// A warning and not <c>ECR-TMPL-4223</c>: nothing in the template says that the two columns belong together, only their places do, and a
/// template that could be published before still can be. <see cref="SnapshotUnitContext"/> refuses a sum over the unit column itself.
/// </remarks>
public static class AmountsBesideUnits
{
    private const string PerRowKey = "expr.unit.rowScopedAggregate";

    /// <summary>Finds the sums.</summary>
    /// <param name="version">Version being published, with its structure.</param>
    /// <param name="formulaEngine">Parser of the formulas.</param>
    /// <returns>One line for each table and amount; empty - nothing to warn about.</returns>
    public static IReadOnlyList<string> Find(TemplateVersion version, IFormulaEngine formulaEngine)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);

        // Most templates have no such column: their formulas are not parsed once more.
        if (!PublishChecks.LiveTables(version.Sheets).Any(t => t.Columns.Any(c => !c.IsDeleted && c.DataType == CellDataType.Unit)))
        {
            return [];
        }

        var found = new List<string>();
        foreach (var table in PublishChecks.LiveTables(version.Sheets))
        {
            foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
            {
                if (formulaEngine.Parse(formula.Expression, formula.Dialect).Expression is not { } parsed)
                {
                    continue;
                }

                // The walk over the expression is that of the refusal, CONVERT included; only the question about a column differs.
                var context = new Context(version, table);
                var diagnostics = new List<ExpressionDiagnostic>();
                new UnitChecker().Check(parsed.Root, context, diagnostics);
                if (diagnostics.Any(d => d.MessageKey == PerRowKey))
                {
                    found.AddRange(context.Found.Select(f =>
                        $"a formula of table {table.Code} aggregates {f.Table}.{f.Amount}, and the unit of each row stands in {f.Table}.{f.Unit}"));
                }
            }
        }

        return [.. found.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Knows no units: it answers only whether a column is an amount with its unit in the next column.</summary>
    private sealed class Context(TemplateVersion version, TableDef own) : IUnitContext
    {
        public HashSet<(string Table, string Amount, string Unit)> Found { get; } = [];

        public int? GetReferenceUnit(CellReferenceNode reference) => null;

        public int? GetColumnUnit(int tableDefId, int columnDefId) => null;

        public int? GetConstantUnit(string code) => null;

        public byte GetDimension(int unitId) => 0;

        public int? FindDerived(int numeratorUnitId, int denominatorUnitId) => null;

        public int? ResolveUnitByCode(string code) => null;

        public bool IsRowScopedUnit(CellReferenceNode reference)
        {
            if (TableOf(reference) is not { } table)
            {
                return false;
            }

            var columns = table.Columns.Where(c => !c.IsDeleted).OrderBy(c => c.Ordinal).ThenBy(c => c.Id).ToList();
            var at = columns.FindIndex(c => string.Equals(c.Code, reference.ColumnSelector, StringComparison.OrdinalIgnoreCase));
            if (at < 0 || at + 1 >= columns.Count)
            {
                return false;
            }

            var (amount, next) = (columns[at], columns[at + 1]);
            if (amount.UnitId is not null
                || amount.DataType is not (CellDataType.Int or CellDataType.Decimal or CellDataType.Formula or CellDataType.Calculated)
                || next.DataType != CellDataType.Unit)
            {
                return false;
            }

            Found.Add((table.Code, amount.Code, next.Code));
            return true;
        }

        /// <summary>The table of a reference: without a code its own one; a code that several sheets have means first the own sheet.</summary>
        private TableDef? TableOf(CellReferenceNode reference)
            => reference.TableCode is null
                ? own
                : PublishChecks.LiveTables(version.Sheets.Where(s => reference.SheetCode is null
                                                                     || string.Equals(s.Code, reference.SheetCode, StringComparison.OrdinalIgnoreCase)))
                    .Where(t => string.Equals(t.Code, reference.TableCode, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(t => t.SheetDefId == own.SheetDefId ? 0 : 1)
                    .FirstOrDefault();
    }
}
