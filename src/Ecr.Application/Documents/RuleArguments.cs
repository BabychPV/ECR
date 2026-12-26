// src/Ecr.Application/Documents/RuleArguments.cs
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;

namespace Ecr.Application.Documents;

/// <summary>
/// The arguments <c>@Code</c> which the category rule of a methodology version asks for together with the formulas it leads to, or
/// (AN-164, <see cref="ICalculationIssueStore.MissingInputs"/>) all formulas of the version.
/// </summary>
/// <remarks>
/// Lives for one answer: the versions and dates of all its rows are named first (<see cref="Want"/>) and read together when the first of
/// them is needed. A store that cannot read many versions at once (<see cref="IMethodologyRuleTexts"/>) is asked version by version.
/// </remarks>
internal sealed class RuleArguments(IMethodologyStore methodologies, IFormulaEngine formulaEngine)
{
    private readonly HashSet<(int VersionId, DateOnly OnDate, bool AllFormulas)> wanted = [];
    private readonly Dictionary<(int VersionId, DateOnly OnDate, bool AllFormulas), IReadOnlySet<string>> found = [];

    /// <summary>Names a version that may be asked for; reads nothing.</summary>
    /// <param name="versionId">Methodology version.</param>
    /// <param name="onDate">The date its libraries are taken for.</param>
    /// <param name="allFormulas">All formulas of the version instead of its category rule.</param>
    public void Want(int versionId, DateOnly onDate, bool allFormulas) => wanted.Add((versionId, onDate, allFormulas));

    /// <summary>Arguments of a version, in the order in which the expressions name them.</summary>
    /// <param name="versionId">Methodology version.</param>
    /// <param name="onDate">The date its libraries are taken for.</param>
    /// <param name="allFormulas">All formulas of the version instead of its category rule.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlySet<string>> OfAsync(int versionId, DateOnly onDate, bool allFormulas, CancellationToken ct)
    {
        var key = (versionId, onDate, allFormulas);
        if (found.TryGetValue(key, out var known))
        {
            return known;
        }

        if (methodologies is not IMethodologyRuleTexts store)
        {
            return found[key] = ArgumentsOf(await OneByOneAsync(versionId, onDate, allFormulas, ct).ConfigureAwait(false), allFormulas);
        }

        wanted.Add(key);
        var pairs = wanted
            .Where(w => w.AllFormulas == allFormulas && !found.ContainsKey(w))
            .Select(w => (w.VersionId, w.OnDate))
            .ToList();
        var texts = await store.GetRuleTextsAsync(pairs, categoryRules: !allFormulas, ct).ConfigureAwait(false);

        // The months of a year mostly have the same texts: they are parsed once.
        var parsed = new Dictionary<MethodologyRuleTexts, IReadOnlySet<string>>(ReferenceEqualityComparer.Instance);
        foreach (var pair in pairs)
        {
            var own = texts[pair];
            if (!parsed.TryGetValue(own, out var arguments))
            {
                parsed[own] = arguments = ArgumentsOf(own, allFormulas);
            }

            found[(pair.VersionId, pair.OnDate, allFormulas)] = arguments;
        }

        return found[key];
    }

    private async Task<MethodologyRuleTexts> OneByOneAsync(int versionId, DateOnly onDate, bool allFormulas, CancellationToken ct)
    {
        var rule = allFormulas ? null : await methodologies.GetCategoryRuleAsync(versionId, ct).ConfigureAwait(false);
        if (!allFormulas && string.IsNullOrWhiteSpace(rule))
        {
            return new MethodologyRuleTexts(null, [], []);
        }

        var own = await methodologies.GetFormulasAsync(versionId, ct).ConfigureAwait(false);
        var libraries = await methodologies.GetLibraryContentsAsync(versionId, onDate, ct).ConfigureAwait(false);
        return new MethodologyRuleTexts(
            rule,
            [.. own.Select(f => new MethodologyFormulaText(f.Code, f.Expression))],
            [.. libraries.SelectMany(l => l.Formulas).Select(f => new MethodologyFormulaText(f.Code, f.Expression))]);
    }

    private HashSet<string> ArgumentsOf(MethodologyRuleTexts texts, bool allFormulas)
    {
        var arguments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!allFormulas && string.IsNullOrWhiteSpace(texts.CategoryRule))
        {
            return arguments;
        }

        // A formula of the version hides the one of a library with the same code, as `!Name` is resolved in a run.
        var formulas = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var formula in texts.Own.Concat(texts.Libraries))
        {
            formulas.TryAdd(formula.Code, formula.Expression);
        }

        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        if (allFormulas)
        {
            foreach (var formula in texts.Own)
            {
                visited.Add(formula.Code);
                pending.Push(formula.Expression);
            }
        }
        else
        {
            pending.Push(texts.CategoryRule!);
        }

        while (pending.Count > 0)
        {
            if (formulaEngine.Parse(pending.Pop(), ExpressionDialect.Methodology).Expression?.Root is not { } root)
            {
                continue;
            }

            foreach (var symbol in CalculationRejectionReasons.Symbols(root))
            {
                if (symbol.Kind == SymbolKind.Argument)
                {
                    arguments.Add(symbol.Name);
                }
                else if (symbol.Kind == SymbolKind.Formula
                         && visited.Add(symbol.Name)
                         && formulas.TryGetValue(symbol.Name, out var expression))
                {
                    pending.Push(expression);
                }
            }
        }

        return arguments;
    }
}
