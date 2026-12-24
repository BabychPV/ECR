using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Templates;

/// <summary>
/// fx-registry-use-complete: which registries the formulas of a template version read - the rows <c>cfg.RegistryUse</c> with
/// <see cref="RegistryUse.TemplateFormulaSource"/>. The rule is the one of the methodologies (<see cref="RegistryReadResolver"/>).
/// </summary>
public static class TemplateRegistryUses
{
    /// <summary>Column code of a header field for the resolver; a real column code cannot contain these symbols.</summary>
    private const string HeaderPrefix = "$hdr:";

    /// <summary>A header field as a column of <see cref="FieldReadsOf"/>.</summary>
    /// <param name="fieldCode">Header field code.</param>
    public static string HeaderColumnCode(string fieldCode) => HeaderPrefix + fieldCode;

    /// <summary>The registry fields one template expression (a formula or a validation rule) can read.</summary>
    /// <param name="root">Parsed expression.</param>
    /// <param name="columns">Lookup columns and header fields of the version.</param>
    /// <param name="shapes">Registry definitions.</param>
    public static IReadOnlyList<RegistryFieldRead> FieldReadsOf(
        AstNode root, IReadOnlyList<LookupColumn> columns, IRegistryShapeSource shapes)
        => RegistryReadResolver.FieldReads([Scope(root)], columns, shapes);

    /// <summary>
    /// Whether any formula or validation rule of the version has a text that can read a registry field: a cheap test before the
    /// definitions are loaded.
    /// </summary>
    /// <param name="version">Version with its structure.</param>
    public static bool MayReadFields(TemplateVersion version)
        => Texts(version).Any(t => t.Expression.Contains("REGFIELD", StringComparison.OrdinalIgnoreCase)
                                   || t.Expression.Contains(SourceDocumentForms.Name, StringComparison.OrdinalIgnoreCase)
                                   || t.Expression.Contains("ROW.", StringComparison.OrdinalIgnoreCase));

    /// <summary>What every live formula and active validation rule of the version reads, by "sheet.table".</summary>
    /// <param name="version">Version with its structure.</param>
    /// <param name="formulaEngine">Parser.</param>
    /// <param name="shapes">Registry definitions.</param>
    public static IReadOnlyList<(string Reader, IReadOnlyList<RegistryFieldRead> Reads)> FieldReadsOfVersion(
        TemplateVersion version, IFormulaEngine formulaEngine, RegistryShapeCatalog shapes)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);
        ArgumentNullException.ThrowIfNull(shapes);

        List<LookupColumn> columns =
        [
            .. LookupColumns(version)
                .Where(c => shapes.CodeOf(c.RegistryId) is not null)
                .Select(c => new LookupColumn(c.Column.Code, shapes.CodeOf(c.RegistryId)!, c.RegistryId, c.HasDefault)),
            .. version.HeaderFields
                .Where(f => !f.IsDeleted && f is { DataType: CellDataType.Lookup, LookupRegistryDefId: { } id } && shapes.CodeOf(id) is not null)
                .Select(f => new LookupColumn(
                    HeaderColumnCode(f.Code), shapes.CodeOf(f.LookupRegistryDefId!.Value)!, f.LookupRegistryDefId!.Value, HasDefault: false)),
        ];
        return
        [
            .. Texts(version)
                .Select(t => (t.Reader, Parsed: formulaEngine.Parse(t.Expression, t.Dialect).Expression))
                .Where(t => t.Parsed is not null)
                .Select(t => (t.Reader, (IReadOnlyList<RegistryFieldRead>)
                    [.. FieldReadsOf(t.Parsed!.Root, columns, shapes), .. SourceDocumentFieldReads.Of([t.Parsed!.Root])])),
        ];
    }

    private static IEnumerable<(string Reader, string Expression, ExpressionDialect Dialect)> Texts(TemplateVersion version)
        => from sheet in version.Sheets
           where !sheet.IsDeleted
           from table in sheet.Tables
           where !table.IsDeleted
           from text in table.Formulas.Where(f => !f.IsDeleted).Select(f => (f.Expression, f.Dialect))
               .Concat(table.ValidationRules.Where(r => r.IsActive).Select(r => (r.Expression, Dialect: ExpressionDialect.Template)))
           select (sheet.Code + "." + table.Code, text.Expression, text.Dialect);

    private static RegistryReadScope Scope(AstNode root)
        => new(
            string.Empty,
            [ForResolver(root)],
            Array.Empty<AstNode>().ToLookup(_ => string.Empty),
            new Dictionary<string, (IReadOnlyList<string> Parameters, AstNode Body)>());

    /// <summary>Whether a formula of the version can read a registry at all: otherwise the definitions are not loaded.</summary>
    /// <param name="version">Version with its structure.</param>
    /// <param name="dependencies">Dependencies of its formulas (<see cref="PublishChecks.Dependencies"/>).</param>
    public static bool CanExist(TemplateVersion version, IReadOnlyList<FormulaDependency> dependencies)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(dependencies);
        var lookups = LookupColumns(version).Select(c => c.Column.Id).ToHashSet();
        return dependencies.Any(d => d.DependsOnKind is DependencyExtractor.KindRegistry or DependencyExtractor.KindHeader
                                     || (d.ColumnDefId is { } column && lookups.Contains(column)));
    }

    /// <summary>The uses of every live formula: the registries it names with their field paths, then the ones it reaches.</summary>
    /// <param name="version">Version with its structure.</param>
    /// <param name="dependencies">Dependencies of its formulas.</param>
    /// <param name="formulaEngine">Parser of the formulas.</param>
    /// <param name="definitions">Registry definitions with their fields.</param>
    public static IReadOnlyList<RegistryUse> Of(
        TemplateVersion version, IReadOnlyList<FormulaDependency> dependencies, IFormulaEngine formulaEngine,
        IReadOnlyList<RegistryDef> definitions)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(dependencies);
        ArgumentNullException.ThrowIfNull(formulaEngine);
        ArgumentNullException.ThrowIfNull(definitions);

        var shapes = RegistryShapeCatalog.From(definitions, new Dictionary<int, IReadOnlyList<RegistryKeyDef>>());
        var codes = definitions.ToDictionary(d => d.Id, d => d.Code);
        var columns = LookupColumns(version)
            .Where(c => codes.ContainsKey(c.RegistryId))
            .ToDictionary(c => c.Column.Id, c => new LookupColumn(c.Column.Code, codes[c.RegistryId], c.RegistryId, c.HasDefault));
        List<LookupColumn> header =
        [
            .. version.HeaderFields
                .Where(f => !f.IsDeleted && f is { DataType: CellDataType.Lookup, LookupRegistryDefId: { } id } && codes.ContainsKey(id))
                .Select(f => new LookupColumn(
                    HeaderPrefix + f.Code, codes[f.LookupRegistryDefId!.Value], f.LookupRegistryDefId!.Value, HasDefault: false)),
        ];
        var edges = dependencies.Where(d => d.FormulaDefId is not null).ToLookup(d => d.FormulaDefId!.Value);

        var result = new List<RegistryUse>();
        foreach (var formula in PublishChecks.LiveTables(version.Sheets).SelectMany(t => t.Formulas).Where(f => !f.IsDeleted))
        {
            var own = edges[formula.Id].ToList();
            if (own.Count == 0 || formulaEngine.Parse(formula.Expression, formula.Dialect).Expression is not { } parsed)
            {
                continue;
            }

            foreach (var edge in own.Where(e => e is { DependsOnKind: DependencyExtractor.KindRegistry, TableDefId: null }))
            {
                if (edge.RowKey is { } code && shapes.IdOf(code) is { } named)
                {
                    result.Add(RegistryUse.ForTemplateFormula(formula.Id, named, edge.FilterJson));
                }
            }

            List<LookupColumn> read =
            [
                .. own.Select(e => e.ColumnDefId).OfType<int>().Distinct().Where(columns.ContainsKey).Select(id => columns[id]),
                .. own.Exists(e => e.DependsOnKind == DependencyExtractor.KindHeader) ? header : [],
            ];
            result.AddRange(RegistryReadResolver.Resolve([Scope(parsed.Root)], read, shapes).Reads
                .Select(r => shapes.IdOf(r.RegistryCode)).OfType<int>()
                .Select(id => RegistryUse.ForTemplateFormula(formula.Id, id, fieldPath: null)));
        }

        return result;
    }

    /// <summary>Live formulas that do not parse, as "sheet / table / column or row": nothing is recorded for them.</summary>
    /// <param name="version">Version with its structure.</param>
    /// <param name="formulaEngine">Parser of the formulas.</param>
    public static IReadOnlyList<string> Unreadable(TemplateVersion version, IFormulaEngine formulaEngine)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(formulaEngine);

        return
        [
            .. from sheet in version.Sheets
               where !sheet.IsDeleted
               from table in sheet.Tables
               where !table.IsDeleted
               from formula in table.Formulas
               where !formula.IsDeleted && formulaEngine.Parse(formula.Expression, formula.Dialect).Expression is null
               select string.Join(
                   " / ",
                   new[]
                   {
                       sheet.Code, table.Code,
                       table.Rows.FirstOrDefault(r => r.Id == formula.RowDefId)?.RowKeyValue,
                       table.Columns.FirstOrDefault(c => c.Id == formula.ColumnDefId)?.Code,
                   }.Where(part => part is not null)),
        ];
    }

    private static IEnumerable<(ColumnDef Column, int RegistryId, bool HasDefault)> LookupColumns(TemplateVersion version)
        => from table in PublishChecks.LiveTables(version.Sheets)
           from column in table.Columns
           where !column.IsDeleted && column is { DataType: CellDataType.Lookup, LookupRegistryDefId: not null }
           select (
               column,
               column.LookupRegistryDefId!.Value,
               !string.IsNullOrWhiteSpace(column.DefaultValue)
               || table.Rows.Any(r => !r.IsDeleted && r.CellDefaults.ContainsKey(column.Code)));

    /// <summary>
    /// The resolver knows the names of the methodology dialect: exact case, a cell is a key. The template dialect ignores the case, and a
    /// cell can be chosen by a condition that reads registries itself.
    /// </summary>
    private static AstNode ForResolver(AstNode node)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (node)
        {
            case FunctionNode call:
                var name = RegistryForms.Handles(call.Name, ExpressionDialect.Template)
                           || call.Name.Equals(RegistryForms.Field, StringComparison.OrdinalIgnoreCase)
                    ? call.Name.ToUpperInvariant()
                    : call.Name.Equals("IF", StringComparison.OrdinalIgnoreCase) ? "if" : call.Name;
                return new FunctionNode(name, [.. call.Arguments.Select(ForResolver)]);
            case BinaryNode binary:
                return binary with { Left = ForResolver(binary.Left), Right = ForResolver(binary.Right) };
            case UnaryNode unary:
                return unary with { Operand = ForResolver(unary.Operand) };
            case ConditionalNode conditional:
                return new ConditionalNode(
                    ForResolver(conditional.Condition), ForResolver(conditional.WhenTrue), ForResolver(conditional.WhenFalse));
            case CellReferenceNode { Row: RowSelector.Predicate predicate } cell:
                return new ConditionalNode(
                    ForResolver(predicate.Condition), Key(cell.ColumnSelector), new LiteralNode(null, ExpressionValueType.Null));
            case CellReferenceNode cell:
                return Key(cell.ColumnSelector);
            case SymbolReferenceNode { Kind: SymbolKind.Header } field:
                return Key(HeaderPrefix + field.Name);
            default:
                return node;
        }
    }

    private static FunctionNode Key(string code) => new("$key", [new LiteralNode(code, ExpressionValueType.Text)]);
}
