// src/Ecr.Infrastructure/Persistence/MethodologyStore.RuleTexts.cs
using Ecr.Application.Ports;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Expressions of many methodology versions in one pass (<see cref="IMethodologyRuleTexts"/>).</summary>
public sealed partial class MethodologyStore : IMethodologyRuleTexts
{
    /// <inheritdoc />
    /// <remarks>
    /// At most five commands: category rules, own formulas, imports, versions of the libraries, formulas of the chosen library versions.
    /// The version of a library is chosen by <see cref="EffectiveLibraries"/>, as for the calculation. The constants of a library are
    /// not read here: nobody looks at them for these texts.
    /// </remarks>
    public async Task<IReadOnlyDictionary<(int VersionId, DateOnly OnDate), MethodologyRuleTexts>> GetRuleTextsAsync(
        IReadOnlyCollection<(int VersionId, DateOnly OnDate)> wanted, bool categoryRules, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(wanted);

        var pairs = wanted.Distinct().ToList();
        var ids = pairs.Select(p => p.VersionId).Distinct().Order().ToList();
        var ruleOf = new Dictionary<int, string>();
        if (categoryRules)
        {
            // Not null and not blank: a version without a rule needs none of the formulas.
            ruleOf = (await IdPortions.ReadAsync(
                        ids,
                        portion => db.MethodologyCategoryRules
                            .AsNoTracking()
                            .Where(r => portion.Contains(r.MethodologyVersionId))
                            .Select(r => new { r.MethodologyVersionId, r.Expression }),
                        ct)
                    .ConfigureAwait(false))
                .Where(r => !string.IsNullOrWhiteSpace(r.Expression))
                .ToDictionary(r => r.MethodologyVersionId, r => r.Expression);
            ids = [.. ids.Where(ruleOf.ContainsKey)];
        }

        var own = await FormulaTextsAsync(ids, ct).ConfigureAwait(false);
        var imported = (await IdPortions.ReadAsync(
                    ids,
                    portion => db.MethodologyImports
                        .AsNoTracking()
                        .Where(i => portion.Contains(i.MethodologyVersionId))
                        .Join(
                            db.Methodologies.AsNoTracking(),
                            i => i.ImportedMethodologyId,
                            m => m.Id,
                            (i, m) => new { i.MethodologyVersionId, m.Id, m.Code })
                        .OrderBy(x => x.MethodologyVersionId)
                        .ThenBy(x => x.Code),
                    ct)
                .ConfigureAwait(false))
            .ToLookup(x => x.MethodologyVersionId, x => x.Id);

        var libraryIds = imported.SelectMany(g => g).Distinct().Order().ToList();
        var versions = libraryIds.Count == 0 ? [] : await LibraryVersionsAsync(libraryIds, ct).ConfigureAwait(false);
        var effectiveOn = pairs
            .Where(p => imported.Contains(p.VersionId))
            .Select(p => p.OnDate)
            .Distinct()
            .ToDictionary(date => date, date => EffectiveLibraries(versions, date));

        // The library versions a pair takes, in the order of the library codes; a library without a version on the date gives nothing.
        List<int> LibrariesOf((int VersionId, DateOnly OnDate) pair)
            => imported.Contains(pair.VersionId)
                ? [.. imported[pair.VersionId].Where(effectiveOn[pair.OnDate].ContainsKey).Select(id => effectiveOn[pair.OnDate][id])]
                : [];

        var shared = await FormulaTextsAsync([.. pairs.SelectMany(p => LibrariesOf(p)).Distinct().Order()], ct).ConfigureAwait(false);

        var result = new Dictionary<(int VersionId, DateOnly OnDate), MethodologyRuleTexts>();
        foreach (var ofVersion in pairs.GroupBy(p => p.VersionId))
        {
            var rule = ruleOf.GetValueOrDefault(ofVersion.Key);
            var formulas = own.GetValueOrDefault(ofVersion.Key) ?? [];
            foreach (var same in ofVersion.GroupBy(p => string.Join(',', LibrariesOf(p)), StringComparer.Ordinal))
            {
                var texts = new MethodologyRuleTexts(
                    rule, formulas, [.. LibrariesOf(same.First()).SelectMany(id => shared.GetValueOrDefault(id) ?? [])]);
                foreach (var pair in same)
                {
                    result[pair] = texts;
                }
            }
        }

        return result;
    }

    /// <summary>Formulas of versions in the order of evaluation, as <see cref="GetFormulasAsync"/> gives them for one.</summary>
    private async Task<Dictionary<int, List<MethodologyFormulaText>>> FormulaTextsAsync(List<int> versionIds, CancellationToken ct)
        => (await IdPortions.ReadAsync(
                    versionIds,
                    portion => db.MethodologyFormulas
                        .AsNoTracking()
                        .Where(f => portion.Contains(f.MethodologyVersionId))
                        .OrderBy(f => f.MethodologyVersionId)
                        .ThenBy(f => f.EvaluationOrder)
                        .ThenBy(f => f.Id)
                        .Select(f => new { f.MethodologyVersionId, f.Code, f.Expression }),
                    ct)
                .ConfigureAwait(false))
            .GroupBy(f => f.MethodologyVersionId)
            .ToDictionary(g => g.Key, g => g.Select(f => new MethodologyFormulaText(f.Code, f.Expression)).ToList());
}
