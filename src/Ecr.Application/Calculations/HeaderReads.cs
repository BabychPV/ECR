using Ecr.Domain.Errors;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Calculations;

/// <summary>
/// F333: a methodology of formulas does not get the header of the document: <c>HDR.X</c> gives <c>#REF</c> in every row. So such a read is
/// refused, with the way that works: a column of the template whose formula reads the header. A script does get it (F400): <c>header.X</c>.
/// </summary>
/// <remarks>
/// ⚠ Checked where a version is saved and published, not in the compiler: a version published before keeps being compiled and calculated.
/// </remarks>
public static class HeaderReads
{
    /// <summary>The problem of a publication; parameters <c>formula</c>, <c>field</c>.</summary>
    public const string ProblemKey = "publish.problem.headerInFormula";

    /// <summary>The finding of the editor; parameter <c>field</c>.</summary>
    public const string EditorKey = "expr.headerInMethodology";

    /// <summary>The header fields that an expression reads, in the order of the text.</summary>
    /// <param name="root">The root of the expression.</param>
    public static IReadOnlyList<SymbolReferenceNode> In(AstNode root)
    {
        ArgumentNullException.ThrowIfNull(root);
        var found = new List<SymbolReferenceNode>();
        var pending = new Stack<AstNode>([root]);
        while (pending.TryPop(out var node))
        {
            switch (node)
            {
                case SymbolReferenceNode { Kind: SymbolKind.Header } header:
                    found.Add(header);
                    break;
                case UnaryNode unary:
                    pending.Push(unary.Operand);
                    break;
                case BinaryNode binary:
                    pending.Push(binary.Left);
                    pending.Push(binary.Right);
                    break;
                case ConditionalNode conditional:
                    pending.Push(conditional.Condition);
                    pending.Push(conditional.WhenTrue);
                    pending.Push(conditional.WhenFalse);
                    break;
                case FunctionNode function:
                    foreach (var argument in function.Arguments)
                    {
                        pending.Push(argument);
                    }

                    break;
                default:
                    break;
            }
        }

        return [.. found.OrderBy(h => h.Position)];
    }

    /// <summary>What to do instead; the same words in every place.</summary>
    /// <param name="field">The header field.</param>
    internal static string Text(string field)
        => $"A methodology of formulas does not get the document header, so it cannot read \"{field}\". "
           + $"Add a column to the template with the formula HDR.{field} and read that column.";

    /// <summary>The problems of the formulas of a version that is being published: one for each formula and field.</summary>
    /// <param name="formulas">The parsed formulas, the category rule among them.</param>
    internal static IEnumerable<PublishProblem> Problems(IEnumerable<ParsedFormula> formulas)
        => from formula in formulas
           where formula.Root is not null
           from field in In(formula.Root!).Select(h => h.Name).Distinct(StringComparer.OrdinalIgnoreCase)
           select PublishProblem.Of(ProblemKey, $"{formula.Code}: {Text(field)}", ("formula", formula.Code), ("field", field));

    /// <summary>The findings of the editor of a methodology expression.</summary>
    /// <param name="root">The root of the expression.</param>
    internal static IEnumerable<ExpressionDiagnostic> Diagnostics(AstNode root)
        => In(root).Select(h => new ExpressionDiagnostic(
            ErrorCodes.MethodologyInvalid,
            Text(h.Name),
            h.Position,
            "HDR.".Length + h.Name.Length,
            EditorKey,
            new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = h.Name }));
}
