// src/Ecr.Application/Templates/TemplateOutputConnector.cs
using Ecr.Application.Calculations;
using Ecr.Application.Calculations.Scripting;
using Ecr.Application.DocumentDependencies;
using Ecr.Application.Ports;
using Ecr.Application.Templates.Dto;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Services;
using Ecr.Domain.ValueObjects;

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
    IRecalcOutbox? outbox = null,
    IBindingMonthStore? bindingMonths = null,
    IUnitCatalog? units = null,
    ICalculationTrigger? recalculation = null)
{
    /// <summary>The commit follows the stored intent sooner than this; the publication of a methodology takes it too.</summary>
    internal static readonly TimeSpan CommitTakes = TimeSpan.FromMinutes(1);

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
        decided = await WithoutSecondUnitsAsync(templateVersionId, decided, ct).ConfigureAwait(false);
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
    /// <remarks>
    /// Inside the transaction of the publication, after the bindings are saved. An approved month keeps its bindings (R4). The months are marked last:
    /// a job that ends without a result does not leave a month that looks calculated, and a calculation that began before does not take the mark away.
    /// ⛔ G08: a month that may not be calculated (its project is archived or its window is over) is neither marked nor queued: nobody there could take
    /// the mark away. What tells it when the project opens again is the journal of the publication
    /// (<see cref="TemplateConnectionPlan.ToJournal"/>, read by <see cref="IUnlockedMonthRecalculation"/>).
    /// </remarks>
    /// <param name="plan">Plan.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The intent that looks after the commit for the calculations going on meanwhile; <c>null</c> - none is stored.</returns>
    public async Task<RecalcIntentRef?> QueueAsync(TemplateConnectionPlan plan, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (outbox is null || plan.Connected.Count == 0)
        {
            return null;
        }

        var years = (await store.ListDocumentYearsAsync(plan.TemplateVersionId, ct).ConfigureAwait(false)).ToHashSet();
        if (years.Count == 0)
        {
            return null;
        }

        var documents = years.Select(y => y.DocumentId).Distinct().ToList();

        // Before the calculated months are listed: a first calculation that ends after that is found as one that went on.
        var asked = clock.UtcNow;
        var methodologiesOfPlan = MethodologiesOf(plan);
        var tables = TablesOf(plan);
        var months = new Dictionary<(long DocumentId, int PeriodKey), int>();
        foreach (var methodologyId in methodologiesOfPlan.Order())
        {
            var own = plan.Versions.Where(v => v.MethodologyId == methodologyId).ToList();
            var calculated = await bindings
                .ListBoundDocumentPeriodsAsync(methodologyId, DateOnly.MinValue, null, documents, ct).ConfigureAwait(false);
            foreach (var month in calculated.Where(m => years.Contains(new DocumentYear(m.DocumentId, m.PeriodKey / 100))
                                                          && PublishedScripts.InForce(own, m.PeriodEnd) is not null))
            {
                months.TryAdd((month.DocumentId, month.PeriodKey), methodologyId);
            }
        }

        IReadOnlyList<CalculatedTableMonth> going = bindingMonths is null
            ? []
            : await GoingInReachAsync(
                bindingMonths, plan.TemplateVersionId, methodologiesOfPlan, plan.Versions, tables, years, asked, clock.UtcNow, ct).ConfigureAwait(false);
        var calculable = await RecalculableAsync([.. months.Keys, .. going.Select(m => (m.DocumentId, m.PeriodKey))], ct).ConfigureAwait(false);
        months = months.Where(m => calculable.Contains(m.Key)).ToDictionary(m => m.Key, m => m.Value);
        going = [.. going.Where(m => calculable.Contains((m.DocumentId, m.PeriodKey)))];
        var withNumbers = months.Keys.ToHashSet();
        foreach (var month in going.Where(m => !m.Approved))
        {
            months.TryAdd((month.DocumentId, month.PeriodKey), methodologiesOfPlan.Min());
        }

        await QueueMonthsAsync(outbox, months, ct).ConfigureAwait(false);
        if (bindingMonths is null)
        {
            return null;
        }

        var calculatedMonths = withNumbers.Count == 0
            ? []
            : (await bindingMonths.ListCalculatedAsync(tables, ct).ConfigureAwait(false)).Where(m => withNumbers.Contains((m.DocumentId, m.PeriodKey)));
        var marked = calculatedMonths.Concat(going).DistinctBy(m => (m.DocumentId, m.PeriodKey)).ToList();
        if (marked.Count > 0)
        {
            await bindingMonths.MarkAsync(tables, marked, ct).ConfigureAwait(false);
        }

        return await outbox
            .AddAsync(
                RecalcIntents.ForTemplateConnected(
                    new RecalcIntents.TemplateConnectedPayload(plan.TemplateVersionId, tables, [.. methodologiesOfPlan.Order()], asked, clock.UtcNow)),
                ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// After the commit: a month that was being calculated during the publication may have been read with the bindings from before, so its new columns can be
    /// empty. <see cref="QueueAsync"/> has marked the calculations it saw; one that began between it and the commit is marked here.
    /// </summary>
    /// <remarks>
    /// The stored intent does it and is repeated until it succeeds (<see cref="TemplateConnectedIntentHandler"/>). Without one (no document has the version, no
    /// outbox) it is done here, once. ⚠ A run that had read the new bindings already is marked too, then the month is calculated once more.
    /// </remarks>
    /// <param name="plan">Plan of the publication.</param>
    /// <param name="intent">What <see cref="QueueAsync"/> has stored.</param>
    /// <param name="since">Before the publication began.</param>
    /// <param name="until">Right after its commit.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task MarkCalculatedMeanwhileAsync(
        TemplateConnectionPlan plan, RecalcIntentRef? intent, DateTime since, DateTime until, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (outbox is not null && intent is { } stored)
        {
            _ = await outbox.DispatchNowAsync(stored, ct).ConfigureAwait(false);
            return;
        }

        if (bindingMonths is null || plan.Connected.Count == 0)
        {
            return;
        }

        var tables = TablesOf(plan);
        var reached = await GoingInReachAsync(
            bindingMonths, plan.TemplateVersionId, MethodologiesOf(plan), plan.Versions, tables, years: null, since, until, ct).ConfigureAwait(false);
        reached = await OnlyRecalculableAsync(reached, ct).ConfigureAwait(false);
        if (reached.Count > 0)
        {
            await bindingMonths.MarkAsync(tables, reached, ct).ConfigureAwait(false);
        }
    }

    /// <summary>The mark of the stored intent, and the recalculation of the marked months. One command when nothing ran, three more otherwise.</summary>
    /// <remarks>
    /// Repeated much later it must not mark a month that was calculated since with the new bindings: only a run counts that began before the commit, which
    /// follows the storing of the intent at once (<see cref="CommitTakes"/>).
    /// </remarks>
    /// <param name="connected">What the publication has connected.</param>
    /// <param name="ct">Cancellation token.</param>
    internal async Task MarkGoingAsync(RecalcIntents.TemplateConnectedPayload connected, CancellationToken ct)
    {
        if (bindingMonths is null)
        {
            return;
        }

        var (now, committed) = (clock.UtcNow, connected.Stored + CommitTakes);
        var reached = await GoingInReachAsync(
                bindingMonths, connected.TemplateVersionId, [.. connected.Methodologies], versions: null, [.. connected.Tables], years: null,
                connected.Since, committed < now ? committed : now, ct)
            .ConfigureAwait(false);
        reached = await OnlyRecalculableAsync(reached, ct).ConfigureAwait(false);
        if (reached.Count > 0)
        {
            await bindingMonths.MarkAsync(connected.Tables, reached, ct).ConfigureAwait(false);
            if (outbox is not null)
            {
                // Those the publication has queued already are queued once more: the calculation that is waiting takes them in.
                var methodologyId = connected.Methodologies.Min();
                await QueueMonthsAsync(
                    outbox, reached.Where(m => !m.Approved).ToDictionary(m => (m.DocumentId, m.PeriodKey), _ => methodologyId), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The months that may be calculated, by the rule of the queue. No months or no trigger (direct constructors in tests) - no command.</summary>
    /// <param name="months">Documents and months.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<HashSet<(long DocumentId, int PeriodKey)>> RecalculableAsync(
        HashSet<(long DocumentId, int PeriodKey)> months, CancellationToken ct)
        => recalculation is null || months.Count == 0
            ? months
            : [.. (await recalculation
                    .FilterRecalculableAsync([.. months.Select(m => new CalculationTarget(m.DocumentId, new PeriodKey(m.PeriodKey)))], ct)
                    .ConfigureAwait(false))
                .Select(t => (t.DocumentId, t.PeriodKey.Value))];

    private async Task<IReadOnlyList<CalculatedTableMonth>> OnlyRecalculableAsync(IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct)
    {
        var calculable = await RecalculableAsync([.. months.Select(m => (m.DocumentId, m.PeriodKey))], ct).ConfigureAwait(false);
        return [.. months.Where(m => calculable.Contains((m.DocumentId, m.PeriodKey)))];
    }

    /// <summary>One part for each document and year; the dispatcher queues it. Nothing - no command.</summary>
    /// <param name="outbox">Outbox.</param>
    /// <param name="months">Months with the methodology the refusal of a submission names.</param>
    /// <param name="ct">Cancellation token.</param>
    private static Task QueueMonthsAsync(IRecalcOutbox outbox, Dictionary<(long DocumentId, int PeriodKey), int> months, CancellationToken ct)
        => outbox.AddDueAsync(
            RecalcIntents.MethodologyDocument,
            [
                .. months
                    .GroupBy(m => (m.Key.DocumentId, Year: m.Key.PeriodKey / 100))
                    .OrderBy(g => g.Key.DocumentId).ThenBy(g => g.Key.Year)
                    .Select(g => RecalcIntents.ForMethodologyDocument(new PublishRecalculationPart(
                        g.Key.DocumentId, g.Key.Year, [.. g.Select(m => m.Key.PeriodKey).Order()], g.Min(m => m.Value)))),
            ],
            ct);

    private static HashSet<int> MethodologiesOf(TemplateConnectionPlan plan)
        => [.. plan.Connected.Select(c => c.Fits[0].Methodology.MethodologyId)];

    private static List<int> TablesOf(TemplateConnectionPlan plan)
        => [.. plan.Connected.Select(c => c.Column.TableDefId).Distinct().Order()];

    /// <summary>The months that were being calculated then and get results of the plan. One command when nothing ran.</summary>
    private async Task<IReadOnlyList<CalculatedTableMonth>> GoingInReachAsync(
        IBindingMonthStore marks, int templateVersionId, HashSet<int> connected, IReadOnlyList<MethodologyVersionInfo>? versions, List<int> tables,
        HashSet<DocumentYear>? years, DateTime since, DateTime until, CancellationToken ct)
    {
        var months = await marks.ListCalculatedDuringAsync(tables, since, until, ct).ConfigureAwait(false);
        if (months.Count == 0)
        {
            return [];
        }

        years ??= [.. await store.ListDocumentYearsAsync(templateVersionId, ct).ConfigureAwait(false)];
        versions ??= await store.ListMethodologyVersionsAsync(ct).ConfigureAwait(false);
        var own = versions.Where(v => connected.Contains(v.MethodologyId)).GroupBy(v => v.MethodologyId).Select(g => g.ToList()).ToList();
        return
        [
            .. months.Where(m => years.Contains(new DocumentYear(m.DocumentId, m.PeriodKey / 100))
                                 && own.Exists(of => PublishedScripts.InForce(of, m.PeriodEnd) is not null)),
        ];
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

        var scripts = await PublishedScripts
            .ReadAsync(versions, [.. asked.Select(t => t.Table.TableCode).Distinct(StringComparer.OrdinalIgnoreCase)], methodologies, clock, ct)
            .ConfigureAwait(false);
        var catalog = units is not null && scripts.Count > 0 && asked.Exists(t => t.Table.Columns.Any(c => c.UnitId is not null))
            ? await units.GetAsync(ct).ConfigureAwait(false)
            : UnitCatalogSnapshot.Empty;
        var fits = new Dictionary<(int ColumnDefId, int MethodologyId, string Output), ColumnFit>();
        foreach (var (version, script) in scripts)
        {
            var named = ScriptOutputColumns.RowTables(script).ToList();
            foreach (var (table, names) in asked.Where(t => ScriptOutputColumns.NamesTable(named, t.Table.TemplateCode, t.Table.TableCode)))
            {
                var withTemplate = ScriptOutputColumns.NamesTable(
                    named.Where(r => r.TemplateCode is not null), table.TemplateCode, table.TableCode);
                foreach (var output in script.Outputs)
                {
                    var outputUnitId = catalog.Units.TryGetValue(output.UnitCode, out var unit) ? unit.Id : (int?)null;
                    foreach (var column in ScriptOutputColumns.Of(table, output.Code, names).Where(c => free.Contains(c.Id)))
                    {
                        var key = (column.Id, version.MethodologyId, output.Code.ToUpperInvariant());
                        fits[key] = new ColumnFit(
                            column.Id, table.TableCode, version, output.Code,
                            withTemplate && (!fits.TryGetValue(key, out var other) || other.WithTemplate))
                        {
                            IsOfOtherUnit = OutputColumnUnits.AreOfOtherDimension(outputUnitId, column.UnitId, catalog),
                            ColumnUnitId = column.UnitId,
                        };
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

    /// <summary>
    /// One number is stored for a row and a result, so columns of a table with different units cannot both take it. New columns that differ from each
    /// other are all left out: which unit is meant is a decision of a person. One command more, only when a column with a unit would be connected.
    /// </summary>
    private async Task<List<ColumnConnection>> WithoutSecondUnitsAsync(
        int templateVersionId, List<ColumnConnection> decided, CancellationToken ct)
    {
        if (!decided.Exists(d => d.Reason is null && d.Fits[0].ColumnUnitId is not null))
        {
            return decided;
        }

        var active = await bindings.ListActiveBindingsAsync(templateVersionId, ct).ConfigureAwait(false);
        var units = active
            .Where(b => b.ColumnUnitId is not null)
            .Select(b => (Key: ResultKey(b.TableDefId, b.MethodologyCode, b.OutputCode), UnitId: b.ColumnUnitId!.Value))
            .Concat(decided
                .Where(d => d.Reason is null && d.Fits[0].ColumnUnitId is not null)
                .Select(d => (Key: ResultKey(d), UnitId: d.Fits[0].ColumnUnitId!.Value)))
            .ToLookup(p => p.Key, p => p.UnitId);
        return
        [
            .. decided.Select(d => d.Reason is null
                                   && units[ResultKey(d)].Any(unitId => OutputColumnUnits.AreTwoUnits(unitId, d.Fits[0].ColumnUnitId))
                ? d with { Reason = UnconnectedReason.SeveralUnits }
                : d),
        ];
    }

    private static (int TableDefId, string Methodology, string Output) ResultKey(ColumnConnection column)
        => ResultKey(column.Column.TableDefId, column.Fits[0].Methodology.Code, column.Fits[0].OutputCode);

    private static (int TableDefId, string Methodology, string Output) ResultKey(int tableDefId, string methodologyCode, string outputCode)
        => (tableDefId, methodologyCode.ToUpperInvariant(), outputCode.ToUpperInvariant());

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
        else if (fits[0].IsOfOtherUnit)
        {
            reason = UnconnectedReason.OtherUnit;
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
    /// binding whose condition it cannot translate: the whole table instead would widen it without a word. A binding to another
    /// result does not count when the template gives the column another name since then: that choice is the later one.
    /// </summary>
    private static bool IsChosenByPerson(ColumnFit fit, List<EarlierColumnBinding> earlier)
    {
        if (earlier.Count == 0)
        {
            return false;
        }

        var last = earlier.Max(b => b.TemplateVersionId);
        return earlier.Any(b => b.TemplateVersionId == last
                                && !(string.Equals(b.OutputCode, fit.OutputCode, StringComparison.OrdinalIgnoreCase)
                                    ? b.IsActive
                                      && b.MethodologyId == fit.Methodology.MethodologyId
                                      && BindingPredicate.AreEquivalent(b.MatchJson, ScriptOutputColumns.WholeTable)
                                    : b.IsRenamed));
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
}
