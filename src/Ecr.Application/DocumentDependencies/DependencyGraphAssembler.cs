// src/Ecr.Application/DocumentDependencies/DependencyGraphAssembler.cs
using Ecr.Expressions.Binding;

namespace Ecr.Application.DocumentDependencies;

/// <summary>
/// B179 L1: збирає граф із сирих ребер — без бази, тому перевіряється юніт-тестами.
/// </summary>
/// <remarks>
/// Згортання до рівня шаблонів (дизайн §2): <c>T_src → T_c</c>, якщо <c>T_src</c> наповнює довідник R (або R', що
/// правилами довідника читає R) і формула <c>T_c</c> читає R, або методологія, прив'язана до <c>T_c</c>, читає R.
/// ⚠ Читання через правило довідника — <see cref="PeriodScope.All"/>: період похідних рядків невідомий.
/// </remarks>
public static class DependencyGraphAssembler
{
    /// <summary>Будує знімок.</summary>
    /// <param name="inputs">Сирі ребра.</param>
    public static DependencyGraphSnapshot Assemble(DependencyGraphInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(inputs);

        var edges = new Dictionary<(DependencyNodeRef From, DependencyNodeRef To, DependencyEdgeKind Kind), (PeriodScope Scope, List<DependencyEvidence> Evidence)>();

        void Add(DependencyNodeRef from, DependencyNodeRef to, DependencyEdgeKind kind, PeriodScope scope, DependencyEvidence evidence)
        {
            var key = (from, to, kind);
            if (edges.TryGetValue(key, out var known))
            {
                known.Evidence.Add(evidence);
                edges[key] = (known.Scope.Join(scope), known.Evidence);
            }
            else
            {
                edges[key] = (scope, [evidence]);
            }
        }

        static DependencyNodeRef T(int id) => new(DependencyNodeKind.Template, id);
        static DependencyNodeRef R(int id) => new(DependencyNodeKind.Registry, id);
        static DependencyNodeRef M(int id) => new(DependencyNodeKind.Methodology, id);

        foreach (var binding in inputs.Bindings)
        {
            Add(T(binding.SourceTemplateId), R(binding.RegistryDefId), DependencyEdgeKind.Fills, PeriodScope.All,
                new DependencyEvidence("sourceBinding", binding.BindingId, null, binding.SourceState.ToString()));
        }

        // ✎ PERF-06b: «кожне читання формулою — комірка періоду-власника літерального місяця» (AND по всіх доказах ребра),
        // і окремо ПО ВЕРСІЯХ шаблону: старі версії (PerMonthCopies) не роблять неможливим звуження для періодів, що на
        // версії YearWithMonthColumns (W15z: Land 1.0.8–1.0.18 читають довідник поза власником, 1.0.20 — у власника).
        var monthOwned = new Dictionary<(int Registry, int Template), bool>();
        var ownedByVersion = new Dictionary<(int Registry, int Template, int Version), bool>();
        foreach (var read in inputs.TemplateReads)
        {
            Add(R(read.RegistryDefId), T(read.TemplateId), DependencyEdgeKind.TemplateFormula, read.Scope,
                new DependencyEvidence(read.Source, read.FormulaDefId, read.TemplateVersionId, read.Detail));
            var key = (read.RegistryDefId, read.TemplateId);
            monthOwned[key] = monthOwned.GetValueOrDefault(key, true) && read.MonthOwned;
            var byVersion = (read.RegistryDefId, read.TemplateId, read.TemplateVersionId);
            ownedByVersion[byVersion] = ownedByVersion.GetValueOrDefault(byVersion, true) && read.MonthOwned;
        }

        foreach (var read in inputs.MethodologyReads)
        {
            Add(R(read.RegistryDefId), M(read.MethodologyId), DependencyEdgeKind.Methodology, read.Scope,
                new DependencyEvidence("registryUse", read.MethodologyVersionId, null, read.FormulaCode));
        }

        foreach (var write in inputs.MethodologyWrites)
        {
            Add(M(write.MethodologyId), T(write.TemplateId), DependencyEdgeKind.WritesInto, PeriodScope.All,
                new DependencyEvidence("calculationBinding", write.CalculationBindingId, null, write.Detail));
        }

        foreach (var read in inputs.MethodologyResultReads)
        {
            Add(M(read.SourceMethodologyId), M(read.ReaderMethodologyId), DependencyEdgeKind.MethodologyResult, PeriodScope.All,
                new DependencyEvidence("methodologyDependency", read.ReaderMethodologyId, null, null));
        }

        foreach (var rule in inputs.RuleReads)
        {
            Add(R(rule.ReadRegistryDefId), R(rule.RuleRegistryDefId), DependencyEdgeKind.RegistryRule, PeriodScope.All,
                new DependencyEvidence("registryRule", rule.RuleId, null, null));
        }

        // ✎ hse400-direct-ref P2: пряме посилання DOCVALUE — шаблон-джерело → шаблон / методологія, без довідника.
        var directOwned = new Dictionary<(int Source, int Template), bool>();
        var directByVersion = new Dictionary<(int Source, int Template, int Version), bool>();
        foreach (var read in inputs.TemplateDocumentReads)
        {
            Add(T(read.SourceTemplateId), T(read.TemplateId), DependencyEdgeKind.DocumentReference, read.Scope,
                new DependencyEvidence(read.Source, read.FormulaDefId, read.TemplateVersionId, read.Detail));
            var key = (read.SourceTemplateId, read.TemplateId);
            directOwned[key] = directOwned.GetValueOrDefault(key, true) && read.MonthOwned;
            var byVersion = (read.SourceTemplateId, read.TemplateId, read.TemplateVersionId);
            directByVersion[byVersion] = directByVersion.GetValueOrDefault(byVersion, true) && read.MonthOwned;
        }

        foreach (var read in inputs.MethodologyDocumentReads)
        {
            Add(T(read.SourceTemplateId), M(read.MethodologyId), DependencyEdgeKind.DocumentReference, read.Scope,
                new DependencyEvidence("methodologyDocValue", read.MethodologyVersionId, null, read.FormulaCode));
        }

        var dependencies = Collapse(
            inputs, edges.ToDictionary(e => e.Key, e => e.Value.Scope), monthOwned, ownedByVersion, directOwned, directByVersion);

        var templateIds = edges.Keys
            .SelectMany(k => new[] { k.From, k.To })
            .Where(r => r.Kind == DependencyNodeKind.Template)
            .Select(r => r.Id);
        var (levels, cycles) = TemplateGraphOrder.Compute(
            templateIds, dependencies.Select(d => (d.SourceTemplateId, d.ConsumerTemplateId)));

        var diagnostics = inputs.Diagnostics.ToList();
        diagnostics.AddRange(cycles.Select(c => new DependencyGraphDiagnostic(
            "cycle", string.Join(" → ", c.Select(id => inputs.TemplateCodes.GetValueOrDefault(id, $"#{id}"))))));

        var nodes = edges.Keys
            .SelectMany(k => new[] { k.From, k.To })
            .Distinct()
            .OrderBy(r => r.Kind).ThenBy(r => r.Id)
            .Select(r => new DependencyNode(r, CodeOf(inputs, r)))
            .ToList();

        return new DependencyGraphSnapshot(
            inputs.Revision,
            nodes,
            [.. edges.OrderBy(e => e.Key.Kind).ThenBy(e => e.Key.From.Id).ThenBy(e => e.Key.To.Id)
                .Select(e => new DependencyEdge(e.Key.From, e.Key.To, e.Key.Kind, e.Value.Scope, e.Value.Evidence))],
            dependencies,
            levels,
            cycles,
            diagnostics);
    }

    private static List<TemplateDependency> Collapse(
        DependencyGraphInputs inputs,
        Dictionary<(DependencyNodeRef From, DependencyNodeRef To, DependencyEdgeKind Kind), PeriodScope> edges,
        Dictionary<(int Registry, int Template), bool> monthOwned,
        Dictionary<(int Registry, int Template, int Version), bool> ownedByVersion,
        Dictionary<(int Source, int Template), bool> directOwned,
        Dictionary<(int Source, int Template, int Version), bool> directByVersion)
    {
        var ruleNext = inputs.RuleReads.ToLookup(r => r.ReadRegistryDefId, r => r.RuleRegistryDefId);
        var templateReaders = edges
            .Where(e => e.Key.Kind == DependencyEdgeKind.TemplateFormula)
            .ToLookup(e => e.Key.From.Id, e => (Template: e.Key.To.Id, Scope: e.Value));
        var methodologyReaders = edges
            .Where(e => e.Key.Kind == DependencyEdgeKind.Methodology)
            .ToLookup(e => e.Key.From.Id, e => (Methodology: e.Key.To.Id, Scope: e.Value));
        var resultReaders = edges
            .Where(e => e.Key.Kind == DependencyEdgeKind.MethodologyResult)
            .ToLookup(e => e.Key.From.Id, e => e.Key.To.Id);
        var writes = edges
            .Where(e => e.Key.Kind == DependencyEdgeKind.WritesInto)
            .ToLookup(e => e.Key.From.Id, e => e.Key.To.Id);
        var registryVersions = ownedByVersion.ToLookup(p => (p.Key.Registry, p.Key.Template), p => (p.Key.Version, p.Value));
        var directVersions = directByVersion.ToLookup(p => (p.Key.Source, p.Key.Template), p => (p.Key.Version, p.Value));

        // ✎ hse400-direct-ref P2 (AC-7): зв'язки (до P4, кожна окремо) і пряме посилання — ребра поряд.
        var result = new Dictionary<(int Source, int Consumer, int Binding), Accumulator>();
        Accumulator Of(int source, int consumer, SourceBindingRow? binding)
        {
            if (!result.TryGetValue((source, consumer, binding?.BindingId ?? 0), out var acc))
            {
                result[(source, consumer, binding?.BindingId ?? 0)] = acc = new Accumulator(source, consumer, binding);
            }

            return acc;
        }

        foreach (var binding in inputs.Bindings.OrderBy(b => b.BindingId))
        {
            // Довідник зв'язки і ті, що читають його правилами (композиція), — обхід у ширину.
            var reach = new Dictionary<int, bool> { [binding.RegistryDefId] = true };
            var queue = new Queue<int>([binding.RegistryDefId]);
            while (queue.TryDequeue(out var registry))
            {
                foreach (var derived in ruleNext[registry].Where(d => reach.TryAdd(d, false)))
                {
                    queue.Enqueue(derived);
                }
            }

            foreach (var (registry, direct) in reach)
            {
                var consumers = templateReaders[registry].Select(r => (r.Template, r.Scope, Formula: true))
                    .Concat(AffectedMethodologies(methodologyReaders[registry], resultReaders)
                        .SelectMany(m => writes[m.Methodology].Select(t => (Template: t, m.Scope, Formula: false))));

                foreach (var (template, scope, formula) in consumers)
                {
                    var acc = Of(binding.SourceTemplateId, template, binding);

                    // ✎ PERF-06b: лише прямі читання формулами, кожне — у комірці періоду-власника місяця; методологія чи
                    // похідний довідник (правило) знімають позначку для всього ребра.
                    acc.Add(
                        direct ? scope : PeriodScope.All,
                        formula,
                        direct && formula && monthOwned.GetValueOrDefault((registry, template)),
                        formula && direct ? registryVersions[(registry, template)] : null,
                        poisoned: formula && !direct);
                }
            }
        }

        // ✎ hse400-direct-ref P2: пряме посилання DOCVALUE — формули шаблонів і методології, що пишуть у шаблон (з читачами
        // їхніх результатів), без довідника між ними.
        var directTemplateReaders = edges
            .Where(e => e.Key.Kind == DependencyEdgeKind.DocumentReference && e.Key.To.Kind == DependencyNodeKind.Template)
            .ToLookup(e => e.Key.From.Id, e => (Template: e.Key.To.Id, Scope: e.Value));
        var directMethodologyReaders = edges
            .Where(e => e.Key.Kind == DependencyEdgeKind.DocumentReference && e.Key.To.Kind == DependencyNodeKind.Methodology)
            .ToLookup(e => e.Key.From.Id, e => (Methodology: e.Key.To.Id, Scope: e.Value));
        var directSources = directTemplateReaders.Select(g => g.Key).Concat(directMethodologyReaders.Select(g => g.Key)).Distinct().Order();
        foreach (var source in directSources)
        {
            var consumers = directTemplateReaders[source].Select(r => (r.Template, r.Scope, Formula: true))
                .Concat(AffectedMethodologies(directMethodologyReaders[source], resultReaders)
                    .SelectMany(m => writes[m.Methodology].Select(t => (Template: t, m.Scope, Formula: false))));
            foreach (var (template, scope, formula) in consumers)
            {
                var acc = Of(source, template, null);
                acc.Add(
                    scope,
                    formula,
                    formula && directOwned.GetValueOrDefault((source, template)),
                    formula ? directVersions[(source, template)] : null,
                    poisoned: false);
            }
        }

        return [.. result.Values
            .Select(a => a.ToDependency(result.Values.Where(o =>
                o.Source == a.Source && o.Consumer == a.Consumer && (o.Binding is null) != (a.Binding is null))))
            .OrderBy(d => d.SourceTemplateId).ThenBy(d => d.ConsumerTemplateId).ThenBy(d => d.BindingId)];
    }

    /// <summary>Накопичувач одного ребра «шаблон-джерело → шаблон-споживач» з усіх його джерел.</summary>
    private sealed class Accumulator(int source, int consumer, SourceBindingRow? binding)
    {
        private readonly Dictionary<int, bool> versions = [];
        private PeriodScope? scope;
        private PeriodScope? methodologyScope;
        private bool viaFormula;
        private bool viaMethodology;
        private bool monthOwned = true;
        private bool poisoned;

        public int Source => source;

        public int Consumer => consumer;

        public SourceBindingRow? Binding => binding;

        /// <summary>Внесок одного читання.</summary>
        /// <param name="effective">Обсяг читання.</param>
        /// <param name="formula">Формула шаблону (інакше — методологія, що пише в шаблон).</param>
        /// <param name="owned">Читання — комірка періоду-власника місяця (PERF-06b).</param>
        /// <param name="byVersion">Версії шаблону-споживача з ознакою «кожне читання версії — у власника» (формули).</param>
        /// <param name="poisoned">Формула читає похідний довідник — звуження по версіях не діє (як доти: порожній перелік).</param>
        public void Add(PeriodScope effective, bool formula, bool owned, IEnumerable<(int Version, bool Owned)>? byVersion, bool poisoned)
        {
            scope = scope is { } s ? s.Join(effective) : effective;
            viaFormula |= formula;
            viaMethodology |= !formula;
            monthOwned &= owned;
            this.poisoned |= poisoned;
            if (!formula)
            {
                // ✎ W15z M1: обсяг методологій — окремо від формул.
                methodologyScope = methodologyScope is { } ms ? ms.Join(effective) : effective;
            }

            foreach (var (version, versionOwned) in byVersion ?? [])
            {
                versions[version] = versions.GetValueOrDefault(version, true) && versionOwned;
            }
        }

        /// <summary>
        /// ✎ W15z M1 + hse400-direct-ref P2: версія звужується до власника місяця, коли КОЖНЕ її читання джерела — комірка
        /// власника, чи то довідник зв'язки, чи документ напряму (<paramref name="others"/> — ребра іншого виду тієї самої пари:
        /// версія, що читає лише одним способом, другого не псує). Без ребер іншого виду — рівно як до P2.
        /// </summary>
        public TemplateDependency ToDependency(IEnumerable<Accumulator> others)
        {
            var known = new Dictionary<int, bool>(versions);
            foreach (var (version, owned) in others.SelectMany(o => o.versions))
            {
                known[version] = known.GetValueOrDefault(version, true) && owned;
            }

            return new(
                source,
                consumer,
                binding?.BindingId,
                binding?.RegistryDefId,
                scope ?? PeriodScope.All,
                viaFormula,
                viaMethodology,
                monthOwned,
                !viaFormula ? null : poisoned ? [] : [.. known.Where(v => v.Value).Select(v => v.Key).Order()],
                methodologyScope,
                binding is null);
        }
    }

    /// <summary>
    /// Методології, чиї результати змінюються, коли змінюється довідник: ті, що його читають, і — транзитивно — ті, що
    /// читають їхні результати (<see cref="DependencyEdgeKind.MethodologyResult"/>: скрипт чи формула беруть чужий вихід,
    /// зокрема з документа іншого шаблону). Обсяг читача результатів — <see cref="PeriodScope.All"/>: за який період
    /// він бере чужий вихід, граф не знає (консервативно).
    /// </summary>
    private static IEnumerable<(int Methodology, PeriodScope Scope)> AffectedMethodologies(
        IEnumerable<(int Methodology, PeriodScope Scope)> direct, ILookup<int, int> resultReaders)
    {
        var scopes = new Dictionary<int, PeriodScope>();
        var queue = new Queue<int>();
        foreach (var (methodology, scope) in direct)
        {
            scopes[methodology] = scopes.TryGetValue(methodology, out var known) ? known.Join(scope) : scope;
            queue.Enqueue(methodology);
        }

        var expanded = new HashSet<int>();
        while (queue.TryDequeue(out var source))
        {
            if (!expanded.Add(source))
            {
                continue;
            }

            foreach (var reader in resultReaders[source])
            {
                scopes[reader] = scopes.TryGetValue(reader, out var known) ? known.Join(PeriodScope.All) : PeriodScope.All;
                queue.Enqueue(reader);
            }
        }

        return scopes.Select(p => (p.Key, p.Value));
    }

    private static string CodeOf(DependencyGraphInputs inputs, DependencyNodeRef node)
    {
        var codes = node.Kind switch
        {
            DependencyNodeKind.Template => inputs.TemplateCodes,
            DependencyNodeKind.Registry => inputs.RegistryCodes,
            _ => inputs.MethodologyCodes,
        };

        return codes.GetValueOrDefault(node.Id, $"#{node.Id}");
    }
}
