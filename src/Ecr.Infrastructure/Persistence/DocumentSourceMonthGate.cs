// src/Ecr.Infrastructure/Persistence/DocumentSourceMonthGate.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.DocumentDependencies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// B80 (N2b, R3.1 A3): реалізація <see cref="ISourceMonthApprovalGate"/> — шаблон документа є споживачем зв'язки в
/// стані <see cref="DocumentSourceState.ApprovedOnly"/>, читання з документа діє, документ-джерело року є, а місяць
/// джерела не затверджено (оригінал аркуша) — тоді місяць названо.
/// </summary>
/// <remarks>
/// <para>
/// Перший запит — зв'язки споживача, і лише в стані <c>ApprovedOnly</c>: за <c>Any</c> і без зв'язки це єдиний запит
/// (порожній результат). Далі — ті самі правила, що в завантажувачі: таблиці й обраний документ
/// (<see cref="DocumentSourceStore"/>, найбільший id за рік, без проєкту золотих тестів), затверджені місяці
/// (<see cref="DocumentSourceGate.ApprovedMonthsAsync"/>, лише оригінал аркуша, період-власник місяця).
/// </para>
/// <para>
/// Місяці споживача — місяці, якими володіє період аркуша за періодичністю ЙОГО проєкту
/// (<see cref="DocumentSourceGate.OwnedMonths"/>): місячний — один <c>yyyyMM</c>; річний якір — усі 12, тобто
/// затвердження цілого року вимагає затвердження кожного місяця джерела.
/// </para>
/// <para>
/// ⚠ Місяць джерела вважається затвердженим, якщо затверджено аркуш БУДЬ-ЯКОЇ таблиці зв'язки обраного документа (як у
/// фактах здоров'я, <c>SystemHealthStore</c>); у HSE400 усі потоки на одному аркуші.
/// </para>
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="graph">Граф залежностей документів: споживачі зв'язки (B179 L6; ручний перелік не читається).</param>
/// <param name="emptyMonths">✎ land-gas-silent-zero: місяці джерела без складу; <c>null</c> (тести воріт) — не читаються.</param>
/// <param name="mentions">b25: кеш формул версій із <c>DOCVALUE</c>; <c>null</c> — без кешу.</param>
/// <param name="pending">Whether a recalculation of the month is queued; <c>null</c> (tests) - not asked.</param>
/// <param name="periods">Periods and the project window: which months may still be recalculated; <c>null</c> (tests) - all.</param>
public sealed class DocumentSourceMonthGate(
    EcrDbContext db, IDependencyGraphProvider graph, SourceEmptyMonths? emptyMonths = null,
    FormulaMentionCache? mentions = null, ISourceCascadePendingGate? pending = null,
    IPeriodStore? periods = null)
    : ISourceMonthApprovalGate, ISourceIssueReader
{
    /// <inheritdoc />
    public Task<Ecr.Application.Documents.Issues.CheckSourceNote?> CheckNoteAsync(long documentId, int periodKey, CancellationToken ct)
        => new DocumentSourceNotes(db, graph, mentions).OfCheckAsync(documentId, periodKey, () => NotedAsync(documentId, periodKey, ct), ct);

    /// <summary>
    /// The kinds that no finding of a check has: they block nothing. A draft month calculated from older source data refuses the
    /// submission, so the check has it; only in a month closed for good it is noted here, and only such a month is asked about it.
    /// </summary>
    private async Task<IReadOnlyCollection<(string Kind, long SourceDocumentId, int MonthNumber)>> NotedAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        List<(string, long, int)> noted =
        [
            .. (await ListEmptyMonthsAsync(documentId, [periodKey], ct).ConfigureAwait(false)).Select(m => (m.Kind, m.SourceDocumentId, m.MonthNumber)),
        ];
        if ((await ClosedMonths.OfAsync(periods, documentId, [periodKey], ct).ConfigureAwait(false)).Count > 0)
        {
            noted.AddRange((await ListOutdatedMonthsAsync(documentId, [periodKey], ct).ConfigureAwait(false))
                .Where(r => r.Kind == ISourceIssueReader.SourceChangedInClosedMonth)
                .Select(r => (r.Kind, r.SourceDocumentId, r.MonthNumber)));
        }

        return noted;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceEmptyMonthRow>> ListEmptyMonthsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => emptyMonths is null ? [] : await emptyMonths.ListAsync(documentId, periodKeys, ct).ConfigureAwait(false);

    /// <summary>Ворота з місяцями джерела без складу.</summary>
    /// <param name="sp">Провайдер.</param>
    public static DocumentSourceMonthGate Create(IServiceProvider sp)
    {
        ArgumentNullException.ThrowIfNull(sp);
        var db = sp.GetRequiredService<EcrDbContext>();
        var graph = sp.GetRequiredService<IDependencyGraphProvider>();
        var mentions = sp.GetService<FormulaMentionCache>();
        return new DocumentSourceMonthGate(
            db,
            graph,
            SourceEmptyMonths.Create(sp),
            mentions,
            sp.GetService<ISourceCascadePendingGate>(),
            sp.GetService<IPeriodStore>());
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SourceIssueRow>> ListOutdatedMonthsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var rows = (await new DocumentSourceIssues(db, graph).ListAsync(documentId, periodKeys, ct, drafts: true).ConfigureAwait(false))
            .ConvertAll(f => f.Row);
        if (rows.Count == 0)
        {
            return rows;
        }

        var closed = await ClosedMonths.OfAsync(periods, documentId, [.. rows.Select(r => r.PeriodKey).Distinct()], ct).ConfigureAwait(false);
        rows = rows.ConvertAll(r => closed.Contains(r.PeriodKey) ? r with { Kind = ISourceIssueReader.SourceChangedInClosedMonth } : r);

        // Without any live job nothing can be pending: one query instead of one per month.
        if (pending is null
            || !await db.JobProgresses.AsNoTracking().AnyAsync(j => j.State == "Queued" || j.State == "Running", ct).ConfigureAwait(false))
        {
            return rows;
        }

        foreach (var periodKey in rows.Select(r => r.PeriodKey).Distinct().ToList())
        {
            if (await pending.IsPendingAsync(documentId, periodKey, ct).ConfigureAwait(false))
            {
                rows.RemoveAll(r => r.PeriodKey == periodKey);
            }
        }

        return rows;
    }

    /// <inheritdoc />
    public async Task<UnapprovedSourceMonth?> FindUnapprovedSourceMonthAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        // ✎ hse400-direct-ref P1 (AC-4, P-1130-HSE400-NOSRC): DOCVALUE без документа-джерела в проєкті — блок подання за
        // будь-якого стану зв'язки (зв'язка для DOCVALUE не потрібна).
        // Власники періоду — тим самим читанням.
        // The methodology texts come from the cache of their revision: a year of checks asks this gate per month, and each read of the
        // texts goes through all bindings of the template. The revision is read here, not taken from the graph: the graph keeps its own
        // for a few seconds, and a methodology published meanwhile must be seen at once. In a transaction the cache is not used.
        var revision = db.Database.CurrentTransaction is null && System.Transactions.Transaction.Current is null
            ? await new MethodologyRegistryEdges(db).RevisionAsync(ct).ConfigureAwait(false)
            : null;
        var (missing, owners) = await DirectSourceProjectCheck.FirstMissingWithOwnersAsync(
            db, documentId, periodKey, ct, mentions, revision).ConfigureAwait(false);
        if (missing is not null)
        {
            return missing;
        }

        var bindings = (await ConsumerBindingsByPeriodAsync(db, graph, documentId, [periodKey], ct, owners: owners).ConfigureAwait(false))
            .GetValueOrDefault(periodKey) ?? [];

        var year = periodKey / 100;
        var store = new DocumentSourceStore(db, graph);
        foreach (var binding in bindings)
        {
            // ✎ hse400-direct-ref P2: ключ — шаблон-джерело; лише пряме посилання — документ ПРОЄКТУ споживача.
            var tableIds = await SourceLinks.TableIdsAsync(db, binding.Link.SourceTemplateId, ct).ConfigureAwait(false);
            var chosen = await store.ChosenSourceDocumentAsync(tableIds, year, ct, binding.SourceProjectId).ConfigureAwait(false);

            // A5: документа-джерела за рік немає — рядки довідника, як доти; перешкоди немає.
            if (chosen is null)
            {
                continue;
            }

            var approved = (await DocumentSourceGate
                    .ApprovedMonthsAsync(db, [chosen.DocumentId], tableIds, ct).ConfigureAwait(false))
                .Where(a => a.Year == year)
                .Select(a => a.Month)
                .ToHashSet();

            foreach (var month in DocumentSourceGate.OwnedMonths(binding.PeriodKind, periodKey % 100))
            {
                if (approved.Contains(month))
                {
                    continue;
                }

                var source = await (
                        from d in db.Documents.AsNoTracking()
                        where d.Id == chosen.DocumentId
                        join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                        select new { ProjectCode = p.Code, d.BusinessKey, p.PeriodKind })
                    .FirstAsync(ct).ConfigureAwait(false);

                // The person approves a period of the source, not a month of it.
                return new UnapprovedSourceMonth(
                    chosen.DocumentId, DocumentSourceIssues.OwnerPeriod(source.PeriodKind, year, month), source.ProjectCode, source.BusinessKey,
                    SourcePeriodKind: source.PeriodKind);
            }
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ B80 N4: спільне тіло з консистентністю — <see cref="DocumentSourceIssues"/> (ті самі зв'язки споживача, обраний
    /// документ і затверджені місяці, що в <see cref="FindUnapprovedSourceMonthAsync"/>).
    /// </remarks>
    public async Task<IReadOnlyList<SourceIssueRow>> ListSourceIssuesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        // ✎ hse400-direct-ref P1 (AC-4): «у проєкті немає HSE400» — причина «немає даних» у панелі проблем. Власники періодів —
        // тим самим запитом (стеля звернень submission-target).
        var revision = (await graph.GetAsync(ct).ConfigureAwait(false)).Revision;
        var (found, owners) = await DirectSourceProjectCheck.ReadAsync(db, documentId, periodKeys, ct, mentions, revision).ConfigureAwait(false);
        return
        [
            .. DirectSourceProjectCheck.Rows(found, owners, periodKeys),
            .. await WithSheetNamesAsync(
                await new DocumentSourceIssues(db, graph).ListAsync(documentId, periodKeys, ct, owners).ConfigureAwait(false), documentId, ct).ConfigureAwait(false),
        ];
    }

    /// <summary>
    /// The rows with the names of the approved sheets they are about: one command, and only when a row is about sheets. The document list
    /// shows no names and does not come here.
    /// </summary>
    private async Task<IEnumerable<SourceIssueRow>> WithSheetNamesAsync(
        List<SourceIssueFinding> findings, long documentId, CancellationToken ct)
    {
        // From each source: together they may concern the whole month, and then the joined row has no sheets.
        var ids = findings.SelectMany(f => f.PerSource ?? [f]).SelectMany(f => f.Sheets ?? []).Select(s => s.SheetDefId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return findings.Select(f => f.Row);
        }

        var names = await db.SheetDefs.AsNoTracking()
            .Where(s => ids.Contains(s.Id))
            .OrderBy(s => s.Ordinal).ThenBy(s => s.Id)
            .Select(s => new
            {
                s.Id,
                s.NameL10n,
                // By code: a month on an older version has another id of the sheet than the document keeps for its copies.
                Group = db.DocumentSheets
                    .Where(d => d.DocumentId == documentId && db.SheetDefs.Any(o => o.Id == d.SheetDefId && o.Code == s.Code))
                    .Select(d => new { d.Id, d.CopyOfId, d.CopyOrdinal, d.NameOverrideL10n })
                    .ToList(),
            })
            .ToListAsync(ct).ConfigureAwait(false);
        return findings.Select(f => f.PerSource is { } sources ? SourceIssueRow.Join([.. sources.Select(Named)]) : Named(f));

        SourceIssueRow Named(SourceIssueFinding finding)
            => finding.Sheets is { } own
                ? finding.Row with
                {
                    ApprovedSheets =
                    [
                        .. names.SelectMany(n => own.Where(s => s.SheetDefId == n.Id).Select(s => new SourceIssueSheet(
                            n.Id,
                            SheetCopyNaming.Display(
                                SheetCopyNaming.Effective(n.NameL10n, n.Group.Find(d => d.CopyOfId is null)?.NameOverrideL10n),
                                n.Group.Find(d => d.Id == s.CopyId)?.CopyOrdinal ?? DocumentSheet.OriginalOrdinal,
                                n.Group.Exists(d => d.CopyOfId is not null)),
                            s.CopyId))),
                    ],
                }
                : finding.Row;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ F5-R (D-570): один екземпляр <see cref="DocumentSourceIssues"/> на всю сторінку — обраний документ-джерело року
    /// й таблиці зв'язки кешуються між документами; граф без жодного ребра «джерело → споживач» — жодного запиту.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<SourceChangedPeriod>>> ListSourceChangedPeriodsAsync(
        IReadOnlyDictionary<long, IReadOnlyList<int>> approved, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approved);
        var result = new Dictionary<long, IReadOnlyList<SourceChangedPeriod>>();
        if (approved.All(a => a.Value.Count == 0)
            || (await graph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies.Count == 0)
        {
            return result;
        }

        var issues = new DocumentSourceIssues(db, graph);
        foreach (var documentId in await issues.PrepareAsync(approved, ct).ConfigureAwait(false))
        {
            var changed = (await issues.ListAsync(documentId, approved[documentId], ct).ConfigureAwait(false))
                .Where(f => f.Row.Kind == ISourceIssueReader.SourceChangedAfterApproval)
                .GroupBy(f => f.Row.PeriodKey)
                .OrderBy(p => p.Key)
                .Select(p => new SourceChangedPeriod(p.Key, DocumentSourceIssues.SheetsOf(p)?.Select(s => s.SheetDefId).Distinct().ToList()))
                .ToList();
            if (changed.Count > 0)
            {
                result[documentId] = changed;
            }
        }

        return result;
    }

    /// <summary>
    /// Зв'язки в стані <c>ApprovedOnly</c> (склад HSE400), споживачем яких є шаблон документа за період: власний шаблон
    /// документа (B74) або шаблон версії ПЕРІОДУ проєкту (шкала, <c>EcrDbContext.VersionOf</c> — сторож B74).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="graph">Граф залежностей документів (споживачі зв'язки).</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>За зростанням id зв'язки; з періодичністю проєкту споживача.</returns>
    internal static async Task<List<ConsumerBinding>> ConsumerBindingsAsync(
        EcrDbContext db, IDependencyGraphProvider graph, long documentId, int periodKey, CancellationToken ct)
        => (await ConsumerBindingsByPeriodAsync(db, graph, documentId, [periodKey], ct).ConfigureAwait(false))
            .GetValueOrDefault(periodKey) ?? [];

    /// <summary>
    /// ✎ B80 N5 (F13): <see cref="ConsumerBindingsAsync"/> для ВСІХ періодів одним проходом — запит шаблонів документа за
    /// кожен період (одне приєднання до списку періодів) і один запит зв'язок, а не пара запитів на період. Кількість
    /// звернень до БД від кількості періодів не залежить (граф — з кешу).
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="graph">Граф залежностей документів (споживачі зв'язки).</param>
    /// <param name="documentId">Документ-споживач.</param>
    /// <param name="periodKeys">Періоди.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Період → зв'язки за зростанням id; періоду без зв'язок у словнику немає.</returns>
    /// <param name="includeAny">
    /// ✎ F5-R (D-570): і зв'язки в стані <c>Any</c> (проблема «джерело змінено після затвердження»); ворота подання їх не
    /// беруть — за <c>Any</c> подання не залежить від затвердження джерела.
    /// </param>
    /// <param name="owners">Уже прочитані власники періодів (<see cref="DirectSourceProjectCheck.ReadAsync"/>); <c>null</c> — читати.</param>
    internal static async Task<Dictionary<int, List<ConsumerBinding>>> ConsumerBindingsByPeriodAsync(
        EcrDbContext db, IDependencyGraphProvider graph, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct,
        bool includeAny = false, IReadOnlyCollection<OwnTemplate>? owners = null)
    {
        var keys = periodKeys.Distinct().ToList();
        if (keys.Count == 0)
        {
            return [];
        }

        // ✎ B179 L6: споживач зв'язки — шаблон, якого граф залежностей називає споживачем (а не ручний перелік).
        var own = await OwnTemplatesAsync(db, documentId, keys, owners, ct).ConfigureAwait(false);
        if (own.Count == 0)
        {
            return [];
        }

        var sources = await LinksByTemplateAsync(db, graph, [.. own.Select(o => o.TemplateId).Distinct()], includeAny, ct).ConfigureAwait(false);
        return Bindings(own, sources);
    }

    /// <summary>
    /// <see cref="ConsumerBindingsByPeriodAsync"/> with links in any state for many documents, in the same two queries as for one. A document
    /// with a period that its project does not have is left out: such a period is looked up alone.
    /// </summary>
    /// <param name="db">Context.</param>
    /// <param name="graph">Graph of the dependencies.</param>
    /// <param name="months">Document - its periods.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<Dictionary<long, Dictionary<int, List<ConsumerBinding>>>> ConsumerBindingsOfDocumentsAsync(
        EcrDbContext db, IDependencyGraphProvider graph, IReadOnlyDictionary<long, IReadOnlyList<int>> months, CancellationToken ct)
    {
        if (months.Count == 0)
        {
            return [];
        }

        var documentIds = months.Keys.ToList();
        var keys = months.Values.SelectMany(p => p).Distinct().ToList();
        var found = await (
                from d in db.Documents.AsNoTracking()
                where documentIds.Contains(d.Id)
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                join per in db.Periods.AsNoTracking() on d.ProjectId equals per.ProjectId
                where keys.Contains(per.PeriodKeyValue)
                from pv in db.TemplateVersions.AsNoTracking()
                where pv.Id == (d.TemplateId == null ? EcrDbContext.VersionOf(d.ProjectId, per.PeriodKeyValue) : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, per.PeriodKeyValue))
                select new { d.Id, PeriodKey = per.PeriodKeyValue, TemplateId = d.TemplateId ?? pv.TemplateId, p.PeriodKind, d.ProjectId })
            .ToListAsync(ct).ConfigureAwait(false);
        var sources = await LinksByTemplateAsync(db, graph, [.. found.Select(r => r.TemplateId).Distinct()], includeAny: true, ct).ConfigureAwait(false);

        var result = new Dictionary<long, Dictionary<int, List<ConsumerBinding>>>();
        foreach (var (documentId, periods) in months)
        {
            var own = found.Where(r => r.Id == documentId && periods.Contains(r.PeriodKey))
                .Select(r => new OwnTemplate(r.PeriodKey, r.TemplateId, r.PeriodKind, r.ProjectId))
                .ToList();
            if (periods.All(p => own.Exists(o => o.PeriodKey == p)))
            {
                result[documentId] = Bindings(own, sources);
            }
        }

        return result;
    }

    private static Dictionary<int, List<ConsumerBinding>> Bindings(List<OwnTemplate> own, Dictionary<int, List<SourceLink>> sources)
    {
        var result = new Dictionary<int, List<ConsumerBinding>>();
        foreach (var o in own)
        {
            if (sources.TryGetValue(o.TemplateId, out var links))
            {
                result[o.PeriodKey] = [.. links.Select(l => new ConsumerBinding(l, o.PeriodKind, o.ProjectId))];
            }
        }

        return result;
    }

    /// <summary>The sources each of the consumer templates reads; a template without one is not in the answer.</summary>
    private static async Task<Dictionary<int, List<SourceLink>>> LinksByTemplateAsync(
        EcrDbContext db, IDependencyGraphProvider graph, List<int> templateIds, bool includeAny, CancellationToken ct)
    {
        // ✎ hse400-direct-ref P2 (DESIGN §3): ребра зв'язок B80 (до P4) і прямого посилання DOCVALUE — поряд.
        var snapshot = await graph.GetAsync(ct).ConfigureAwait(false);
        var templateSources = snapshot.TemplateDependencies
            .GroupBy(d => d.ConsumerTemplateId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var dependencies = templateIds
            .SelectMany(t => templateSources.GetValueOrDefault(t) ?? [])
            .ToList();
        if (dependencies.Count == 0)
        {
            return [];
        }

        var wanted = dependencies.Select(d => d.EdgeKey).ToHashSet();
        // ⚡ b32: джерела з кешу за ревізією графа й відбитком шаблонів (читальний шлях: панель проблем, ворота подання).
        var links = (await SourceLinks
                .LoadCachedAsync(db, snapshot.Revision, ct, [.. dependencies.Where(d => d.Direct).Select(d => d.SourceTemplateId).Distinct()])
                .ConfigureAwait(false))
            .Where(l => wanted.Contains(l.EdgeKey) && (includeAny || l.State == DocumentSourceState.ApprovedOnly))
            .ToList();

        var result = new Dictionary<int, List<SourceLink>>();
        foreach (var templateId in templateIds)
        {
            var edges = templateSources.GetValueOrDefault(templateId) ?? [];
            var found = links.Where(l => edges.Exists(e => e.EdgeKey == l.EdgeKey)).ToList();
            if (found.Count > 0)
            {
                result[templateId] = found;
            }
        }

        return result;
    }


    /// <summary>
    /// Шаблон документа й періодичність проєкту за кожен період. Періоди проєкту, що існують у <c>doc.Period</c>, —
    /// ОДНИМ запитом (приєднання до <c>doc.Period</c> із <c>Contains</c> по ключах; шкала версій <c>VersionOf</c> /
    /// <c>TemplateVersionOf</c> залежить від періоду). Ключ, якого в <c>doc.Period</c> немає (рядок не заведено), —
    /// окремий запит на такий ключ, як було доти: поведінка не змінюється, а кількість звернень росте лише з кількістю
    /// ЗАВЕДЕНИХ-НЕ-ІСНУЮЧИХ ключів (у продукті періоди документа завжди є в <c>doc.Period</c>).
    /// </summary>
    private static async Task<List<OwnTemplate>> OwnTemplatesAsync(
        EcrDbContext db, long documentId, List<int> keys, IReadOnlyCollection<OwnTemplate>? owners, CancellationToken ct)
    {
        var result = owners?.Where(o => keys.Contains(o.PeriodKey)).ToList() ?? [];
        if (owners is null)
        {
            var found = await (
                    from d in db.Documents.AsNoTracking()
                    where d.Id == documentId
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    join per in db.Periods.AsNoTracking() on d.ProjectId equals per.ProjectId
                    where keys.Contains(per.PeriodKeyValue)
                    from pv in db.TemplateVersions.AsNoTracking()
                    where pv.Id == (d.TemplateId == null ? EcrDbContext.VersionOf(d.ProjectId, per.PeriodKeyValue) : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, per.PeriodKeyValue))
                    select new { PeriodKey = per.PeriodKeyValue, TemplateId = d.TemplateId ?? pv.TemplateId, p.PeriodKind, d.ProjectId })
                .ToListAsync(ct).ConfigureAwait(false);

            result = [.. found.Select(r => new OwnTemplate(r.PeriodKey, r.TemplateId, r.PeriodKind, r.ProjectId))];
        }

        foreach (var key in keys.Except(result.Select(r => r.PeriodKey)))
        {
            var periodKey = key;
            var single = await (
                    from d in db.Documents.AsNoTracking()
                    where d.Id == documentId
                    join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                    from pv in db.TemplateVersions.AsNoTracking()
                    where pv.Id == (d.TemplateId == null ? EcrDbContext.VersionOf(d.ProjectId, periodKey) : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey))
                    select new { TemplateId = d.TemplateId ?? pv.TemplateId, p.PeriodKind, d.ProjectId })
                .FirstOrDefaultAsync(ct).ConfigureAwait(false);
            if (single is not null)
            {
                result.Add(new OwnTemplate(periodKey, single.TemplateId, single.PeriodKind, single.ProjectId));
            }
        }

        return result;
    }

}

/// <summary>Шаблон документа, проєкт і його періодичність за період.</summary>
internal sealed record OwnTemplate(int PeriodKey, int TemplateId, PeriodKind PeriodKind, int ProjectId);

/// <summary>
/// Джерело документа-споживача (<c>ApprovedOnly</c>; ✎ F5-R — і <c>Any</c>, коли запитано). ✎ hse400-direct-ref P2: ключ —
/// шаблон-джерело (<see cref="SourceLink"/>: зв'язка B80 до P4 чи пряме посилання).
/// </summary>
/// <param name="Link">Джерело з налаштуваннями.</param>
/// <param name="PeriodKind">Періодичність проєкту СПОЖИВАЧА (які місяці володіє його період).</param>
/// <param name="SourceProjectId">
/// Проєкт, у якому обирається документ-джерело: споживач читає лише напряму — його проєкт (P-1130-HSE400-PROJ); <c>null</c> —
/// зв'язка (обраний документ року в усіх проєктах).
/// </param>
internal sealed record ConsumerBinding(SourceLink Link, PeriodKind PeriodKind, int? SourceProjectId = null)
{
    /// <summary>Ключ ребра джерела.</summary>
    public int Id => Link.EdgeKey;

    /// <summary>Стан-ворота джерела.</summary>
    public DocumentSourceState State => Link.State;
}


