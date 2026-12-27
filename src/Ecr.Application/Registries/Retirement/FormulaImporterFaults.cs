using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Expressions.Ast;

namespace Ecr.Application.Registries.Retirement;

/// <summary>
/// The importers calculated by formulas that an edition of a library leaves without a formula they read (D11). A name is looked for as the run does
/// it: in the version itself, then in exactly one of its imports on that day; in none or in two of them the run gives no result.
/// </summary>
/// <remarks>Three commands for all importers together, and none without them; the rest is done in memory.</remarks>
internal static class FormulaImporterFaults
{
    /// <summary>The importers with a fault on a day of the edition, each on the first such day.</summary>
    /// <param name="store">Reads the versions, imports and formulas.</param>
    /// <param name="engine">Parses the formulas.</param>
    /// <param name="importers">Importers of the library.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlyList<ImporterDay>> FindAsync(
        IRegistryFieldReaderStore store, IFormulaEngine engine, LibraryImporters importers, CancellationToken ct)
    {
        if (importers.Formulas.Count == 0)
        {
            return [];
        }

        // Read again: the edition is saved as published by now.
        var versions = (await store.ListMethodologyVersionsAsync([], ct).ConfigureAwait(false))
            .Where(v => v.EffectiveFrom is not null)
            .ToLookup(v => v.MethodologyId);
        var imports = await store.ListImportsAsync(ct).ConfigureAwait(false);
        var starts = imports.SelectMany(i => i).Distinct()
            .SelectMany(id => versions[id]).Select(v => v.EffectiveFrom!.Value).Distinct().Order().ToList();

        var cases = new List<(MethodologyReaderVersion Importer, DateOnly Day, Dictionary<int, List<MethodologyReaderVersion>> Imports)>();
        foreach (var importer in importers.Formulas)
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (var day in DaysOf(importer, importers, versions, starts))
            {
                var reached = Reached(importer, day, versions, imports);
                if (known.Add(string.Join(',', reached.Keys.Order())))
                {
                    cases.Add((importer, day, reached));
                }
            }
        }

        var texts = await store
            .ListFormulaTextsAsync([.. cases.SelectMany(c => c.Imports.Keys).Distinct()], ct).ConfigureAwait(false);
        var formulas = texts.GroupBy(t => t.VersionId).ToDictionary(
            g => g.Key,
            g => g.GroupBy(t => t.Code, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(same => same.Key, same => same.First(), StringComparer.OrdinalIgnoreCase));
        var references = new Dictionary<int, List<SymbolReferenceNode>>();
        List<SymbolReferenceNode> ReferencesOf(FormulaText formula)
        {
            if (!references.TryGetValue(formula.Id, out var found))
            {
                found = engine.Parse(formula.Expression, ExpressionDialect.Methodology).Expression?.Root is { } root
                    ? [.. CalculationRejectionReasons.Symbols(root).Where(s => s.Kind == SymbolKind.Formula)]
                    : [];
                references[formula.Id] = found;
            }

            return found;
        }

        var result = new List<ImporterDay>();
        foreach (var importer in cases.GroupBy(c => c.Importer.Id))
        {
            foreach (var (version, day, reached) in importer.OrderBy(c => c.Day))
            {
                if (FaultOf(version, reached, formulas, ReferencesOf) is { } fault)
                {
                    result.Add(new ImporterDay(version, IsLibrary: false, day, [], fault));
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>The days of the edition on which another version of some library can start to count for the importer, for months not approved.</summary>
    private static List<DateOnly> DaysOf(
        MethodologyReaderVersion importer, LibraryImporters edition, ILookup<int, MethodologyReaderVersion> versions, List<DateOnly> starts)
    {
        var own = importer.EffectiveFrom!.Value;
        var first = own > edition.From ? own : edition.From;
        var next = versions[importer.MethodologyId].Where(v => v.EffectiveFrom > own).Min(v => v.EffectiveFrom);
        return edition.Counted(
            importer.Id,
            [.. starts.Where(d => d > first).Prepend(first)
                .Where(d => (next is null || d < next) && (edition.Until is null || d < edition.Until))],
            next);
    }

    /// <summary>The importer and every library version that it reaches on the day, each with the versions of its imports.</summary>
    private static Dictionary<int, List<MethodologyReaderVersion>> Reached(
        MethodologyReaderVersion importer, DateOnly day, ILookup<int, MethodologyReaderVersion> versions, ILookup<int, int> imports)
    {
        var reached = new Dictionary<int, List<MethodologyReaderVersion>>();
        var pending = new Queue<int>([importer.Id]);
        while (pending.TryDequeue(out var id))
        {
            if (reached.ContainsKey(id))
            {
                continue;
            }

            var libraries = imports[id]
                .Select(methodology => versions[methodology]
                    .Where(v => v.EffectiveFrom <= day)
                    .MaxBy(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.Id), MethodologyVersionKey.Currency))
                .OfType<MethodologyReaderVersion>()
                .ToList();
            reached[id] = libraries;
            libraries.ForEach(l => pending.Enqueue(l.Id));
        }

        return reached;
    }

    /// <summary>The first name that leads nowhere or to two imports, among the formulas of the importer and those they need.</summary>
    private static ImporterFault? FaultOf(
        MethodologyReaderVersion importer,
        Dictionary<int, List<MethodologyReaderVersion>> reached,
        Dictionary<int, Dictionary<string, FormulaText>> formulas,
        Func<FormulaText, List<SymbolReferenceNode>> referencesOf)
    {
        FormulaText? Find(int versionId, string name) => formulas.GetValueOrDefault(versionId)?.GetValueOrDefault(name);

        var needed = new HashSet<int>();
        var pending = new Queue<(MethodologyReaderVersion Version, FormulaText Formula)>();
        void Need(MethodologyReaderVersion version, FormulaText formula)
        {
            if (needed.Add(formula.Id))
            {
                pending.Enqueue((version, formula));
            }
        }

        if (formulas.TryGetValue(importer.Id, out var roots))
        {
            foreach (var formula in roots.Values.OrderBy(f => f.Id))
            {
                Need(importer, formula);
            }
        }

        while (pending.TryDequeue(out var item))
        {
            foreach (var reference in referencesOf(item.Formula))
            {
                if (Find(item.Version.Id, reference.Name) is { } own)
                {
                    Need(item.Version, own);
                    continue;
                }

                var found = reached[item.Version.Id].Where(library => Find(library.Id, reference.Name) is not null).ToList();
                if (found.Count != 1)
                {
                    return Fault(item.Version.Id == importer.Id ? null : item.Version.Code, item.Formula.Code, reference, found);
                }

                Need(found[0], Find(found[0].Id, reference.Name)!);
            }
        }

        return null;
    }

    /// <summary>The same words as when the importer itself is published.</summary>
    private static ImporterFault Fault(
        string? library, string formula, SymbolReferenceNode reference, List<MethodologyReaderVersion> found)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal) { ["formula"] = formula, ["name"] = reference.Name };
        if (found.Count == 0)
        {
            values["position"] = reference.Position.ToString(CultureInfo.InvariantCulture);
            return new ImporterFault(
                library, "publish.problem.formulaNotFound", values,
                $"Formula {formula}: reference !{reference.Name} does not match a formula of this version or of any imported methodology");
        }

        values["count"] = found.Count.ToString(CultureInfo.InvariantCulture);
        values["candidates"] = string.Join(", ", found.Select(f => f.Code).Order(StringComparer.Ordinal));
        return new ImporterFault(
            library, "publish.problem.ambiguousReference", values,
            $"Formula {formula}: reference !{reference.Name} is found in {values["count"]} imports ({values["candidates"]})");
    }
}
