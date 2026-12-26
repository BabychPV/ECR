using System.Globalization;
using System.Runtime.CompilerServices;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Templates;

/// <summary>
/// F164, F218: the formulas and the active validation rules of a version that read an attribute their registry does not have, directly or
/// through a reference, or go on behind an attribute that is no reference. In a document there is no value to read.
/// </summary>
/// <remarks>
/// The same type checker as for the methodologies, so both name the same attributes. An entry whose registry is not known from the text and a
/// computed path are not judged, nor is a choice (<c>IF</c>, <c>IFERROR</c>) between entries of different registries: one of them may have the
/// attribute.
/// </remarks>
public static class FormulaAttributeCheck
{
    /// <summary>Key of the finding.</summary>
    public const string MessageKey = "err.ECR-TMPL-0422.formulaAttributeUnknown";

    /// <summary>Key of the finding for a person who may not see the registry.</summary>
    public const string HiddenMessageKey = "err.ECR-TMPL-0422.formulaAttributeUnknownHidden";

    /// <summary>Key of the finding: a path goes on behind an attribute that is no reference.</summary>
    public const string NoReferenceKey = "err.ECR-TMPL-0422.formulaAttributeNoReference";

    /// <summary>The same for a person who may not see the registry.</summary>
    public const string HiddenNoReferenceKey = "err.ECR-TMPL-0422.formulaAttributeNoReferenceHidden";

    private const string UnknownField = "expr.registryFieldUnknown";
    private const string NoLookupField = "expr.registryFieldNotLookup";

    /// <summary>One finding for each such attribute of each live formula and active rule.</summary>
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
                var texts = table.Formulas.Where(f => !f.IsDeleted)
                    .Select(f => (f.Expression, f.Dialect, Place: PlaceOf(sheet, table, f)))
                    .Concat(table.ValidationRules.Where(r => r.IsActive)
                        .Select(r => (r.Expression, Dialect: ExpressionDialect.Template, Place: $"{sheet.Code} / {table.Code} / {r.Code}")));
                foreach (var (expression, dialect, place) in texts)
                {
                    // A text that does not parse has its own finding.
                    if (formulaEngine.Parse(expression, dialect).Expression is not { } parsed)
                    {
                        continue;
                    }

                    var found = new List<ExpressionDiagnostic>();
                    checker.Check(parsed.Root, context, found);
                    var choices = new List<(int From, int To)>();
                    CollectChoices(parsed.Root, context, choices);
                    findings.AddRange(found
                        .Where(d => (d.MessageKey == UnknownField || IsNoReference(d, shapes))
                                    && !choices.Exists(c => d.Position >= c.From && d.Position < c.To))
                        .Select(d => Finding(d, place)));
                }
            }
        }

        return findings;
    }

    /// <summary>The findings as a person may read them: without the code of a registry the person may not see.</summary>
    /// <param name="findings">Findings of <see cref="Run"/>.</param>
    /// <param name="sees">Whether the person may see the registry with this code.</param>
    public static IReadOnlyList<ExpressionDiagnostic> ToldTo(IReadOnlyList<ExpressionDiagnostic> findings, Func<string, bool> sees)
    {
        ArgumentNullException.ThrowIfNull(findings);
        ArgumentNullException.ThrowIfNull(sees);

        return
        [
            .. findings.Select(f => f.MessageParams is { } p && !sees(p["registry"])
                ? f with
                {
                    Message = f.MessageKey == NoReferenceKey
                        ? $"{p["place"]}: attribute \"{p["field"]}\" is not a reference, nothing can be read behind it."
                        : $"{p["place"]}: the registry behind the reference has no attribute \"{p["field"]}\".",
                    MessageKey = f.MessageKey == NoReferenceKey ? HiddenNoReferenceKey : HiddenMessageKey,
                    MessageParams = new Dictionary<string, string>(StringComparer.Ordinal) { ["place"] = p["place"], ["field"] = p["field"] },
                }
                : f),
        ];
    }

    /// <summary>Where the paths stand that are read from a choice between entries of different registries.</summary>
    private static void CollectChoices(AstNode node, Context context, List<(int From, int To)> found)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (node is FunctionNode { Arguments: [var entry, LiteralNode { Value: string path } literal] } field && IsNamed(field, RegistryForms.Field)
            && Registries(entry, context).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any())
        {
            found.Add((literal.Position, literal.Position + path.Length + 2));
        }

        IReadOnlyList<AstNode> children = node switch
        {
            UnaryNode unary => [unary.Operand],
            BinaryNode binary => [binary.Left, binary.Right],
            ConditionalNode choice => [choice.Condition, choice.WhenTrue, choice.WhenFalse],
            FunctionNode function => function.Arguments,
            _ => [],
        };
        foreach (var child in children)
        {
            CollectChoices(child, context, found);
        }
    }

    /// <summary>The registries an entry can belong to; one that is not known is different from all others.</summary>
    private static IEnumerable<string> Registries(AstNode entry, Context context)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        switch (entry)
        {
            case LiteralNode:
                return [];
            case ConditionalNode choice:
                return Registries(choice.WhenTrue, context).Concat(Registries(choice.WhenFalse, context));
            case FunctionNode { Arguments: [_, var whenTrue, var whenFalse] } choice when IsNamed(choice, "IF"):
                return Registries(whenTrue, context).Concat(Registries(whenFalse, context));
            case FunctionNode { Arguments: [var first, var second] } choice when IsNamed(choice, "IFERROR"):
                return Registries(first, context).Concat(Registries(second, context));
            case FunctionNode { Arguments: [var named, ..] } search when IsNamed(search, RegistryForms.Find) || IsNamed(search, RegistryForms.One):
                return [ReferenceResolver.RegistryCodeLiteral(named) ?? Unknown(search)];
            case FunctionNode { Arguments: [var from, LiteralNode { Value: string path }] } field when IsNamed(field, RegistryForms.Field):
                return Registries(from, context).Select(registry => context.TargetOf(registry, path) ?? Unknown(field));
            case CellReferenceNode cell:
                return [context.GetReferenceRegistry(cell) ?? Unknown(cell)];
            case SymbolReferenceNode { Kind: SymbolKind.Header } header:
                return [context.GetHeaderRegistry(header.Name) ?? Unknown(header)];
            default:
                return [Unknown(entry)];
        }
    }

    private static bool IsNamed(FunctionNode call, string name) => string.Equals(call.Name, name, StringComparison.OrdinalIgnoreCase);

    /// <summary>No code of a registry starts with this character.</summary>
    private static string Unknown(AstNode node) => "?" + node.Position.ToString(CultureInfo.InvariantCulture);

    /// <summary>The attribute is no reference by its type. A reference to a registry that is switched off is one, and is not judged.</summary>
    private static bool IsNoReference(ExpressionDiagnostic found, RegistryShapeCatalog shapes)
        => found is { MessageKey: NoLookupField, MessageParams: { } p }
           && shapes.FindRegistry(p["registry"])?.FindField(p["field"]) is { DataType: not CellDataType.Lookup };

    private static ExpressionDiagnostic Finding(ExpressionDiagnostic found, string place)
    {
        var parameters = found.MessageParams ?? new Dictionary<string, string>();
        var registry = parameters.GetValueOrDefault("registry", string.Empty);
        var field = parameters.GetValueOrDefault("field", string.Empty);
        var missing = found.MessageKey == UnknownField;
        return new ExpressionDiagnostic(
            ErrorCodes.TemplateInvalid,
            missing
                ? $"{place}: registry \"{registry}\" has no attribute \"{field}\"."
                : $"{place}: attribute \"{field}\" of registry \"{registry}\" is not a reference, nothing can be read behind it.",
            found.Position,
            found.Length,
            missing ? MessageKey : NoReferenceKey,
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

        /// <summary>Registry a path of references ends in; <c>null</c> - it does not end in a reference.</summary>
        public string? TargetOf(string registry, string path)
            => shapes.FindRegistry(registry) is { } shape
                ? ReferenceResolver.ResolveRegistryPath(shapes, shape, path.Split('.'), _ => (0, 0), diagnostics: null)?.LookupRegistryCode
                : null;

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
