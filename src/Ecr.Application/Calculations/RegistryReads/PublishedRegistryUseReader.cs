using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;
using Ecr.Expressions.Binding;

namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>
/// fx-registry-use-complete: which registries a version that is already published reads, by the rules of its publication. It only reads:
/// what to do with the answer is decided by the caller.
/// </summary>
/// <remarks>
/// ⛔ A version that cannot be read is an exception, not an empty answer: "reads nothing" would be recorded as a fact.
/// </remarks>
public sealed class PublishedRegistryUseReader(
    ITemplateVersionStore templateVersions,
    IMethodologyStore methodologies,
    ICalculationBindingStore bindings,
    IRegistryStore registries,
    IRegistryKeyStore registryKeys,
    IFormulaEngine formulaEngine,
    ScriptSourceCompiler scripts)
{
    /// <summary>Uses of the formulas of a template version.</summary>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The uses, and the formulas that no longer parse: a publication refuses them, but an earlier one had another parser.</returns>
    public async Task<(IReadOnlyList<RegistryUse> Uses, IReadOnlyList<string> Unreadable)> OfTemplateAsync(
        int templateVersionId, CancellationToken ct)
    {
        var version = await templateVersions.GetWithStructureAsync(templateVersionId, ct).ConfigureAwait(false);

        // From the formulas, not from cfg.FormulaDependency: an old version may have no rows there.
        var dependencies = PublishChecks.Dependencies(version, formulaEngine);
        var uses = TemplateRegistryUses.CanExist(version, dependencies)
            ? TemplateRegistryUses.Of(
                version, dependencies, formulaEngine, await registries.ListDefinitionsAsync(ct).ConfigureAwait(false))
            : [];
        return (uses, TemplateRegistryUses.Unreadable(version, formulaEngine));
    }

    /// <summary>Uses of a methodology version, by its current engine.</summary>
    /// <param name="methodologyVersionId">Version.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<MethodologyRegistryUseSet> OfMethodologyAsync(int methodologyVersionId, CancellationToken ct)
    {
        var methodology = await methodologies.FindByVersionAsync(methodologyVersionId, ct).ConfigureAwait(false)
                          ?? throw new InvalidOperationException($"Methodology version {methodologyVersionId} does not exist.");
        var version = methodology.Versions.Single(v => v.Id == methodologyVersionId);
        var onDate = version.EffectiveFrom ?? new DateOnly(2000, 1, 1);
        return version.Engine == MethodologyEngine.Script
            ? await OfScriptAsync(methodology, version, onDate, ct).ConfigureAwait(false)
            : await OfFormulasAsync(methodology, version, onDate, ct).ConfigureAwait(false);
    }

    private async Task<MethodologyRegistryUseSet> OfScriptAsync(
        Methodology methodology, MethodologyVersion version, DateOnly onDate, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(version.ScriptText))
        {
            throw new InvalidOperationException($"Methodology version {version.Id} has no script.");
        }

        var compilation = await scripts.CompileForVersionAsync(version.ScriptText, methodology, version, onDate, ct).ConfigureAwait(false);
        return compilation.Script is { } script
            ? await MethodologyRegistryUseBuilder
                .OfScriptAsync(version.Id, methodology.Id, script, [], bindings, registries, ct)
                .ConfigureAwait(false)
            : throw new InvalidOperationException(
                $"The script of methodology version {version.Id} does not compile: {string.Join(", ", compilation.Diagnostics.Select(d => d.Code).Distinct())}.");
    }

    private async Task<MethodologyRegistryUseSet> OfFormulasAsync(
        Methodology methodology, MethodologyVersion version, DateOnly onDate, CancellationToken ct)
    {
        var formulas = await methodologies.GetFormulasAsync(version.Id, ct).ConfigureAwait(false);
        if (formulas.Count == 0)
        {
            return MethodologyRegistryUseSet.Empty;
        }

        List<ParsedFormula> own =
        [
            .. formulas.Select(f => new ParsedFormula(
                f.Code, f.ResultType, Root(f.Expression, f.Code, version.Id), ArgumentDeclarationChecker.Declared(f.ArgumentsCsv))),
        ];
        var rule = await methodologies.GetCategoryRuleAsync(version.Id, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(rule))
        {
            const string code = MethodologyCategoryRuleChecks.RuleCode;
            own.Add(own[0] with { Code = code, Root = Root(rule, code, version.Id) });
        }

        var libraries = await MethodologyLibraryClosure
            .LoadAsync(methodologies, formulaEngine, methodology.Id, version.Id, formulas, onDate, ct)
            .ConfigureAwait(false);
        List<ParsedFormula> reached = [.. MethodologyRegistryUseBuilder.LibraryFormulas(libraries, formulaEngine)];
        List<ParsedFormula> all = [.. own, .. reached];
        var shapes = MethodologyRegistryChecks.UsesRegistries(all)
            ? await MethodologyRegistryChecks.LoadShapesAsync(all, registries, registryKeys, ct).ConfigureAwait(false)
            : null;
        var arguments = shapes is null
            ? null
            : await MethodologyRegistryUseBuilder.ArgumentRegistriesAsync(methodology.Id, bindings, ct).ConfigureAwait(false);
        return await MethodologyRegistryUseBuilder
            .OfFormulasAsync(methodology, version.Id, own, reached, shapes, arguments, bindings, ct)
            .ConfigureAwait(false);
    }

    private AstNode Root(string expression, string code, int versionId)
        => formulaEngine.Parse(expression, ExpressionDialect.Methodology).Expression?.Root
           ?? throw new InvalidOperationException($"Formula {code} of methodology version {versionId} does not parse.");
}
