// src/Ecr.Infrastructure/Persistence/RegistryImpactStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Configuration;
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
    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Зв'язок «документ → довідник» виводиться, а не зберігається: актуальний прогін
    /// (<c>Status = Current</c>) дав результат за версією методології, а ребра версії
    /// (<c>cfg.RegistryUse</c>, <c>SourceKind = 1</c>) кажуть, що ця версія читає довідник.
    /// Формули ШАБЛОНУ (<c>SourceKind = 0</c>) сюди не входять — їх ребра пише публікація
    /// шаблону (RT-24), а результатів у <c>calc.CalculationResult</c> вони не лишають.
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
        return await QueryAsync(registryDefId, Visible(projectIds), limit, ct, inWindow: inWindow, exceptApproved: true).ConfigureAwait(false);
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
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForDocumentsAsync(
        int registryDefId, IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        if (documentIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<RegistryImpactRow>>([]);
        }

        var ids = documentIds.Distinct().ToList();
        return QueryAsync(
            registryDefId, db.Documents.AsNoTracking().Where(d => ids.Contains(d.Id)), limit: null, ct, anyState: true);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий запит (<see cref="QueryAsync"/>), лише без умови «прогін до <c>DataChangedAt</c>» і в межах року.
    /// Open months only: its caller is a change of a gas composition, and that is refused for dates of a closed month
    /// (<c>GasCompositionRules.RequireUnlocked</c>), so no closed month can be out of date because of it.
    /// </remarks>
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForYearAsync(int registryDefId, int year, CancellationToken ct)
        => QueryAsync(registryDefId, db.Documents.AsNoTracking(), limit: null, ct, (year * 100, (year * 100) + 99));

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
        var rows = await (
                from instance in db.TableInstances.AsNoTracking()
                where instance.SheetCopyId == null
                      && instance.PeriodKeyValue >= firstPeriod && instance.PeriodKeyValue <= lastPeriod
                join d in db.Documents.AsNoTracking() on instance.DocumentId equals d.Id
                join project in db.Projects.AsNoTracking() on d.ProjectId equals project.Id
                join period in db.Periods.AsNoTracking()
                    on new { d.ProjectId, PeriodKey = instance.PeriodKeyValue }
                    equals new { period.ProjectId, PeriodKey = period.PeriodKeyValue }
                where period.State != PeriodState.Closed || everyClosed || windowed.Contains(d.ProjectId)
                      || (knowsNow && db.DocumentPeriodReopens.Any(x => x.DocumentId == d.Id && x.PeriodKeyValue == instance.PeriodKeyValue
                                                                        && x.ClosedAt == null && x.OpenUntil > now))
                let versionId = d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, instance.PeriodKeyValue)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, instance.PeriodKeyValue)
                where db.TemplateVersions.Any(v => consumers.Contains(v.TemplateId) && v.Id == versionId)
                select new
                {
                    d.Id, d.BusinessKey, d.ProjectId, PeriodKey = instance.PeriodKeyValue, period.State, project.PeriodKind,
                    VersionId = versionId,
                })
            .Distinct()
            .OrderBy(r => r.Id).ThenBy(r => r.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);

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
        Dictionary<long, int?> ownerVersion = [];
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
                var found = await db.Documents.AsNoTracking()
                    .Where(d => docs.Contains(d.Id))
                    .Select(d => new
                    {
                        d.Id,
                        Version = d.TemplateId == null
                            ? EcrDbContext.VersionOf(d.ProjectId, ownerKey)
                            : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, ownerKey),
                    })
                    .ToListAsync(ct)
                    .ConfigureAwait(false);
                foreach (var f in found)
                {
                    ownerVersion[(f.Id * 1_000_000) + ownerKey] = f.Version;
                }
            }
        }

        bool OwnerOnRoutedVersion(long documentId, int ownerKey)
            => ownerVersion.TryGetValue((documentId * 1_000_000) + ownerKey, out var v) && v is { } version
               && routedVersions!.Contains(version);

        // B179 L2: обсяг «місяць» — лише період, що володіє місяцем (те саме правило, що ворота затверджених місяців).
        return [.. rows
            .Where(r => month is not { } m || DocumentSourceGate.OwnedMonths(r.PeriodKind, r.PeriodKey % 100).Contains(m))
            .Where(r => routedMonth is not { } owned
                        || routedVersions is null
                        || !routedVersions.Contains(r.VersionId)
                        || wholeYear.Contains(r.Id)
                        || !OwnerOnRoutedVersion(r.Id, (r.PeriodKey / 100 * 100) + owned)
                        || !MonthOwnerRouting.Narrows(r.PeriodKind, owners.Contains((r.ProjectId, (r.PeriodKey / 100 * 100) + owned)))
                        || r.PeriodKey % 100 == owned)
            .Select(r => new RegistryImpactRow(r.Id, r.BusinessKey, r.ProjectId, r.PeriodKey, r.State, string.Empty))];
    }

    /// <summary>Projects whose recalculation window is open; <c>null</c> - not known (built without the period store).</summary>
    private async Task<IReadOnlyList<int>?> InWindowAsync(CancellationToken ct)
        => periods is null ? null : await periods.ListProjectsInRecalculationWindowAsync(ct).ConfigureAwait(false);

    /// <summary>Спільне тіло вибірок: документи — з <paramref name="documents"/>.</summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="documents">Документи, серед яких шукати.</param>
    /// <param name="limit">Стеля рядків; <c>null</c> — без стелі (межа — сам <paramref name="documents"/>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="sourcePeriods">
    /// Зміна документа-джерела (HSE400 3b): межі ключів періодів результатів (включно), без умови
    /// <c>DataChangedAt</c>; <c>null</c> — правка самого довідника.
    /// </param>
    /// <param name="anyState">Periods of every state: the caller applies the rule itself.</param>
    /// <param name="inWindow">Projects whose closed months may be recalculated.</param>
    /// <param name="exceptApproved">Without the months in which every sheet is approved: nobody would recalculate them.</param>
    private async Task<IReadOnlyList<RegistryImpactRow>> QueryAsync(
        int registryDefId,
        IQueryable<Ecr.Domain.Entities.Documents.Document> documents,
        int? limit,
        CancellationToken ct,
        (int From, int To)? sourcePeriods = null,
        bool anyState = false,
        IReadOnlyList<int>? inWindow = null,
        bool exceptApproved = false)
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

        var query =
            from use in db.RegistryUses.AsNoTracking()
            where use.SourceKind == RegistryUse.MethodologyVersionSource && use.RegistryDefId == registryDefId
            join result in db.CalculationResults.AsNoTracking()
                on use.SourceId equals result.MethodologyVersionId
            join run in db.CalculationRuns.AsNoTracking() on result.CalculationRunId equals run.Id
            where run.Status == CalculationRun.CurrentStatus
                  && (anyRun || (run.InputsAsOfUtc ?? run.StartedAt) < changedAt)
                  && result.PeriodKey >= firstPeriod && result.PeriodKey <= lastPeriod
            join document in documents on result.DocumentId equals document.Id
            join period in db.Periods.AsNoTracking()
                on new { document.ProjectId, result.PeriodKey }
                equals new { period.ProjectId, PeriodKey = period.PeriodKeyValue }
            where anyState || period.State == PeriodState.Open || period.State == PeriodState.Grace
                  || (period.State == PeriodState.Closed
                      && (windowed.Contains(document.ProjectId)
                          || (knowsNow && db.DocumentPeriodReopens.Any(x => x.DocumentId == document.Id && x.PeriodKeyValue == result.PeriodKey
                                                                            && x.ClosedAt == null && x.OpenUntil > now))))
            join version in db.MethodologyVersions.AsNoTracking() on use.SourceId equals version.Id
            join methodology in db.Methodologies.AsNoTracking() on version.MethodologyId equals methodology.Id
            select new
            {
                document.Id,
                document.BusinessKey,
                document.ProjectId,
                result.PeriodKey,
                period.State,
                MethodologyCode = methodology.Code,
            };

        if (exceptApproved)
        {
            // Every sheet of the document in the period is approved: the composition rule of WorkflowStore.AllSheetsApprovedAsync; a
            // document without a composition - every state it has is approved (CalculationTrigger.AllApproved).
            var composition = ApprovalSheetScope.InScope(db);
            query = query
                .Where(r => !db.ApprovalStates.Any(a => a.DocumentId == r.Id && a.PeriodKey == r.PeriodKey && a.Status == DocumentStatus.Approved)
                            || composition.Any(s => s.DocumentId == r.Id && PeriodSheetRule.StateOf(s, r.PeriodKey) != null
                                && !db.ApprovalStates.Any(a => a.DocumentId == r.Id && a.PeriodKey == r.PeriodKey
                                    && a.SheetDefId == PeriodSheetRule.StateOf(s, r.PeriodKey) && a.Status == DocumentStatus.Approved
                                    && ((s.CopyOfId == null && a.SheetCopyId == null) || a.SheetCopyId == s.Id)))
                            || (!composition.Any(s => s.DocumentId == r.Id && PeriodSheetRule.StateOf(s, r.PeriodKey) != null)
                                && db.ApprovalStates.Any(a => a.DocumentId == r.Id && a.PeriodKey == r.PeriodKey && a.Status != DocumentStatus.Approved)))
                .Expand(db);
        }

        var ordered = query
            .Distinct()
            .OrderBy(r => r.Id).ThenBy(r => r.PeriodKey).ThenBy(r => r.MethodologyCode);

        var rows = await (limit is { } top ? ordered.Take(top) : ordered)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new RegistryImpactRow(
            r.Id, r.BusinessKey, r.ProjectId, r.PeriodKey, r.State, r.MethodologyCode))];
    }

    /// <summary>Документи дозволених проєктів — фільтр іде в SQL, до <c>TOP</c> (S18).</summary>
    private IQueryable<Ecr.Domain.Entities.Documents.Document> Visible(IReadOnlyCollection<int>? projectIds)
    {
        var documents = db.Documents.AsNoTracking();
        if (projectIds is null)
        {
            return documents;
        }

        var ids = projectIds.ToList();
        return documents.Where(d => ids.Contains(d.ProjectId));
    }
}
