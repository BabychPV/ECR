using Ecr.Application.Calculations;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IPeriodStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <param name="db">Контекст бази.</param>
/// <param name="clock">
/// Годинник для ЕФЕКТИВНОГО стану періоду (<see cref="FindPeriodStateAsync"/>, F-08, X6-01).
/// <c>null</c> — лише пряме конструювання поза DI (тести, читання меж у
/// <c>IntegrationCellPatcher</c>): тоді стан — збережений, як до X6-01.
/// </param>
/// <param name="windowDefaults">✎ project-window: системне типове зміщення вікна; <c>null</c> (тести) — 45.</param>
/// <param name="windowResolver">✎ project-window: резолвер вікна; <c>null</c> — вбудований.</param>
public sealed class PeriodStore(
    EcrDbContext db,
    Ecr.Domain.Abstractions.IClock? clock = null,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null) : IPeriodStore
{
    /// <summary>Правило ефективного стану — те саме, що в рішенні про запис (F-08).</summary>
    private static readonly Ecr.Domain.Services.PeriodStateCalculator PeriodStates = new();

    /// <inheritdoc />
    public async Task<Project?> FindProjectAsync(int projectId, CancellationToken ct)
    {
        var project = await db.Projects
            .FirstOrDefaultAsync(p => p.Id == projectId, ct)
            .ConfigureAwait(false);

        if (project is null)
        {
            return null;
        }

        // Періоди завантажуються явно: календар звіряє наявні ключі, і
        // порожня колекція означала б «періодів немає» — тобто побудову
        // дублікатів на кожному виклику.
        //
        // ⛔ B158 (b10): `IsLoaded = false` — повторний виклик на тому самому контексті (активація: прочитати проєкт,
        // взяти блок, перечитати) інакше НЕ ходив би в базу (EF пропускає завантаження вже завантаженої колекції) і
        // не побачив би періодів, які одночасний запит зберіг між двома читаннями, — дублікат на `UQ_Period`.
        var periods = db.Entry(project).Collection(p => p.Periods);
        periods.IsLoaded = false;
        await periods.LoadAsync(ct).ConfigureAwait(false);

        // B74: шаблони проєкту (клон копіює їх; AttachTemplate звіряє повтор за завантаженою навігацією).
        await db.Entry(project).Collection(p => p.Templates).LoadAsync(ct).ConfigureAwait(false);
        return project;
    }

    /// <inheritdoc />
    public async Task<PeriodPolicy> GetPolicyAsync(int periodPolicyId, CancellationToken ct)
        => await db.PeriodPolicies
            .FirstOrDefaultAsync(p => p.Id == periodPolicyId, ct)
            .ConfigureAwait(false)
           ?? throw new NotFoundException(
               "ECR-PRD-0422",
               $"Політику періодів {periodPolicyId} не знайдено. Виконайте seed перед створенням проєкту.",
               new Dictionary<string, object?>
               {
                   ["messageKey"] = "err.ECR-PRD-0422.policyNotFound",
                   ["periodPolicyId"] = periodPolicyId.ToString(System.Globalization.CultureInfo.InvariantCulture),
               });

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListProjectIdsUsingPolicyAsync(int periodPolicyId, CancellationToken ct)
        => await db.Projects
            .AsNoTracking()
            .Where(p => p.PeriodPolicyId == periodPolicyId)
            .OrderBy(p => p.Id)
            .Select(p => p.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<PeriodPolicy>> ListPoliciesAsync(CancellationToken ct)
        => await db.PeriodPolicies
            .AsNoTracking()
            .OrderBy(p => p.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public void AddPolicy(PeriodPolicy policy) => db.PeriodPolicies.Add(policy);

    /// <inheritdoc />
    public Task<Period?> LockAsync(int periodId, CancellationToken ct)
        // ⚠ UPDLOCK тримається до кінця транзакції: адміністративне відкриття і
        // PeriodStateJob беруть той самий рядок і мусять серіалізуватися
        // (ФВ-1.10a). ROWLOCK — щоб блокування не розповзалося на сторінку і не
        // зупиняло сусідні проєкти.
        => db.Periods
            .FromSql($"""
                SELECT * FROM doc.Period WITH (UPDLOCK, ROWLOCK) WHERE Id = {periodId}
                """)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ <c>UPDLOCK</c> обходить версіонування рядків RCSI (звичайний <c>SELECT</c> не чекав би ні на кого);
    /// <c>HOLDLOCK</c> тримає блок до кінця транзакції. Поза транзакцією блок звільнився б одразу — помилка
    /// програміста, тому <see cref="InvalidOperationException"/>.
    /// </remarks>
    public async Task LockProjectCalendarAsync(int projectId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "LockProjectCalendarAsync called outside a transaction: the project row lock would be released immediately.");
        }

        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @locked int;
            SELECT @locked = Id FROM doc.Project WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE Id = {projectId};
            """,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// <c>XLOCK</c> doesn't stop an ordinary reading of the project: under row versioning it takes no lock. Who does wait: the readings with
    /// a hint (<c>ArchivedProjectLock</c>, <c>CalcSubjectStore</c>, the <c>UPDLOCK</c> of a creation, a move, a purge, a rollover, the
    /// templates and the access mode of the project) and the inserts of rows that refer to the project.
    /// </remarks>
    public async Task LockProjectForArchivingAsync(int projectId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "LockProjectForArchivingAsync called outside a transaction: the project row lock would be released immediately.");
        }

        await db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @locked int;
            SELECT @locked = Id FROM doc.Project WITH (XLOCK, HOLDLOCK, ROWLOCK) WHERE Id = {projectId};
            """,
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ProjectCalendarCopy?> ReadCalendarCopyAsync(int projectId, CancellationToken ct)
    {
        // Not tracked: the caller works the calendar out on it only to compare, and reads both again under the lock.
        var project = await db.Projects.AsNoTracking()
            .Include(p => p.Periods)
            .FirstOrDefaultAsync(p => p.Id == projectId, ct)
            .ConfigureAwait(false);
        var policy = project is null
            ? null
            : await db.PeriodPolicies.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == project.PeriodPolicyId, ct)
                .ConfigureAwait(false);
        return project is null || policy is null ? null : new ProjectCalendarCopy(project, policy);
    }

    /// <inheritdoc />
    public void AddRange(IEnumerable<Period> periods) => db.Periods.AddRange(periods);

    /// <inheritdoc />
    public Task AddProjectAsync(Project project, CancellationToken ct)
    {
        db.Projects.Add(project);
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<PeriodStateRef>> GetPeriodStatesAsync(
        int projectId, int? periodKey, CancellationToken ct)
    {
        var query = db.Periods
            .AsNoTracking()
            .Where(p => p.ProjectId == projectId);

        if (periodKey is { } single)
        {
            query = query.Where(p => p.PeriodKeyValue == single);
        }

        // Take за межею календаря: 12 місяців × запас. Без неї помилка в даних
        // виглядала б як повільність, а не як помилка (правило 6 архітектурних
        // тестів — ToListAsync без Take).
        return await query
            .OrderBy(p => p.PeriodKeyValue)
            .Take(MaxPeriods)
            .Select(p => new PeriodStateRef(p.PeriodKeyValue, p.State))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>Стеля вибірки періодів: рік має щонайбільше 12 (D-108).</summary>
    private const int MaxPeriods = 64;

    /// <inheritdoc />
    public async Task<PeriodBounds?> FindPeriodBoundsAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        var query =
            from document in db.Documents.AsNoTracking()
            join period in db.Periods.AsNoTracking()
                on document.ProjectId equals period.ProjectId
            where document.Id == documentId && period.PeriodKeyValue == periodKey
            select new PeriodBounds(period.PeriodStart, period.PeriodEnd);

        return await query.FirstOrDefaultAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, PeriodBounds>> FindPeriodBoundsOfPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var keys = periodKeys.Distinct().ToList();
        if (keys.Count == 0)
        {
            return new Dictionary<int, PeriodBounds>();
        }

        // Той самий ланцюг документ → проєкт → період, що й у FindPeriodBoundsAsync, одним запитом на всі періоди.
        var rows = await (
                from document in db.Documents.AsNoTracking()
                join period in db.Periods.AsNoTracking()
                    on document.ProjectId equals period.ProjectId
                where document.Id == documentId && keys.Contains(period.PeriodKeyValue)
                select new { period.PeriodKeyValue, period.PeriodStart, period.PeriodEnd })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new Dictionary<int, PeriodBounds>();
        foreach (var row in rows)
        {
            result.TryAdd(row.PeriodKeyValue, new PeriodBounds(row.PeriodStart, row.PeriodEnd));
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<Ecr.Domain.Enums.PeriodState?> FindPeriodStateAsync(
        long documentId, int periodKey, CancellationToken ct)
        => (await FindEvaluationStateAsync(documentId, periodKey, ct).ConfigureAwait(false))?.State;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-575: той самий запит, що й був у <see cref="FindPeriodStateAsync"/> (тепер він читає звідси) — правило
    /// ефективного стану одне.
    /// </remarks>
    public async Task<PeriodEvaluationState?> FindEvaluationStateAsync(
        long documentId, int periodKey, CancellationToken ct)
    {
        // Той самий ланцюг документ → проєкт → період, що й у меж: `PeriodKey`
        // не унікальний глобально, і без проєкту питання «який стан у 202601»
        // відповіді не має.
        //
        // ⛔ X6-01: стан — ЕФЕКТИВНИЙ на `clock.UtcNow`, тим самим правилом, що й
        // рішення про запис (`AccessDecisionService`, F-08). Доти тут був
        // збережений `period.State`, який просуває лише годинна задача станів
        // (о :05): від межі `Grace` до її прогону доступ уже пускав правку як
        // пізню, а `IsLateEdit` (D-70) писав у журнал `0` — «вчасно» саме в годину
        // дедлайну. Один запит, як і доти (храповик кількості запитів PATCH):
        // проєкт — з того самого рядка, період — підзапитом.
        // ⚠ Приймальна 08.11 (i): виняток документа діє лише за годинником. Без нього (пряме конструювання поза DI)
        // — збережений стан, як до X6-01, і винятку немає.
        var withException = clock is not null;
        var now = clock?.UtcNow ?? default;
        var row = await (
                from document in db.Documents.AsNoTracking()
                where document.Id == documentId
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                select new EvaluationRow
                {
                    DocumentId = document.Id,
                    Status = project.Status,
                    PeriodStart = project.PeriodStart,
                    PeriodEnd = project.PeriodEnd,
                    WindowOffsetDays = project.WindowOffsetDays,
                    TimeZoneId = project.TimeZoneId,
                    DocumentReopened = withException && db.DocumentPeriodReopens.Any(x => x.DocumentId == documentId
                                                                            && x.PeriodKeyValue == periodKey
                                                                            && x.ClosedAt == null
                                                                            && x.OpenUntil > now),
                    HasApprovedSheet = db.ApprovalStates.Any(s => s.DocumentId == documentId
                                                                  && s.PeriodKey == periodKey
                                                                  && s.Status == Ecr.Domain.Enums.DocumentStatus.Approved),
                    Period = db.Periods
                        .AsNoTracking()
                        .Where(p => p.ProjectId == document.ProjectId && p.PeriodKeyValue == periodKey)
                        .FirstOrDefault(),
                    // ✎ project-window (етап 2, §5.2 п. 3): правило шаблону документа в проєкті — тим самим запитом.
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == document.ProjectId
                                  && ((document.TemplateId != null && pt.TemplateId == document.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (document.TemplateId == null
                                              ? EcrDbContext.VersionOf(document.ProjectId, periodKey)
                                              : EcrDbContext.TemplateVersionOf(document.ProjectId, document.TemplateId.Value, periodKey))))
                            from pp in db.PeriodPolicies.Where(pol => (int?)pol.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new Security.TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return await EvaluationOfAsync(row, documentId, now, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// The database uses row versioning, so a plain read would not wait for anything: <c>REPEATABLEREAD</c> takes a real shared
    /// lock and keeps it to the end of the transaction. The document's own exception ("the month is open for this document") is
    /// held too: closing it by hand, or by its expiry, changes only that row and leaves the period's one alone. Both closings
    /// take the period row first or not at all and take no sheet - no cycle.
    /// <para>
    /// A job is also asked here whether its document lock is still held: this is the one place that every write transaction of a
    /// recalculation passes once, after it has waited for the sheets (<see cref="Jobs.RecalculationDocumentLock.EnsureStillHeldAsync"/>).
    /// </para>
    /// <para>Where a closed month may be written anyway, closing changes nothing for the writer: a plain read, no lock.</para>
    /// </remarks>
    public async Task<RecalculationWriteDenial> HoldForRecalculationAsync(
        long documentId, int periodKey, bool allowClosed, CancellationToken ct)
    {
        await Jobs.RecalculationDocumentLock.EnsureStillHeldAsync(db, documentId, ct).ConfigureAwait(false);

        var now = clock?.UtcNow ?? default;
        IQueryable<Period> held = allowClosed
            ? db.Periods.Where(p => p.PeriodKeyValue == periodKey
                                    && p.ProjectId == db.Documents.Where(d => d.Id == documentId).Select(d => d.ProjectId).FirstOrDefault())
            : db.Periods.FromSql($"""
                SELECT * FROM doc.Period WITH (REPEATABLEREAD, ROWLOCK)
                 WHERE PeriodKey = {periodKey} AND ProjectId = (SELECT d.ProjectId FROM doc.Document AS d WHERE d.Id = {documentId})
                """);
        IQueryable<DocumentPeriodReopen> exceptions = allowClosed
            ? db.DocumentPeriodReopens
            : db.DocumentPeriodReopens.FromSql($"""
                SELECT * FROM doc.DocumentPeriodReopen WITH (REPEATABLEREAD, ROWLOCK)
                 WHERE DocumentId = {documentId} AND PeriodKey = {periodKey} AND ClosedAt IS NULL
                """);
        var row = await (
                from document in db.Documents.AsNoTracking()
                where document.Id == documentId
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                join ofProject in held.AsNoTracking() on project.Id equals ofProject.ProjectId into calendar
                from period in calendar.DefaultIfEmpty()
                select new
                {
                    // No such row in the calendar: nothing to hold and nothing closed, but an archive still refuses.
                    Period = (Period?)period,
                    Project = project,
                    LastArchiveDirection = db.ArchiveRuns
                        .Where(r => r.ProjectId == project.Id && r.Status == "Completed"
                                    && r.FromPeriodKey <= periodKey && r.ToPeriodKey >= periodKey)
                        .OrderByDescending(r => r.StartedAt)
                        .Select(r => r.Direction)
                        .FirstOrDefault(),
                    Reopened = exceptions.Any(x => x.DocumentId == documentId
                                                   && x.PeriodKeyValue == periodKey
                                                   && x.ClosedAt == null
                                                   && x.OpenUntil > now),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (row is null)
        {
            return RecalculationWriteDenial.None;
        }

        var archived = RecalculationWritePolicy.CheckProject(
            row.Project.Status, row.Project.IsArchiving,
            row.LastArchiveDirection == Ecr.Domain.Entities.Integration.ArchiveRun.ToArchive);
        if (archived != RecalculationWriteDenial.None || clock is null || row.Period is null)
        {
            return archived;
        }

        var (state, window) = await RecalculationWritePolicy
            .WindowOfAsync(row.Project, windowResolver, windowDefaults, now, ct)
            .ConfigureAwait(false);
        var effective = row.Project.Status == Ecr.Domain.Enums.ProjectStatus.Active
            ? PeriodStates.Effective(row.Period, now, window.PeriodGrace)
            : row.Period.State;
        return RecalculationWritePolicy.Check(
            state,
            Ecr.Domain.Services.DocumentPeriodReopenRule.Apply(effective, allowClosed || row.Reopened),
            hasSubmittedSheets: false);
    }

    /// <summary>Рядок стану періоду документа (<see cref="FindEvaluationStateAsync"/>, пакет — <see cref="FindPeriodStatesOfDocumentsAsync"/>).</summary>
    private sealed record EvaluationRow
    {
        public long DocumentId { get; init; }

        public Ecr.Domain.Enums.ProjectStatus Status { get; init; }

        public DateOnly PeriodStart { get; init; }

        public DateOnly PeriodEnd { get; init; }

        public int? WindowOffsetDays { get; init; }

        public string TimeZoneId { get; init; } = null!;

        public bool DocumentReopened { get; init; }

        public bool HasApprovedSheet { get; init; }

        public Period? Period { get; init; }

        public Security.TemplateRuleRow? Rule { get; init; }
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ D-603/D-118: той самий запит, що й <see cref="FindEvaluationStateAsync"/> (документ — множиною), і те саме правило
    /// стану й пам'ять вікна на кожен документ.
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, Ecr.Domain.Enums.PeriodState?>> FindPeriodStatesOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        var states = ids.ToDictionary(id => id, _ => (Ecr.Domain.Enums.PeriodState?)null);
        if (ids.Count == 0)
        {
            return states;
        }

        var now = clock?.UtcNow ?? default;
        foreach (var row in await EvaluationRowsAsync(ids, [periodKey], now, ct).ConfigureAwait(false))
        {
            states[row.DocumentId] = (await EvaluationOfAsync(row, row.DocumentId, now, ct).ConfigureAwait(false))?.State;
        }

        return states;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyCollection<CalculationTarget>> FindClosedMonthsAsync(
        IReadOnlyCollection<long> documentIds, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        ArgumentNullException.ThrowIfNull(periodKeys);
        var (ids, keys) = (documentIds.Distinct().ToList(), periodKeys.Distinct().ToList());
        if (ids.Count == 0 || keys.Count == 0)
        {
            return [];
        }

        var now = clock?.UtcNow ?? default;
        var open = new HashSet<(long DocumentId, int PeriodKey)>();
        foreach (var row in await EvaluationRowsAsync(ids, keys, now, ct).ConfigureAwait(false))
        {
            if (await EvaluationOfAsync(row, row.DocumentId, now, ct).ConfigureAwait(false) is { State: not Ecr.Domain.Enums.PeriodState.Closed })
            {
                open.Add((row.DocumentId, row.Period!.PeriodKeyValue));
            }
        }

        return
        [
            .. ids.SelectMany(_ => keys, (id, key) => (id, key)).Where(m => !open.Contains(m))
                .Select(m => new CalculationTarget(m.id, new Ecr.Domain.ValueObjects.PeriodKey(m.key))),
        ];
    }

    /// <summary>A row for each document and each of the months its project has. One command.</summary>
    private Task<List<EvaluationRow>> EvaluationRowsAsync(List<long> ids, List<int> periodKeys, DateTime now, CancellationToken ct)
    {
        var withException = clock is not null;
        return (
                from document in db.Documents.AsNoTracking()
                where ids.Contains(document.Id)
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                join period in db.Periods.AsNoTracking().Where(p => periodKeys.Contains(p.PeriodKeyValue)) on document.ProjectId equals period.ProjectId
                select new EvaluationRow
                {
                    DocumentId = document.Id,
                    Status = project.Status,
                    PeriodStart = project.PeriodStart,
                    PeriodEnd = project.PeriodEnd,
                    WindowOffsetDays = project.WindowOffsetDays,
                    TimeZoneId = project.TimeZoneId,
                    DocumentReopened = withException && db.DocumentPeriodReopens.Any(x => x.DocumentId == document.Id
                                                                            && x.PeriodKeyValue == period.PeriodKeyValue
                                                                            && x.ClosedAt == null
                                                                            && x.OpenUntil > now),
                    Period = period,
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == document.ProjectId
                                  && ((document.TemplateId != null && pt.TemplateId == document.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (document.TemplateId == null
                                              ? EcrDbContext.VersionOf(document.ProjectId, period.PeriodKeyValue)
                                              : EcrDbContext.TemplateVersionOf(document.ProjectId, document.TemplateId.Value, period.PeriodKeyValue))))
                            from pp in db.PeriodPolicies.Where(pol => (int?)pol.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new Security.TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                })
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    /// <remarks>✎ D-603/D-118: той самий предикат, що й <see cref="HasReopenedSheetAsync"/>, — одним запитом на документи.</remarks>
    public async Task<IReadOnlySet<long>> DocumentsWithReopenedSheetAsync(
        IReadOnlyDictionary<long, IReadOnlyCollection<int>> sheetsOfDocuments, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheetsOfDocuments);
        var reopened = new HashSet<long>();
        if (sheetsOfDocuments.Count == 0)
        {
            return reopened;
        }

        var ids = sheetsOfDocuments.Keys.ToList();
        var sheetIds = sheetsOfDocuments.Values.SelectMany(s => s).Distinct().ToList();
        var found = await db.ApprovalStates.AsNoTracking().OriginalOnly()
            .Where(a => ids.Contains(a.DocumentId)
                        && a.PeriodKey == periodKey
                        && sheetIds.Contains(a.SheetDefId)
                        && a.ReopenedAt != null
                        && !(a.Status == Ecr.Domain.Enums.DocumentStatus.Approved && a.ApprovedAt >= a.ReopenedAt))
            .Select(a => new { a.DocumentId, a.SheetDefId })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var hit in found)
        {
            if (sheetsOfDocuments[hit.DocumentId].Contains(hit.SheetDefId))
            {
                reopened.Add(hit.DocumentId);
            }
        }

        return reopened;
    }

    /// <summary>Стан періоду з рядка <see cref="EvaluationRow"/> — спільне для поштучного й пакетного читання.</summary>
    private async Task<PeriodEvaluationState?> EvaluationOfAsync(
        EvaluationRow? row, long documentId, DateTime now, CancellationToken ct)
    {
        if (row is not null)
        {
            // ✎ recalc-window: стан вікна проєкту — з цього ж рядка, у пам'ять екземпляра (нового запиту не буде).
            await RememberWindowAsync(
                    documentId, row.Status,
                    new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId), ct)
                .ConfigureAwait(false);
        }

        if (row?.Period is not { } period)
        {
            return null;
        }

        // ⚠ Лише для АКТИВНОГО проєкту — як у `AccessDecisionService`, `WorkflowStore`
        // і в самій задачі станів (`A7-25`): періоди чернетки за датами не просуваються.
        var active = row.Status == Ecr.Domain.Enums.ProjectStatus.Active;
        var effective = clock is null || !active
            ? period.State
            : PeriodStates.Effective(
                period,
                now,
                (await windowResolver.ResolveAsync(
                        windowDefaults,
                        new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId),
                        ct)
                    .ConfigureAwait(false)).PeriodGrace);

        // ✎ project-window (етап 2): правило шаблону документа поверх стану проєкту (лише за годинником, як і стан).
        if (clock is not null)
        {
            effective = await Security.TemplateRuleFacts.PeriodStateAsync(
                    effective, row.Rule, period, active,
                    new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId),
                    windowResolver, windowDefaults, now, ct)
                .ConfigureAwait(false);
        }

        // Закритий місяць, відкритий лише для цього документа, — Grace для нього (пізня правка, автоперерахунок).
        var state = Ecr.Domain.Services.DocumentPeriodReopenRule.Apply(effective, row.DocumentReopened);

        // ✎ D-575: «ще не відкрито» — лише в активному проєкті (у чернетці Scheduled — усі періоди за побудовою).
        return new PeriodEvaluationState(
            state, active && state == Ecr.Domain.Enums.PeriodState.Scheduled, row.HasApprovedSheet);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ PERF-06b (<c>D-572</c>): той самий ланцюг і те саме правило, що <see cref="FindPeriodStateAsync"/> (ефективний стан на
    /// годиннику, виняток документа), — одним запитом на всі ключі.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, Ecr.Domain.Enums.PeriodState?>> FindPeriodStatesAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var keys = periodKeys.Distinct().ToList();
        var states = keys.ToDictionary(k => k, _ => (Ecr.Domain.Enums.PeriodState?)null);
        if (keys.Count == 0)
        {
            return states;
        }

        var withException = clock is not null;
        var now = clock?.UtcNow ?? default;

        // ✎ project-window: шаблон документа один на всі ключі; без TemplateId — шаблон версії першого з них.
        var ruleKey = keys.Min();
        var row = await (
                from document in db.Documents.AsNoTracking()
                where document.Id == documentId
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                select new
                {
                    project.Status,
                    project.PeriodStart,
                    project.PeriodEnd,
                    project.WindowOffsetDays,
                    project.TimeZoneId,
                    // ✎ project-window (етап 2, §5.2 п. 3): правило шаблону документа в проєкті — тим самим запитом.
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == document.ProjectId
                                  && ((document.TemplateId != null && pt.TemplateId == document.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (document.TemplateId == null
                                              ? EcrDbContext.VersionOf(document.ProjectId, ruleKey)
                                              : EcrDbContext.TemplateVersionOf(document.ProjectId, document.TemplateId.Value, ruleKey))))
                            from pp in db.PeriodPolicies.Where(pol => (int?)pol.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new Security.TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                    Reopened = db.DocumentPeriodReopens
                        .Where(x => withException && x.DocumentId == documentId && keys.Contains(x.PeriodKeyValue)
                                    && x.ClosedAt == null && x.OpenUntil > now)
                        .Select(x => x.PeriodKeyValue)
                        .ToList(),
                    Periods = db.Periods
                        .AsNoTracking()
                        .Where(p => p.ProjectId == document.ProjectId && keys.Contains(p.PeriodKeyValue))
                        .ToList(),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (row is null)
        {
            return states;
        }

        // ✎ project-window: вікно — одне на проєкт, через резолвер (системне типове — лише якщо проєкт його успадковує).
        ProjectWindow? window = clock is null || row.Status != Ecr.Domain.Enums.ProjectStatus.Active
            ? null
            : await windowResolver.ResolveAsync(
                    windowDefaults,
                    new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId),
                    ct)
                .ConfigureAwait(false);

        var facts = new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId);
        await RememberWindowAsync(documentId, row.Status, facts, ct).ConfigureAwait(false);
        foreach (var period in row.Periods)
        {
            var effective = window is not { } resolved
                ? period.State
                : PeriodStates.Effective(period, now, resolved.PeriodGrace);
            effective = window is null
                ? effective
                : await Security.TemplateRuleFacts.PeriodStateAsync(
                        effective, row.Rule, period, true, facts, windowResolver, windowDefaults, now, ct)
                    .ConfigureAwait(false);
            states[period.PeriodKeyValue] = Ecr.Domain.Services.DocumentPeriodReopenRule.Apply(
                effective, row.Reopened.Contains(period.PeriodKeyValue));
        }

        return states;
    }

    /// <summary>✎ recalc-window: стан вікна за документом — на час життя екземпляра сховища (запит чи прогін).</summary>
    private readonly Dictionary<long, Application.Calculations.RecalculationWindowState> windowOfDocument = [];

    /// <inheritdoc />
    public async Task<Application.Calculations.RecalculationWindowState> FindRecalculationWindowAsync(
        long documentId, CancellationToken ct)
    {
        if (windowOfDocument.TryGetValue(documentId, out var known))
        {
            return known;
        }

        var row = await (
                from document in db.Documents.AsNoTracking()
                where document.Id == documentId
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                select new { project.Status, project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is null
            ? Application.Calculations.RecalculationWindowState.Open
            : await RememberWindowAsync(
                    documentId, row.Status,
                    new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId), ct)
                .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<Application.Calculations.RecalculationWindowState> FindProjectRecalculationWindowAsync(
        int projectId, CancellationToken ct)
    {
        var row = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new { p.Status, p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays, p.TimeZoneId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is null
            ? Application.Calculations.RecalculationWindowState.Open
            : await WindowStateAsync(
                    row.Status, new ProjectWindowFacts(row.PeriodStart, row.PeriodEnd, row.WindowOffsetDays, row.TimeZoneId), ct)
                .ConfigureAwait(false);
    }

    private async ValueTask<Application.Calculations.RecalculationWindowState> RememberWindowAsync(
        long documentId, Ecr.Domain.Enums.ProjectStatus status, ProjectWindowFacts facts, CancellationToken ct)
        => windowOfDocument[documentId] = await WindowStateAsync(status, facts, ct).ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListProjectsInRecalculationWindowAsync(CancellationToken ct)
    {
        var projects = await db.Projects
            .AsNoTracking()
            .Where(p => p.Status == Ecr.Domain.Enums.ProjectStatus.Active)
            .Select(p => new { p.Id, p.Status, p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays, p.TimeZoneId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var open = new List<int>();
        foreach (var p in projects)
        {
            var facts = new ProjectWindowFacts(p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays, p.TimeZoneId);
            if (await WindowStateAsync(p.Status, facts, ct).ConfigureAwait(false) == Application.Calculations.RecalculationWindowState.Open)
            {
                open.Add(p.Id);
            }
        }

        return open;
    }

    /// <summary>
    /// Правило — <c>RecalculationWritePolicy.WindowOf</c>; без годинника (пряме конструювання поза DI) вікна не визначити —
    /// «закінчилось» (закритий період відмовляє, як до рішення 12.12).
    /// </summary>
    private async ValueTask<Application.Calculations.RecalculationWindowState> WindowStateAsync(
        Ecr.Domain.Enums.ProjectStatus status, ProjectWindowFacts facts, CancellationToken ct)
    {
        // Чернетка й архів вікна не мають — без читання налаштування й без арифметики вікна.
        if (clock is null || status != Ecr.Domain.Enums.ProjectStatus.Active)
        {
            return Application.Calculations.RecalculationWindowState.Ended;
        }

        return Application.Calculations.RecalculationWritePolicy.WindowOf(
            status, await windowResolver.ResolveAsync(windowDefaults, facts, ct).ConfigureAwait(false), clock.UtcNow);
    }

    /// <inheritdoc />
    public async Task<bool> HasReopenedSheetAsync(
        long documentId, IReadOnlyCollection<int> sheetDefIds, int periodKey, CancellationToken ct)
    {
        // ⚠ `Reject` теж ставить ApprovedAt, але статус тоді Rejected: доопрацювання
        // відхиленого після Reopen лишається пізньою правкою. Знімає позначку
        // лише Approved, датований не раніше за Reopen.
        // RS: «позначка пізньої правки» — стан оригінала; стан копії має власний ключ і сюди не змішується.
        return await db.ApprovalStates.AsNoTracking().OriginalOnly()
            .AnyAsync(
                a => a.DocumentId == documentId
                     && a.PeriodKey == periodKey
                     && sheetDefIds.Contains(a.SheetDefId)
                     && a.ReopenedAt != null
                     && !(a.Status == Ecr.Domain.Enums.DocumentStatus.Approved && a.ApprovedAt >= a.ReopenedAt),
                ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> HasReopenedSheetCopyAsync(
        long documentId, IReadOnlyCollection<int> sheetDefIds, int periodKey, long sheetCopyId, CancellationToken ct)
        => await db.ApprovalStates.AsNoTracking()
            .AnyAsync(
                a => a.DocumentId == documentId
                     && a.PeriodKey == periodKey
                     && a.SheetCopyId == sheetCopyId
                     && sheetDefIds.Contains(a.SheetDefId)
                     && a.ReopenedAt != null
                     && !(a.Status == Ecr.Domain.Enums.DocumentStatus.Approved && a.ApprovedAt >= a.ReopenedAt),
                ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> IsProjectArchivedOrArchivingAsync(int projectId, CancellationToken ct)
        => db.Projects
            .AsNoTracking()
            .AnyAsync(
                p => p.Id == projectId
                     && (p.Status == Ecr.Domain.Enums.ProjectStatus.Archived || p.IsArchiving),
                ct);

    /// <inheritdoc />
    public async Task<bool> IsVersionMoveUnfinishedAsync(int projectId, CancellationToken ct)
        => await new DocumentVersionMigrationStore(db).ReadMigrationMarkerAsync(projectId, ct).ConfigureAwait(false) is not null;

    /// <inheritdoc />
    public Task<bool> IsDocumentProjectArchivedOrArchivingAsync(long documentId, CancellationToken ct)
        => (from document in db.Documents.AsNoTracking()
            where document.Id == documentId
            join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
            select project)
            .AnyAsync(p => p.Status == Ecr.Domain.Enums.ProjectStatus.Archived || p.IsArchiving, ct);

    /// <inheritdoc />
    public Task<Ecr.Domain.Enums.PeriodKind?> FindPeriodKindAsync(long documentId, CancellationToken ct)
        => (from document in db.Documents.AsNoTracking()
            where document.Id == documentId
            join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
            select (Ecr.Domain.Enums.PeriodKind?)project.PeriodKind)
            .FirstOrDefaultAsync(ct);

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, Ecr.Domain.Enums.PeriodKind>> FindPeriodKindsAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        return await (
                from document in db.Documents.AsNoTracking()
                where ids.Contains(document.Id)
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                select new { document.Id, project.PeriodKind })
            .ToDictionaryAsync(d => d.Id, d => d.PeriodKind, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>✎ integ-calc-trigger-batch: той самий предикат, що <see cref="IsDocumentProjectArchivedOrArchivingAsync"/>, — одним запитом.</remarks>
    public async Task<IReadOnlySet<long>> DocumentsWithArchivedProjectAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return new HashSet<long>();
        }

        var archived = await (
                from document in db.Documents.AsNoTracking()
                where ids.Contains(document.Id)
                join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
                where project.Status == Ecr.Domain.Enums.ProjectStatus.Archived || project.IsArchiving
                select document.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return archived.ToHashSet();
    }
}
