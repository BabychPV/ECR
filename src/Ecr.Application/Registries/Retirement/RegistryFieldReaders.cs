using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Registries.Retirement;

/// <summary>One current formula, rule or methodology that reads a field, or may read it.</summary>
/// <param name="Use">What a person sees.</param>
/// <param name="CannotTell">The name of the field is computed, or the text cannot be read now.</param>
public sealed record RegistryFieldReader(UsageItemDto Use, bool CannotTell);

/// <summary>
/// Who reads a registry field now. Scripts and template expressions are read from their text by the same walk that records the
/// registries they use (<see cref="RegistryReadResolver"/>), so the answer is never narrower than what a run can do; when the name
/// of the field cannot be known before the run, the answer says so instead of "nobody".
/// </summary>
public sealed class RegistryFieldReaders(
    IRegistryFieldReaderStore store,
    IMethodologyStore methodologies,
    ICalculationBindingStore bindings,
    ScriptSourceCompiler scripts,
    IFormulaEngine formulaEngine,
    Rules.RegistryRuleCompiler ruleCompiler,
    IClock clock)
{
    /// <summary>Readers of the field.</summary>
    /// <param name="registry">Registry of the field.</param>
    /// <param name="field">The field.</param>
    /// <param name="definitions">All registry definitions with their fields, by id.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<RegistryFieldReader>> FindAsync(
        RegistryDef registry, RegistryFieldDef field, IReadOnlyDictionary<int, RegistryDef> definitions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(definitions);

        var shapes = RegistryShapeCatalog.From([.. definitions.Values], new Dictionary<int, IReadOnlyList<RegistryKeyDef>>());
        var reaching = definitions.Keys.Where(id => RegistryFieldReads.MayReach(id, registry.Id, definitions)).ToList();
        var result = new List<RegistryFieldReader>();

        // null - this expression does not read the field; false - it does; true - we cannot tell.
        bool? Judge(IReadOnlyList<RegistryFieldRead> reads)
        {
            bool? answer = null;
            foreach (var read in reads)
            {
                if (shapes.IdOf(read.RegistryCode) is not { } start)
                {
                    continue;
                }

                if (read.Path is { } path)
                {
                    if (RegistryFieldReads.Reads(start, string.Join('.', path), registry.Id, field.Code, definitions))
                    {
                        return false;
                    }
                }
                else if (RegistryFieldReads.MayReach(start, registry.Id, definitions))
                {
                    answer = true;
                }
            }

            return answer;
        }

        var months = await store.ListUnapprovedMonthsAsync(clock.UtcNow, ct).ConfigureAwait(false);
        var templates = (await store.ListCurrentTemplateVersionsAsync(months, ct).ConfigureAwait(false))
            .ToDictionary(v => v.Key, v => Range([.. v.Value.Select(k => $"{k / 100}-{k % 100:00}")]));
        await TemplatesAsync(templates, shapes, Judge, result, ct).ConfigureAwait(false);

        var all = await store.ListMethodologyVersionsAsync(reaching, ct).ConfigureAwait(false);
        var current = CurrentMethodologyVersions.Of(all, [.. months.Select(m => m.Start)]);
        var suffixes = current.ToDictionary(
            v => v.Version.Id,
            v => Range([.. v.Months.Select(d => d.ToString("yyyy-MM", CultureInfo.InvariantCulture))]));

        foreach (var (version, _) in current.Where(v => v.Version.MayReadField))
        {
            var cannotTell = await ScriptAsync(version, shapes, Judge, ct).ConfigureAwait(false);
            if (cannotTell is { } unsure)
            {
                result.Add(new RegistryFieldReader(
                    new UsageItemDto(
                        UsageKinds.MethodologyFormula, Text(version.Id), $"{version.Code} v{version.Version}" + suffixes[version.Id],
                        "/admin/methodologies/" + Text(version.MethodologyId) + "/versions"),
                    unsure));
            }
        }

        var recorded = await store
            .ListRecordedPathUsesAsync(suffixes, templates, ct)
            .ConfigureAwait(false);
        result.AddRange(recorded
            .Where(u => RegistryFieldReads.Reads(u.RegistryDefId, u.FieldPath, registry.Id, field.Code, definitions))
            .Select(u => new RegistryFieldReader(new UsageItemDto(u.Kind, u.Id, u.Label, u.Route), CannotTell: false)));

        result.AddRange((await store.ListPermitRuleReadersAsync(registry.Id, field.Code, ct).ConfigureAwait(false))
            .Select(u => new RegistryFieldReader(u, CannotTell: false)));

        result.AddRange((await store.ListPermitBindingReadersAsync(registry.Id, field.Code, templates, ct).ConfigureAwait(false))
            .Select(u => new RegistryFieldReader(u, CannotTell: false)));

        // A literal field name of a rule is in the recorded paths above; a computed one is not recorded anywhere.
        foreach (var (owner, rule) in await store.ListFieldRulesAsync(ct).ConfigureAwait(false))
        {
            if (Judge(ruleCompiler.ComputedReadsOf(rule, owner)) is { } unsure)
            {
                result.Add(new RegistryFieldReader(
                    new UsageItemDto(
                        UsageKinds.RegistryRule, Text(rule.Id), owner + "." + rule.Code, "/admin/registries/" + owner + "/definition"),
                    unsure));
            }
        }

        return
        [
            .. result.DistinctBy(r => (r.Use.Kind, r.Use.Id))
                .OrderBy(r => r.CannotTell)
                .ThenBy(r => r.Use.Label, StringComparer.Ordinal),
        ];
    }

    /// <summary>The months in brackets, first to last; nothing for a version that no month takes.</summary>
    private static string Range(IReadOnlyList<string> months)
    {
        if (months.Count == 0)
        {
            return string.Empty;
        }

        var first = months.Min(StringComparer.Ordinal)!;
        var last = months.Max(StringComparer.Ordinal)!;
        return first == last ? $" ({first})" : $" ({first} – {last})";
    }

    private async Task TemplatesAsync(
        IReadOnlyDictionary<int, string> versions,
        RegistryShapeCatalog shapes,
        Func<IReadOnlyList<RegistryFieldRead>, bool?> judge,
        List<RegistryFieldReader> result,
        CancellationToken ct)
    {
        var texts = await store.ListTemplateReadersAsync(versions, ct).ConfigureAwait(false);
        if (texts.Count == 0)
        {
            return;
        }

        var columns = await store
            .ListLookupColumnsAsync([.. texts.Select(t => t.TemplateVersionId).Distinct()], ct)
            .ConfigureAwait(false);
        foreach (var text in texts)
        {
            // A text that no longer parses cannot be shown to leave the field alone.
            var answer = formulaEngine.Parse(text.Expression, text.Dialect).Expression is { } parsed
                ? judge(TemplateRegistryUses.FieldReadsOf(parsed.Root, [.. columns[text.TemplateVersionId]], shapes))
                : true;
            if (answer is { } cannotTell)
            {
                result.Add(new RegistryFieldReader(new UsageItemDto(text.Kind, text.Id, text.Label, null), cannotTell));
            }
        }
    }

    private async Task<bool?> ScriptAsync(
        MethodologyReaderVersion candidate,
        RegistryShapeCatalog shapes,
        Func<IReadOnlyList<RegistryFieldRead>, bool?> judge,
        CancellationToken ct)
    {
        var methodology = await methodologies.FindByVersionAsync(candidate.Id, ct).ConfigureAwait(false);
        var version = methodology?.Versions.SingleOrDefault(v => v.Id == candidate.Id);
        if (methodology is null || version?.ScriptText is not { } text)
        {
            return true;
        }

        var compilation = await scripts
            .CompileForVersionAsync(text, methodology, version, candidate.EffectiveFrom!.Value, ct)
            .ConfigureAwait(false);
        if (compilation.Script is not { } script)
        {
            return true;
        }

        var tables = (await bindings.ListAsync(methodology.Id, ct).ConfigureAwait(false) ?? [])
            .Select(b => b.TableDefId).Distinct().ToList();
        IReadOnlyList<LookupColumn> columns = tables.Count == 0
            ? []
            : await bindings.ListLookupColumnsAsync(tables, ct).ConfigureAwait(false);

        return judge(RegistryReadResolver.FieldReads(
            RegistryReadScopeBuilder.Of(script), columns, shapes, script.IsLibrary, shapes.Codes));
    }

    private static string Text(int id) => id.ToString(CultureInfo.InvariantCulture);
}
