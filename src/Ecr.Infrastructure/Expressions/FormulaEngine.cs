using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Graph;
using Ecr.Expressions.Parsing;

namespace Ecr.Infrastructure.Expressions;

/// <summary>
/// Implementation of <see cref="IFormulaEngine"/> — a facade over the lexer, parser,
/// resolver, checks and evaluator.
/// </summary>
/// <remarks>
/// Lives in <c>Ecr.Infrastructure</c>, not in <c>Ecr.Expressions</c> (decision
/// per <c>Q-013</c>, option A). Reason: the <see cref="IFormulaEngine"/> port
/// is declared in <c>Ecr.Application.Ports</c> and itself operates on expression types, so
/// <c>Ecr.Application</c> depends on <c>Ecr.Expressions</c> (tz/03 §3.3).
/// An implementation in <c>Ecr.Expressions</c> would close a cycle; <c>Ecr.Infrastructure</c> is the
/// only project that, per <c>05-skeleton.md</c> §4, knows both.
/// </remarks>
public sealed class FormulaEngine(
    Parser parser,
    Evaluator evaluator,
    TopologicalSorter sorter) : IFormulaEngine
{
    /// <summary>Evaluator for a mode.</summary>
    /// <remarks>
    /// ⚠ Two instances for the whole application, not a new one per expression:
    /// the nightly recalculation is millions of calls, and an allocation for each would be
    /// paying for nothing. Both are stateless, so sharing is safe.
    /// </remarks>
    /// <param name="mode">Version mode.</param>
    private Evaluator EvaluatorFor(Ecr.Domain.Enums.NumericMode mode)
        => mode == Ecr.Domain.Enums.NumericMode.Legacy ? _legacy : evaluator;

    /// <summary>Evaluator with the arithmetic of the current system.</summary>
    private readonly Evaluator _legacy =
        evaluator.WithArithmetic(
            EvaluationArithmetics.For(Ecr.Domain.Enums.NumericMode.Legacy));

    /// <summary>
    /// A "no structure" snapshot for a call without a template version.
    /// </summary>
    /// <remarks>
    /// ⚠ An empty snapshot, not <c>null</c> inside: <c>ReferenceResolver</c>
    /// requires a snapshot, and without it a cell reference would fail with an exception
    /// instead of becoming a remark. In the methodology dialect there are no such
    /// references by construction, so the resolver does not look here at all.
    /// </remarks>
    private static readonly TemplateVersionSnapshot Structureless = new(
        TemplateVersionId: 0,
        PresentationRevision: 0,
        Sheets: [],
        ColumnsById: new Dictionary<int, ColumnDef>(),
        RowsByKey: new Dictionary<(int TableDefId, string RowKey), RowDef>());

    /// <inheritdoc />
    public ParseResult Parse(string expression, ExpressionDialect dialect)
        => parser.Parse(expression, dialect);

    /// <inheritdoc />
    public DependencyExtraction ExtractDependencies(
        ParsedExpression expression, TemplateVersionSnapshot? snapshot, DependencyContext context)
    {
        ArgumentNullException.ThrowIfNull(expression);
        ArgumentNullException.ThrowIfNull(context);

        var structure = snapshot ?? Structureless;

        var tables = structure.Sheets
            .SelectMany(s => s.Tables)
            .ToDictionary(t => t.Id);

        // ⛔ Resolution remarks are collected by the same traversal and returned
        // together: without them checks 2, 5 and 12 of `02b` §12 would simply vanish —
        // an unresolved reference would pass publishing and become `#REF` in
        // the report a month later.
        var diagnostics = new List<ExpressionDiagnostic>();
        var extractor = new DependencyExtractor(new ReferenceResolver(structure), new RangeExpander());

        var found = extractor.Extract(
            expression.Root,
            context.CurrentTableDefId,
            context.CurrentRowKey,
            tables,
            diagnostics,
            context.CurrentColumnDefId);

        return new DependencyExtraction(
            [.. found.Select(d => new FormulaDependencyRef(
                d.DependsOnKind, d.TableDefId, d.RowKey, d.ColumnDefId,
                d.FilterJson, d.PeriodOffset, d.SortOrder))],
            diagnostics);
    }

    /// <inheritdoc />
    public EvaluationResult Evaluate(
        ParsedExpression expression,
        IEvaluationContext context,
        Ecr.Domain.Enums.NumericMode mode = Ecr.Domain.Enums.NumericMode.Strict)
    {
        ArgumentNullException.ThrowIfNull(expression);

        // A calculation error is a VALUE inside ExpressionValue
        // (#DIV/0, #REF, #VALUE), not an entry in Diagnostics: a single corrupted
        // cell does not break the table recalculation (02b §6.4).
        //
        // ⛔ The dialect is taken from the PARSE, not from a call parameter: one language
        // must accept and calculate. Until the evaluator knew the dialect,
        // `POWER(2;3)` in a methodology was calculated by the invented `02b` §8 set,
        // although the current engine does not know such a name (`Q-082`).
        // ⛔ Arithmetic is taken by the version MODE (`I.7`). Until then
        // there was one evaluator and it was always `Strict`, so `Legacy` calculated in
        // `decimal` — and a mode that exists to reproduce numbers
        // reproduced different ones.

        return new EvaluationResult(
            EvaluatorFor(mode).Evaluate(expression.Root, context, expression.Dialect), []);
    }

    /// <inheritdoc />
    public OrderingResult BuildEvaluationOrder(IReadOnlyList<FormulaNode> nodes)
    {
        ArgumentNullException.ThrowIfNull(nodes);

        var graph = new DependencyGraph();
        foreach (var node in nodes)
        {
            // ⚠ Self-references are NOT filtered out: a formula that depends on itself
            // is a cycle, and publishing must see it as such (FV-9.4).
            foreach (var dependency in node.DependsOnFormulaDefIds)
            {
                graph.AddEdge(node.FormulaDefId, dependency);
            }
        }

        var result = sorter.Sort(graph);
        if (!result.IsSuccess)
        {
            return result;
        }

        // A formula with no dependency at all has no edges and therefore does not get into the
        // graph. It must be added to the order: otherwise it would simply not be calculated.
        var order = result.Order.ToList();
        var known = order.ToHashSet();
        foreach (var node in nodes.Where(n => known.Add(n.FormulaDefId)))
        {
            order.Add(node.FormulaDefId);
        }

        return new OrderingResult(true, order, null);
    }
}
