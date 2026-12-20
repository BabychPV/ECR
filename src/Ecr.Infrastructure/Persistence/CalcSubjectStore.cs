using Ecr.Application.Calculations.Subjects;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-calc-subject: сховище суб'єктів розрахунку без документа (DESIGN-pi-composition-methodology §4).
/// </summary>
/// <remarks>
/// ⛔ Запис прогону — одна транзакція під стратегією повторів EF: блокування рядка періоду (<c>UPDLOCK, HOLDLOCK</c>) →
/// перевірка «не погоджено» → результати (<see cref="ICalculationResultStore.WriteResultsAsync"/> — той самий запис, що в
/// документного прогону; власника бере з прогону) → зняття актуальності з попереднього прогону суб'єкта × періоду →
/// актуальний новий → стан періоду. Погодження (<see cref="ApproveAsync"/>) змінює той самий рядок і тому серіалізується з
/// записом: між перевіркою й записом погодити не можна.
/// </remarks>
public sealed class CalcSubjectStore(
    EcrDbContext db,
    ICalculationResultStore results,
    ISourceDocumentValues? sourceDocuments = null,
    CalcSubjectRegistryFactsCache? factsCache = null,
    CalcSubjectSupersededScanMemo? supersededMemo = null) : ICalcSubjectStore
{
    /// <summary>✎ fx-calc-subject-superseded-scan: пам'ять звірених суб'єктів (без DI — власна на екземпляр).</summary>
    private readonly CalcSubjectSupersededScanMemo _supersededMemo = supersededMemo ?? new CalcSubjectSupersededScanMemo();

    /// <summary>✎ огляд #1111 №2: записи довідників — спільний кеш процесу (без DI — власний на екземпляр).</summary>
    private readonly CalcSubjectRegistryFactsCache _facts = factsCache ?? new CalcSubjectRegistryFactsCache();

    // ✎ PERF-5: токени довідників, спільні в області проходу (ShareRegistryTokens); null — читаються щоразу.
    private SharedTokens? _shared;

    /// <inheritdoc />
    public IDisposable ShareRegistryTokens()
    {
        var scope = new SharedTokens(this);
        _shared = scope;
        return scope;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectInfo>> ListAsync(CancellationToken ct)
        => await Query().ToListAsync(ct).ConfigureAwait(false) is var rows ? [.. rows.Select(Info)] : [];

    /// <inheritdoc />
    public async Task<CalcSubjectInfo?> FindAsync(int id, CancellationToken ct)
        => await Query(id).FirstOrDefaultAsync(ct).ConfigureAwait(false) is { } row ? Info(row) : null;

    /// <inheritdoc />
    /// <remarks>
    /// «Читає документи-джерела» — ребро <c>SourceDocument</c> будь-якої опублікованої чи виведеної версії методологій суб'єкта
    /// (той самий перелік, що в штампі входів). Архів — <c>Status = Archived</c> або <c>IsArchiving</c>: обізнаність читачів
    /// HSE400 про архів — етап 7, доти запуск відмовляє явно.
    /// </remarks>
    public async Task<CalcSubjectSourceChoice> SourceProjectAsync(int subjectId, int year, CancellationToken ct)
    {
        var row = year is < CalcSubjectSourceProject.MinYear or > CalcSubjectSourceProject.MaxYear
            ? null
            : await (
                    from x in db.CalcSubjectSourceProjects.AsNoTracking()
                    where x.CalcSubjectId == subjectId && x.Year == (short)year
                    join p in db.Projects.AsNoTracking() on x.ProjectId equals p.Id
                    select new { x.ProjectId, p.Code, Archived = p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving })
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
        if (row is { Archived: false })
        {
            return new CalcSubjectSourceChoice(row.ProjectId, row.Code, CalcSubjectSourceState.Found);
        }

        var resolved = await ResolveRegistryInputsAsync(subjectId, false, ct).ConfigureAwait(false);
        var reads = resolved is { } r && r.Edges.Exists(e => e.Kind == CalcSubjectEdgeKind.SourceDocument);
        return row is null
            ? new CalcSubjectSourceChoice(null, null, reads ? CalcSubjectSourceState.Missing : CalcSubjectSourceState.NotNeeded)
            : new CalcSubjectSourceChoice(row.ProjectId, row.Code, reads ? CalcSubjectSourceState.Archived : CalcSubjectSourceState.Found);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectPeriodInfo>> ListPeriodsAsync(int subjectId, CancellationToken ct)
    {
        var rows = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId)
            .OrderByDescending(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(Info)];
    }

    /// <inheritdoc />
    public async Task<CalcSubjectPeriodInfo?> FindPeriodAsync(int subjectId, int periodKey, CancellationToken ct)
        => await db.CalcSubjectPeriods.AsNoTracking()
            .FirstOrDefaultAsync(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey, ct)
            .ConfigureAwait(false) is { } period ? Info(period) : null;

    /// <inheritdoc />
    public async Task<long> StartRunAsync(int subjectId, int periodKey, int? userId, DateTime utcNow, CancellationToken ct)
    {
        var run = CalculationRun.ForSubject(subjectId, periodKey, userId, utcNow);
        db.CalculationRuns.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return run.Id;
    }

    /// <inheritdoc />
    public Task<CalcSubjectCompleteOutcome> CompleteRunAsync(
        long runId, int subjectId, int periodKey, IReadOnlyList<CalculationOutput> outputs, int sourceRows,
        IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, string? compositionStamp, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        ArgumentNullException.ThrowIfNull(rejections);

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

            // ⛔ AC-3: стан періоду — під блокуванням до кінця транзакції; погодження чекає на нас або ми — на нього.
            var status = await db.Database
                .SqlQuery<byte>($"""
                    SELECT Status AS Value
                      FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                     WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            var run = await db.CalculationRuns.FirstAsync(r => r.Id == runId, ct).ConfigureAwait(false);

            // ✎ fx-calc-subject-followups AC-1: стратегія повторів EF повторює ВСЮ дію, якщо зв'язок упав на COMMIT, що вже
            // пройшов. Прогін тоді вже завершено — повертаємо зафіксоване, а не пишемо результати й проблеми вдруге.
            if (run.FinishedAt is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return run.Status is CalculationRun.CurrentStatus or CalculationRun.SupersededStatus
                    ? CalcSubjectCompleteOutcome.Written
                    : status.Count > 0 && status[0] == (byte)CalcSubjectPeriodStatus.Approved
                        ? CalcSubjectCompleteOutcome.PeriodApproved
                        : CalcSubjectCompleteOutcome.NewerRunCurrent;
            }

            if (status.Count > 0 && status[0] == (byte)CalcSubjectPeriodStatus.Approved)
            {
                run.Complete("Failed", utcNow, summaryJson, $"Період {periodKey} погоджено: результати незмінні.");
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectCompleteOutcome.PeriodApproved;
            }

            // ✎ AC-3: порядок — за стартом прогону (Id — identity рядка, вставленого на старті), а не за тим, хто першим узяв
            // блокування: старіший прогін, що дописався пізніше, не перезаписує чисел новішого.
            var newer = await db.CalculationRuns.AsNoTracking()
                .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey
                            && r.Status == CalculationRun.CurrentStatus && r.Id > runId)
                .Select(r => (long?)r.Id)
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (newer is { } newerId)
            {
                run.Complete("Failed", utcNow, summaryJson, $"Актуальний уже новіший прогін {newerId}: результати цього не записано.");
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectCompleteOutcome.NewerRunCurrent;
            }

            await results.WriteResultsAsync(runId, outputs, ct).ConfigureAwait(false);
            await AddIssuesAsync(run, rejections, utcNow, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            // Спершу зняти актуальність зі старого (UX_CalculationRun_Current), потім зробити актуальним новий.
            await db.CalculationRuns
                .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey
                            && r.Status == CalculationRun.CurrentStatus && r.Id != runId)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.Status, CalculationRun.SupersededStatus), ct)
                .ConfigureAwait(false);

            run.Complete("Succeeded", utcNow, summaryJson, null);
            run.MakeCurrent();

            var period = await db.CalcSubjectPeriods
                .FirstOrDefaultAsync(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey, ct)
                .ConfigureAwait(false);
            if (period is null)
            {
                period = new CalcSubjectPeriod(subjectId, periodKey);
                db.CalcSubjectPeriods.Add(period);
            }

            period.RecordRun(runId, sourceRows, outputs.Sum(o => o.Values.Count), compositionStamp, utcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return CalcSubjectCompleteOutcome.Written;
        });
    }

    /// <inheritdoc />
    public Task FailRunAsync(
        long runId, string message, IReadOnlyList<CalcSubjectRejection> rejections, string? summaryJson, DateTime utcNow,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rejections);

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var run = await db.CalculationRuns.FirstOrDefaultAsync(r => r.Id == runId, ct).ConfigureAwait(false);
            if (run is null || run.FinishedAt is not null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return;
            }

            run.Complete("Failed", utcNow, summaryJson, message);
            await AddIssuesAsync(run, rejections, utcNow, ct).ConfigureAwait(false);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
        });
    }

    /// <summary>
    /// ✎ fx-calc-subject-followups AC-7: відхилені рядки — рядки <c>calc.CalculationIssue</c> прогону (вид
    /// <c>CategoryRuleRejected</c>, ключ, номер, причина; перші <see cref="ICalcSubjectStore.MaxIssues"/>).
    /// </summary>
    private async Task AddIssuesAsync(CalculationRun run, IReadOnlyList<CalcSubjectRejection> rejections, DateTime utcNow, CancellationToken ct)
    {
        if (rejections.Count == 0 || run.CalcSubjectId is not { } subjectId || run.PeriodKey is not { } periodKey)
        {
            return;
        }

        var methodologyId = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => s.MethodologyId)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        db.CalculationIssues.AddRange(rejections.Take(ICalcSubjectStore.MaxIssues).Select(r => CalculationIssue.ForSubject(
            subjectId, periodKey, r.RowKey.Length > 0 ? r.RowKey : "-", r.RowNumber, methodologyId, run.Id, utcNow,
            CalculationIssue.CategoryRuleRejectedKind, r.Reason)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ AZ-9 (аудит calc-perf): перевірка «склад змінився після прогону» — ТУТ, у транзакції погодження, під тим самим
    /// блокуванням рядка періоду (<c>UPDLOCK, HOLDLOCK</c>), що й запис прогону (<see cref="CompleteRunAsync"/>). Доти служба
    /// перевіряла штамп ДО виклику сховища: прогін, що завершився між перевіркою й погодженням (інший штамп періоду), чи правка
    /// складу в цьому проміжку давали погоджені числа на старому складі. Тепер штамп періоду й поточний штамп входів порівнюються
    /// поруч з оновленням; прогін чекає на погодження або погодження — на прогін.
    /// ⚠ Правка довідника, закомічена в мілісекунди між обчисленням штампа й комітом погодження, не блокується (довідники не
    /// беруться під замок на час погодження): її бачить прохід штампів і позначає «склад змінено після погодження» — як будь-яку
    /// правку складу ПІСЛЯ погодження.
    /// </remarks>
    public Task<CalcSubjectApproveOutcome> ApproveAsync(
        int subjectId, int periodKey, int userId, DateTime utcNow, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var period = await db.CalcSubjectPeriods
                .FromSql($"""
                    SELECT * FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                     WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}
                    """)
                .AsNoTracking()
                .FirstOrDefaultAsync(ct)
                .ConfigureAwait(false);
            if (period?.Status == CalcSubjectPeriodStatus.Approved)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectApproveOutcome.AlreadyApproved;
            }

            if (period?.LastRunId is null)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectApproveOutcome.NotCalculated;
            }

            // Той самий вердикт, що в службі й проході (CalcSubjectInputStamp.Compare): NULL чи старий формат — не «змінився».
            var stamps = await CompositionStampsAsync(subjectId, [periodKey], ct).ConfigureAwait(false);
            if (stamps.TryGetValue(periodKey, out var current)
                && CalcSubjectInputStamp.Compare(period.CompositionStamp, current) == CalcSubjectStampVerdict.Stale)
            {
                await tx.CommitAsync(ct).ConfigureAwait(false);
                return CalcSubjectApproveOutcome.CompositionStale;
            }

            var approved = await db.CalcSubjectPeriods
                .Where(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey
                            && p.Status == CalcSubjectPeriodStatus.Open && p.LastRunId != null)
                .ExecuteUpdateAsync(
                    s => s.SetProperty(p => p.Status, CalcSubjectPeriodStatus.Approved)
                          .SetProperty(p => p.ApprovedAt, utcNow)
                          .SetProperty(p => p.ApprovedByUserId, userId),
                    ct)
                .ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            return approved == 1 ? CalcSubjectApproveOutcome.Approved : CalcSubjectApproveOutcome.NotCalculated;
        });

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectOwnerProject>> OwnerProjectsAsync(int subjectId, CancellationToken ct)
        => await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                orderby p.Id
                select new CalcSubjectOwnerProject(
                    p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.WindowOffsetDays, p.Status, p.IsArchiving))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<CalcSubjectReopenedPeriod?> ReopenPeriodAsync(
        int subjectId, int periodKey, int userId, string reason, DateTime utcNow, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "ReopenPeriodAsync called outside a transaction: the period row lock would be released immediately.");

        // Той самий блок, що в погодженні й записі прогону: повернення серіалізується з ними на рядку періоду.
        var period = await db.CalcSubjectPeriods
            .FromSql($"""
                SELECT * FROM calc.CalcSubjectPeriod WITH (UPDLOCK, HOLDLOCK)
                 WHERE CalcSubjectId = {subjectId} AND PeriodKey = {periodKey}
                """)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (period is null)
        {
            return null;
        }

        // Відстежений раніше екземпляр міг застаріти — стан беремо з бази під блоком.
        await db.Entry(period).ReloadAsync(ct).ConfigureAwait(false);
        if (!period.IsApproved)
        {
            return null;
        }

        var before = new CalcSubjectReopenedPeriod(period.ApprovedAt, period.ApprovedByUserId);
        period.Reopen(userId, utcNow, reason);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return before;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectSourceYear>> ListSourceYearsAsync(int subjectId, CancellationToken ct)
    {
        var rows = await (
                from x in db.CalcSubjectSourceProjects.AsNoTracking()
                where x.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on x.ProjectId equals p.Id
                orderby x.Year
                select new { x.Year, x.ProjectId, p.Code, Archived = p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var approved = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId && p.Status == CalcSubjectPeriodStatus.Approved)
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var perYear = approved.GroupBy(k => k / 100).ToDictionary(g => g.Key, g => g.Count());
        return [.. rows.Select(r => new CalcSubjectSourceYear(r.Year, r.ProjectId, r.Code, r.Archived, perYear.GetValueOrDefault(r.Year)))];
    }

    /// <inheritdoc />
    public async Task<CalcSubjectSourceCandidate?> FindSourceCandidateAsync(int projectId, CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => new CalcSubjectSourceCandidate(
                p.Id, p.Code, p.Year, p.PeriodStart, p.PeriodEnd, p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectSourceCandidate>> ListSourceCandidatesAsync(CancellationToken ct)
        => await db.Projects.AsNoTracking()
            .Where(p => p.Status != Domain.Enums.ProjectStatus.Archived && !p.IsArchiving)
            .OrderBy(p => p.Code)
            .Select(p => new CalcSubjectSourceCandidate(p.Id, p.Code, p.Year, p.PeriodStart, p.PeriodEnd, false))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> LockApprovedPeriodsOfYearAsync(int subjectId, int year, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "LockApprovedPeriodsOfYearAsync called outside a transaction: the year periods lock would be released immediately.");

        // Блок діапазону місяців року до кінця транзакції: погодження місяця (UPDLOCK рядка періоду) чекає на нього.
        var (from, to) = (year * 100, (year * 100) + 99);
        var periods = await db.CalcSubjectPeriods
            .FromSql($"""
                SELECT * FROM calc.CalcSubjectPeriod WITH (HOLDLOCK)
                 WHERE CalcSubjectId = {subjectId} AND PeriodKey BETWEEN {from} AND {to}
                """)
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. periods.Where(p => p.IsApproved).Select(p => p.PeriodKey).Order()];
    }

    /// <inheritdoc />
    public async Task<int?> SetSourceYearAsync(int subjectId, short year, int projectId, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("SetSourceYearAsync called outside a transaction.");

        var before = await db.CalcSubjectSourceProjects.AsNoTracking()
            .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
            .Select(x => (int?)x.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (before is null)
        {
            var added = db.CalcSubjectSourceProjects.Add(new CalcSubjectSourceProject(subjectId, year, projectId));
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
            catch (DbUpdateException ex) when (SqlConflict.ViolatesIndex(ex, "'PK_CalcSubjectSourceProject'"))
            {
                // ⛔ Гонка двох перших записів на рік: обидва прочитали «запису немає», другого відбив первинний ключ.
                // Без цього — сирий DbUpdateException (голий 500). Конфлікт стану: 409, повтор уже побачить запис.
                added.State = EntityState.Detached;
                throw CalcSubjectService.SourceYearConcurrent(year);
            }
        }
        else if (before != projectId)
        {
            await db.CalcSubjectSourceProjects
                .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.ProjectId, projectId), ct)
                .ConfigureAwait(false);
        }

        return before;
    }

    /// <inheritdoc />
    public async Task<int?> RemoveSourceYearAsync(int subjectId, short year, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException("RemoveSourceYearAsync called outside a transaction.");

        var before = await db.CalcSubjectSourceProjects.AsNoTracking()
            .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
            .Select(x => (int?)x.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (before is not null)
        {
            await db.CalcSubjectSourceProjects
                .Where(x => x.CalcSubjectId == subjectId && x.Year == year)
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        return before;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectResultRow>> ReadResultsAsync(
        int subjectId, int periodKey, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        var rows = await (
                from r in db.CalculationResults.AsNoTracking()
                join run in db.CalculationRuns.AsNoTracking() on r.CalculationRunId equals run.Id
                join u in db.Units.AsNoTracking() on r.UnitId equals u.Id
                where r.PeriodKey == periodKey && r.CalcSubjectId == subjectId
                      && run.Status == CalculationRun.CurrentStatus && run.CalcSubjectId == subjectId
                      && r.Kind == Domain.Enums.CalculationResultKind.Output
                orderby r.SourceRowKey, r.OutputCode
                select new CalcSubjectResultRow(r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.MethodologyVersionId, u.Code))
            .Take(maxRows)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return rows;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ fx-calc-subject-recalc-triggers: ребра — <c>cfg.RegistryUse</c> версій І виведені зі скрипта
    /// (<see cref="CalcSubjectInputEdges"/>): версія, якій ребер не записали (провізія до AC-1), однаково видна. Записи довідників —
    /// один запит (ефективне вікно й відбиток значень, <see cref="EntryFactsAsync"/>), документи-джерела — раз на рік.
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, string>> CompositionStampsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var inputs = await InputsAsync(subjectId, periodKeys, withChanges: false, ct).ConfigureAwait(false);
        return inputs is null
            ? new Dictionary<int, string>()
            : periodKeys.Distinct().ToDictionary(
                p => p, p => CalcSubjectInputStamp.Compute(
                    p, inputs.Value.RegistryIds, inputs.Value.Entries, inputs.Value.Sources, inputs.Value.References));
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, DateTime>> LastInputChangesAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var inputs = await InputsAsync(subjectId, periodKeys, withChanges: true, ct).ConfigureAwait(false);
        var result = new Dictionary<int, DateTime>();
        if (inputs is null)
        {
            return result;
        }

        foreach (var period in periodKeys.Distinct())
        {
            if (CalcSubjectInputStamp.LastChange(period, inputs.Value.Entries, inputs.Value.Sources, inputs.Value.References) is { } last)
            {
                result[period] = last;
            }
        }

        return result;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Дешевий шлях спершу: заміщені версії лише методологій суб'єкта (своєї й правил потоку); немає — результати не читаються
    /// (прохід кожні 10 хв). Версія лише виведена з обігу без наступниці від тієї ж дати — не «заміщена»: перерахунок дав би
    /// рядки без версії замість чисел.
    /// </remarks>
    public async Task<CalcSubjectSupersededPeriods> PeriodsOnSupersededVersionsAsync(
        int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0)
        {
            return CalcSubjectSupersededPeriods.None;
        }

        var methodologyIds = await SubjectMethodologyIdsAsync(subjectId, ct).ConfigureAwait(false);
        var superseded = await db.MethodologyVersions.AsNoTracking()
            .Where(v => methodologyIds.Contains(v.MethodologyId)
                        && v.Status == Domain.Enums.TemplateVersionStatus.Deprecated
                        && db.MethodologyVersions.Any(n => n.MethodologyId == v.MethodologyId
                                                           && n.Status == Domain.Enums.TemplateVersionStatus.Published
                                                           && n.EffectiveFrom == v.EffectiveFrom))
            .Select(v => v.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (superseded.Count == 0)
        {
            return CalcSubjectSupersededPeriods.None;
        }

        var mark = await VersionMarkAsync(methodologyIds, ct).ConfigureAwait(false);

        // Лише відкриті періоди: погоджений не перераховується (B69) — його читати не треба.
        var openKeys = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId && p.Status != CalcSubjectPeriodStatus.Approved && periodKeys.Contains(p.PeriodKey))
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        // ✎ огляд #1174 MED-1: прогін Running уже має Id, але ще не Current — його завершення не міняє «макс. Id». Тому в відбитку
        // ще й кількість Running і макс. Id Current, а при Running «чисто» не запам'ятовується взагалі.
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(run => run.CalcSubjectId == subjectId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Latest = g.Max(x => x.Id),
                Running = g.Count(x => x.Status == "Running"),
                CurrentMax = g.Where(x => x.Status == CalculationRun.CurrentStatus).Max(x => (long?)x.Id) ?? 0L,
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var inFlight = runs?.Running ?? 0;
        var fingerprint = string.Join(
            '|',
            string.Join(',', superseded.Order()),
            mark,
            runs?.Latest ?? 0,
            runs?.CurrentMax ?? 0,
            inFlight,
            string.Join(',', openKeys.Order()));
        if (openKeys.Count == 0 || _supersededMemo.IsClean(subjectId, fingerprint))
        {
            return new CalcSubjectSupersededPeriods(new HashSet<int>(), mark);
        }

        _supersededMemo.CountRead();
        var periods = await (
                from r in db.CalculationResults.AsNoTracking()
                join run in db.CalculationRuns.AsNoTracking() on r.CalculationRunId equals run.Id
                where r.CalcSubjectId == subjectId && run.CalcSubjectId == subjectId && run.Status == CalculationRun.CurrentStatus
                      && openKeys.Contains(r.PeriodKey) && superseded.Contains(r.MethodologyVersionId)
                select r.PeriodKey)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (periods.Count == 0 && inFlight == 0)
        {
            _supersededMemo.MarkClean(subjectId, fingerprint);
        }
        else
        {
            _supersededMemo.Forget(subjectId);
        }

        return new CalcSubjectSupersededPeriods(periods.ToHashSet(), mark);
    }

    /// <summary>Методології суб'єкта: своя й правил потоку.</summary>
    private Task<List<int>> SubjectMethodologyIdsAsync(int subjectId, CancellationToken ct)
        => db.CalcSubjectMethodologyRules.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .Select(r => r.MethodologyId)
            .Union(db.CalcSubjects.AsNoTracking().Where(s => s.Id == subjectId && s.MethodologyId != null).Select(s => s.MethodologyId!.Value))
            .ToListAsync(ct);

    /// <summary>✎ fx-flert-fg-new-version (MED-1): позначка набору версій — найбільший Id ОПУБЛІКОВАНОЇ версії методологій суб'єкта.</summary>
    private async Task<int> VersionMarkAsync(List<int> methodologyIds, CancellationToken ct)
        => await db.MethodologyVersions.AsNoTracking()
            .Where(v => methodologyIds.Contains(v.MethodologyId) && v.Status == Domain.Enums.TemplateVersionStatus.Published)
            .Select(v => (int?)v.Id)
            .MaxAsync(ct)
            .ConfigureAwait(false) ?? 0;

    /// <summary>
    /// Входи суб'єкта: довідники (ребра й <c>REG*</c>), їхні записи (кеш), документи-джерела років періодів і (✎ calc-pi-2b)
    /// рядки довідкових потоків <c>STREAMVALUE</c> з часом до кінця найпізнішого періоду.
    /// </summary>
    private async Task<(List<int> RegistryIds, IReadOnlyList<CalcSubjectRegistryEntryFact> Entries, List<CalcSubjectSourceDocumentFact> Sources, List<CalcSubjectReferenceRowFact> References)?>
        InputsAsync(int subjectId, IReadOnlyCollection<int> periodKeys, bool withChanges, CancellationToken ct)
    {

        var resolved = await ResolveRegistryInputsAsync(subjectId, periodKeys.Count == 0, ct).ConfigureAwait(false);
        if (resolved is null)
        {
            return null;
        }

        var (subject, edges, registryIds) = resolved.Value;

        var entries = await EntryFactsAsync(registryIds, ct).ConfigureAwait(false);

        var sources = new List<CalcSubjectSourceDocumentFact>();
        var templates = edges.Where(e => e.Kind == CalcSubjectEdgeKind.SourceDocument).Select(e => e.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (templates.Count > 0 && sourceDocuments is not null)
        {
            // ✎ project-window (§7.7): проєкт документів — за РОКОМ періоду (calc.CalcSubjectSourceProject); року без запису
            // документи не читаються взагалі (запуск такого періоду відмовляє — SourceProjectAsync).
            var years = periodKeys.Select(p => p / 100).Distinct().ToList();
            var yearKeys = years.Select(y => (short)Math.Clamp(y, short.MinValue, short.MaxValue)).ToList();
            var projects = await db.CalcSubjectSourceProjects.AsNoTracking()
                .Where(x => x.CalcSubjectId == subjectId && yearKeys.Contains(x.Year))
                .ToDictionaryAsync(x => (int)x.Year, x => x.ProjectId, ct)
                .ConfigureAwait(false);
            foreach (var year in years)
            {
                if (!projects.TryGetValue(year, out var projectId))
                {
                    continue;
                }

                foreach (var template in templates)
                {
                    sources.Add(new CalcSubjectSourceDocumentFact(
                        template, year, await sourceDocuments.GetAsync(projectId, template, year, ct).ConfigureAwait(false))
                    {
                        LastChangedAt = withChanges
                            ? await sourceDocuments.LastChangedAtAsync(projectId, template, year, ct).ConfigureAwait(false)
                            : null,

                        // ✎ fx-calc-subject-approve-trigger (AC-1): затвердження місяця документа-джерела — у штамп періоду.
                        ApprovedParts = withChanges
                            ? null
                            : await sourceDocuments.ApprovedPartsAsync(projectId, template, year, ct).ConfigureAwait(false),
                    });
                }
            }
        }

        // ✎ calc-pi-2b (item 7): ребро ReferenceStream — рядки довідкових потоків (без власних рядків суб'єкта), час до першого
        // дня після найпізнішого періоду; кожен період бере свою частину (CalcSubjectInputStamp.Compute).
        var references = new List<CalcSubjectReferenceRowFact>();
        string[] streams = [.. edges.Where(e => e.Kind == CalcSubjectEdgeKind.ReferenceStream).Select(e => e.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase)];
        if (streams.Length > 0)
        {
            var last = periodKeys.Max();
            var until = new DateTime(last / 100, last % 100, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMonths(1);
            references = await (
                    from row in db.CalcSubjectSourceRows.AsNoTracking()
                    join stream in db.CalcSubjects.AsNoTracking() on row.CalcSubjectId equals stream.Id
                    // ✎ PERF-2: AsOfTime = COALESCE(RowDate, SourceTime) — той самий вираз (штамп незмінний), шуканий і покритий
                    // індексом IX_CalcSubjectSourceRow_AsOf: ValuesJson не читається.
                    where streams.Contains(stream.Code) && stream.Id != subjectId && row.AsOfTime < until
                    select new CalcSubjectReferenceRowFact(
                        stream.Code, row.RowKey, row.AsOfTime, row.SourceTime, row.ValuesHash, row.SyncedAt))
                .ToListAsync(ct)
                .ConfigureAwait(false);
        }

        return (registryIds, entries, sources, references);
    }

    /// <inheritdoc />
    public async Task<bool> ReadsAnyRegistryAsync(int subjectId, IReadOnlyCollection<int> registryIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registryIds);
        var resolved = await ResolveRegistryInputsAsync(subjectId, false, ct).ConfigureAwait(false);
        return resolved is { } r && r.RegistryIds.Exists(registryIds.Contains);
    }

    private sealed record SubjectHead(int? MethodologyId);

    /// <summary>
    /// ✎ fx-low-followups-1312: довідники входів суб'єкта (ребра <c>cfg.RegistryUse</c> версій і <c>REG*</c> скриптів) — спільне
    /// для штампа (<see cref="InputsAsync"/>) і дешевого питання «чи читає суб'єкт довідник» (<see cref="ReadsAnyRegistryAsync"/>).
    /// </summary>
    private async Task<(SubjectHead Subject, List<CalcSubjectInputEdge> Edges, List<int> RegistryIds)?> ResolveRegistryInputsAsync(
        int subjectId, bool noPeriods, CancellationToken ct)
    {
        var subject = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == subjectId)
            .Select(s => new SubjectHead(s.MethodologyId))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (subject is null || noPeriods)
        {
            return null;
        }

        // Методологія суб'єкта і методології правил потоку (рядок потоку рахує та, чиє правило збіглося).
        var methodologyIds = await db.CalcSubjectMethodologyRules.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .Select(r => r.MethodologyId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (subject.MethodologyId is { } own)
        {
            methodologyIds.Add(own); // ✎ calc-pi-2b: довідковий потік методології не має
        }

        var versions = await db.MethodologyVersions.AsNoTracking()
            .Where(v => methodologyIds.Contains(v.MethodologyId)
                        && (v.Status == Domain.Enums.TemplateVersionStatus.Published
                            || v.Status == Domain.Enums.TemplateVersionStatus.Deprecated))
            .Select(v => new { v.Id, v.Engine, v.ScriptText, v.NumericMode, v.Level, v.MethodologyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var libraries = await db.Methodologies.AsNoTracking()
            .Where(m => methodologyIds.Contains(m.Id) && m.Kind == Domain.Enums.MethodologyKind.Library)
            .Select(m => m.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var edges = versions
            .Where(v => v.Engine == Domain.Enums.MethodologyEngine.Script && v.ScriptText is not null)
            .SelectMany(v => CalcSubjectInputEdges.FromScript(
                v.ScriptText!, v.NumericMode, libraries.Contains(v.MethodologyId), v.Level == Domain.Enums.CalculationLevel.Module))
            .ToList();
        var registryCodes = edges.Where(e => e.Kind == CalcSubjectEdgeKind.Registry).Select(e => e.Code)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var versionIds = versions.Select(v => v.Id).ToList();
        var registryIds = await db.RegistryDefs.AsNoTracking()
            .Where(rd => registryCodes.Contains(rd.Code)
                         || db.RegistryUses.Any(u => u.SourceKind == Domain.Entities.Configuration.RegistryUse.MethodologyVersionSource
                                                     && u.RegistryDefId == rd.Id
                                                     && versionIds.Contains(u.SourceId)))
            .Select(rd => rd.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return (subject, edges, registryIds);
    }

    /// <summary>
    /// ✎ огляд #1111 №2: записи довідників через спільний кеш процесу (<see cref="CalcSubjectRegistryFactsCache"/>): прохід,
    /// прогін і сторінка періодів перевіряють лише токени; повне читання — тільки довідника, що змінився.
    /// </summary>
    private async Task<IReadOnlyList<CalcSubjectRegistryEntryFact>> EntryFactsAsync(List<int> registryIds, CancellationToken ct)
    {
        if (registryIds.Count == 0)
        {
            return [];
        }

        // ✎ огляд #1111 №2: токени — два агреговані запити; записи читаються лише для довідників, чий токен змінився.
        // ✎ PERF-5: в області проходу — раз на прохід (усі довідники одразу), далі зі спільної області.
        if (_shared is { } shared)
        {
            shared.Tokens ??= await ReadTokensAsync(null, ct).ConfigureAwait(false);
            return await FactsByTokensAsync(registryIds, shared.Tokens, ct).ConfigureAwait(false);
        }

        return await FactsByTokensAsync(registryIds, await ReadTokensAsync(registryIds, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
    }

    /// <summary>Токени довідників: <paramref name="registryIds"/> — лише ці; <c>null</c> — усі (область проходу).</summary>
    private async Task<RegistryTokens> ReadTokensAsync(List<int>? registryIds, CancellationToken ct)
    {
        var entriesToken = await db.Database
            .SqlQuery<TokenRow>($"""
                SELECT 0 AS RegistryDefId, COUNT_BIG(*) AS Cnt,
                       ISNULL(SUM(DATEDIFF_BIG(millisecond, CAST('2000-01-01' AS datetime2(3)), e.PeriodStart)), 0) AS Ticks
                  FROM dic.RegistryEntry e
                """)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        var values = db.Database
            .SqlQuery<TokenRow>($"""
                SELECT e.RegistryDefId AS RegistryDefId, COUNT_BIG(*) AS Cnt,
                       SUM(DATEDIFF_BIG(millisecond, CAST('2000-01-01' AS datetime2(3)), x.PeriodStart)) AS Ticks
                  FROM dic.RegistryValue x
                  JOIN dic.RegistryEntry e ON e.Id = x.RegistryEntryId
                 GROUP BY e.RegistryDefId
                """);
        if (registryIds is not null)
        {
            values = values.Where(t => registryIds.Contains(t.RegistryDefId));
        }

        var valueTokens = (await values.ToListAsync(ct).ConfigureAwait(false)).ToDictionary(t => t.RegistryDefId);
        return new RegistryTokens(entriesToken, valueTokens);
    }

    /// <summary>Записи довідників за токенами: з кешу процесу, перечитуються лише довідники зі зміненим токеном.</summary>
    private async Task<IReadOnlyList<CalcSubjectRegistryEntryFact>> FactsByTokensAsync(
        List<int> registryIds, RegistryTokens read, CancellationToken ct)
    {
        var (entriesToken, valueTokens) = (read.Entries, read.Values);
        var tokens = registryIds.Distinct().ToDictionary(
            id => id,
            id => string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"{entriesToken.Cnt}:{entriesToken.Ticks}|{valueTokens.GetValueOrDefault(id)?.Cnt ?? 0}:{valueTokens.GetValueOrDefault(id)?.Ticks ?? 0}"));

        var result = new List<CalcSubjectRegistryEntryFact>();
        var missing = new List<int>();
        foreach (var (id, token) in tokens)
        {
            if (_facts.TryGet(id, token, out var cached))
            {
                result.AddRange(cached);
            }
            else
            {
                missing.Add(id);
            }
        }

        if (missing.Count > 0)
        {
            var loaded = await LoadEntryFactsAsync(missing, ct).ConfigureAwait(false);
            foreach (var id in missing)
            {
                var own = loaded.Where(f => f.RegistryDefId == id).ToList();
                _facts.Put(id, tokens[id], own);
                result.AddRange(own);
            }
        }

        return result;
    }

    /// <summary>
    /// Записи довідників з ЕФЕКТИВНИМ вікном (власне ∩ батька ∩ записів, на які посилаються поля первинного ключа довідника) і
    /// відбитком значень (кількість, сума моментів системної історії в мс).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>MAX(ValidFrom)</c> / <c>MIN(ValidTo)</c> ігнорують <c>NULL</c> — це і є перетин вікон («без межі» не звужує).
    /// Момент системної історії рядка значення лише росте з кожною правкою (SQL Server відмовляє в зміні з ранішим моментом),
    /// тож сума змінюється з будь-якою правкою, вставкою чи видаленням значення.
    /// <para>
    /// ✎ integ-recalc-coalesce (D1, п. 3): агрегати значень і ключа — групуванням один раз (з'єднання за записом), а не
    /// <c>OUTER APPLY</c> на кожен запис: план сканував <c>cfg.RegistryKeyDef</c> і робочу таблицю на кожен із ~27,5 тис. записів
    /// (копія: ~890 тис. логічних читань, 2,2 с CPU → ~5,4 тис., 0,56 с; результат той самий — EXCEPT в обидва боки 0 рядків).
    /// </para>
    /// </remarks>
    private async Task<List<CalcSubjectRegistryEntryFact>> LoadEntryFactsAsync(List<int> registryIds, CancellationToken ct)
    {
        var rows = await db.Database
            .SqlQuery<EntryFactRow>(EntryFactsSql(registryIds))
            .Where(r => registryIds.Contains(r.RegistryDefId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(r => new CalcSubjectRegistryEntryFact(
            r.EntryId,
            r.RegistryDefId,
            r.Code,
            r.IsActive,
            r.IsDeleted,
            r.ParentEntryId,
            Latest(r.ValidFrom, r.ParentFrom, r.KeyFrom),
            Earliest(r.ValidTo, r.ParentTo, r.KeyTo),
            r.ValueCount,
            r.ValueTicks)
        {
            LastChangedAt = new[] { r.EntryChanged, r.ParentChanged, r.ValueChanged, r.KeyChanged }.Max() is { } changed
                ? DateTime.SpecifyKind(changed, DateTimeKind.Utc)
                : null,
        })];
    }

    /// <summary>
    /// Текст запиту відбитку записів довідників (див. <see cref="LoadEntryFactsAsync"/>; фільтр самих записів за
    /// <paramref name="registryIds"/> — зовнішній <c>Where</c> там).
    /// </summary>
    /// <remarks>
    /// ✎ lane/all1218-recalc-fix (огляд L #1312): фільтр довідників — усередині агрегату КЛЮЧА (<c>kd.RegistryDefId</c>,
    /// <c>cfg</c> мала; перелік — один параметр JSON (<c>OPENJSON</c>; не ключ партиції)).
    /// Агрегат ЗНАЧЕНЬ лишається одним скануванням <c>dic.RegistryValue</c> свідомо: індексу з <c>PeriodStart</c> немає, тож
    /// фільтр за записами запитаних довідників не дає пошуку, а додає з'єднання з <c>dic.RegistryEntry</c> — заміряно на копії
    /// (79 довідників, 97 тис. значень): усі довідники 3,5k → 5,5k reads, CPU 0,6 → 0,9 с; один великий 3,2k → 4,6k reads.
    /// Варіант лише з фільтром ключа — не гірший за попередній на всіх наборах. Семантику зі старим <c>OUTER APPLY</c> на запис
    /// звіряє <c>CalcSubjectEntryFactsQueryTests</c>.
    /// </remarks>
    internal static FormattableString EntryFactsSql(IReadOnlyCollection<int> registryIds)
    {
        var ids = System.Text.Json.JsonSerializer.Serialize(registryIds);
        return $"""
                SELECT CAST(e.Id AS bigint) AS EntryId, CAST(e.RegistryDefId AS int) AS RegistryDefId, e.Code, e.IsActive, e.IsDeleted, CAST(e.ParentEntryId AS bigint) AS ParentEntryId,
                       e.ValidFrom, e.ValidTo, p.ValidFrom AS ParentFrom, p.ValidTo AS ParentTo, k.KeyFrom, k.KeyTo,
                       CAST(ISNULL(v.Cnt, 0) AS bigint) AS ValueCount, CAST(ISNULL(v.Ticks, 0) AS bigint) AS ValueTicks,
                       e.PeriodStart AS EntryChanged, p.PeriodStart AS ParentChanged, v.Changed AS ValueChanged, k.KeyChanged
                  FROM dic.RegistryEntry e
                  LEFT JOIN dic.RegistryEntry p ON p.Id = e.ParentEntryId
                  LEFT JOIN (SELECT x.RegistryEntryId, COUNT_BIG(*) AS Cnt,
                                    SUM(DATEDIFF_BIG(millisecond, CAST('2000-01-01' AS datetime2(3)), x.PeriodStart)) AS Ticks,
                                    MAX(x.PeriodStart) AS Changed
                               FROM dic.RegistryValue x
                              GROUP BY x.RegistryEntryId) v ON v.RegistryEntryId = e.Id
                  LEFT JOIN (SELECT kv.RegistryEntryId, kd.RegistryDefId,
                                    MAX(r.ValidFrom) AS KeyFrom, MIN(r.ValidTo) AS KeyTo, MAX(r.PeriodStart) AS KeyChanged
                               FROM cfg.RegistryKeyDef kd
                               JOIN cfg.RegistryKeyField kf ON kf.RegistryKeyDefId = kd.Id
                               JOIN dic.RegistryValue kv ON kv.RegistryFieldDefId = kf.RegistryFieldDefId
                               JOIN dic.RegistryEntry r ON r.Id = kv.ValueRefEntryId
                              WHERE kd.IsPrimary = 1 AND kd.IsActive = 1
                                AND kd.RegistryDefId IN (SELECT CAST(j.[value] AS int) FROM OPENJSON({ids}) AS j)
                              GROUP BY kv.RegistryEntryId, kd.RegistryDefId) k ON k.RegistryEntryId = e.Id AND k.RegistryDefId = e.RegistryDefId
            """;
    }

    /// <summary>Найпізніша з відомих дат (<c>null</c> — «без межі», не звужує).</summary>
    private static DateOnly? Latest(params DateOnly?[] dates)
    {
        DateOnly? result = null;
        foreach (var date in dates)
        {
            if (date is { } d && (result is null || d > result))
            {
                result = d;
            }
        }

        return result;
    }

    /// <summary>Найраніша з відомих дат (<c>null</c> — «без межі», не звужує).</summary>
    private static DateOnly? Earliest(params DateOnly?[] dates)
    {
        DateOnly? result = null;
        foreach (var date in dates)
        {
            if (date is { } d && (result is null || d < result))
            {
                result = d;
            }
        }

        return result;
    }

    /// <summary>Рядок запиту записів довідників (властивості — за іменами колонок; запис — рівність за значенням для звірки в тестах).</summary>
    internal sealed record EntryFactRow
    {
        public long EntryId { get; init; }

        public int RegistryDefId { get; init; }

        public string Code { get; init; } = string.Empty;

        public bool IsActive { get; init; }

        public bool IsDeleted { get; init; }

        public long? ParentEntryId { get; init; }

        public DateOnly? ValidFrom { get; init; }

        public DateOnly? ValidTo { get; init; }

        public DateOnly? ParentFrom { get; init; }

        public DateOnly? ParentTo { get; init; }

        public DateOnly? KeyFrom { get; init; }

        public DateOnly? KeyTo { get; init; }

        public long ValueCount { get; init; }

        public long ValueTicks { get; init; }

        public DateTime? EntryChanged { get; init; }

        public DateTime? ParentChanged { get; init; }

        public DateTime? ValueChanged { get; init; }

        public DateTime? KeyChanged { get; init; }
    }

    /// <summary>✎ PERF-5: прочитані токени — записів (усі довідники) і значень за довідником.</summary>
    private sealed record RegistryTokens(TokenRow Entries, Dictionary<int, TokenRow> Values);

    /// <summary>✎ PERF-5: область спільних токенів проходу; закриття повертає читання токенів щоразу.</summary>
    private sealed class SharedTokens(CalcSubjectStore owner) : IDisposable
    {
        public RegistryTokens? Tokens { get; set; }

        public void Dispose()
        {
            if (ReferenceEquals(owner._shared, this))
            {
                owner._shared = null;
            }
        }
    }

    /// <summary>Токен довідника: кількість рядків і сума моментів системної історії (мс).</summary>
    private sealed class TokenRow
    {
        public int RegistryDefId { get; init; }

        public long Cnt { get; init; }

        public long Ticks { get; init; }
    }

    /// <inheritdoc />
    public async Task<bool> BackfillCompositionStampAsync(int subjectId, int periodKey, string? expected, string stamp, CancellationToken ct)
        => await db.CalcSubjectPeriods
            .Where(p => p.CalcSubjectId == subjectId && p.PeriodKey == periodKey && p.CompositionStamp == expected)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.CompositionStamp, stamp), ct)
            .ConfigureAwait(false) == 1;

    /// <inheritdoc />
    /// <remarks>✎ fx-flert-fg-new-version (MED-1): поруч зі штампом — позначка версій (<see cref="VersionMarkAsync"/>): прохід
    /// повторює період на заміщеній версії один раз на кожну нову версію, а не щоразу.</remarks>
    public async Task RecordAttemptStampAsync(long runId, string stamp, CancellationToken ct)
    {
        var subjectId = await db.CalculationRuns.AsNoTracking().Where(r => r.Id == runId).Select(r => r.CalcSubjectId).FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var mark = subjectId is { } id ? await VersionMarkAsync(await SubjectMethodologyIdsAsync(id, ct).ConfigureAwait(false), ct).ConfigureAwait(false) : 0;
        var json = AttemptJson(stamp, mark);
        await db.CalculationRuns
            .Where(r => r.Id == runId && r.CalcSubjectId != null)
            .ExecuteUpdateAsync(s => s.SetProperty(r => r.SourceStateJson, json), ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<string?> FailedAttemptStampAsync(int subjectId, int periodKey, CancellationToken ct)
        => (await FailedAttemptAsync(subjectId, periodKey, ct).ConfigureAwait(false)).Stamp;

    /// <inheritdoc />
    public async Task<int?> FailedAttemptVersionMarkAsync(int subjectId, int periodKey, CancellationToken ct)
        => (await FailedAttemptAsync(subjectId, periodKey, ct).ConfigureAwait(false)).VersionMark;

    private async Task<(string? Stamp, int? VersionMark)> FailedAttemptAsync(int subjectId, int periodKey, CancellationToken ct)
    {
        var last = await db.CalculationRuns
            .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey)
            .OrderByDescending(r => r.Id)
            .Select(r => new { r.Status, r.SourceStateJson })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (last is null || last.Status != "Failed" || last.SourceStateJson is null)
        {
            return (null, null);
        }

        using var doc = System.Text.Json.JsonDocument.Parse(last.SourceStateJson);
        var stamp = doc.RootElement.TryGetProperty(AttemptStampProperty, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;
        int? mark = doc.RootElement.TryGetProperty(AttemptVersionMarkProperty, out var m) && m.ValueKind == System.Text.Json.JsonValueKind.Number
            ? m.GetInt32()
            : null;
        return (stamp, mark);
    }

    private const string AttemptStampProperty = "compositionStamp";

    private const string AttemptVersionMarkProperty = "versionMark";

    private static string AttemptJson(string stamp, int versionMark)
        => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object> { [AttemptStampProperty] = stamp, [AttemptVersionMarkProperty] = versionMark });

    /// <inheritdoc />
    /// <remarks>
    /// ✎ project-window (етап 4d, §7.5): те саме правило, що в синку (<see cref="Application.Calculations.Subjects.CalcSubjectSync.StreamOwner.WithoutProject"/>),
    /// на прив'язках суб'єкта; дати, правила й стан — з проєктів (живі). Без прив'язок під новими правилами — нічого.
    /// </remarks>
    public async Task<IReadOnlySet<int>> PeriodsWithoutProjectAsync(int subjectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var result = new HashSet<int>();
        if (periodKeys.Count == 0)
        {
            return result;
        }

        var rows = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                select new { l.ProjectId, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.StreamEnforcement, p.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (!rows.Any(r => r.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced))
        {
            return result;
        }

        List<CalcSubjectProjectLink> links =
        [
            .. rows.Select(r => new CalcSubjectProjectLink(r.ProjectId, r.Code, r.PeriodStart, r.PeriodEnd, r.TimeZoneId, 0, 0, 0, [])
            {
                Enforced = r.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced,
                Draft = r.Status == Domain.Enums.ProjectStatus.Draft,
            }),
        ];
        result.UnionWith(periodKeys.Where(k => Application.Calculations.Subjects.CalcSubjectSync.StreamOwner.WithoutProject(k, links)));
        return result;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectExportRow>> ReadExportAsync(
        int periodKey, int? subjectId, int maxRows, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRows);

        // Вид звітів, а не власний запит: експорт екрана й звіт SSRS бачать ті самі рядки (лише актуальні прогони).
        var rows = await db.Database
            .SqlQuery<ExportRow>($"""
                SELECT CalcSubjectId, SubjectCode, SubjectName, PeriodKey, PeriodStatus, SourceRowKey, OutputCode, [Value],
                       UnitCode, MethodologyCode, MethodologyVersion
                  FROM rpt.v_FlaringResults
                """)
            .Where(r => r.PeriodKey == periodKey && (subjectId == null || r.CalcSubjectId == subjectId))
            .OrderBy(r => r.SubjectCode).ThenBy(r => r.SourceRowKey).ThenBy(r => r.OutputCode)
            .Take(maxRows)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => new CalcSubjectExportRow(
            r.SubjectCode, r.SubjectName, r.PeriodKey, r.PeriodStatus, r.SourceRowKey, r.OutputCode, r.Value, r.UnitCode,
            r.MethodologyCode, r.MethodologyVersion))];
    }

    /// <summary>Рядок <c>rpt.v_FlaringResults</c> для <c>SqlQuery</c> (властивості — за іменами колонок).</summary>
    private sealed class ExportRow
    {
        public int CalcSubjectId { get; init; }

        public string SubjectCode { get; init; } = string.Empty;

        public string SubjectName { get; init; } = string.Empty;

        public int PeriodKey { get; init; }

        public string PeriodStatus { get; init; } = string.Empty;

        public string? SourceRowKey { get; init; }

        public string OutputCode { get; init; } = string.Empty;

        public decimal Value { get; init; }

        public string UnitCode { get; init; } = string.Empty;

        public string MethodologyCode { get; init; } = string.Empty;

        public string MethodologyVersion { get; init; } = string.Empty;
    }

    /// <summary>Суб'єкти з кодами джерела й методології; фільтр за Id — до проєкції (record EF не транслює).</summary>
    private IQueryable<SubjectRow> Query(int? id = null)
        => from s in db.CalcSubjects.AsNoTracking()
           where (id == null && s.DeletedAt == null) || s.Id == id // ✎ integ-source-delete-cascade: у переліку видалених немає
           join d in db.DataSources.AsNoTracking() on s.DataSourceId equals d.Id
           join m0 in db.Methodologies.AsNoTracking() on s.MethodologyId equals (int?)m0.Id into ms
           from m in ms.DefaultIfEmpty()
           select new SubjectRow(
               s, d.Code, d.Transport, m != null ? m.Code : string.Empty,
               db.CalcSubjects.Any(b => s.Code == b.Code + CalcSubject.ShadowSuffix));

    private static CalcSubjectInfo Info(SubjectRow row)
        => new(
            row.Subject.Id,
            row.Subject.Code,
            row.Subject.Name,
            row.Subject.DataSourceId,
            row.DataSourceCode,
            row.Transport,
            row.Subject.SourceQuery,
            row.Subject.KeyColumns(),
            row.Subject.DateColumn,
            row.Subject.MethodologyId,
            row.MethodologyCode,
            row.Subject.Grain,
            row.Subject.SourceProjectId,
            row.Subject.IsActive)
        {
            SourceEntityId = row.Subject.SourceEntityId,
            IsShadow = row.IsShadow,
        };

    private static CalcSubjectPeriodInfo Info(CalcSubjectPeriod p)
        => new(p.PeriodKey, p.Status, p.LastRunId, p.SourceRows, p.ResultRows, p.CalculatedAt, p.ApprovedAt, p.ApprovedByUserId,
            p.CompositionStamp);

    private sealed record SubjectRow(
        CalcSubject Subject, string DataSourceCode, Domain.Enums.ExternalTransport Transport, string MethodologyCode, bool IsShadow);
}
