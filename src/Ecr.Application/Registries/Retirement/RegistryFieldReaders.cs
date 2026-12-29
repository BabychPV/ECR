using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.RegistryReads;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Scripting;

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
    {
        if (_own.TryGetValue(key, out reads!))
        {
            return true;
        }

        if (!Shared.TryGetValue(key, out reads))
        {
            return false;
        }

        _own[key] = reads;
        return true;
    }

    internal void Set(string key, CompiledReads reads)
    {
        _own[key] = reads;
        Shared.Set(key, reads);
    }
}

/// <summary>What was compiled on one day.</summary>
/// <param name="Scopes">The scopes of the script; <c>null</c> - it cannot be compiled now.</param>
/// <param name="Fault">What stops a calculation with it (a script with a fault can still have scopes); <c>null</c> - nothing.</param>
internal sealed record CompiledReads(IReadOnlyList<RegistryReadScope>? Scopes, ImporterFault? Fault = null);

/// <summary>Why an importer cannot be calculated: its first fault.</summary>
/// <param name="Library">The library it reaches in which the fault is; <c>null</c> - the importer itself.</param>
/// <param name="MessageKey">Key of the reason in the catalogue.</param>
/// <param name="Params">Values of the reason.</param>
/// <param name="Message">The reason in English, for a catalogue without the key.</param>
internal sealed record ImporterFault(string? Library, string MessageKey, IReadOnlyDictionary<string, string> Params, string Message)
{
    /// <summary>The fault of a script.</summary>
    /// <param name="library">The library it reaches in which the fault is; <c>null</c> - the script itself.</param>
    /// <param name="diagnostic">The first fault.</param>
    public ImporterFault(string? library, ScriptDiagnostic diagnostic)
        : this(library, diagnostic.MessageKey, diagnostic.Params, diagnostic.Message)
    {
    }
}

/// <summary>The importers of one library that count now, for the publication of its next edition.</summary>
/// <param name="All">Every published or deprecated version.</param>
/// <param name="Versions">The importers among them that are scripts, through other libraries too.</param>
/// <param name="Formulas">Those that are calculated by formulas; a library is not among them, it has no months of its own.</param>
/// <param name="From">First day of the edition.</param>
/// <param name="Until">The day on which a later edition of the library takes over; <c>null</c> - none.</param>
/// <param name="Months">First and last days of the periods not approved yet, for each importer that counts only through them; the newest version of a methodology is not
/// here, it counts on every day.</param>
internal sealed record LibraryImporters(
    IReadOnlyList<MethodologyReaderVersion> All, IReadOnlyList<MethodologyReaderVersion> Versions,
    IReadOnlyList<MethodologyReaderVersion> Formulas, DateOnly From, DateOnly? Until,
    IReadOnlyDictionary<int, IReadOnlyList<(DateOnly Start, DateOnly End)>> Months)
{
    /// <summary>
    /// Those of the days whose state some calculation can still meet: a period that is not approved has a day between this one and the next. A calculation
    /// takes the versions of the last day of the period, or of the day of a row.
    /// </summary>
    /// <param name="versionId">Importer.</param>
    /// <param name="days">Days of the edition on which something changes for it, in order.</param>
    /// <param name="next">The first day of the next version of the importer; <c>null</c> - none.</param>
    public List<DateOnly> Counted(int versionId, List<DateOnly> days, DateOnly? next)
    {
        if (!Months.TryGetValue(versionId, out var months))
        {
            return days;
        }

        var until = next is null || Until < next ? Until : next;
        return [.. days.Where((day, i) =>
        {
            var last = i + 1 < days.Count ? days[i + 1] : until;
            return months.Any(period => day <= period.End && (last is null || period.Start < last));
        })];
    }
}

/// <summary>An importer on one day on which the edition is in force.</summary>
/// <param name="Version">The importer.</param>
/// <param name="IsLibrary">It is a library: it has no months of its own.</param>
/// <param name="Day">The day.</param>
/// <param name="Reads">What it reads; nothing when it cannot be calculated.</param>
/// <param name="Fault">Why it cannot be calculated; <c>null</c> - it can.</param>
internal sealed record ImporterDay(
    MethodologyReaderVersion Version, bool IsLibrary, DateOnly Day, IReadOnlyList<RegistryFieldRead> Reads, ImporterFault? Fault)
{
    /// <summary>Its code and number.</summary>
    public string Reader => $"{Version.Code} {Version.Version}";
}

/// <summary>
/// Who reads a registry field now. Scripts and template expressions are read from their text by the same walk that records the
/// registries they use (<see cref="RegistryReadResolver"/>), so the answer is never narrower than what a run can do; when the name
/// of the field cannot be known before the run, the answer says so instead of "nobody".
/// </summary>
public sealed class RegistryFieldReaders(
    IRegistryFieldReaderStore store,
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
    public Task<IReadOnlyList<RegistryFieldReader>?> TryFindAsync(
        RegistryDef registry, RegistryFieldDef field, IReadOnlyDictionary<int, RegistryDef> definitions, ScriptReadSet known,
        bool readScripts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(field);
        return FindAsync(registry, [field], [], definitions, known, readScripts, ct);
    }

    /// <summary>
    /// Who reads the stored values of some fields: as <c>FindAsync</c>, and also who finds a record by them, when they are a part of the
    /// primary key.
    /// </summary>
    /// <param name="registry">Registry of the fields.</param>
    /// <param name="fields">Fields whose values change.</param>
    /// <param name="keys">Active keys of the registry.</param>
    /// <param name="definitions">All registry definitions with their fields, by id.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<RegistryFieldReader>> FindOfValuesAsync(
        RegistryDef registry, IReadOnlyList<RegistryFieldDef> fields, IReadOnlyList<RegistryKeyDef> keys,
        IReadOnlyDictionary<int, RegistryDef> definitions, CancellationToken ct)
        => (await FindAsync(registry, fields, keys, definitions, new ScriptReadSet(), readScripts: true, ct).ConfigureAwait(false))!;

    private async Task<IReadOnlyList<RegistryFieldReader>?> FindAsync(
        RegistryDef registry, IReadOnlyList<RegistryFieldDef> fields, IReadOnlyList<RegistryKeyDef> keys,
        IReadOnlyDictionary<int, RegistryDef> definitions, ScriptReadSet known, bool readScripts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(fields);
        ArgumentNullException.ThrowIfNull(keys);
        ArgumentNullException.ThrowIfNull(definitions);

        var shapes = RegistryShapeCatalog.From(
            [.. definitions.Values], new Dictionary<int, IReadOnlyList<RegistryKeyDef>> { [registry.Id] = keys });
        bool ReadsAny(int start, string path)
            => fields.Any(f => RegistryFieldReads.Reads(start, path, registry.Id, f.Code, definitions));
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
                    if (ReadsAny(start, string.Join('.', path)))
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
            .ToDictionary(v => v.Key, v => Range(v.Value));
        await TemplatesAsync(templates, shapes, Judge, result, ct).ConfigureAwait(false);

        var all = await store.ListMethodologyVersionsAsync(reaching, ct).ConfigureAwait(false);
        var current = CurrentMethodologyVersions.Of(all, [.. months.Select(m => (m.Start, m.End))]);
        var periodsOf = months.ToLookup(m => (m.Start, m.End), m => new KindedPeriod(m.PeriodKey, m.Kind));
        var suffixes = current.ToDictionary(v => v.Version.Id, v => Range([.. v.Periods.SelectMany(p => periodsOf[(p.Start, p.End)])]));

        var candidates = current.Where(v => v.Version.MayReadField).Select(v => v.Version).ToList();
        var scriptReads = await ScriptsAsync(candidates, all, shapes, known, readScripts, ct).ConfigureAwait(false);
        if (scriptReads is null)
        {
            return null;
        }

        foreach (var version in candidates)
        {
            var reads = scriptReads[version.Id];
            if ((reads is null ? true : Judge(reads)) is { } unsure)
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
            .Where(u => ReadsAny(u.RegistryDefId, u.FieldPath))
            .Select(u => new RegistryFieldReader(new UsageItemDto(u.Kind, u.Id, u.Label, u.Route), CannotTell: false)));

        // A formula or rule that names the registry as a whole is recorded without a path: it finds a record by the key, or goes over
        // all of them. Which of the two is not recorded. A script whose text was read above has its answer already.
        if (keys.Any(k => k.IsPrimary && k.Fields.Any(part => fields.Any(f => f.Id == part.RegistryFieldDefId))))
        {
            var notRead = suffixes.Where(v => !scriptReads.ContainsKey(v.Key)).ToDictionary(v => v.Key, v => v.Value);
            result.AddRange((await store.ListRecordedWholeUsesAsync(registry.Id, notRead, ct).ConfigureAwait(false))
                .Select(u => new RegistryFieldReader(u, CannotTell: true)));
        }

        foreach (var field in fields)
        {
            result.AddRange((await store.ListPermitRuleReadersAsync(registry.Id, field.Code, ct).ConfigureAwait(false))
                .Select(u => new RegistryFieldReader(u, CannotTell: false)));

            result.AddRange((await store.ListPermitBindingReadersAsync(registry.Id, field.Code, templates, ct).ConfigureAwait(false))
                .Select(u => new RegistryFieldReader(u, CannotTell: false)));
        }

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
            .. result.OrderBy(r => r.CannotTell).ThenBy(r => r.Use.Label, StringComparer.Ordinal)
                .DistinctBy(r => (r.Use.Kind, r.Use.Id)),
        ];
    }

    /// <summary>
    /// What the calculations of some months of one document read: the formulas and rules of the template versions and the
    /// methodology versions those months take, of the methodologies bound to these template versions. The number of commands does
    /// not grow with the months, formulas or versions.
    /// </summary>
    /// <param name="months">Months of one document.</param>
    /// <param name="registryDefIds">Registries that matter and every registry that links to them.</param>
    /// <param name="shapes">Registry definitions.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Kind and id of each reader (a script version or a formula), what it reads and in which of the months.</returns>
    public async Task<IReadOnlyList<MonthReader>> ReadsOfMonthsAsync(
        IReadOnlyList<UnapprovedMonth> months, IReadOnlyCollection<int> registryDefIds, RegistryShapeCatalog shapes, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(months);
        var result = new List<MonthReader>();
        var asked = months.Select(m => m.PeriodKey).ToHashSet();
        var monthsOfTemplate = (await store.ListCurrentTemplateVersionsAsync(months, ct).ConfigureAwait(false))
            .Select(v => (v.Key, Months: (IReadOnlyList<int>)[.. v.Value.Select(p => p.PeriodKey).Where(asked.Contains)]))
            .Where(v => v.Months.Count > 0)
            .ToDictionary(v => v.Key, v => v.Months);
        var templates = monthsOfTemplate.ToDictionary(v => v.Key, _ => string.Empty);
        if (templates.Count == 0)
        {
            return result;
        }

        var texts = await store.ListTemplateReadersAsync(templates, ct).ConfigureAwait(false);
        if (texts.Count > 0)
        {
            var columns = await store
                .ListLookupColumnsAsync([.. texts.Select(t => t.TemplateVersionId).Distinct()], ct)
                .ConfigureAwait(false);
            foreach (var text in texts)
            {
                // A text that does not parse is shown as a formula error, not here.
                if (formulaEngine.Parse(text.Expression, text.Dialect).Expression is { } parsed)
                {
                    result.Add(new MonthReader(
                        text.Kind, int.Parse(text.Id, CultureInfo.InvariantCulture),
                        TemplateRegistryUses.FieldReadsOf(parsed.Root, [.. columns[text.TemplateVersionId]], shapes),
                        monthsOfTemplate[text.TemplateVersionId]));
                }
            }
        }

        var bound = await store.ListBoundMethodologiesAsync([.. templates.Keys], ct).ConfigureAwait(false);
        var versions = bound.Count == 0
            ? []
            : (await store.ListMethodologyVersionsAsync(registryDefIds, ct).ConfigureAwait(false))
                .Where(v => bound.Contains(v.MethodologyId)).ToList();

        // Months of one document: it is calculated with the versions of the last day only, and a month must not get a reader it doesn't have.
        var current = CurrentMethodologyVersions.Of(versions, [.. months.Select(m => (m.End, m.End))])
            .Where(v => v.Periods.Count > 0).ToList();
        var taken = current.Select(v => v.Version).ToList();
        var monthsOfVersion = current.ToDictionary(
            v => v.Version.Id,
            v => (IReadOnlyList<int>)[.. months.Where(m => v.Periods.Contains((m.End, m.End))).Select(m => m.PeriodKey)]);
        var candidates = taken.Where(v => v.MayReadField).ToList();
        var scriptReads = (await ScriptsAsync(candidates, versions, shapes, new ScriptReadSet(), readScripts: true, ct).ConfigureAwait(false))!;
        foreach (var candidate in candidates)
        {
            if (scriptReads[candidate.Id] is { } reads)
            {
                result.Add(new MonthReader(UsageKinds.MethodologyFormula, candidate.Id, reads, monthsOfVersion[candidate.Id]));
            }
        }

        var recorded = await store
            .ListRecordedPathUsesAsync(taken.ToDictionary(v => v.Id, _ => string.Empty), templates, ct)
            .ConfigureAwait(false);
        foreach (var use in recorded.Where(u => u.Kind != UsageKinds.RegistryRule))
        {
            // The id of a methodology use starts with the version; of a template use it is the formula.
            var id = int.Parse(use.Id.Split(':')[0], CultureInfo.InvariantCulture);
            if (shapes.CodeOf(use.RegistryDefId) is { } code)
            {
                var of = use.Kind == UsageKinds.MethodologyFormula
                    ? monthsOfVersion.GetValueOrDefault(id, [])
                    : [.. asked.Order()];
                result.Add(new MonthReader(use.Kind, id, [new RegistryFieldRead(code, use.FieldPath.Split('.'))], of));
            }
        }

        return result;
    }

    /// <summary>The periods in brackets, first to last of each kind; nothing for a version that no period takes.</summary>
    private static string Range(IReadOnlyList<KindedPeriod> periods)
    {
        if (periods.Count == 0)
        {
            return string.Empty;
        }

        var ranges = periods.GroupBy(p => p.Kind).OrderBy(g => g.Key).Select(g =>
        {
            var kind = g.Key.ToString();
            var first = Documents.HeaderSheetLayout.PeriodLabel(g.Min(p => p.PeriodKey), kind);
            var last = Documents.HeaderSheetLayout.PeriodLabel(g.Max(p => p.PeriodKey), kind);
            return first == last ? first : $"{first} – {last}";
        });
        return $" ({string.Join(", ", ranges)})";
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
    /// What every candidate reads, by version (<c>null</c> - it cannot be told); the whole answer is <c>null</c> when a script has to be compiled and that is not allowed now. The
    /// number of commands does not grow with the versions; a library is loaded once for each date it is imported on.
    /// </summary>
    /// <remarks>
    /// An importer is judged on its first day and on every day of its life on which some library starts a new edition: a function
    /// of the library that returns an entry changes what the importer reads. With <c>edition</c> only the days of that edition count, its
    /// first day among them, and <c>days</c> gets each of them; a day on which the script has a fault has the fault instead of reads.
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, IReadOnlyList<RegistryFieldRead>?>?> ScriptsAsync(
        List<MethodologyReaderVersion> candidates,
        IReadOnlyList<MethodologyReaderVersion> all,
        RegistryShapeCatalog shapes,
        ScriptReadSet known,
        bool readScripts,
        CancellationToken ct,
        LibraryImporters? edition = null,
        List<ImporterDay>? days = null)
    {
        var verdicts = new Dictionary<int, IReadOnlyList<RegistryFieldRead>?>();
        if (candidates.Count == 0)
        {
            return verdicts;
        }

        var sources = (await store.ListScriptSourcesAsync([.. candidates.Select(c => c.Id)], ct).ConfigureAwait(false))
            .ToDictionary(s => s.VersionId);
        var libraries = sources.Values.Any(s => s.Imports)
            // Its hash: the stamp names every version of every library, and it is a part of each key.
            ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(await store.LibraryStampAsync(ct).ConfigureAwait(false))))
            : string.Empty;
        var columns = await store
            .ListScriptLookupColumnsAsync([.. candidates.Select(c => c.MethodologyId).Distinct()], ct)
            .ConfigureAwait(false);

        var editions = sources.Values.Any(s => s.Imports)
            ? await store.ListLibraryDatesAsync(ct).ConfigureAwait(false)
            : [];
        List<DateOnly> DatesOf(MethodologyReaderVersion version)
        {
            var from = version.EffectiveFrom!.Value;
            var dates = new List<DateOnly> { from };
            DateOnly? next = null;
            if (sources[version.Id].Imports)
            {
                next = all
                    .Where(v => v.MethodologyId == version.MethodologyId && v.EffectiveFrom > from)
                    .Min(v => v.EffectiveFrom);
                dates.AddRange(editions.Where(d => d > from && (next is null || d < next)));
                if (edition is not null && edition.From > from && (next is null || edition.From < next))
                {
                    dates.Add(edition.From);
                }
            }

            return edition is null
                ? [.. dates.Distinct().Order()]
                : edition.Counted(
                    version.Id, [.. dates.Where(d => d >= edition.From && (edition.Until is null || d < edition.Until)).Distinct().Order()], next);
        }

        // What is known from the hashes; only the rest needs its text.
        var keys = new Dictionary<(int Version, DateOnly Date), string>();
        var unread = new List<MethodologyReaderVersion>();
        foreach (var candidate in candidates)
        {
            if (!sources.TryGetValue(candidate.Id, out var source))
            {
                continue; // no script text: cannot tell
            }

            if (source.Hash is { } hash)
            {
                var missing = false;
                foreach (var date in DatesOf(candidate))
                {
                    keys[(candidate.Id, date)] = Key(source, date, libraries, hash);
                    missing |= !known.TryGet(keys[(candidate.Id, date)], out _);
                }

                if (!missing)
                {
                    continue;
                }
            }

            unread.Add(candidate);
        }

        if (unread.Count > 0 && !readScripts)
        {
            // Without a stored checksum it is unread on every pass: trying again cannot end, and nothing was published.
            if (unread.Find(c => sources[c.Id].Hash is null) is { } unsummed)
            {
                throw new BusinessRuleException(
                    "ECR-REG-0422",
                    $"Version {unsummed.Code} {unsummed.Version} is stored without a checksum of its text.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-REG-0422.retireScriptNoHash",
                        ["reader"] = $"{unsummed.Code} {unsummed.Version}",
                    });
            }

            return null;
        }

        var texts = unread.Count == 0
            ? null
            : await store.ListScriptTextsAsync([.. unread.Select(c => c.Id)], ct).ConfigureAwait(false);

        var memory = new ScriptLibraryMemory();
        foreach (var candidate in unread)
        {
            var source = sources[candidate.Id];
            if (!texts!.TryGetValue(candidate.Id, out var text))
            {
                continue;
            }

            var isLibrary = source.Kind == MethodologyKind.Library;
            (DateOnly Day, CompiledReads Reads)? last = null;
            foreach (var date in DatesOf(candidate))
            {
                if (!keys.TryGetValue((candidate.Id, date), out var key))
                {
                    key = Key(source, date, libraries, SHA256.HashData(Encoding.UTF8.GetBytes(text)));
                    keys[(candidate.Id, date)] = key;
                }

                if (known.TryGet(key, out _))
                {
                    continue;
                }

                // Most editions belong to libraries that this script does not reach.
                if (last is { } same && memory.SameOn(same.Day, date))
                {
                    known.Set(key, same.Reads);
                    continue;
                }

                var compilation = await scripts
                    .CompileAsync(
                        text, source.Code, source.NumericMode, isLibrary, date, ct,
                        isModuleLevel: ModuleLevel(source), memory: memory)
                    .ConfigureAwait(false);
                var fault = memory.Fault is { } inLibrary
                    ? new ImporterFault(inLibrary.Library, inLibrary.Diagnostic)
                    : compilation.Diagnostics.Count > 0 ? new ImporterFault(null, compilation.Diagnostics[0]) : null;
                var compiled = new CompiledReads(
                    compilation.Script is { } script ? RegistryReadScopeBuilder.Of(script) : null, fault);
                known.Set(key, compiled);
                last = (date, compiled);
            }
        }

        foreach (var candidate in candidates)
        {
            verdicts[candidate.Id] = sources.ContainsKey(candidate.Id) ? ReadsOf(candidate) : null;
        }

        IReadOnlyList<RegistryFieldRead>? ReadsOf(MethodologyReaderVersion candidate)
        {
            var reads = new List<RegistryFieldRead>();
            var dates = DatesOf(candidate);
            foreach (var date in dates)
            {
                if (!keys.TryGetValue((candidate.Id, date), out var key) || !known.TryGet(key, out var compiled))
                {
                    return null;
                }

                var isLibrary = sources[candidate.Id].Kind == MethodologyKind.Library;
                if (days is not null && compiled.Fault is { } fault)
                {
                    days.Add(new ImporterDay(candidate, isLibrary, date, [], fault));
                    continue;
                }

                if (compiled.Scopes is not { } scopes)
                {
                    return null;
                }

                var ofDay = RegistryReadResolver.FieldReads(
                    scopes, [.. columns[candidate.MethodologyId]], shapes, isLibrary, shapes.Codes);
                days?.Add(new ImporterDay(candidate, isLibrary, date, ofDay, Fault: null));
                reads.AddRange(ofDay);
            }

            return reads;
        }

        return verdicts;
    }

    /// <summary>Whether a version that is no draft imports the methodology, itself or through another one. One command.</summary>
    /// <param name="methodologyId">Methodology of any kind.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<bool> IsImportedAsync(int methodologyId, CancellationToken ct)
        => (await store.ListImporterVersionsAsync(methodologyId, ct).ConfigureAwait(false)).Count > 0;

    /// <summary>
    /// The importers of a library that count now, by the same rule as for a retirement: the newest published version and those a month
    /// not yet approved takes. One command while nothing imports the library, three otherwise.
    /// </summary>
    /// <param name="libraryId">Library.</param>
    /// <param name="from">First day of its new edition.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<LibraryImporters> ListImportersAsync(int libraryId, DateOnly from, CancellationToken ct)
    {
        var importing = await store.ListImporterVersionsAsync(libraryId, ct).ConfigureAwait(false);
        if (importing.Count == 0)
        {
            return new LibraryImporters([], [], [], from, Until: null, new Dictionary<int, IReadOnlyList<(DateOnly Start, DateOnly End)>>());
        }

        var all = await store.ListMethodologyVersionsAsync([], ct).ConfigureAwait(false);
        var months = await store.ListUnapprovedMonthsAsync(clock.UtcNow, ct).ConfigureAwait(false);
        var counted = CurrentMethodologyVersions.Of(all, [.. months.Select(m => (m.Start, m.End))])
            .Where(v => importing.Contains(v.Version.Id)).ToList();
        var newest = CurrentMethodologyVersions.Of(all, []).Select(v => v.Version.Id).ToHashSet();
        var current = counted.ConvertAll(v => v.Version);
        return new LibraryImporters(
            all,
            [.. current.Where(v => v.IsScript)],
            [.. current.Where(v => v is { IsScript: false, IsLibrary: false })],
            from,
            all.Where(v => v.MethodologyId == libraryId && v.EffectiveFrom > from).Min(v => v.EffectiveFrom),
            counted.Where(v => !newest.Contains(v.Version.Id)).ToDictionary(v => v.Version.Id, v => v.Periods));
    }

    /// <summary>
    /// What these importers read on each day of the edition, and on which of them they cannot be calculated. Asked before the edition is saved as
    /// published and after it, the two answers differ by what the edition does.
    /// </summary>
    /// <param name="importers">From <see cref="ListImportersAsync"/>.</param>
    /// <param name="shapes">Registry definitions.</param>
    /// <param name="known">What the scripts read so far.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<IReadOnlyList<ImporterDay>> ImporterDaysAsync(
        LibraryImporters importers, RegistryShapeCatalog shapes, ScriptReadSet known, CancellationToken ct)
    {
        var days = new List<ImporterDay>();
        await ScriptsAsync([.. importers.Versions], importers.All, shapes, known, readScripts: true, ct, importers, days).ConfigureAwait(false);
        return days;
    }

    /// <summary>The importers calculated by formulas that cannot be calculated on a day of the edition. Asked after it is saved as published.</summary>
    /// <param name="importers">From <see cref="ListImportersAsync"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    internal Task<IReadOnlyList<ImporterDay>> FormulaFaultsAsync(LibraryImporters importers, CancellationToken ct)
        => FormulaImporterFaults.FindAsync(store, formulaEngine, importers, ct);

    private static bool ModuleLevel(ScriptSource source)
        => source.Kind != MethodologyKind.Library && source.Level == CalculationLevel.Module;

    private static string Key(ScriptSource source, DateOnly date, string libraries, byte[] hash)
    {
        var imported = source.Imports ? $"{source.Code}|{date:O}|{libraries}" : string.Empty;
        return FormattableString.Invariant(
            $"{source.NumericMode}|{source.Kind == MethodologyKind.Library}|{ModuleLevel(source)}|{Convert.ToHexString(hash)}|{imported}");
    }

    private static string Text(int id) => id.ToString(CultureInfo.InvariantCulture);
}

/// <summary>One calculation of some months with what it reads.</summary>
/// <param name="Kind">Kind of the reader (<see cref="UsageKinds"/>).</param>
/// <param name="Id">Formula, rule or methodology version.</param>
/// <param name="Reads">What it reads.</param>
/// <param name="Months">Period keys of the months that are calculated with it.</param>
public sealed record MonthReader(string Kind, int Id, IReadOnlyList<RegistryFieldRead> Reads, IReadOnlyList<int> Months);
