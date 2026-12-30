// src/Ecr.Application/Calculations/Subjects/CalcSubjectService.cs
using System.Globalization;
using Ecr.Application.Calculations.Dto;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Localization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations.Subjects;

/// <summary>
/// Розрахунки без документа (суб'єкти, DESIGN-pi-composition-methodology §4): перелік, періоди, запуск прогону задачею,
/// погодження періоду.
/// </summary>
/// <remarks>
/// Права (рішення агента L1, нових прав і сіду прав немає): читання — <see cref="ViewPermission"/>, прогін —
/// <see cref="RunPermission"/>, погодження — <see cref="ApprovePermission"/>.
/// </remarks>
public sealed partial class CalcSubjectService(
    ICalcSubjectStore store,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IBackgroundJobScheduler jobs,
    IClock clock,
    ICalcSubjectSyncStore streamLinks,
    IUnitOfWork? uow = null,
    IAuditWriter? audit = null,
    IGasCompositionStore? compositions = null)
{
    /// <summary>Право перегляду.</summary>
    public const string ViewPermission = "Calculation.View";

    /// <summary>Право запуску прогону.</summary>
    public const string RunPermission = "Calculation.Recalculate";

    /// <summary>Право погодження періоду.</summary>
    public const string ApprovePermission = "Document.ApproveAny";

    /// <summary>Ключ: період ще не пораховано — погоджувати нічого.</summary>
    public const string NotCalculatedKey = "err.ECR-CALC-0409.calcSubjectNotCalculated";

    /// <summary>
    /// ✎ огляд #1100 №3: склад газу змінився після прогону — період уже в черзі на перерахунок; погодити зараз означало б
    /// заморозити числа на старому складі.
    /// </summary>
    public const string CompositionStaleKey = "err.ECR-CALC-0409.calcSubjectCompositionStale";

    /// <summary>A shadow of another calculation is not approved (409).</summary>
    public const string ShadowNotApprovableKey = "err.ECR-CALC-0409.calcSubjectShadowNotApprovable";

    /// <summary>Стеля рядків результатів у відповіді.</summary>
    public const int MaxResultRows = 5_000;

    /// <summary>Ціль злиття постановок прогону: <c>calc-subject:{id}:{periodKey}</c>.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    public static string TargetKey(int subjectId, int periodKey)
        => string.Create(CultureInfo.InvariantCulture, $"calc-subject:{subjectId}:{periodKey}");

    /// <summary>Перелік суб'єктів.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectListDto> ListAsync(CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, ViewPermission, ct).ConfigureAwait(false);
        var subjects = await store.ListAsync(ct).ConfigureAwait(false);
        return new CalcSubjectListDto(
            [.. subjects.OrderBy(s => s.Code, StringComparer.Ordinal).Select(Dto)],
            PermissionCheck.IsGranted(profile, RunPermission),
            PermissionCheck.IsGranted(profile, ApprovePermission))
        {
            CanReopen = PermissionCheck.IsGranted(profile, ReopenCalcSubjectPeriodHandler.Permission),
        };
    }

    /// <summary>Періоди суб'єкта.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<CalcSubjectPeriodDto>> ListPeriodsAsync(int subjectId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, ViewPermission, ct).ConfigureAwait(false);
        _ = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        var periods = await store.ListPeriodsAsync(subjectId, ct).ConfigureAwait(false);
        var stamps = periods.Count == 0
            ? new Dictionary<int, string>()
            : await store.CompositionStampsAsync(subjectId, [.. periods.Select(p => p.PeriodKey)], ct).ConfigureAwait(false);

        // ✎ sync-months-outside-project (AC-D): the last attempt of each month. A month whose runs all failed has no
        // period row — it is listed too («no result» with the reason), and a month whose last run failed says that its shown
        // numbers come from an earlier run.
        var attempts = (await store.LastAttemptsAsync(subjectId, ct).ConfigureAwait(false)).ToDictionary(a => a.PeriodKey);
        var known = periods.Select(p => p.PeriodKey).ToHashSet();
        var neverCalculated = attempts.Values.Where(a => !known.Contains(a.PeriodKey))
            .Select(a => new CalcSubjectPeriodInfo(a.PeriodKey, CalcSubjectPeriodStatus.Open, null, 0, 0, null, null, null, null));
        // Without a wrong composition there is nothing to name and no command.
        var wrong = await CompositionIssues
            .NamedAsync(compositions, profile, CalcSubjectCompositions.OfMonths(attempts.Values), ct)
            .ConfigureAwait(false);
        var wrongOf = (wrong ?? []).ToLookup(c => c.PeriodKey);
        return [.. periods.Concat(neverCalculated)
            .OrderByDescending(p => p.PeriodKey)
            .Select(p => (Period: p, Attempt: attempts.GetValueOrDefault(p.PeriodKey)))
            .Select(x => Dto(x.Period, stamps.GetValueOrDefault(x.Period.PeriodKey)) with
            {
                LastAttempt = Attempt(x.Attempt),
                OutsideProjects = x.Attempt?.OutsideProjects ?? false,
                OutdatedReason = x.Attempt?.OutdatedReason,
                Compositions = wrongOf.Contains(x.Period.PeriodKey) ? [.. wrongOf[x.Period.PeriodKey]] : null,
            })];
    }

    /// <summary>
    /// ✎ sync-months-outside-project (AC-2): rejected rows of the last finished run of the period with the reason of each
    /// (up to <see cref="MaxRejectedRows"/>); no finished run — an empty list.
    /// </summary>
    /// <param name="subjectId">Subject.</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation.</param>
    public async Task<CalcSubjectRejectionsDto> RejectionsAsync(int subjectId, int periodKey, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, ViewPermission, ct).ConfigureAwait(false);
        _ = RunCalcSubjectHandler.Bounds(periodKey);
        _ = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        var found = await store.LastAttemptRejectionsAsync(subjectId, periodKey, MaxRejectedRows, ct).ConfigureAwait(false);
        return found is null
            ? new CalcSubjectRejectionsDto(null, false, 0, [])
            : new CalcSubjectRejectionsDto(
                found.RunId,
                found.Failed,
                found.Total,
                [.. found.Rows.Select(r => new CalcSubjectRejectionDto(r.RowNumber, r.RowKey, r.Rule, r.MissingSourceCode, r.MissingSourceName)
                {
                    RuleCode = r.NoMethodologyRule ? "noMethodologyRule" : null,
                })]);
    }

    /// <summary>✎ sync-months-outside-project: how many rejected rows one response lists (no more are stored).</summary>
    /// <remarks>
    /// Why it is enough: measured 22.12.2026, the largest run rejected 290 rows and the largest month has 689 source rows with a
    /// result. Above it the list says how many there are and how to see the rest: fix the causes shown and recalculate.
    /// </remarks>
    public const int MaxRejectedRows = ICalcSubjectStore.MaxIssues;

    private static CalcSubjectAttemptDto? Attempt(CalcSubjectAttemptInfo? attempt)
        => attempt is null ? null : new CalcSubjectAttemptDto(attempt.RunId, attempt.Failed, attempt.FinishedAt, attempt.RowsRejected)
        {
            Cause = attempt.Cause,
        };

    /// <summary>Результати актуального прогону за період (до <see cref="MaxResultRows"/>).</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectResultsDto> ResultsAsync(int subjectId, int periodKey, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, ViewPermission, ct).ConfigureAwait(false);
        _ = RunCalcSubjectHandler.Bounds(periodKey);
        _ = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        var rows = await store.ReadResultsAsync(subjectId, periodKey, MaxResultRows + 1, ct).ConfigureAwait(false);
        return new CalcSubjectResultsDto(
            [.. rows.Take(MaxResultRows).Select(r => new CalcSubjectResultDto(r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.MethodologyVersionId) { UnitCode = r.UnitCode })],
            rows.Count > MaxResultRows);
    }

    /// <summary>Ставить прогін суб'єкта за період задачею; повертає її Id.</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// Період погоджено або вікно проєкту-власника місяця закрите під новими правилами (409); ключ періоду неправильний (422).
    /// </exception>
    public async Task<string> StartRunAsync(int subjectId, int periodKey, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, RunPermission, ct).ConfigureAwait(false);
        _ = RunCalcSubjectHandler.Bounds(periodKey);
        var subject = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        if (await store.FindPeriodAsync(subjectId, periodKey, ct).ConfigureAwait(false) is { Status: CalcSubjectPeriodStatus.Approved })
        {
            throw RunCalcSubjectHandler.Approved(subject, periodKey);
        }

        // ✎ project-window (етап 4d, §7.5): місяць «без проєкту» під новими правилами потоків — ручний запуск відмовляє.
        await EnsureHasProjectAsync(subject, periodKey, ct).ConfigureAwait(false);

        // ✎ project-window (рішення власника 14.12): закрите вікно проєкту-власника місяця під новими правилами — відмова
        // одразу, без задачі; той самий сторож ще раз спрацьовує в RunCalcSubjectHandler (задача, поставлена до закриття).
        await CalcSubjectWindowGuard.EnsureRunAllowedAsync(streamLinks, subject, periodKey, clock.UtcNow, ct).ConfigureAwait(false);

        return await CalcSubjectRuns
            .EnqueueAsync(jobs, subjectId, subject.SourceEntityId is not null, periodKey, profile.UserId, ct)
            .AskedByAsync(jobs, profile.UserId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Погоджує період: після цього результати незмінні (B69).</summary>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="BusinessRuleException">Не пораховано або вже погоджено (409).</exception>
    public async Task<CalcSubjectPeriodDto> ApproveAsync(int subjectId, int periodKey, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, ApprovePermission, ct).ConfigureAwait(false);
        _ = RunCalcSubjectHandler.Bounds(periodKey);
        var subject = await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? throw RunCalcSubjectHandler.NotFound(subjectId);
        if (subject.IsShadow)
        {
            throw ShadowNotApprovable(subject, periodKey);
        }

        // ✎ project-window (етап 4d, §7.5): місяць «без проєкту» під новими правилами потоків не погоджується (наявний
        // прогін такого місяця лишається в історії, але числа у звіти не йдуть — погоджувати нічого).
        await EnsureHasProjectAsync(subject, periodKey, ct).ConfigureAwait(false);

        // ✎ AZ-9 (аудит calc-perf): «склад змінився після прогону» перевіряє сховище В транзакції погодження, під блокуванням
        // рядка періоду. Перевірка тут, до виклику, лишала вікно: прогін чи правка складу між нею й погодженням давали
        // погоджені числа на старому складі.
        var outcome = await store.ApproveAsync(subjectId, periodKey, profile.UserId, clock.UtcNow, ct).ConfigureAwait(false);
        switch (outcome)
        {
            case CalcSubjectApproveOutcome.CompositionStale:
                throw new BusinessRuleException(
                    ErrorCodes.MethodologyConflict,
                    $"Склад газу періоду {periodKey} розрахунку {subject.Code} змінився після прогону: спершу перерахунок, потім погодження.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = CompositionStaleKey,
                        ["code"] = subject.Code,
                        ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                        [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
                    });
            case CalcSubjectApproveOutcome.LastRunFailed:
                throw OutdatedRefusal(subject, periodKey, ApproveLastRunFailedKey, "its last run failed, the numbers come from an earlier one");
            case CalcSubjectApproveOutcome.ChangeNotCalculated:
                throw OutdatedRefusal(subject, periodKey, ApproveChangeNotCalculatedKey, "its source changed and the change is not calculated yet");
            case CalcSubjectApproveOutcome.OutsideProjects:
                throw OutdatedRefusal(subject, periodKey, ApproveOutsideProjectsKey, "it belongs to no linked project and its source changed");
            case CalcSubjectApproveOutcome.AlreadyApproved:
                throw RunCalcSubjectHandler.Approved(subject, periodKey);
            case CalcSubjectApproveOutcome.Shadow:
                throw ShadowNotApprovable(await store.FindAsync(subjectId, ct).ConfigureAwait(false) ?? subject, periodKey);
            case CalcSubjectApproveOutcome.NotCalculated:
                throw new BusinessRuleException(
                    ErrorCodes.MethodologyConflict,
                    $"Період {periodKey} розрахунку {subject.Code} ще не пораховано: погоджувати нічого.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = NotCalculatedKey,
                        ["code"] = subject.Code,
                        ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                        [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
                    });
        }

        var period = await store.FindPeriodAsync(subjectId, periodKey, ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"Period {periodKey} of subject {subjectId} vanished after approval.");
        var stamp = (await store.CompositionStampsAsync(subjectId, [periodKey], ct).ConfigureAwait(false)).GetValueOrDefault(periodKey);
        return Dto(period, stamp);
    }

    private static BusinessRuleException ShadowNotApprovable(CalcSubjectInfo subject, int periodKey)
        => new(
            ErrorCodes.MethodologyConflict,
            $"Calculation {subject.Code} is a shadow of {subject.ShadowOfCode}: its periods are not approved.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = ShadowNotApprovableKey,
                ["code"] = subject.Code,
                ["shadowOf"] = subject.ShadowOfCode,
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
            });

    /// <summary>✎ sync-months-outside-project: key — the last run failed: the earlier numbers are not approved.</summary>
    public const string ApproveLastRunFailedKey = "err.ECR-CALC-0409.calcSubjectApproveLastRunFailed";

    /// <summary>integ-recalc-self-heal: key - the source changed and the change waits for an open project window.</summary>
    public const string ApproveChangeNotCalculatedKey = "err.ECR-CALC-0409.calcSubjectApproveChangeNotCalculated";

    /// <summary>✎ sync-months-outside-project: key — the month is in no linked project and its source changed.</summary>
    public const string ApproveOutsideProjectsKey = "err.ECR-CALC-0409.calcSubjectApproveOutsideProjects";

    private static BusinessRuleException OutdatedRefusal(CalcSubjectInfo subject, int periodKey, string key, string why)
        => new(
            ErrorCodes.MethodologyConflict,
            $"Period {periodKey} of calculation {subject.Code} is out of date and can not be approved: {why}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = key,
                ["code"] = subject.Code,
                ["periodKey"] = periodKey.ToString(CultureInfo.InvariantCulture),
                [UiStringResolver.PeriodKindDetail] = nameof(PeriodKind.Monthly),
            });

    private async Task EnsureHasProjectAsync(CalcSubjectInfo subject, int periodKey, CancellationToken ct)
    {
        if ((await store.PeriodsWithoutProjectAsync(subject.Id, [periodKey], ct).ConfigureAwait(false)).Contains(periodKey))
        {
            throw RunCalcSubjectHandler.WithoutProject(subject, periodKey);
        }
    }

    private static CalcSubjectDto Dto(CalcSubjectInfo s)
        => new(s.Id, s.Code, s.Name, s.DataSourceCode, s.MethodologyId, s.MethodologyCode, s.Grain.ToString(), s.IsActive) { ShadowOfCode = s.ShadowOfCode };

    /// <summary>Стан періоду; <c>CompositionChanged</c> — пораховано на іншому складі, ніж поточний (AC-4).</summary>
    internal static CalcSubjectPeriodDto Dto(CalcSubjectPeriodInfo p, string? currentStamp)
        => new(p.PeriodKey, p.Status.ToString(), p.LastRunId, p.SourceRows, p.ResultRows, p.CalculatedAt, p.ApprovedAt)
        {
            CompositionChanged = IsStale(p, currentStamp),
        };

    /// <summary>
    /// Пораховано на іншому складі, ніж поточний. ✎ огляд #1100 №1: штамп <c>NULL</c> (прогін до штампів) — склад невідомий,
    /// не «змінився»: прохід поставить йому вихідний штамп. ✎ fx-calc-subject-recalc-triggers: так само штамп старого формату.
    /// </summary>
    /// <remarks>
    /// ✎ fx-calc-subject-approve-trigger: той самий вердикт, що в проході (<see cref="CalcSubjectInputStamp.Compare"/>): штамп
    /// попереднього формату з тими самими значеннями — не «змінився»; джерело місяця затвердили після прогону — змінився.
    /// </remarks>
    private static bool IsStale(CalcSubjectPeriodInfo p, string? currentStamp)
        => p.LastRunId is not null && currentStamp is not null
           && CalcSubjectInputStamp.Compare(p.CompositionStamp, currentStamp) == CalcSubjectStampVerdict.Stale;
}

/// <summary>Маркер задачі прогону суб'єкта розрахунку, що читає джерело напряму (суб'єкт без потоку, лейн <c>default</c> Api).</summary>
public interface ICalcSubjectRunJob : IBackgroundJob;

/// <summary>
/// ✎ PERF-1 (аудит calc-perf): маркер задачі прогону ПОТОКУ — рахує збережені рядки (<c>calc.CalcSubjectSourceRow</c>), до
/// джерела не звертається. Лейн <c>recalc</c> (<c>JobLaneMap</c>): під глобальною стелею важких перерахунків (<c>D-564c</c>) і,
/// за <c>Executor = Worker</c>, у пулі <c>EcrWorker</c> з межею пам'яті процесу, а не в процесі, що обслуговує HTTP.
/// </summary>
/// <remarks>
/// ⛔ Чому окремий маркер, а не <see cref="ICalcSubjectRunJob"/> у лейні <c>recalc</c>: суб'єкт без потоку читає PI/SQL
/// адаптером, а адаптерів джерел у дочірньому процесі воркера немає (їх реєструє лише <c>Program.cs</c> Api) — його прогін
/// там упав би «немає адаптера». Лейн — за типом задачі, тож тип обирає постановка (<see cref="CalcSubjectRuns"/>).
/// ⚠ Повне ім'я — код задачі (<c>itg.JobProgress.JobCode</c>, nvarchar(64)): 62 символи.
/// </remarks>
public interface ICalcSubjectStreamRunJob : IBackgroundJob;

/// <summary>✎ PERF-1: постановка прогону суб'єкта × періоду задачею того типу, що відповідає суб'єкту.</summary>
public static class CalcSubjectRuns
{
    /// <summary>
    /// Ставить прогін зі злиттям за ціллю (<see cref="CalcSubjectService.TargetKey"/>): потік — <see cref="ICalcSubjectStreamRunJob"/>,
    /// решта — <see cref="ICalcSubjectRunJob"/>.
    /// </summary>
    /// <param name="jobs">Планувальник.</param>
    /// <param name="subjectId">Суб'єкт.</param>
    /// <param name="isStream">Суб'єкт — потік (<see cref="CalcSubjectInfo.SourceEntityId"/> задано).</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="userId">Хто запустив; <c>null</c> — система.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Id задачі.</returns>
    public static Task<string> EnqueueAsync(
        IBackgroundJobScheduler jobs, int subjectId, bool isStream, int periodKey, int? userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        var target = CalcSubjectService.TargetKey(subjectId, periodKey);
        var request = new CalcSubjectRunRequest(subjectId, periodKey, userId);
        return isStream
            ? jobs.EnqueueCoalescedAsync<ICalcSubjectStreamRunJob>(target, request, ct, userId)
            : jobs.EnqueueCoalescedAsync<ICalcSubjectRunJob>(target, request, ct, userId);
    }
}

/// <summary>Завдання задачі прогону.</summary>
/// <param name="SubjectId">Суб'єкт.</param>
/// <param name="PeriodKey">Період.</param>
/// <param name="UserId">Хто запустив; <c>null</c> — автоматично.</param>
public sealed record CalcSubjectRunRequest(int SubjectId, int PeriodKey, int? UserId = null);

/// <summary>Перелік суб'єктів і права поточного користувача.</summary>
/// <param name="Items">Суб'єкти.</param>
/// <param name="CanRun">Може запускати прогін.</param>
/// <param name="CanApprove">Може погоджувати період.</param>
public sealed record CalcSubjectListDto(IReadOnlyList<CalcSubjectDto> Items, bool CanRun, bool CanApprove)
{
    /// <summary>
    /// ✎ project-window (етап 4, §7.6): може повертати погоджений місяць у роботу (<c>Calculation.ReopenSubjectPeriod</c>).
    /// </summary>
    public bool CanReopen { get; init; }
}

/// <summary>Суб'єкт розрахунку.</summary>
/// <param name="Id">Id.</param>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва.</param>
/// <param name="DataSourceCode">Джерело.</param>
/// <param name="MethodologyId">Методологія; ✎ calc-pi-2b <c>null</c> — довідковий потік (без розрахунку).</param>
/// <param name="MethodologyCode">Код методології; порожньо — немає.</param>
/// <param name="Grain">Зернистість: Event, Day, Month.</param>
/// <param name="IsActive">Активний.</param>
public sealed record CalcSubjectDto(
    int Id, string Code, string Name, string DataSourceCode, int? MethodologyId, string MethodologyCode, string Grain, bool IsActive)
{
    /// <summary>The code of the calculation this one is a shadow of: it only compares the numbers; none - an ordinary calculation.</summary>
    public string? ShadowOfCode { get; init; }
}

/// <summary>Стан суб'єкта за період.</summary>
/// <param name="PeriodKey">Період РРРРММ.</param>
/// <param name="Status">Open або Approved.</param>
/// <param name="LastRunId">Останній прогін.</param>
/// <param name="SourceRows">Рядків джерела.</param>
/// <param name="ResultRows">Результатів.</param>
/// <param name="CalculatedAt">Коли пораховано.</param>
/// <param name="ApprovedAt">Коли погоджено.</param>
public sealed record CalcSubjectPeriodDto(
    int PeriodKey, string Status, long? LastRunId, int SourceRows, int ResultRows, DateTime? CalculatedAt, DateTime? ApprovedAt)
{
    /// <summary>
    /// ✎ integ-flert-ui (AC-4): склад газу змінився після прогону — відкритий період уже стоїть у черзі на перерахунок,
    /// погоджений лишається як є (екран: «склад змінено після погодження»).
    /// </summary>
    public bool CompositionChanged { get; init; }

    /// <summary>
    /// ✎ sync-months-outside-project (AC-D): the last finished run of the month; <c>null</c> — none. <c>Failed</c> with
    /// <see cref="LastRunId"/> set — the shown numbers come from an EARLIER run; without it — the month has no result.
    /// </summary>
    public CalcSubjectAttemptDto? LastAttempt { get; init; }

    /// <summary>
    /// ✎ sync-months-outside-project: the month lies in no project linked to the stream. It is not recalculated; the owner decides
    /// about its earlier numbers.
    /// </summary>
    public bool OutsideProjects { get; init; }

    /// <summary>
    /// ✎ sync-months-outside-project: why the numbers are out of date — <c>OutsideProjects</c> (the source changed and the month is in
    /// no linked project), <c>LastRunFailed</c> or <c>ChangeNotCalculated</c>; <c>null</c> — they are not. While it is set, approval is refused.
    /// </summary>
    public string? OutdatedReason { get; init; }

    /// <summary>
    /// Gas compositions the shown numbers were calculated with although their components do not add up to 100 %: 20 at most are named and one
    /// more entry counts the others; <c>null</c> — none.
    /// </summary>
    public IReadOnlyList<CompositionIssueDto>? Compositions { get; init; }
}

/// <summary>✎ sync-months-outside-project (AC-D): the last finished run of a month.</summary>
/// <param name="RunId">Run.</param>
/// <param name="Failed">The run failed: nothing of it is current.</param>
/// <param name="FinishedAt">When it finished (UTC).</param>
/// <param name="RowsRejected">All rejected rows of the run (the first 1000 with a reason each: <c>GET …/rejections</c>).</param>
public sealed record CalcSubjectAttemptDto(long RunId, bool Failed, DateTime FinishedAt, int RowsRejected)
{
    /// <summary>
    /// Known cause of the failure: <c>sourceProjectMissing</c>, <c>sourceProjectArchived</c> or <c>windowClosed</c>; <c>null</c> — not failed or not
    /// known (also runs stored before the code).
    /// </summary>
    public string? Cause { get; init; }
}

/// <summary>✎ sync-months-outside-project (AC-2): rejected rows of the last finished run of a month.</summary>
/// <param name="RunId">Run; <c>null</c> — the month has no finished run.</param>
/// <param name="Failed">The run failed.</param>
/// <param name="Total">All rejected rows of the run, also those that are not listed.</param>
/// <param name="Items">The first rows by row number (1000 at most: no more are stored).</param>
public sealed record CalcSubjectRejectionsDto(long? RunId, bool Failed, int Total, IReadOnlyList<CalcSubjectRejectionDto> Items);

/// <summary>✎ sync-months-outside-project (AC-2): one rejected row.</summary>
/// <param name="RowNumber">Row number in the source, from 1; 0 — unknown.</param>
/// <param name="RowKey">Source row key.</param>
/// <param name="Rule">The script reason (<c>reject when</c> condition).</param>
/// <param name="MissingSourceCode">
/// Source document template whose value of the month the row did not get; <c>null</c> — the row was rejected by its own data.
/// </param>
/// <param name="MissingSourceName">Its name in the catalog languages; <c>null</c> — unknown (the code is shown).</param>
public sealed record CalcSubjectRejectionDto(
    int RowNumber, string RowKey, string? Rule, string? MissingSourceCode, Ecr.Domain.ValueObjects.LocalizedText? MissingSourceName)
{
    /// <summary><c>noMethodologyRule</c> — no methodology rule of the stream matched the row; <c>null</c> — a script rule (<c>Rule</c>).</summary>
    public string? RuleCode { get; init; }
}

/// <summary>Результати актуального прогону.</summary>
/// <param name="Items">Рядки.</param>
/// <param name="Truncated">Є ще рядки понад стелю.</param>
public sealed record CalcSubjectResultsDto(IReadOnlyList<CalcSubjectResultDto> Items, bool Truncated);

/// <summary>Один результат.</summary>
/// <param name="SourceRowKey">Ключ рядка джерела.</param>
/// <param name="OutputCode">Вихід.</param>
/// <param name="Value">Значення.</param>
/// <param name="UnitId">Одиниця.</param>
/// <param name="MethodologyVersionId">Версія методології.</param>
public sealed record CalcSubjectResultDto(string? SourceRowKey, string OutputCode, decimal Value, int UnitId, int MethodologyVersionId)
{
    /// <summary>✎ integ-flert-ui: код одиниці для екрана.</summary>
    public string UnitCode { get; init; } = string.Empty;
}
