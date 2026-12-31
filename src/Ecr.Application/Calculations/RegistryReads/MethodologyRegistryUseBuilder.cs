using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Expressions.Binding;
using Ecr.Scripting;

namespace Ecr.Application.Calculations.RegistryReads;

/// <summary>The registries a methodology version reads, as rows of <c>cfg.RegistryUse</c>.</summary>
/// <param name="Uses">Named uses and the ones the version reaches without naming them.</param>
/// <param name="ReadsCallerEntries">A library reads an entry its caller gives it (<see cref="IRegistryUseStore.AddImporterUsesAsync"/>).</param>
public sealed record MethodologyRegistryUseSet(IReadOnlyList<RegistryUse> Uses, bool ReadsCallerEntries)
{
    /// <summary>The version reads no registry.</summary>
    public static MethodologyRegistryUseSet Empty { get; } = new([], false);
}

/// <summary>
/// fx-registry-use-complete: the one rule that turns a methodology version into its uses, shared by the publication and by the start-up
/// completion of versions published before the rule (<see cref="PublishedRegistryUseReader"/>). It only reads.
/// </summary>
public static class MethodologyRegistryUseBuilder
{
    /// <summary>Uses of a version calculated by formulas.</summary>
    /// <param name="methodology">Methodology: its tables give the lookup columns.</param>
    /// <param name="methodologyVersionId">Version.</param>
    /// <param name="parsed">Its formulas with the category rule.</param>
    /// <param name="libraryFormulas">Library formulas it reaches.</param>
    /// <param name="shapes">Registry definitions; <c>null</c> - no formula has a registry function.</param>
    /// <param name="argumentRegistries">Lookup column code → registry, for arguments <c>@Col</c>.</param>
    /// <param name="bindings">Bindings of methodologies to tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<MethodologyRegistryUseSet> OfFormulasAsync(
        Methodology methodology,
        int methodologyVersionId,
        IReadOnlyList<ParsedFormula> parsed,
        IReadOnlyList<ParsedFormula> libraryFormulas,
        RegistryShapeCatalog? shapes,
        IReadOnlyDictionary<string, string>? argumentRegistries,
        ICalculationBindingStore bindings,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodology);
        ArgumentNullException.ThrowIfNull(bindings);

        var uses = shapes is null
            ? []
            : MethodologyRegistryChecks.BuildUses(methodologyVersionId, parsed, shapes, argumentRegistries);

        // Lookup columns, paths into other registries, libraries and column defaults.
        var tables = (await bindings.ListAsync(methodology.Id, ct).ConfigureAwait(false) ?? []).Select(b => b.TableDefId).Distinct().ToList();
        IReadOnlyList<LookupColumn> columns = tables.Count == 0 ? [] : await bindings.ListLookupColumnsAsync(tables, ct).ConfigureAwait(false);
        var (reads, unproven) = RegistryReadResolver.Resolve(
            RegistryReadScopeBuilder.Of(parsed, libraryFormulas),
            columns,
            shapes ?? RegistryShapeCatalog.From([], new Dictionary<int, IReadOnlyList<RegistryKeyDef>>()),
            methodology.Kind == MethodologyKind.Library);
        return new([.. MethodologyRegistryChecks.WithReads(methodologyVersionId, uses, reads, columns, shapes)], unproven);
    }

    /// <summary>Uses of a version calculated by a script.</summary>
    /// <param name="versionId">Version.</param>
    /// <param name="methodologyId">Methodology: its tables give the lookup columns.</param>
    /// <param name="script">Script compiled together with its libraries.</param>
    /// <param name="rowTables">Tables of this publication: their bindings are not saved yet.</param>
    /// <param name="bindings">Bindings of methodologies to tables.</param>
    /// <param name="registries">Registry definitions.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<MethodologyRegistryUseSet> OfScriptAsync(
        int versionId,
        int methodologyId,
        CompiledScript script,
        IReadOnlyList<LiveTable> rowTables,
        ICalculationBindingStore bindings,
        IRegistryStore registries,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(registries);

        var uses = new List<RegistryUse>();
        foreach (var code in script.RegistryCodes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (await registries.FindDefinitionAsync(code, ct).ConfigureAwait(false) is { } definition)
            {
                uses.Add(RegistryUse.ForMethodologyFormula(versionId, ScriptMaterializer.RegistryUseSource, definition.Id, fieldPath: null));
            }
        }

        var bound = await bindings.ListAsync(methodologyId, ct).ConfigureAwait(false);
        var tables = bound.Select(b => b.TableDefId).Concat(rowTables.Select(t => t.TableDefId)).Distinct().ToList();
        IReadOnlyList<LookupColumn> columns = tables.Count == 0 ? [] : await bindings.ListLookupColumnsAsync(tables, ct).ConfigureAwait(false);
        columns = [.. columns, .. await HeaderLookupsAsync(methodologyId, script, tables, bindings, ct).ConfigureAwait(false)];
        var shapes = RegistryShapeCatalog.From(
            script.NeedsRegistries ? await registries.ListDefinitionsAsync(ct).ConfigureAwait(false) : [],
            new Dictionary<int, IReadOnlyList<RegistryKeyDef>>());
        var (reads, unproven) = RegistryReadResolver.Resolve(RegistryReadScopeBuilder.Of(script), columns, shapes, script.IsLibrary);
        return new([.. MethodologyRegistryChecks.WithReads(versionId, uses, reads, columns, shapes)], unproven);
    }

    /// <summary>Header fields a script can take an entry from; nothing is asked when neither it nor its libraries read the header.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="script">Script compiled together with its libraries.</param>
    /// <param name="tables">Tables of the methodology, also those not bound yet.</param>
    /// <param name="bindings">Bindings of methodologies to tables.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<IReadOnlyList<LookupColumn>> HeaderLookupsAsync(
        int methodologyId, CompiledScript script, IReadOnlyCollection<int> tables, ICalculationBindingStore bindings, CancellationToken ct)
        => ReadsHeader(script) ? await bindings.ListHeaderLookupsAsync(methodologyId, tables, ct).ConfigureAwait(false) ?? [] : [];

    private static bool ReadsHeader(CompiledScript script) => script.HeaderFields.Count > 0 || script.Libraries.Values.Any(ReadsHeader);

    /// <summary>Lookup column code → its registry in the tables the methodology is bound to; empty - no bindings.</summary>
    /// <param name="methodologyId">Methodology.</param>
    /// <param name="bindings">Bindings of methodologies to tables.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyDictionary<string, string>> ArgumentRegistriesAsync(
        int methodologyId, ICalculationBindingStore bindings, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bindings);
        var bound = await bindings.ListAsync(methodologyId, ct).ConfigureAwait(false);
        if (bound is null || bound.Count == 0)
        {
            return new Dictionary<string, string>();
        }

        var map = await bindings
            .ListLookupRegistryCodesAsync([.. bound.Select(b => b.TableDefId).Distinct()], ct)
            .ConfigureAwait(false);
        return map ?? new Dictionary<string, string>();
    }

    /// <summary>The library formulas a version reaches, parsed.</summary>
    /// <param name="libraries">Closure of the libraries; <c>null</c> - none.</param>
    /// <param name="formulaEngine">Parser.</param>
    public static IEnumerable<ParsedFormula> LibraryFormulas(CalculationLibraries? libraries, IFormulaEngine formulaEngine)
    {
        ArgumentNullException.ThrowIfNull(formulaEngine);
        return libraries?.Versions
                   .SelectMany(v => v.Formulas)
                   .Select(f => new ParsedFormula(
                       f.Code,
                       f.ResultType,
                       formulaEngine.Parse(f.Expression, ExpressionDialect.Methodology).Expression?.Root,
                       // D-OA: for 0438 only - the marker `Name?` of a library formula frees the argument of the caller.
                       ArgumentDeclarationChecker.Declared(f.ArgumentsCsv)))
               ?? [];
    }
}
