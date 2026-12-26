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
/// F164: the formulas of a version that read an attribute their registry does not have, directly or through a reference. In a document it has
/// no value to read.
/// </summary>
/// <remarks>
/// The same type checker as for the methodologies, so both name the same attributes. An entry whose registry is not known from the text and a
/// computed path are not judged; of a choice between two entries (<c>IF</c>, <c>IFERROR</c>) the first is.
/// </remarks>
public static class FormulaAttributeCheck
{
    /// <summary>Key of the finding.</summary>
    public const string MessageKey = "err.ECR-TMPL-0422.formulaAttributeUnknown";

    /// <summary>One finding for each missing attribute of each live formula.</summary>
    /// <param name="version">Version with its structure.</param>
    /// <param name="formulaEngine">Parser.</param>
    /// <param name="definitions">Active registries with their fields.</param>
    public static IReadOnlyList<ExpressionDiagnostic> Run(
        TemplateVersion version, IFormulaEngine formulaEngine, IReadOnlyList<RegistryDef> definitions)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);
        ArgumentNullException.ThrowIfNull(definitions);

        var shapes = RegistryShapeCatalog.From(definitions, new Dictionary<int, IReadOnlyList<RegistryKeyDef>>());
        var codes = definitions.ToDictionary(d => d.Id, d => d.Code);
        var checker = new TypeChecker();
        var findings = new List<ExpressionDiagnostic>();
        foreach (var sheet in version.Sheets.Where(s => !s.IsDeleted))
        {
            foreach (var table in sheet.Tables.Where(t => !t.IsDeleted))
            {
                var context = new Context(version, table, shapes, codes);
                foreach (var formula in table.Formulas.Where(f => !f.IsDeleted))
                {
                    // A text that does not parse has its own finding.
                    if (formulaEngine.Parse(formula.Expression, formula.Dialect).Expression is not { } parsed)
                    {
                        continue;
                    }

                    var found = new List<ExpressionDiagnostic>();
                    checker.Check(parsed.Root, context, found);
                    findings.AddRange(found
                        .Where(d => d.MessageKey == "expr.registryFieldUnknown")
                        .Select(d => Finding(d, PlaceOf(sheet, table, formula))));
                }
            }
        }

        return findings;
    }

    private static ExpressionDiagnostic Finding(ExpressionDiagnostic found, string place)
    {
        var parameters = found.MessageParams ?? new Dictionary<string, string>();
        var registry = parameters.GetValueOrDefault("registry", string.Empty);
        var field = parameters.GetValueOrDefault("field", string.Empty);
        return new ExpressionDiagnostic(
            ErrorCodes.TemplateInvalid,
            $"Formula {place}: registry \"{registry}\" has no attribute \"{field}\".",
            found.Position,
            found.Length,
            MessageKey,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["place"] = place, ["registry"] = registry, ["field"] = field });
    }

    /// <summary>"sheet / table / row / column", as much of it as the formula has.</summary>
    private static string PlaceOf(SheetDef sheet, TableDef table, FormulaDef formula)
        => string.Join(
            " / ",
            new[]
            {
                sheet.Code, table.Code,
                table.Rows.FirstOrDefault(r => r.Id == formula.RowDefId)?.RowKeyValue,
                table.Columns.FirstOrDefault(c => c.Id == formula.ColumnDefId)?.Code,
            }.Where(part => part is not null));

    /// <summary>Which registry an entry in a formula of one table belongs to. Types are not judged here.</summary>
    private sealed class Context(
        TemplateVersion version, TableDef table, RegistryShapeCatalog shapes, Dictionary<int, string> codes) : ITypeContext
    {
        public IRegistryShapeSource? Registries => shapes;

        public string? GetReferenceRegistry(CellReferenceNode reference)
        {
            // Without a table it is the table of the formula.
            List<TableDef> tables = reference.TableCode is null
                ? [table]
                : [.. version.Sheets
                    .Where(s => !s.IsDeleted && (reference.SheetCode is null || Same(s.Code, reference.SheetCode)))
                    .SelectMany(s => s.Tables)
                    .Where(t => !t.IsDeleted && Same(t.Code, reference.TableCode))];
            var registries = tables
                .Select(t => t.Columns.FirstOrDefault(c => !c.IsDeleted && Same(c.Code, reference.ColumnSelector)))
                .Select(c => c is { DataType: CellDataType.Lookup, LookupRegistryDefId: { } id } ? codes.GetValueOrDefault(id) : null)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            // Tables of the same code in several sheets that disagree: not certain, not judged.
            return registries.Count == 1 ? registries[0] : null;
        }

        public string? GetHeaderRegistry(string code)
            => version.HeaderFields.FirstOrDefault(f => !f.IsDeleted && Same(f.Code, code))
                is { DataType: CellDataType.Lookup, LookupRegistryDefId: { } id }
                ? codes.GetValueOrDefault(id)
                : null;

        public ExpressionValueType GetReferenceType(CellReferenceNode reference) => ExpressionValueType.Null;

        public ExpressionValueType GetColumnType(int tableDefId, int columnDefId) => ExpressionValueType.Null;

        public ExpressionValueType GetArgumentType(string name) => ExpressionValueType.Null;

        private static bool Same(string left, string? right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
    }
}
