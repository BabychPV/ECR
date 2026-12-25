using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;

namespace Ecr.Application.Registries.Retirement;

/// <summary>One current formula, rule or methodology that reads a field, or may read it.</summary>
/// <param name="Use">What a person sees.</param>
/// <param name="CannotTell">The name of the field is computed, or the text cannot be read now.</param>
public sealed record RegistryFieldReader(UsageItemDto Use, bool CannotTell);

/// <summary>
/// What the scripts read so far in one change, so that the second pass, under the lock, reads none again. A published version
/// does not change, so the same answer is also kept for the next request, by the hash of everything that was compiled.
/// </summary>
public sealed class ScriptReadSet
{
    /// <summary>Entries kept between requests; a full cache is emptied.</summary>
    private const int Kept = 2048;

    private static readonly BoundedCache<string, CompiledReads> Shared = new(Kept);

    private readonly Dictionary<string, CompiledReads> _own = new(StringComparer.Ordinal);

    internal bool TryGet(string key, out CompiledReads reads)
        => _own.TryGetValue(key, out reads!) || Shared.TryGetValue(key, out reads);

    internal void Set(string key, CompiledReads reads)
    {
        _own[key] = reads;
        Shared.Set(key, reads);
    }
}

/// <summary>The scopes of a compiled script; <c>null</c> - it cannot be compiled now.</summary>
internal sealed record CompiledReads(IReadOnlyList<RegistryReadScope>? Scopes);

/// <summary>
/// Who reads a registry field now. Scripts and template expressions are read from their text by the same walk that records the
/// registries they use (<see cref="RegistryReadResolver"/>), so the answer is never narrower than what a run can do; when the name
/// of the field cannot be known before the run, the answer says so instead of "nobody".
/// </summary>
public sealed class RegistryFieldReaders(
    IRegistryFieldReaderStore store,
    IMethodologyDraftStore drafts,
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
        => (await TryFindAsync(registry, field, definitions, new ScriptReadSet(), readScripts: true, ct).ConfigureAwait(false))!;

    /// <summary>
    /// The same. With <paramref name="readScripts"/> off no script is compiled: the answer is <c>null</c> when a version is
    /// there that <paramref name="known"/> has not read, and the caller, who holds locks, lets go of them first.
    /// </summary>
    /// <param name="registry">Registry of the field.</param>
    /// <param name="field">The field.</param>
    /// <param name="definitions">All registry definitions with their fields, by id.</param>
    /// <param name="known">What the scripts read so far.</param>
    /// <param name="readScripts">Compile a script that is not known yet.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<RegistryFieldReader>?> TryFindAsync(
        RegistryDef registry, RegistryFieldDef field, IReadOnlyDictionary<int, RegistryDef> definitions, ScriptReadSet known,
        bool readScripts, CancellationToken ct)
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

        var candidates = current.Where(v => v.Version.MayReadField).Select(v => v.Version).ToList();
        var verdicts = await ScriptsAsync(candidates, shapes, Judge, known, readScripts, ct).ConfigureAwait(false);
        if (verdicts is null)
        {
            return null;
        }

        foreach (var version in candidates)
        {
            if (verdicts[version.Id] is { } unsure)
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

    /// <summary>
    /// The verdict of every candidate, by version; <c>null</c> - a script has to be compiled and that is not allowed now. The
    /// number of commands does not grow with the versions; a library is loaded once for each date it is imported on.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, bool?>?> ScriptsAsync(
        List<MethodologyReaderVersion> candidates,
        RegistryShapeCatalog shapes,
        Func<IReadOnlyList<RegistryFieldRead>, bool?> judge,
        ScriptReadSet known,
        bool readScripts,
        CancellationToken ct)
    {
        var verdicts = new Dictionary<int, bool?>();
        if (candidates.Count == 0)
        {
            return verdicts;
        }

        var sources = (await store.ListScriptSourcesAsync([.. candidates.Select(c => c.Id)], ct).ConfigureAwait(false))
            .ToDictionary(s => s.VersionId);
        var libraries = sources.Values.Any(Imports)
            ? await store.LibraryStampAsync(ct).ConfigureAwait(false)
            : string.Empty;
        var columns = await store
            .ListScriptLookupColumnsAsync([.. candidates.Select(c => c.MethodologyId).Distinct()], ct)
            .ConfigureAwait(false);

        var found = new Dictionary<string, Domain.Entities.Calculations.Methodology?>(StringComparer.OrdinalIgnoreCase);
        async Task<Domain.Entities.Calculations.Methodology?> LibraryAsync(string name, CancellationToken token)
        {
            if (!found.TryGetValue(name, out var library))
            {
                library = await drafts.FindByCodeAsync(name, token).ConfigureAwait(false);
                found[name] = library;
            }

            return library;
        }

        foreach (var candidate in candidates)
        {
            if (!sources.TryGetValue(candidate.Id, out var source))
            {
                verdicts[candidate.Id] = true;
                continue;
            }

            var date = candidate.EffectiveFrom!.Value;
            var isLibrary = source.Kind == MethodologyKind.Library;
            var moduleLevel = !isLibrary && source.Level == CalculationLevel.Module;
            var key = Key(source, moduleLevel, Imports(source) ? $"{source.Code}|{date:O}|{libraries}" : string.Empty);
            if (!known.TryGet(key, out var reads))
            {
                if (!readScripts)
                {
                    return null;
                }

                var compilation = await scripts
                    .CompileAsync(
                        source.Text, source.Code, source.NumericMode, isLibrary, date, ct,
                        isModuleLevel: moduleLevel, findLibrary: LibraryAsync)
                    .ConfigureAwait(false);
                reads = new CompiledReads(compilation.Script is { } script ? RegistryReadScopeBuilder.Of(script) : null);
            }

            known.Set(key, reads);
            verdicts[candidate.Id] = reads.Scopes is null
                ? true
                : judge(RegistryReadResolver.FieldReads(
                    reads.Scopes, [.. columns[candidate.MethodologyId]], shapes, isLibrary, shapes.Codes));
        }

        return verdicts;
    }

    private static bool Imports(ScriptSource source) => source.Text.Contains("import", StringComparison.OrdinalIgnoreCase);

    private static string Key(ScriptSource source, bool moduleLevel, string imported)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant(
            $"{source.NumericMode}|{source.Kind == MethodologyKind.Library}|{moduleLevel}|{imported}\n{source.Text}"))));

    private static string Text(int id) => id.ToString(CultureInfo.InvariantCulture);
}
