using Ecr.Application.Calculations.Subjects.CalcSubjectSync;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §3): сховище синку потоку й збережених рядків.
/// </summary>
/// <remarks>
/// ⛔ <see cref="CommitSyncAsync"/> — ✎ PERF-4: короткі транзакції під стратегією повторів EF (намір «брудні» → пакети рядків →
/// фінал з проблемами B69, станом і водяним знаком). Невдалий запис — водяний знак попередній, наступний синк перечитає ту саму
/// дельту й зійдеться до того самого стану. Погоджені періоди читаються в кожній транзакції (review LOW-2).
/// </remarks>
/// <param name="db">Контекст.</param>
/// <param name="subjects">Сховище потоків.</param>
/// <param name="windowDefaults">✎ project-window: системне типове зміщення вікна; <c>null</c> (тести) — 45.</param>
public sealed class CalcSubjectSyncStore(EcrDbContext db, ICalcSubjectStore subjects, IProjectWindowDefaults? windowDefaults = null)
    : ICalcSubjectSyncStore, ICalcSubjectRowSource
{
    private const int Chunk = 1000;


    /// <inheritdoc />
    public async Task<CalcSubjectStreamConfig?> FindStreamAsync(int subjectId, CancellationToken ct)
    {
        var info = await subjects.FindAsync(subjectId, ct).ConfigureAwait(false);
        if (info?.SourceEntityId is null)
        {
            return null;
        }

        var entity = await db.CalcSubjects.AsNoTracking().FirstAsync(s => s.Id == subjectId, ct).ConfigureAwait(false);
        var stream = entity.Stream()!;
        var view = await db.SourceEntities.AsNoTracking()
            .Where(e => e.Id == stream.SourceEntityId)
            .Select(e => new { e.Code, e.IsActive })
            .FirstAsync(ct)
            .ConfigureAwait(false);
        var slots = await db.CalcSubjectSlots.AsNoTracking()
            .Where(s => s.CalcSubjectId == subjectId)
            .OrderBy(s => s.Ordinal)
            .Select(s => new CalcSubjectSlotInfo(s.Ordinal, s.Name, s.DataType))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return new CalcSubjectStreamConfig(info, view.Code, stream, slots, await ProjectsAsync(subjectId, ct).ConfigureAwait(false))
        {
            SourceEntityActive = view.IsActive,
        };
    }

    /// <summary>Звʼязки потоку з проєктами: періоди й пояси — з проєктів (живі), фільтри — за порядком.</summary>
    /// <param name="subjectId">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<CalcSubjectProjectLink>> ProjectsAsync(int subjectId, CancellationToken ct)
    {
        // ✎ project-window: чинне зміщення вікна — COALESCE(власне, системне типове), типове прочитане раз на виклик.
        var systemDefault = await Application.Projects.ProjectWindowResolution
            .SystemOffsetDaysAsync(windowDefaults, ct).ConfigureAwait(false);
        var links = await (
                from l in db.CalcSubjectProjects.AsNoTracking()
                where l.CalcSubjectId == subjectId
                join p in db.Projects.AsNoTracking() on l.ProjectId equals p.Id
                orderby l.ProjectId
                select new
                {
                    l.ProjectId,
                    p.Code,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.TimeZoneId,
                    YearGraceOffsetDays = p.WindowOffsetDays ?? systemDefault,
                    l.OffsetBeforeDays,
                    l.OffsetAfterDays,
                    p.StreamEnforcement,
                    p.Status,
                    p.IsArchiving,
                    p.WindowOffsetDays,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var filters = await db.CalcSubjectProjectFilters.AsNoTracking()
            .Where(f => f.CalcSubjectId == subjectId)
            .OrderBy(f => f.ProjectId).ThenBy(f => f.Ordinal)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. links.Select(l => new CalcSubjectProjectLink(
            l.ProjectId, l.Code, l.PeriodStart, l.PeriodEnd, l.TimeZoneId, l.YearGraceOffsetDays, l.OffsetBeforeDays, l.OffsetAfterDays,
            [.. filters.Where(f => f.ProjectId == l.ProjectId).Select(f => new CalcSubjectRuleInfo(f.Ordinal, f.Column, f.Op, f.Value))])
        {
            Enforced = l.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced,

            // ✎ project-window (етап 4c): архів і кінець вікна проєкту — з того самого резолвера, що й решта продукту. Кінець
            // вікна рахується лише під новими правилами: під старими його ніхто не читає (і пояс старого запису не перевіряється).
            Archived = l.Status == Domain.Enums.ProjectStatus.Archived || l.IsArchiving,

            // ✎ project-window (етап 4d, рішення 23-A): чернетка — її місяці «без проєкту», доки проєкт не активовано.
            Draft = l.Status == Domain.Enums.ProjectStatus.Draft,
            WindowEndsAtUtc = l.StreamEnforcement == Domain.Enums.StreamEnforcement.Enforced
                ? Application.Projects.ProjectWindowResolver.Instance
                    .Resolve(new ProjectWindowFacts(l.PeriodStart, l.PeriodEnd, l.WindowOffsetDays, l.TimeZoneId), systemDefault)
                    .EndsAtUtc
                : null,
        })];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledAsync(CancellationToken ct)
    {
        var rows = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.IsActive && s.SourceEntityId != null && s.ScheduleCron != null)
            // fx-source-entity-active-toggle (огляд #1280): потік вимкненої сутності на старті не ставиться — кожен тик був би
            // відмовою ECR-CALC-0409; увімкнення сутності поставить його саме.
            .Where(s => db.SourceEntities.Any(e => e.Id == s.SourceEntityId && e.IsActive))
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.ScheduleCron })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => (r.Id, r.ScheduleCron!))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<(int SubjectId, string Cron)>> ListScheduledBySourceEntityAsync(int sourceEntityId, CancellationToken ct)
    {
        var rows = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.IsActive && s.SourceEntityId == sourceEntityId && s.ScheduleCron != null)
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.ScheduleCron })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. rows.Select(r => (r.Id, r.ScheduleCron!))];
    }

    /// <inheritdoc />
    public async Task<CalcSubjectSyncStateInfo?> FindSyncStateAsync(int subjectId, CancellationToken ct)
        => await db.CalcSubjectSyncStates.AsNoTracking()
            .Where(s => s.CalcSubjectId == subjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false) is { } state
            ? new CalcSubjectSyncStateInfo(
                state.RangeSignature, state.WatermarkModified, state.LastReconcileAt, state.LastSyncAt, state.LastStatus, state.SourceRows,
                state.DeletedRows, state.SkippedDeletes, state.DroppedSlots, state.ApprovedConflicts, state.Message)
            {
                DirtyPeriods = state.Dirty(),
                DeferredPeriods = state.Deferred(),
            }
            : null;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectRowHead>> ListRowHeadsAsync(int subjectId, CancellationToken ct)
        => await db.CalcSubjectSourceRows.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .Select(r => new CalcSubjectRowHead(r.RowKey, r.EventId, r.SourceTime, r.PeriodKey, r.ValuesHash))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>> ApprovedPeriodsAsync(int subjectId, CancellationToken ct)
        => (await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == subjectId && p.Status == CalcSubjectPeriodStatus.Approved)
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <inheritdoc />
    /// <remarks>
    /// ✎ PERF-4 (аудит calc-perf): запис — КІЛЬКА коротких транзакцій замість однієї на всю дельту: (1) намір — змінені періоди
    /// стають брудними ДО рядків; (2) пакети видалень і upsert по <see cref="Chunk"/> рядків — кожен у своїй транзакції; (3) фінал —
    /// проблеми B69, стан, брудні/відкладені і водяний знак. Одна транзакція тримала X-блокування на всіх змінених рядках потоку
    /// (до 200 тис.) і весь журнал до кінця: прогони, сторінки й звіти того самого потоку чекали весь запис, а великий журнал —
    /// відкат на хвилини.
    /// <para>
    /// ⛔ Чому перерваний запис безпечний. Водяний знак і підпис діапазону рухаються лише фіналом: наступний синк перечитає ту саму
    /// дельту, уже записані рядки мають той самий хеш (<see cref="SyncPlan.Delta"/> — «без змін»), видалені вже не серед голів —
    /// стан сходиться до того самого. Брудні періоди записано наміром ДО рядків: інакше період, чиї рядки встигли записатись, на
    /// повторному синку виглядав би незмінним, і прогону йому ніхто б не поставив. Зайвий брудний період (збій до запису) коштує
    /// лише зайвого прогону. Видалення приходять лише з повної ID-звірки (<see cref="SyncPlan.ReconcileIntervals"/>) — обрізаний чи
    /// невдалий перелік ID сюди видалень не дає.
    /// </para>
    /// <para>
    /// ⚠ Між пакетами інші читачі бачать частково записану дельту (прогін, що стартував посеред синку, порахує суміш) — період уже
    /// брудний, і після фіналу його прогін ставиться знову (новіший прогін заміщує старіший, <c>CompleteRunAsync</c>). Погоджені
    /// періоди перечитуються в КОЖНІЙ транзакції (review LOW-2): період, погоджений посеред синку, далі отримує лише проблеми.
    /// </para>
    /// </remarks>
    public async Task<CalcSubjectSyncCommit> CommitSyncAsync(CalcSubjectSyncWrite write, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(write);

        // 1. Намір: брудні — до рядків (див. remarks).
        if (write.ChangedPeriods is { Count: > 0 } changed)
        {
            await InTransactionAsync(
                async () =>
                {
                    var approved = Frozen(write, await ApprovedInTransactionAsync(write.SubjectId, ct).ConfigureAwait(false));
                    var state = await StateAsync(write.SubjectId, ct).ConfigureAwait(false);
                    state.SetPeriods(state.Dirty().Concat(changed).Where(p => !approved.Contains(p)), state.Deferred());
                    await db.SaveChangesAsync(ct).ConfigureAwait(false);
                    return 0;
                },
                ct).ConfigureAwait(false);
        }

        // 2. Пакети — кожен у своїй транзакції; повтор стратегії EF повторює лише свій пакет (запис за ключем — ідемпотентний).
        var conflicts = write.Conflicts.ToList();
        var deleted = 0;
        foreach (var keys in write.DeleteKeys.Chunk(Chunk))
        {
            var (count, missing) = await InTransactionAsync(() => DeleteBatchAsync(write, keys, ct), ct).ConfigureAwait(false);
            deleted += count;
            conflicts.AddRange(missing);
        }

        foreach (var batch in write.Upserts.Chunk(Chunk))
        {
            conflicts.AddRange(await InTransactionAsync(() => UpsertBatchAsync(write, batch, ct), ct).ConfigureAwait(false));
        }

        // 3. Фінал: проблеми, стан і водяний знак — разом.
        conflicts = [.. conflicts.GroupBy(c => c.RowKey, StringComparer.Ordinal).Select(g => g.First())];
        return await InTransactionAsync(
            async () =>
            {
                var approved = Frozen(write, await ApprovedInTransactionAsync(write.SubjectId, ct).ConfigureAwait(false));
                var withoutRun = await AddConflictsAsync(write, conflicts, ct).ConfigureAwait(false);
                await ResolveStreamIssuesAsync(write, ct).ConfigureAwait(false);
                var state = await StateAsync(write.SubjectId, ct).ConfigureAwait(false);

                // review MED-1: брудні — у тій самій транзакції, що стан; знімаються лише після постановки прогону.
                var dirty = state.Dirty().Concat(write.ChangedPeriods ?? []).Where(p => !approved.Contains(p)).Distinct().Order().ToList();

                // review MED-4: відкладені — погоджені періоди зі змінами джерела; знімаються, лише коли синк перечитав їх відкритими.
                var resolved = (write.ResolvedDeferred ?? []).ToHashSet();
                var deferred = state.Deferred().Where(p => !resolved.Contains(p))
                    .Concat(conflicts.Select(c => c.PeriodKey))
                    .Distinct()
                    .Order()
                    .ToList();
                state.SetPeriods(dirty, deferred);

                state.Succeeded(
                    write.RangeSignature, write.Watermark, write.Reconciled, write.SourceRows, deleted, write.SkippedDeletes,
                    write.DroppedSlots, conflicts.Count,
                    Message(write.Message, deferred, withoutRun, write.Freeze is { } f && deferred.Any(f.ByProject)), write.UtcNow);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new CalcSubjectSyncCommit(dirty, conflicts.Count, deferred);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Дія в ОДНІЙ транзакції під стратегією повторів EF (повтор — уся дія наново, з чистим трекером).</summary>
    private Task<T> InTransactionAsync<T>(Func<Task<T>> action, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var tx = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
            var result = await action().ConfigureAwait(false);
            await tx.CommitAsync(ct).ConfigureAwait(false);
            db.ChangeTracker.Clear();
            return result;
        });

    /// <summary>⛔ review LOW-2: погоджені — у поточній транзакції (план зроблено раніше; період міг стати погодженим між ними).</summary>
    private async Task<HashSet<int>> ApprovedInTransactionAsync(int subjectId, CancellationToken ct)
        => (await db.CalcSubjectPeriods
            .Where(p => p.CalcSubjectId == subjectId && p.Status == CalcSubjectPeriodStatus.Approved)
            .Select(p => p.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <summary>Стан синку потоку (новий — доданий у трекер).</summary>
    private async Task<CalcSubjectSyncState> StateAsync(int subjectId, CancellationToken ct)
    {
        var state = await db.CalcSubjectSyncStates.FirstOrDefaultAsync(s => s.CalcSubjectId == subjectId, ct).ConfigureAwait(false);
        if (state is null)
        {
            state = new CalcSubjectSyncState(subjectId);
            db.CalcSubjectSyncStates.Add(state);
        }

        return state;
    }

    /// <summary>
    /// ✎ project-window (етап 4c, §7.4): «заморожено» замість «погоджено» в перевірках запису — погоджені (прочитані в цій
    /// транзакції) ∪ місяці, заморожені проєктами потоку (<see cref="CalcSubjectSyncWrite.Freeze"/>). Без заморожених
    /// проєктом — ті самі погоджені, як доти.
    /// </summary>
    private static IReadOnlySet<int> Frozen(CalcSubjectSyncWrite write, HashSet<int> approved)
        => write.Freeze is { } freeze ? freeze.With(approved) : approved;

    /// <summary>Розбіжність замороженого місяця, знайдена перевіркою запису (а не планом): причина — за тим, що заморозило.</summary>
    private static CalcSubjectSyncConflict? Conflict(CalcSubjectSyncWrite write, string rowKey, int periodKey, bool missing, HashSet<int> approved)
        => (write.Freeze ?? StreamFreeze.None).Classify(rowKey, periodKey, missing, approved.Contains(periodKey));

    /// <summary>Пакет видалень: рядки заморожених (погоджених) періодів не видаляються — лише проблема (B69).</summary>
    private async Task<(int Deleted, List<CalcSubjectSyncConflict> Conflicts)> DeleteBatchAsync(CalcSubjectSyncWrite write, string[] keys, CancellationToken ct)
    {
        var subjectId = write.SubjectId;
        var approvedOnly = await ApprovedInTransactionAsync(subjectId, ct).ConfigureAwait(false);
        var approved = Frozen(write, approvedOnly);
        var periods = await db.CalcSubjectSourceRows.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId && keys.Contains(r.RowKey))
            .Select(r => new { r.RowKey, r.PeriodKey })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var conflicts = periods.Where(r => approved.Contains(r.PeriodKey))
            .Select(r => Conflict(write, r.RowKey, r.PeriodKey, missing: true, approvedOnly))
            .OfType<CalcSubjectSyncConflict>()
            .ToList();
        var open = periods.Where(r => !approved.Contains(r.PeriodKey)).Select(r => r.RowKey).ToList();
        var deleted = open.Count == 0
            ? 0
            : await db.CalcSubjectSourceRows
                .Where(r => r.CalcSubjectId == subjectId && open.Contains(r.RowKey))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        return (deleted, conflicts);
    }

    /// <summary>Пакет upsert: рядок погодженого періоду (новий чи старий період) не змінюється — лише проблема (B69).</summary>
    private async Task<List<CalcSubjectSyncConflict>> UpsertBatchAsync(CalcSubjectSyncWrite write, CalcSubjectRowWrite[] batch, CancellationToken ct)
    {
        var approvedOnly = await ApprovedInTransactionAsync(write.SubjectId, ct).ConfigureAwait(false);
        var approved = Frozen(write, approvedOnly);
        var conflicts = new List<CalcSubjectSyncConflict>();
        var keys = batch.Select(b => b.RowKey).ToList();
        var existing = await db.CalcSubjectSourceRows
            .Where(r => r.CalcSubjectId == write.SubjectId && keys.Contains(r.RowKey))
            .ToDictionaryAsync(r => r.RowKey, StringComparer.Ordinal, ct)
            .ConfigureAwait(false);
        foreach (var row in batch)
        {
            existing.TryGetValue(row.RowKey, out var entity);
            if (approved.Contains(row.PeriodKey) || (entity is not null && approved.Contains(entity.PeriodKey)))
            {
                if (Conflict(write, row.RowKey, entity?.PeriodKey ?? row.PeriodKey, missing: false, approvedOnly) is { } conflict)
                {
                    conflicts.Add(conflict);
                }

                continue;
            }

            if (entity is null)
            {
                entity = new CalcSubjectSourceRow(write.SubjectId, row.RowKey);
                db.CalcSubjectSourceRows.Add(entity);
                existing[row.RowKey] = entity;
            }

            entity.Set(row.EventId, row.SourceTime, row.PeriodKey, row.RowDate, row.ModifiedAt, row.ValuesJson, row.ValuesHash, write.UtcNow, row.LocalDate);
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return conflicts;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<int>?> PeriodsWithRunsAsync(int subjectId, CancellationToken ct)
        => (await db.CalculationRuns.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey != null)
            .Select(r => r.PeriodKey!.Value)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false)).ToHashSet();

    /// <inheritdoc />
    public Task<int> OpenStreamIssueCountAsync(int subjectId, CancellationToken ct)
        => db.CalcSubjectIssues.AsNoTracking().CountAsync(i => i.CalcSubjectId == subjectId && i.ResolvedAt == null, ct);

    /// <inheritdoc />
    public Task ClearDirtyPeriodsAsync(int subjectId, IReadOnlyList<int> enqueued, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(enqueued);
        if (enqueued.Count == 0)
        {
            return Task.CompletedTask;
        }

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var state = await db.CalcSubjectSyncStates.FirstOrDefaultAsync(s => s.CalcSubjectId == subjectId, ct).ConfigureAwait(false);
            if (state is not null)
            {
                state.ClearDirty(enqueued);
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }
        });
    }

    /// <param name="message">Повідомлення синку.</param>
    /// <param name="deferred">Відкладені місяці.</param>
    /// <param name="withoutRun">Змін без прогону.</param>
    /// <param name="byWindow">
    /// ✎ project-window (етап 4d): серед відкладених є місяці, заморожені ПРОЄКТОМ (вікно закрите) — текст узагальнено:
    /// зміни застосуються після повернення місяця в роботу або продовження вікна. Без таких — текст як доти.
    /// </param>
    private static string? Message(string? message, List<int> deferred, int withoutRun, bool byWindow)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(message))
        {
            parts.Add(message);
        }

        // ⛔ review MED-4: не мовчки — відкладені зміни й проблеми без прогону називаються в стані синку.
        if (deferred.Count > 0)
        {
            var periods = string.Join(',', deferred);
            parts.Add(byWindow
                ? $"source changes deferred in frozen periods {periods} (approved or project window closed): applied after reopen or window extension"
                : $"source changes deferred in approved periods {periods}: applied after reopen");
        }

        if (withoutRun > 0)
        {
            parts.Add(string.Create(
                System.Globalization.CultureInfo.InvariantCulture, $"{withoutRun} approved-period changes without a run to attach an issue"));
        }

        return parts.Count == 0 ? null : string.Join("; ", parts);
    }

    /// <summary>
    /// B69: зміна в погодженому періоді — проблема <see cref="CalculationIssue.SourceChangedAfterApprovalKind"/> до чинного
    /// прогону періоду; той самий рядок × прогін не дублюється на кожному синку.
    /// </summary>
    /// <returns>Скільки змін не мають прогону, до якого прив'язати проблему (період відкладено, у стані синку названо).</returns>
    private async Task<int> AddConflictsAsync(CalcSubjectSyncWrite write, List<CalcSubjectSyncConflict> conflicts, CancellationToken ct)
    {
        if (conflicts.Count == 0)
        {
            return 0;
        }

        // ✎ project-window (етап 4c, §7.4): місяць, заморожений під новими правилами проєкту, — запис розбіжності потоку
        // (без прогону). Закрите вікно — лише він; погоджений — ще й проблема прогону, як доти.
        await AddStreamIssuesAsync(write, conflicts, ct).ConfigureAwait(false);
        conflicts = [.. conflicts.Where(c => c.StreamIssueKind != CalcSubjectIssue.SourceChangedAfterWindowKind)];

        var periods = conflicts.Select(c => c.PeriodKey).Distinct().ToList();
        var runs = await db.CalcSubjectPeriods.AsNoTracking()
            .Where(p => p.CalcSubjectId == write.SubjectId && periods.Contains(p.PeriodKey) && p.LastRunId != null)
            .ToDictionaryAsync(p => p.PeriodKey, p => p.LastRunId!.Value, ct)
            .ConfigureAwait(false);
        var runIds = runs.Values.ToList();
        var known = (await db.CalculationIssues.AsNoTracking()
            .Where(i => i.CalcSubjectId == write.SubjectId && runIds.Contains(i.CalculationRunId)
                        && i.Kind == CalculationIssue.SourceChangedAfterApprovalKind)
            .Select(i => new { i.CalculationRunId, i.RowKey })
            .ToListAsync(ct)
            .ConfigureAwait(false)).Select(i => (i.CalculationRunId, i.RowKey)).ToHashSet();
        var methodologyId = await db.CalcSubjects.AsNoTracking()
            .Where(s => s.Id == write.SubjectId).Select(s => s.MethodologyId).FirstAsync(ct).ConfigureAwait(false);

        var withoutRun = 0;
        foreach (var conflict in conflicts.Take(ICalcSubjectStore.MaxIssues))
        {
            if (!runs.TryGetValue(conflict.PeriodKey, out var runId))
            {
                // Під новими правилами зміну без прогону вже записано розбіжністю потоку — вона не «без місця».
                withoutRun += conflict.StreamIssueKind is null ? 1 : 0;
                continue;
            }

            var issue = CalculationIssue.ForSubject(
                write.SubjectId, conflict.PeriodKey, conflict.RowKey, 0, methodologyId, runId, write.UtcNow,
                CalculationIssue.SourceChangedAfterApprovalKind, conflict.Reason);
            if (known.Add((runId, issue.RowKey!)))
            {
                db.CalculationIssues.Add(issue);
            }
        }

        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return withoutRun;
    }

    /// <summary>
    /// ✎ project-window (етап 4c, §7.4): розбіжності заморожених місяців — у <c>calc.CalcSubjectIssue</c>; той самий рядок ×
    /// місяць × вид, доки запис не закрито, не дублюється на кожному синку.
    /// </summary>
    private async Task AddStreamIssuesAsync(CalcSubjectSyncWrite write, List<CalcSubjectSyncConflict> conflicts, CancellationToken ct)
    {
        var mine = conflicts.Where(c => c.StreamIssueKind is not null).Take(ICalcSubjectStore.MaxIssues).ToList();
        if (mine.Count == 0)
        {
            return;
        }

        var periods = mine.Select(c => c.PeriodKey).Distinct().ToList();
        var known = (await db.CalcSubjectIssues.AsNoTracking()
            .Where(i => i.CalcSubjectId == write.SubjectId && periods.Contains(i.PeriodKey) && i.ResolvedAt == null)
            .Select(i => new { i.PeriodKey, i.RowKey, i.Kind })
            .ToListAsync(ct)
            .ConfigureAwait(false)).Select(i => (i.PeriodKey, i.RowKey, i.Kind)).ToHashSet();
        foreach (var conflict in mine)
        {
            if (known.Add((conflict.PeriodKey, conflict.RowKey, conflict.StreamIssueKind!)))
            {
                db.CalcSubjectIssues.Add(new CalcSubjectIssue(
                    write.SubjectId, conflict.PeriodKey, conflict.RowKey, conflict.StreamIssueKind!, write.UtcNow,
                    System.Text.Json.JsonSerializer.Serialize(new { reason = conflict.Reason })));
            }
        }
    }

    /// <summary>
    /// ✎ project-window (етап 4c): місяць розморожено й перечитано відкритим (<see cref="CalcSubjectSyncWrite.ResolvedDeferred"/>)
    /// — його відкриті розбіжності потоку закриваються.
    /// </summary>
    private async Task ResolveStreamIssuesAsync(CalcSubjectSyncWrite write, CancellationToken ct)
    {
        if (write.ResolvedDeferred is not { Count: > 0 } resolved)
        {
            return;
        }

        var open = await db.CalcSubjectIssues
            .Where(i => i.CalcSubjectId == write.SubjectId && resolved.Contains(i.PeriodKey) && i.ResolvedAt == null)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var issue in open)
        {
            issue.Resolve(write.UtcNow);
        }
    }

    /// <inheritdoc />
    public Task RecordSyncFailureAsync(int subjectId, string message, DateTime utcNow, CancellationToken ct)
        => db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            var state = await db.CalcSubjectSyncStates.FirstOrDefaultAsync(s => s.CalcSubjectId == subjectId, ct).ConfigureAwait(false);
            if (state is null)
            {
                state = new CalcSubjectSyncState(subjectId);
                db.CalcSubjectSyncStates.Add(state);
            }

            state.Failed(message, utcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        });

    /// <inheritdoc />
    public async Task<IReadOnlyList<StoredCalcSubjectRow>> ReadRowsAsync(int subjectId, int periodKey, CancellationToken ct)
        => await db.CalcSubjectSourceRows.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId && r.PeriodKey == periodKey)
            .OrderBy(r => r.RowKey)
            .Select(r => new StoredCalcSubjectRow(r.RowKey, r.SourceTime, r.RowDate, r.ValuesJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectRuleInfo>> ReadMethodologyRulesAsync(int subjectId, CancellationToken ct)
        => await db.CalcSubjectMethodologyRules.AsNoTracking()
            .Where(r => r.CalcSubjectId == subjectId)
            .OrderBy(r => r.Ordinal)
            .Select(r => new CalcSubjectRuleInfo(r.Ordinal, r.Column, r.Op, r.Value, r.MethodologyId, null))
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
