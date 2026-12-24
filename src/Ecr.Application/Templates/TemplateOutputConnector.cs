// src/Ecr.Application/Templates/TemplateOutputConnector.cs
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Services;
using Ecr.Scripting;

namespace Ecr.Application.Templates;

/// <summary>
/// fx-publish-connects-columns: the publication of a template version connects its result columns to the published methodologies. Before,
/// a new column stayed empty until somebody published the methodology once more.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ Which column belongs to which result is decided by <see cref="ScriptOutputColumns"/>, the rule the publication of a methodology
/// uses. Here is only what that publication refuses or a person decides: in doubt nothing is connected and the answer names the column.
/// </para>
/// <para>
/// Only columns nothing fills are looked at, so a binding that exists is never changed and nothing is added twice.
/// </para>
/// <para>
/// The number of commands does not depend on the number of columns, scripts or documents. A version without such a column costs one.
/// </para>
/// </remarks>
public sealed class TemplateOutputConnector(
    ITemplateConnectionStore store,
    ICalculationBindingStore bindings,
    IMethodologyStore methodologies,
    MonthColumnCodes monthCodes,
    IClock clock,
    IDependencyGraphProvider? dependencyGraph = null,
    IRecalcOutbox? outbox = null)
{
    /// <summary>What the publication would connect now, and what stays empty.</summary>
    /// <param name="templateVersionId">Template version.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<TemplateConnectionPlan> PlanAsync(int templateVersionId, CancellationToken ct)
    {
        var columns = await store.ListUnconnectedColumnsAsync(templateVersionId, ct).ConfigureAwait(false);
        if (columns.Count == 0)
        {
            return TemplateConnectionPlan.Empty;
        }

        var tables = await store.ListTablesAsync(columns, templateVersionId, ct).ConfigureAwait(false);
        var versions = await store.ListMethodologyVersionsAsync(ct).ConfigureAwait(false);
        var fits = (await FitsAsync(columns, tables, versions, ct).ConfigureAwait(false)).ToLookup(f => f.ColumnDefId);
        var shared = await TablesOfOtherTemplatesAsync(columns, fits, ct).ConfigureAwait(false);
        IReadOnlyList<EarlierColumnBinding> known = fits.Count == 0
            ? []
            : await store.ListEarlierBindingsAsync(templateVersionId, ct).ConfigureAwait(false);
        var earlier = known.ToLookup(b => b.ColumnDefId);

        var decided = columns.Select(c => Decide(c, [.. fits[c.ColumnDefId]], shared, [.. earlier[c.ColumnDefId]])).ToList();
        var cycles = await OnNewCycleAsync(
            columns[0].TemplateId, [.. decided.Where(d => d.Reason is null).Select(d => d.Fits[0].Methodology.MethodologyId).Distinct()], ct)
            .ConfigureAwait(false);
        return new TemplateConnectionPlan(
            templateVersionId,
            [
                .. decided.Select(d => d.Reason is null && cycles.Contains(d.Fits[0].Methodology.MethodologyId)
                    ? d with { Reason = UnconnectedReason.Cycle }
                    : d),
            ],
            versions);
    }

    /// <summary>Adds the bindings of the plan; the caller saves them in the transaction of the publication.</summary>
    /// <param name="plan">Plan.</param>
    public void Add(TemplateConnectionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        foreach (var column in plan.Connected)
        {
            bindings.Add(new CalculationBinding(
                column.Column.TableDefId, column.Column.ColumnDefId, column.Fits[0].Methodology.MethodologyId, column.Fits[0].OutputCode,
                ScriptOutputColumns.WholeTable));
        }
    }

    /// <summary>
    /// The calculated months of documents that already use the version: out of date from the commit on, and queued by the dispatcher. The
    /// same parts and the same gate as after a publication of a methodology (<see cref="MethodologyPublishedIntentHandler"/>), but only for
    /// the years in which a document runs on this version: nothing changed for the others.
    /// </summary>
    /// <remarks>Inside the transaction of the publication, after the bindings are saved. An approved month keeps its bindings (R4).</remarks>
    /// <param name="plan">Plan.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task QueueAsync(TemplateConnectionPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (outbox is null || plan.Connected.Count == 0)
        {
            return;
        }

        var years = (await store.ListDocumentYearsAsync(plan.TemplateVersionId, ct).ConfigureAwait(false)).ToHashSet();
        if (years.Count == 0)
        {
            return;
        }

        var documents = years.Select(y => y.DocumentId).Distinct().ToList();

        var months = new Dictionary<(long DocumentId, int PeriodKey), int>();
        foreach (var methodologyId in plan.Connected.Select(c => c.Fits[0].Methodology.MethodologyId).Distinct().Order())
        {
            var own = plan.Versions.Where(v => v.MethodologyId == methodologyId).ToList();
            var calculated = await bindings
                .ListBoundDocumentPeriodsAsync(methodologyId, DateOnly.MinValue, null, documents, ct).ConfigureAwait(false);
            foreach (var month in calculated.Where(m => years.Contains(new DocumentYear(m.DocumentId, m.PeriodKey / 100))
                                                          && InForce(own, m.PeriodEnd) is not null))
            {
                months.TryAdd((month.DocumentId, month.PeriodKey), methodologyId);
            }
        }

        await outbox.AddDueAsync(
            RecalcIntents.MethodologyDocument,
            [
                .. months
                    .GroupBy(m => (m.Key.DocumentId, Year: m.Key.PeriodKey / 100))
                    .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
                    .Select(g => RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(
                        g.Key.DocumentId, g.Key.Year, [.. g.Select(m => m.Key.PeriodKey).Order()], g.Min(m => m.Value)))),
            ],
            ct).ConfigureAwait(false);
    }

    /// <summary>Every pair of a column and a result that belongs to it by the rule of the publication of a methodology.</summary>
    private async Task<List<ColumnFit>> FitsAsync(
        IReadOnlyList<UnconnectedColumn> columns,
        IReadOnlyList<LiveTable> tables,
        IReadOnlyList<MethodologyVersionInfo> versions,
        CancellationToken ct)
    {
        // A script calculates the first table of a code: ScriptEnvironmentChecker takes the first one too.
        var free = columns.Where(c => !c.IsRepeatedTable).Select(c => c.ColumnDefId).ToHashSet();
        var asked = tables
            .Where(t => t.Columns.Any(c => free.Contains(c.Id)))
            .Select(t => (Table: t, Names: t.MonthNames(monthCodes)))
            .ToList();

        // In force today, or published for a later day: what the last publication of the methodology would have connected.
        var today = DateOnly.FromDateTime(clock.UtcNow);
        var current = versions
            .GroupBy(v => v.MethodologyId)
            .SelectMany(g => g.Where(v => v.EffectiveFrom > today).Cast<MethodologyVersionInfo?>().Append(InForce(g, today)))
            .OfType<MethodologyVersionInfo>()
            .Where(v => v is { Status: TemplateVersionStatus.Published, Engine: MethodologyEngine.Script })
            .ToList();
        if (asked.Count == 0 || current.Count == 0)
        {
            return [];
        }

        var texts = await methodologies.GetScriptsAsync([.. current.Select(v => v.VersionId)], ct).ConfigureAwait(false);
        var fits = new Dictionary<(int ColumnDefId, int MethodologyId, string Output), ColumnFit>();
        foreach (var version in current)
        {
            // A script that calculates a table names it: the others are not compiled.
            if (!texts.TryGetValue(version.VersionId, out var text)
                || !asked.Any(t => text.Text.Contains(t.Table.TableCode, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            // Tables and outputs do not need the libraries: an import that is not resolved is a diagnostic, the script is still built.
            var script = ScriptCompiler.Compile(
                    text.Text,
                    new ScriptCompileOptions(text.NumericMode, IsLibrary: false, IsModuleLevel: version.Level == CalculationLevel.Module))
                .Script;
            var named = script is null ? [] : ScriptOutputColumns.RowTables(script).ToList();
            foreach (var (table, names) in asked.Where(t => ScriptOutputColumns.NamesTable(named, t.Table.TemplateCode, t.Table.TableCode)))
            {
                var withTemplate = ScriptOutputColumns.NamesTable(
                    named.Where(r => r.TemplateCode is not null), table.TemplateCode, table.TableCode);
                foreach (var output in script!.Outputs)
                {
                    foreach (var column in ScriptOutputColumns.Of(table, output.Code, names).Where(c => free.Contains(c.Id)))
                    {
                        var key = (column.Id, version.MethodologyId, output.Code.ToUpperInvariant());
                        fits[key] = new ColumnFit(
                            column.Id, table.TableCode, version, output.Code,
                            withTemplate && (!fits.TryGetValue(key, out var other) || other.WithTemplate));
                    }
                }
            }
        }

        return [.. fits.Values];
    }

    /// <summary>
    /// Codes of tables that other templates have too: a script that names such a table without its template is refused by the publication
    /// of the methodology (<see cref="ScriptEnvironmentChecker"/>), so it does not say which template it means.
    /// </summary>
    private async Task<HashSet<string>> TablesOfOtherTemplatesAsync(
        IReadOnlyList<UnconnectedColumn> columns, ILookup<int, ColumnFit> fits, CancellationToken ct)
    {
        var codes = fits.SelectMany(g => g).Where(f => !f.WithTemplate).Select(f => f.TableCode)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return codes.Count == 0
            ? []
            : (await methodologies.FindLiveTablesByCodesAsync(codes, ct).ConfigureAwait(false))
                .Where(t => t.TemplateId != columns[0].TemplateId)
                .Select(t => t.TableCode)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    private static ColumnConnection Decide(
        UnconnectedColumn column, List<ColumnFit> fits, HashSet<string> shared, List<EarlierColumnBinding> earlier)
    {
        UnconnectedReason? reason = null;
        if (column.HasSwitchedOffBinding)
        {
            reason = UnconnectedReason.SwitchedOff;
        }
        else if (fits.Count != 1)
        {
            reason = fits.Count == 0 ? UnconnectedReason.NoResult : UnconnectedReason.SeveralResults;
        }
        else if (IsChosenByPerson(fits[0], earlier))
        {
            reason = UnconnectedReason.ChangedByPerson;
        }
        else if (!fits[0].WithTemplate && shared.Contains(column.TableCode))
        {
            reason = UnconnectedReason.SeveralTemplates;
        }
        else if (PublishChecks.HasOneValueForYear(column.Layout, column.LayoutKind, column.IsMonthColumn))
        {
            reason = UnconnectedReason.YearColumn;
        }

        return new ColumnConnection(column, fits, reason);
    }

    /// <summary>
    /// The last version in which the column was bound had something else than this automatic binding. A copy of a version leaves out a
    /// binding whose condition it cannot translate: the whole table instead would widen it without a word.
    /// </summary>
    private static bool IsChosenByPerson(ColumnFit fit, List<EarlierColumnBinding> earlier)
    {
        if (earlier.Count == 0)
        {
            return false;
        }

        var last = earlier.Max(b => b.TemplateVersionId);
        return earlier.Any(b => b.TemplateVersionId == last
                                && !(b.IsActive
                                     && b.MethodologyId == fit.Methodology.MethodologyId
                                     && string.Equals(b.OutputCode, fit.OutputCode, StringComparison.OrdinalIgnoreCase)
                                     && BindingPredicate.AreEquivalent(b.MatchJson, ScriptOutputColumns.WholeTable)));
    }

    /// <summary>Methodologies whose first binding to this template would close a cycle of documents.</summary>
    private async Task<HashSet<int>> OnNewCycleAsync(int templateId, List<int> methodologyIds, CancellationToken ct)
    {
        if (dependencyGraph is null || methodologyIds.Count == 0)
        {
            return [];
        }

        var graph = await dependencyGraph.GetAsync(ct).ConfigureAwait(false);
        var edges = graph.Edges.Select(e => (e.From, e.To)).ToHashSet();
        var template = new DependencyNodeRef(DependencyNodeKind.Template, templateId);
        return
        [
            .. methodologyIds.Where(id =>
            {
                var methodology = new DependencyNodeRef(DependencyNodeKind.Methodology, id);
                return !edges.Contains((methodology, template))
                       && DependencyCycleCheck.CycleThrough(edges, methodology) is null
                       && DependencyCycleCheck.CycleThrough(edges.Append((methodology, template)), methodology) is not null;
            }),
        ];
    }

    /// <summary>The choice of <see cref="Methodology.VersionOn"/> without the entity.</summary>
    private static MethodologyVersionInfo? InForce(IEnumerable<MethodologyVersionInfo> versions, DateOnly on)
        => versions
            .Where(v => v.EffectiveFrom <= on)
            .MaxBy(v => new MethodologyVersionKey(v.EffectiveFrom, v.Version, v.VersionId), MethodologyVersionKey.Currency);
}
