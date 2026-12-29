// src/Ecr.Infrastructure/Persistence/RegistryImpactStore.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IRegistryImpactStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <param name="db">The context.</param>
/// <param name="periods">The project windows; without it (direct construction) a closed month is not offered.</param>
/// <param name="clock">Now, for a month reopened for one document.</param>
public sealed class RegistryImpactStore(
    EcrDbContext db, IPeriodStore? periods = null, Ecr.Domain.Abstractions.IClock? clock = null) : IRegistryImpactStore
{
    /// <summary>
    /// The seek on the month and the document is forced: left to itself the server read the table instances of every document of the month
    /// and dropped the foreign ones after that (30,000 pages for one document beside 5,000 others).
    /// </summary>
    private const string TableInstancesOfADocument =
        "SELECT * FROM doc.TableInstance WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))";

    /// <summary>
    /// The seek by the id is forced: a document comes from the table that reads the registry. Left to itself the server could make the months of every
    /// document first and keep them aside to look one up (49,000 pages for one document beside 2,000 others, or 138,000 when it took them for few).
    /// </summary>
    private const string DocumentsById = "SELECT * FROM doc.Document WITH (FORCESEEK (PK_Document (Id)))";

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Зв'язок «документ → довідник» виводиться, а не зберігається: актуальний прогін
    /// (<c>Status = Current</c>) дав результат за версією методології, а ребра версії
    /// (<c>cfg.RegistryUse</c>, <c>SourceKind = 1</c>) кажуть, що ця версія читає довідник.
    /// A formula of the TEMPLATE (<c>SourceKind = 0</c>) leaves no result there: its documents are found by their tables
    /// (<see cref="FormulaReadersAsync"/>), and such a month is affected until a run of the document that began after the change is current.
    /// <para>
    /// The list offers only what a recalculation would do: open months, and closed ones while the project window is open
    /// (<see cref="IPeriodStore.ListProjectsInRecalculationWindowAsync"/>) or while the month is reopened for the document.
    /// </para>
    /// <para>
    /// ⛔ Зачеплений — лише прогін, що ПОЧАВСЯ до правки довідника (<c>DataChangedAt &gt; StartedAt</c>),
    /// тим самим правилом, що й банер свіжості (<c>MethodologyStore.GetCalculationFreshnessAsync</c>).
    /// Доти перелік показував кожен документ, що колись читав довідник, і перерахований документ
    /// лишався в ньому назавжди. Довідник без жодної правки (<c>DataChangedAt = null</c>) не зачепив нічого.
    /// </para>
    /// <para>
    /// ⛔ N2-03: «почався» міряється від <c>COALESCE(InputsAsOfUtc, StartedAt)</c> — прогін, що переніс результати
    /// старішого прогону, лишає їх на довіднику того прогону. Інакше банер свідчив би «застаріло», а документа
    /// в переліку для перерахунку не було б.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<RegistryImpactRow>> ListImpactedAsync(
        int registryDefId, IReadOnlyCollection<int>? projectIds, int take, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(take);
        int? limit = take == int.MaxValue ? null : Math.Min(take, IRegistryImpactStore.MaxRows);

        if (projectIds is { Count: 0 })
        {
            return [];
        }

        var inWindow = await InWindowAsync(ct).ConfigureAwait(false) ?? [];
        var offered = await OfferedAsync(registryDefId, documents => Visible(documents, projectIds), inWindow, ct).ConfigureAwait(false);
        return [.. limit is { } top ? offered.Take(top) : offered];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RegistryImpactRow>> ListOfferedForDocumentsAsync(
        int registryDefId, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var inWindow = await InWindowAsync(ct).ConfigureAwait(false) ?? [];
        var rows = new List<RegistryImpactRow>();
        foreach (var ids in documentIds.Distinct().Order().Chunk(IdPortions.Size))
        {
            rows.AddRange(await OfferedAsync(
                    registryDefId, documents => documents.Where(d => ids.Contains(d.Id)), inWindow, ct, named: true)
                .ConfigureAwait(false));
        }

        return rows;
    }

    /// <summary>The affected months that a recalculation would cover, of the given documents.</summary>
    private async Task<IEnumerable<RegistryImpactRow>> OfferedAsync(
        int registryDefId, Func<IQueryable<Document>, IQueryable<Document>> among, IReadOnlyList<int> inWindow, CancellationToken ct,
        bool named = false)
    {
        var rows = await QueryAsync(registryDefId, among, ct, inWindow: inWindow, named: named).ConfigureAwait(false);

        // The months with every sheet approved go BEFORE the limit: nobody recalculates them, and closed months are mostly approved, so
        // they would fill the list. The rows are read without a limit for that; sorting them costs the same with and without it.
        var approved = await FullyApprovedMonths
            .FindAsync(db, [.. rows.Select(r => (r.DocumentId, r.PeriodKey)).Distinct()], ct)
            .ConfigureAwait(false);
        return rows.Where(r => !approved.Contains((r.DocumentId, r.PeriodKey)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ D2-04: той самий запит (<see cref="QueryAsync"/>), що й перелік, лише звужений до
    /// названих документів у SQL і без <c>TOP</c>: вибраний документ не випадає через те, що перша
    /// тисяча рядків довідника належить іншим документам.
    /// <para>
    /// fx-cascade-skips-closed-months: periods of every state; whether a month may be recalculated is decided by
    /// <c>CalculationTrigger.WritableAsync</c>, as for the consumers of a source.
    /// </para>
    /// </remarks>
    public async Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForDocumentsAsync(
        int registryDefId, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        // In portions: thousands of documents in one list go to the server as JSON, and the read may not end in time. The ids
        // are sorted, so the rows stay ordered by document across the portions.
        var rows = new List<RegistryImpactRow>();
        foreach (var ids in documentIds.Distinct().Order().Chunk(IdPortions.Size))
        {
            rows.AddRange(await QueryAsync(
                    registryDefId, documents => documents.Where(d => ids.Contains(d.Id)), ct, anyState: true, named: true)
                .ConfigureAwait(false));
        }

        return rows;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий запит (<see cref="QueryAsync"/>), лише без умови «прогін до <c>DataChangedAt</c>» і в межах року.
    /// Open months only: its caller is a change of a gas composition, and that is refused for dates of a closed month
    /// (<c>GasCompositionRules.RequireUnlocked</c>), so no closed month can be out of date because of it.
    /// </remarks>
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForYearAsync(int registryDefId, int year, CancellationToken ct)
        => QueryAsync(registryDefId, documents => documents, ct, (year * 100, (year * 100) + 99));

    /// <inheritdoc />
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForYearAsync(
        int registryDefId, int year, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        return QueryAsync(
            registryDefId, documents => documents.Where(d => ids.Contains(d.Id)), ct, (year * 100, (year * 100) + 99), named: true);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ Шаблон документа за період — <c>d.TemplateId</c>, інакше шаблон версії проєкту за період (B74:
    /// <c>VersionOf</c>/<c>TemplateVersionOf</c>, не <c>Project.TemplateVersionId</c>). «Документ × період є» — екземпляр
    /// таблиці оригіналу аркуша (<c>SheetCopyId = null</c>) у цьому періоді.
    /// <para>
    /// ✎ B179 L2: шаблони дає граф залежностей (а не ручний <c>cfg.DocumentSourceBindingConsumer</c>), і стан-ворота тут
    /// не перевіряється — його перевірив той, хто поставив задачу (хук завершення за <c>Any</c>, тригер затвердження за
    /// <c>ApprovedOnly</c>).
    /// </para>
    /// </remarks>
    public Task<IReadOnlyList<RegistryImpactRow>> ListTemplateConsumersAsync(
        IReadOnlyCollection<int> templateIds, int firstPeriod, int lastPeriod, int? month, CancellationToken ct)
        => ListTemplateConsumersRoutedAsync(templateIds, firstPeriod, lastPeriod, month, routedMonth: null, routedVersions: null, ct);

    /// <inheritdoc />
    /// <remarks>
    /// fx-cascade-skips-closed-months: closed months are not left out, except those after the end of the project window. Whether a month may be recalculated (project window, closed months,
    /// a month reopened for one document, approval) is one rule, applied by <c>CalculationTrigger.WritableAsync</c>; another
    /// rule here (open months only) kept closed months with old numbers after a change in their source.
    /// </remarks>
    public async Task<IReadOnlyList<RegistryImpactRow>> ListTemplateConsumersRoutedAsync(
        IReadOnlyCollection<int> templateIds, int firstPeriod, int lastPeriod, int? month, int? routedMonth,
        IReadOnlySet<int>? routedVersions, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templateIds);
        if (templateIds.Count == 0)
        {
            return [];
        }

        var consumers = templateIds.Distinct().ToList();

        // Review L1 of #1516: an edge over all periods would ask the trigger about every year whose window has ended, four reads each,
        // only to be refused. They are left out by the same rule; the decision stays with the trigger.
        var inWindow = await InWindowAsync(ct).ConfigureAwait(false);
        var everyClosed = inWindow is null;
        var windowed = inWindow ?? [];
        var knowsNow = clock is not null;
        var now = clock?.UtcNow ?? default;
        // The version function once per project, template and month: in a query over the table instances it was called for each of them,
        // with closed months counted for a whole year of tables.
        // perf-source-impact-consumer-versions: the template is checked before the version is asked. A version found for a template is one of
        // that template (composite foreign keys). Checked on the version found, the function ran again for every version the reading
        // template has. A document without a template follows the main one of its project: its versions are checked by their keys below.
        var found = await (
                from pair in db.Documents.AsNoTracking().Select(d => new { d.ProjectId, d.TemplateId }).Distinct()
                join project in db.Projects.AsNoTracking() on pair.ProjectId equals project.Id
                join period in db.Periods.AsNoTracking() on pair.ProjectId equals period.ProjectId
                where period.PeriodKeyValue >= firstPeriod && period.PeriodKeyValue <= lastPeriod
                      && (period.State != PeriodState.Closed || everyClosed || windowed.Contains(pair.ProjectId)
                          || (knowsNow && db.DocumentPeriodReopens.Any(x => x.PeriodKeyValue == period.PeriodKeyValue && x.ClosedAt == null
                                                                            && x.OpenUntil > now
                                                                            && db.Documents.Any(o => o.Id == x.DocumentId && o.ProjectId == pair.ProjectId))))
                where pair.TemplateId == null || consumers.Contains(pair.TemplateId.Value)
                select new
                {
                    pair.ProjectId, pair.TemplateId, PeriodKey = period.PeriodKeyValue, period.State, project.PeriodKind,
                    VersionId = (int?)(pair.TemplateId == null
                        ? EcrDbContext.VersionOf(pair.ProjectId, period.PeriodKeyValue)
                        : EcrDbContext.TemplateVersionOf(pair.ProjectId, pair.TemplateId.Value, period.PeriodKeyValue)),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var ofMain = found.Where(g => g.TemplateId is null).Select(g => g.VersionId).OfType<int>().Distinct().ToList();
        HashSet<int> mainVersions = ofMain.Count == 0
            ? []
            : [.. await db.TemplateVersions.AsNoTracking()
                .Where(v => ofMain.Contains(v.Id) && consumers.Contains(v.TemplateId))
                .Select(v => v.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false)];

        // A month without a version is left out, as before.
        var groups = found
            .Where(g => g.VersionId is { } version && (g.TemplateId is not null || mainVersions.Contains(version)))
            .Select(g => new { g.ProjectId, g.TemplateId, g.PeriodKey, g.State, g.PeriodKind, VersionId = g.VersionId!.Value })
            .ToList();
        if (groups.Count == 0)
        {
            return [];
        }

        var projectIds = groups.Select(g => g.ProjectId).Distinct().ToList();
        var periodKeys = groups.Select(g => g.PeriodKey).Distinct().ToList();
        // Documents of the templates found only; NULL is the main template of the project and is in the list on its own.
        var ownTemplates = groups.Select(g => g.TemplateId).OfType<int>().Distinct().ToList();
        var mainTemplate = groups.Exists(g => g.TemplateId is null);
        var months = await (
                from d in db.Documents.AsNoTracking()
                where projectIds.Contains(d.ProjectId)
                      && ((mainTemplate && d.TemplateId == null) || (d.TemplateId != null && ownTemplates.Contains(d.TemplateId.Value)))
                join period in db.Periods.AsNoTracking() on d.ProjectId equals period.ProjectId
                where periodKeys.Contains(period.PeriodKeyValue)
                      && (period.State != PeriodState.Closed || everyClosed || windowed.Contains(d.ProjectId)
                          || (knowsNow && db.DocumentPeriodReopens.Any(x => x.DocumentId == d.Id && x.PeriodKeyValue == period.PeriodKeyValue
                                                                            && x.ClosedAt == null && x.OpenUntil > now)))
                      && db.TableInstances.FromSqlRaw(TableInstancesOfADocument)
                          .Any(i => i.PeriodKeyValue == period.PeriodKeyValue && i.DocumentId == d.Id && i.SheetCopyId == null)
                select new { d.Id, d.BusinessKey, d.ProjectId, d.TemplateId, PeriodKey = period.PeriodKeyValue })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var groupOf = groups.ToDictionary(g => (g.ProjectId, g.TemplateId, g.PeriodKey));
        var rows = months
            .Where(m => groupOf.ContainsKey((m.ProjectId, m.TemplateId, m.PeriodKey)))
            .Select(m => (Month: m, Group: groupOf[(m.ProjectId, m.TemplateId, m.PeriodKey)]))
            .Select(m => new
            {
                m.Month.Id, m.Month.BusinessKey, m.Month.ProjectId, m.Month.TemplateId, m.Month.PeriodKey, m.Group.State, m.Group.PeriodKind,
                m.Group.VersionId,
            })
            .OrderBy(r => r.Id).ThenBy(r => r.PeriodKey)
            .ToList();

        // ✎ PERF-06b (D-572): ребро «комірка періоду-власника місяця» — у місячному проєкті лише період (рік, m), якщо він є в
        // календарі проєкту (будь-який стан: закритий власник не рахується, а інші періоди цю комірку не рахують). Без
        // рядка календаря маршрутизація віддає комірку екземпляру перегляду — тоді всі періоди, як доти. Рішення — спільне з
        // воротами F5 (MonthOwnerRouting). ✎ W15z M1: і лише для періоду на версії з routedVersions (версія за періодом — B74).
        HashSet<(int ProjectId, int PeriodKey)> owners = [];
        if (routedMonth is { } rm && rows.Exists(r => r.PeriodKind == PeriodKind.Monthly))
        {
            owners = await MonthOwnerRouting.ExistingOwnersAsync(
                    db,
                    [.. rows.Where(r => r.PeriodKind == PeriodKind.Monthly).Select(r => r.ProjectId).Distinct()],
                    [.. rows.Select(r => (r.PeriodKey / 100 * 100) + rm).Distinct()],
                    ct)
                .ConfigureAwait(false);
        }

        // ✎ Огляд b11-2 (C): копії аркушів маршрутизація не віддає власнику місяця (MonthColumnRouter — лише оригінали): документ із
        // копіями в діапазоні чи версія з аркушем, що копіюється, — увесь рік. (D): власник місяця — на версії, що звужує (рік
        // зі змішаними версіями — інакше увесь рік).
        HashSet<long> wholeYear = [];
        Dictionary<(int ProjectId, int? TemplateId, int OwnerKey), int?> ownerVersion = [];
        if (routedMonth is { } routed && routedVersions is { Count: > 0 })
        {
            var versions = routedVersions.ToList();
            var copyable = await db.SheetDefs.AsNoTracking()
                .Where(s => versions.Contains(s.TemplateVersionId) && s.IsCopyable)
                .Select(s => s.TemplateVersionId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            routedVersions = routedVersions.Except(copyable).ToHashSet();

            var docs = rows.Select(r => r.Id).Distinct().ToList();
            wholeYear = [.. await db.TableInstances.AsNoTracking()
                .Where(i => docs.Contains(i.DocumentId) && i.SheetCopyId != null
                            && i.PeriodKeyValue >= firstPeriod && i.PeriodKeyValue <= lastPeriod)
                .Select(i => i.DocumentId)
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false)];

            foreach (var ownerKey in rows.Select(r => (r.PeriodKey / 100 * 100) + routed).Distinct().ToList())
            {
                var ofOwner = await db.Documents.AsNoTracking()
                    .Where(d => docs.Contains(d.Id))
                    .Select(d => new { d.ProjectId, d.TemplateId })
                    .Distinct()
                    .Select(p => new
                    {
                        p.ProjectId,
                        p.TemplateId,
                        Version = (int?)(p.TemplateId == null
                            ? EcrDbContext.VersionOf(p.ProjectId, ownerKey)
                            : EcrDbContext.TemplateVersionOf(p.ProjectId, p.TemplateId.Value, ownerKey)),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                foreach (var f in ofOwner)
                {
                    ownerVersion[(f.ProjectId, f.TemplateId, ownerKey)] = f.Version;
                }
            }
        }

        bool OwnerOnRoutedVersion(int projectId, int? templateId, int ownerKey)
            => ownerVersion.TryGetValue((projectId, templateId, ownerKey), out var v) && v is { } version
               && routedVersions!.Contains(version);

        // B179 L2: обсяг «місяць» — лише період, що володіє місяцем (те саме правило, що ворота затверджених місяців).
        return [.. rows
            .Where(r => month is not { } m || DocumentSourceGate.OwnedMonths(r.PeriodKind, r.PeriodKey % 100).Contains(m))
            .Where(r => routedMonth is not { } owned
                        || routedVersions is null
                        || !routedVersions.Contains(r.VersionId)
                        || wholeYear.Contains(r.Id)
                        || !OwnerOnRoutedVersion(r.ProjectId, r.TemplateId, (r.PeriodKey / 100 * 100) + owned)
                        || !MonthOwnerRouting.Narrows(r.PeriodKind, owners.Contains((r.ProjectId, (r.PeriodKey / 100 * 100) + owned)))
                        || r.PeriodKey % 100 == owned)
            .Select(r => new RegistryImpactRow(r.Id, r.BusinessKey, r.ProjectId, r.PeriodKey, r.State, string.Empty))];
    }

    /// <summary>Projects whose recalculation window is open; <c>null</c> - not known (built without the period store).</summary>
    private async Task<IReadOnlyList<int>?> InWindowAsync(CancellationToken ct)
        => periods is null ? null : await periods.ListProjectsInRecalculationWindowAsync(ct).ConfigureAwait(false);

    /// <summary>Спільне тіло вибірок: документи — з <paramref name="among"/>.</summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="among">Документи, серед яких шукати.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sourcePeriods">
    /// Зміна документа-джерела (HSE400 3b): межі ключів періодів результатів (включно), без умови
    /// <c>DataChangedAt</c>; <c>null</c> — правка самого довідника.
    /// </param>
    /// <param name="anyState">Periods of every state: the caller applies the rule itself.</param>
    /// <param name="inWindow">Projects whose closed months may be recalculated.</param>
    /// <param name="named">The documents are given by their ids: the server looks up their tables by itself, nothing is asked first.</param>
    private async Task<IReadOnlyList<RegistryImpactRow>> QueryAsync(
        int registryDefId,
        Func<IQueryable<Document>, IQueryable<Document>> among,
        CancellationToken ct,
        (int From, int To)? sourcePeriods = null,
        bool anyState = false,
        IReadOnlyList<int>? inWindow = null,
        bool named = false)
    {
        var anyRun = sourcePeriods is not null;
        var changedAt = anyRun
            ? null
            : await db.RegistryDefs.AsNoTracking()
                .Where(r => r.Id == registryDefId)
                .Select(r => r.DataChangedAt)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);

        if (!anyRun && changedAt is null)
        {
            return [];
        }

        var firstPeriod = sourcePeriods?.From ?? int.MinValue;
        var lastPeriod = sourcePeriods?.To ?? int.MaxValue;
        var windowed = inWindow ?? [];
        var knowsNow = clock is not null;
        var now = clock?.UtcNow ?? default;

        var monthsOf = (IQueryable<Document> source) =>
            from document in among(source)
            join period in db.Periods.AsNoTracking() on document.ProjectId equals period.ProjectId
            where period.PeriodKeyValue >= firstPeriod && period.PeriodKeyValue <= lastPeriod
                  && (anyState || period.State == PeriodState.Open || period.State == PeriodState.Grace
                      || (period.State == PeriodState.Closed
                          && (windowed.Contains(document.ProjectId)
                              || (knowsNow && db.DocumentPeriodReopens.Any(x => x.DocumentId == document.Id && x.PeriodKeyValue == period.PeriodKeyValue
                                                                                && x.ClosedAt == null && x.OpenUntil > now)))))
            select new { document.Id, document.BusinessKey, document.ProjectId, PeriodKey = period.PeriodKeyValue, period.State };

        var methodologies =
            from use in db.RegistryUses.AsNoTracking()
            where use.SourceKind == RegistryUse.MethodologyVersionSource && use.RegistryDefId == registryDefId
            join result in db.CalculationResults.AsNoTracking() on use.SourceId equals result.MethodologyVersionId
            join run in db.CalculationRuns.AsNoTracking() on result.CalculationRunId equals run.Id
            where run.Status == CalculationRun.CurrentStatus
                  && (anyRun || (run.InputsAsOfUtc ?? run.StartedAt) < changedAt)
            join month in monthsOf(db.Documents.AsNoTracking()) on new { Id = result.DocumentId, result.PeriodKey } equals new { Id = (long?)month.Id, month.PeriodKey }
            join version in db.MethodologyVersions.AsNoTracking() on use.SourceId equals version.Id
            join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
            select new { month.Id, month.BusinessKey, month.ProjectId, month.PeriodKey, month.State, MethodologyCode = methodology.Code };
        var byMethodology = await methodologies
            .Distinct()
            .OrderBy(r => r.Id).ThenBy(r => r.PeriodKey).ThenBy(r => r.MethodologyCode)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // A recalculation makes its run current even in a document without methodologies, so a recalculated month leaves the list. The moment
        // is that of the mark (FullCalculation): a run of one sheet did not calculate the others, and older results a full run took over
        // for an approved sheet are results of methodologies, not of formulas. A sheet that a run after the change did calculate leaves the list, as it
        // loses its mark (StaleFormulaRegistries.NotCalculatedSince): what the runs have recorded is read below, once for a run.
        // The current run of the month is looked for once, for both questions: is the month calculated since the change, and did a run after the change
        // calculate a part of it. DocumentId is null when the month has no run of its own.
        var runs = FullCalculation.Moments(db);
        var ofFormulas = named
            ? FormulaReaders(db, [registryDefId], byDocument: null)
            : await FormulaReadersAsync(db, [registryDefId], ct).ConfigureAwait(false);
        var concerned = monthsOf((named ? db.Documents : db.Documents.FromSqlRaw(DocumentsById)).AsNoTracking());
        var readers = await (
                from read in ofFormulas
                join month in concerned on new { Id = read.DocumentId, read.PeriodKey } equals new { month.Id, month.PeriodKey }
                join table in db.TableDefs.AsNoTracking() on read.TableDefId equals table.Id
                join sheet in db.SheetDefs.AsNoTracking() on table.SheetDefId equals sheet.Id
                join own in runs
                    on new { Project = (int?)month.ProjectId, Document = (long?)month.Id, Period = (int?)month.PeriodKey }
                    equals new { Project = own.ProjectId, Document = own.DocumentId, Period = own.PeriodKey } into ofMonth
                from last in ofMonth.DefaultIfEmpty()
                where anyRun || ((last!.DocumentId == null || last!.Since < changedAt)
                                 && !runs.Any(run => run.ProjectId == month.ProjectId && run.PeriodKey == month.PeriodKey
                                                     && run.DocumentId == null && run.Since >= changedAt))
                select new
                {
                    month.Id, month.BusinessKey, month.ProjectId, month.PeriodKey, month.State, Sheet = sheet.Code, Table = table.Code,
                    table.SheetDefId, IsCopy = read.SheetCopyId != null,
                    PartialRunId = last!.StartedAt >= changedAt ? (long?)last!.Id : null,
                })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // No such run - no command.
        var records = (await IdPortions
                .ReadAsync(
                    readers.Select(r => r.PartialRunId).OfType<long>().Distinct().Order(),
                    ids => FullCalculation.Records(db).Where(r => ids.Contains(r.RunId)), ct)
                .ConfigureAwait(false))
            .ToDictionary(r => r.RunId);
        var byFormula = readers
            .Where(r => r.PartialRunId is not { } id || !records.TryGetValue(id, out var run) || !run.Calculated(r.SheetDefId, r.IsCopy, changedAt))
            .Select(r => new { r.Id, r.BusinessKey, r.ProjectId, r.PeriodKey, r.State, r.Sheet, r.Table })
            .Distinct();

        return
        [
            .. byMethodology.Select(r => new RegistryImpactRow(r.Id, r.BusinessKey, r.ProjectId, r.PeriodKey, r.State, r.MethodologyCode))
                .Concat(byFormula.OrderBy(r => r.Sheet, StringComparer.Ordinal).ThenBy(r => r.Table, StringComparer.Ordinal)
                    .Select(r => new RegistryImpactRow(
                        r.Id, r.BusinessKey, r.ProjectId, r.PeriodKey, r.State, string.Empty, $"{r.Sheet}.{r.Table}")))
                .OrderBy(r => r.DocumentId).ThenBy(r => r.PeriodKey),
        ];
    }

    /// <summary>
    /// The one answer to "who reads these reference lists by a formula of its template": the tables with such a formula, in every month of a
    /// document that has them. Opening a month creates all its tables, so a month that only shows a value kept in another month is there too.
    /// </summary>
    /// <remarks>
    /// No index of the instances starts with the table: the documents concerned are looked up while they are few, otherwise the index is read
    /// once (<see cref="BindingMonthStore.FewDocumentsAsync"/>). A row may come twice: every caller is distinct.
    /// </remarks>
    /// <param name="db">The context.</param>
    /// <param name="registryDefIds">Reference lists.</param>
    /// <param name="ct">Cancellation.</param>
    internal static async Task<IQueryable<FormulaReader>> FormulaReadersAsync(
        EcrDbContext db, IReadOnlyCollection<int> registryDefIds, CancellationToken ct)
    {
        var ids = registryDefIds.ToList();
        var asked = await (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.TemplateFormulaSource && ids.Contains(use.RegistryDefId)
                join formula in db.FormulaDefs.AsNoTracking() on use.SourceId equals formula.Id
                where !formula.IsDeleted
                select formula.TableDefId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var few = asked.Count == 0
                  || await BindingMonthStore.FewDocumentsAsync(db, asked, ct, LookedUpPagesPerMonth).ConfigureAwait(false);
        return FormulaReaders(db, ids, few ? asked : null);
    }

    /// <summary>
    /// Pages of a document in one of its months when it is looked up: its tables, period and run. Measured with 500 documents concerned among 2,500:
    /// 363 pages a document in the list of affected months, 75 in that of a gas composition.
    /// </summary>
    private const int LookedUpPagesPerMonth = 30;

    /// <summary>The same answer both ways.</summary>
    /// <param name="db">The context.</param>
    /// <param name="ids">Reference lists.</param>
    /// <param name="byDocument">The tables with such a formula, to look up the documents concerned; <c>null</c> - read the index of all instances.</param>
    internal static IQueryable<FormulaReader> FormulaReaders(EcrDbContext db, List<int> ids, IReadOnlyCollection<int>? byDocument)
    {
        IQueryable<TableInstance> instances = byDocument is null
            ? db.TableInstances
            : db.TableInstances.FromSqlRaw(BindingMonthStore.InstancesOfTables, JsonSerializer.Serialize(byDocument));
        var tables = (
                from use in db.RegistryUses.AsNoTracking()
                where use.SourceKind == RegistryUse.TemplateFormulaSource && ids.Contains(use.RegistryDefId)
                join formula in db.FormulaDefs.AsNoTracking() on use.SourceId equals formula.Id
                where !formula.IsDeleted
                select new { use.RegistryDefId, formula.TableDefId })
            .Distinct();
        return from table in tables
               join instance in instances.AsNoTracking() on table.TableDefId equals instance.TableDefId
               select new FormulaReader
               {
                   RegistryDefId = table.RegistryDefId, TableDefId = table.TableDefId, DocumentId = instance.DocumentId,
                   PeriodKey = instance.PeriodKeyValue, SheetCopyId = instance.SheetCopyId,
               };
    }

    /// <summary>Row of <see cref="FormulaReadersAsync"/>: property names, so EF translates what is composed over it.</summary>
    internal sealed class FormulaReader
    {
        public int RegistryDefId { get; init; }

        public int TableDefId { get; init; }

        public long DocumentId { get; init; }

        public int PeriodKey { get; init; }

        public long? SheetCopyId { get; init; }
    }

    /// <summary>Документи дозволених проєктів — фільтр іде в SQL, до <c>TOP</c> (S18).</summary>
    private static IQueryable<Document> Visible(IQueryable<Document> documents, IReadOnlyCollection<int>? projectIds)
    {
        if (projectIds is null)
        {
            return documents;
        }

        var ids = projectIds.ToList();
        return documents.Where(d => ids.Contains(d.ProjectId));
    }
}
