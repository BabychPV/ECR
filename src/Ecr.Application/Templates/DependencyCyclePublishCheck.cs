// src/Ecr.Application/Templates/DependencyCyclePublishCheck.cs
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Errors;
using Ecr.Expressions.Binding;

namespace Ecr.Application.Templates;

/// <summary>B179 L3 (дизайн §4): відмова публікації версії шаблону, що замкнула б цикл залежностей документів.</summary>
public static class DependencyCyclePublishCheck
{
    /// <summary>Ключ відмови «версія замкнула б цикл залежностей документів» (B179 L3).</summary>
    public const string MessageKey = "err.ECR-TMPL-0422.dependencyCycle";

    /// <summary>
    /// B179 L3: «що, якби» — поточний граф без ребер формул цього шаблону плюс ребра нової версії; новий цикл через шаблон —
    /// відмова <c>ECR-TMPL-0422</c> з шляхом кодами (шаблони й довідники за порядком).
    /// </summary>
    /// <remarks>
    /// ⚠ Граф не будується для шаблону, що не наповнює жодного довідника (єдине вихідне ребро шаблону — зв'язка джерела):
    /// для майже всіх публікацій це один запит. Довідники нової версії — ребра виду 2 щойно видобутих залежностей: за
    /// кодом (<c>RowKey</c>, RT-21) і за Lookup-колонкою (<c>REGFIELD([Lookup],…)</c>).
    /// </remarks>
    /// <param name="dependencyGraph">Граф; <c>null</c> — збирання без графа (перевірки немає).</param>
    /// <param name="version">Версія зі структурою.</param>
    /// <param name="dependencies">Щойно видобуті залежності версії.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task RefuseAsync(
        IDependencyGraphProvider? dependencyGraph, TemplateVersion version, IReadOnlyList<FormulaDependency> dependencies, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(version);
        ArgumentNullException.ThrowIfNull(dependencies);
        // ✎ hse400-direct-ref P2: і нова версія читає документ напряму (DOCVALUE) — ребро «джерело → цей шаблон» з'являється
        // зараз, зокрема петля DOCVALUE на власний шаблон; без вихідних ребер шаблону цикл можливий лише такою петлею.
        // ⚠ Шаблон ребра ставить збереження залежностей (ReplaceFormulaDependenciesAsync) — його кличуть ДО цієї перевірки.
        var sources = dependencies
            .Where(d => d.DependsOnKind == DependencyExtractor.KindSourceDocument && d.SourceTemplateId is not null)
            .Select(d => d.SourceTemplateId!.Value)
            .Distinct()
            .ToList();
        if (dependencyGraph is null
            || (sources.Count == 0 && !await dependencyGraph.FillsRegistryAsync(version.TemplateId, ct).ConfigureAwait(false)))
        {
            return;
        }

        var graph = await dependencyGraph.GetAsync(ct).ConfigureAwait(false);
        var registryByCode = graph.Nodes
            .Where(n => n.Ref.Kind == DependencyNodeKind.Registry)
            .GroupBy(n => n.Code, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Min(n => n.Ref.Id), StringComparer.OrdinalIgnoreCase);
        var lookupRegistry = PublishChecks.LiveTables(version.Sheets)
            .SelectMany(t => t.Columns)
            .Where(c => c.LookupRegistryDefId is not null)
            .ToDictionary(c => c.Id, c => c.LookupRegistryDefId!.Value);

        var reads = new HashSet<int>();
        foreach (var dependency in dependencies.Where(d => d.DependsOnKind == DependencyExtractor.KindRegistry))
        {
            // Довідник без вузла в графі нічим не наповнюється й нічого не читає — цикл через нього неможливий.
            if (dependency.TableDefId is null && dependency.RowKey is { } code && registryByCode.TryGetValue(code, out var byCode))
            {
                reads.Add(byCode);
            }
            else if (dependency.ColumnDefId is { } column && lookupRegistry.TryGetValue(column, out var byLookup))
            {
                reads.Add(byLookup);
            }
        }

        if (DependencyCycleCheck.ForTemplatePublish(graph, version.TemplateId, reads, sources) is not { } cycle)
        {
            return;
        }

        // Петля DOCVALUE на власний шаблон: до публікації шаблону у графі немає — назва з коду посилання, а не «#id».
        var known = graph.Nodes.Select(n => n.Ref).ToHashSet();
        var named = dependencies
            .Where(d => d.DependsOnKind == DependencyExtractor.KindSourceDocument && d.SourceTemplateId is not null && d.RowKey is not null)
            .Select(d => new DependencyNode(new DependencyNodeRef(DependencyNodeKind.Template, d.SourceTemplateId!.Value), d.RowKey!))
            .DistinctBy(n => n.Ref)
            .Where(n => !known.Contains(n.Ref));
        var path = DependencyCycleCheck.Describe(graph with { Nodes = [.. graph.Nodes, .. named] }, cycle);
        throw new BusinessRuleException(
            ErrorCodes.TemplateInvalid,
            $"Публікацію відхилено: версія замкнула б цикл залежностей документів ({path}) — документ читав би сам себе.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = MessageKey,
                ["cycle"] = path,
            });
    }

    /// <summary>
    /// MS × B179: методології з <paramref name="methodologyIds"/>, що ВЖЕ лежать на циклі поточного графа (до зміни) —
    /// такі публікації цикл не створюють і не блокуються (як для шаблонів).
    /// </summary>
    /// <param name="dependencyGraph">Граф; <c>null</c> — збирання без графа.</param>
    /// <param name="methodologyIds">Методології.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task<IReadOnlySet<int>> MethodologiesOnCycleAsync(
        IDependencyGraphProvider? dependencyGraph, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        if (dependencyGraph is null || methodologyIds.Count == 0)
        {
            return new HashSet<int>();
        }

        var graph = await dependencyGraph.GetFreshAsync(ct).ConfigureAwait(false);
        return OnCycle(graph, methodologyIds);
    }

    /// <summary>
    /// MS × B179: відмова публікації (чи перемикання на скрипт) методології, чиї ребра — читання довідників, читання
    /// результатів інших методологій (<c>calc.MethodologyDependency</c>), прив'язки до колонок — замкнули НОВИЙ цикл
    /// залежностей документів. Викликається ПІСЛЯ збереження нових ребер у транзакції викликача (граф читає базу):
    /// відмова відкочує публікацію.
    /// </summary>
    /// <param name="dependencyGraph">Граф; <c>null</c> — перевірки немає.</param>
    /// <param name="methodologyIds">Методології, чиї ребра змінено.</param>
    /// <param name="alreadyOnCycle">Результат <see cref="MethodologiesOnCycleAsync"/> ДО зміни.</param>
    /// <param name="ct">Токен скасування.</param>
    public static async Task RefuseMethodologiesAsync(
        IDependencyGraphProvider? dependencyGraph,
        IReadOnlyCollection<int> methodologyIds,
        IReadOnlySet<int> alreadyOnCycle,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(methodologyIds);
        ArgumentNullException.ThrowIfNull(alreadyOnCycle);
        if (dependencyGraph is null || methodologyIds.Count == 0)
        {
            return;
        }

        var graph = await dependencyGraph.GetFreshAsync(ct).ConfigureAwait(false);
        foreach (var id in methodologyIds.Where(id => !alreadyOnCycle.Contains(id)))
        {
            var anchor = new DependencyNodeRef(DependencyNodeKind.Methodology, id);
            if (DependencyCycleCheck.CycleThrough(graph.Edges.Select(e => (e.From, e.To)), anchor) is not { } cycle)
            {
                continue;
            }

            var path = DependencyCycleCheck.Describe(graph, cycle);
            throw new BusinessRuleException(
                ErrorCodes.TemplateInvalid,
                $"Публікацію відхилено: версія замкнула б цикл залежностей документів ({path}) — документ читав би сам себе.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = MessageKey,
                    ["cycle"] = path,
                });
        }
    }

    private static HashSet<int> OnCycle(DependencyGraphSnapshot graph, IReadOnlyCollection<int> methodologyIds)
    {
        var edges = graph.Edges.Select(e => (e.From, e.To)).ToList();
        return [.. methodologyIds.Where(id =>
            DependencyCycleCheck.CycleThrough(edges, new DependencyNodeRef(DependencyNodeKind.Methodology, id)) is not null)];
    }
}
