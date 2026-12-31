// src/Ecr.Application/Calculations/RunCalculationHandler.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Application.Calculations;

/// <summary>
/// Прогін розрахунку. **Бюджет повного року — 10 хвилин** (ПРД-13, D-63)
/// проти 20 у чинній системі.
/// </summary>
/// <remarks>
/// Це вимога, а не результат заміру: профіль по модулях (`J-1`) показує,
/// звідки взяти різницю. Тому <c>ModulesProfileJson</c> заповнюється завжди,
/// а не лише в діагностичному режимі.
/// </remarks>
public sealed class RunCalculationHandler(
    IPeriodStore periods,
    IWorkflowStore workflow,
    ICalculationResultStore results,
    IBackgroundJobScheduler jobs,
    IUnitOfWork uow,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,
    IJobQueue? queue = null,
    IJobLeaseContext? lease = null,
    ICalculationIssueStore? issues = null,
    ICalculationRowStatusStore? rowStatuses = null)
{
    // ⛔ Константи `RecalculateClosedPermission` тут більше немає (`A7-20`): права
    // `Calculation.RecalculateClosed` немає в каталозі `sec.Permission`. ✎ 07.11 (D-468): і погодження
    // перерахунку закритого періоду (аудит S1) прибрано — закритий місяць має ОДИН шлях: Reopen (з причиною)
    // → звичайний перерахунок. ✎ recalc-window (рішення людини 12.12): закритий для вводу місяць перераховується, доки
    // відкрите вікно проєкту; відмова — поза вікном і в архіві (`RecalculationWritePolicy`).

    /// <summary>Право на запуск перерахунку проєкту (`02-contracts.md` §9).</summary>
    /// <remarks>
    /// ⛔ Q-151 (аудит фази 1). До цього пакета обробник не мав жодної
    /// перевірки права взагалі — лише те, що запит автентифікований. Той самий
    /// клас дефекту, що й `A7-53`: право оголошене в контракті документного
    /// маршруту (<c>RecalculateDocumentHandler.Permission</c>), а маршрут
    /// проєкту не був підключений НІ до чого — тож перевіряти права не було де.
    /// Тепер обидва маршрути перевіряють те саме право: перерахунок є
    /// перерахунок, незалежно від того, одного документа він стосується чи всіх.
    /// </remarks>
    public const string Permission = "Calculation.Recalculate";

    /// <summary>Ставить прогін у чергу і повертає ідентифікатор задачі.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Період; <c>null</c> — повний рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-CALC-4221</c> <c>windowClosed</c> — названий період закритий, а вікно проєкту закінчилось.
    /// </exception>
    public async Task<string> HandleAsync(int projectId, int? periodKey, CancellationToken ct)
    {
        var outcome = await RequestAsync(projectId, periodKey, ct).ConfigureAwait(false);

        // ⚠ Старий виклик (без переліку): «рахувати нічого» лишається відмовою 4221, як і до UAT-recalc-ux.
        return outcome.JobId
            ?? throw RecalculationWritePolicy.Reject(RecalculationWriteDenial.SheetsSubmitted, periodKey ?? 0, projectId: projectId);
    }

    /// <summary>
    /// UAT-recalc-ux: ставить прогін у чергу, ПРОПУСКАЮЧИ затверджені аркуші, і повертає їх перелік.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Період; <c>null</c> — повний рік.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Задача і пропущені (затверджені) аркуші; <c>JobId = null</c> — у названому періоді всі аркуші всіх документів
    /// затверджені, рахувати нічого (не помилка: людина бачить перелік і куди перейти).
    /// </returns>
    /// <exception cref="BusinessRuleException">
    /// <c>ECR-CALC-4221</c> <c>windowClosed</c> — названий період закритий, а вікно проєкту закінчилось.
    /// </exception>
    /// <remarks>
    /// ⛔ Слово людини 07.11: «тільки погоджені не мають перераховуватися». Затверджений аркуш не перераховується,
    /// поданий — перераховується й позначається для погоджувача; захист — ПО АРКУШУ (тримає задача:
    /// <c>RecalculationJob.SubmittedSheetsAsync</c> / <c>GuardSheetsAsync</c>, а розклад проєкту не ставить
    /// документ, у якому затверджено все), а не відмовою всьому проєкту. Відмова цілим запитом була глухим кутом:
    /// людина не бачила, які саме аркуші заважають (UAT 07.11).
    /// </remarks>
    public async Task<RecalculationRequestOutcome> RequestAsync(int projectId, int? periodKey, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ Q-238: глобального `Calculation.Recalculate` самого по собі недостатньо, коли ціль запиту
        // (projectId) не прив'язана до викликача жодним грантом: власник проєкту A міг перерахувати ЦІЛИЙ
        // чужий проєкт B. Поріг — `RecalculationGrantPolicy.InitiatorGrant` (нині Read), в ОДНОМУ місці.
        RecalculationGrantPolicy.RequireProjectGrant(profile, projectId, RecalculationGrantPolicy.InitiatorGrant);

        // ⛔ ФВ-6.14: право — у ЦЬОМУ проєкті.
        Security.PermissionCheck.RequireIn(profile, Permission, projectId);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401", "An anonymous request does not run a calculation.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite" });

        var targets = await periods
            .GetPeriodStatesAsync(projectId, periodKey, ct)
            .ConfigureAwait(false);

        if (targets.Count == 0)
        {
            throw new NotFoundException(
                "ECR-PRD-0404", $"Period {periodKey} does not exist in project {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0404.periodForProject",
                    ["periodKey"] = periodKey?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                });
        }

        // ⛔ B69: архівований (чи той, що архівується) проєкт не перераховується взагалі — ані роком, ані названим
        // періодом. Без цього рядка річний запит вилучав закриті періоди й ставив задачу, а виняток «місяць відкрито для
        // документа», що пережив архівацію, пускав її писати в архів (`RecalculationJob.RefusedPeriodsAsync` тепер теж
        // відмовляє — тут швидка відмова для людини, а не другий гейт).
        if (await periods.IsProjectArchivedOrArchivingAsync(projectId, ct).ConfigureAwait(false))
        {
            throw RecalculationWritePolicy.Reject(RecalculationWriteDenial.ProjectArchived, periodKey ?? 0, projectId: projectId);
        }

        // ⛔ ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §1.2): період, закритий для вводу, перераховується,
        // доки відкрите ВІКНО ПРОЄКТУ; відмова — лише закритому періоду поза вікном (і архіву, вище). Доти закритий період
        // не перераховувався ніколи (ФВ-9.7, D-468). Стан вікна — чинний, через резолвер (`IPeriodStore`), той самий, що
        // в маршруті документа й у задачі; рішення — у `RecalculationWritePolicy`.
        //
        // ✎ UAT-recalc-ux (07.11): поданий аркуш НЕ відмовляє всьому проєкту — його пропускає задача (по
        // аркушу), а запит повертає перелік пропущених. Тут лишається лише відмова закритого періоду поза вікном.
        //
        // ✎ UAT-recalc-ux (e2e 07.11): перерахунок за ВЕСЬ рік (`periodKey: null`, кнопка Periods) закритий період
        // НЕ відмовляє — він вилучається зі скоупу, рівно як це вже робить задача (`RecalculationJob.RefusedPeriodsAsync`:
        // «запит не називав закритого періоду»). Відмова тут робила кнопку проєкту глухим кутом у будь-якому році після
        // першого закритого місяця. Названий закритий період — відмова (шлях — Reopen, D-468).
        var window = await periods.FindProjectRecalculationWindowAsync(projectId, ct).ConfigureAwait(false);
        var excluded = new HashSet<int>();
        foreach (var period in targets)
        {
            var denial = RecalculationWritePolicy.Check(window, period.State, hasSubmittedSheets: false);
            if (denial == RecalculationWriteDenial.None)
            {
                continue;
            }

            if (periodKey is null && denial == RecalculationWriteDenial.WindowClosed)
            {
                excluded.Add(period.PeriodKey);
                continue;
            }

            throw RecalculationWritePolicy.Reject(denial, period.PeriodKey, projectId: projectId);
        }

        var (skipped, truncated) = await SkippedAsync(profile, projectId, periodKey, excluded, ct).ConfigureAwait(false);

        // Названий період, де затверджено ВСЕ: задачу не ставимо.
        if (periodKey is { } named
            && await workflow.AllSheetsApprovedAsync(projectId, named, ct).ConfigureAwait(false))
        {
            return new RecalculationRequestOutcome(null, skipped, truncated);
        }

        // ✎ UAT recalc-progress (08.11): ціль `project{id}-…` — за нею перелік задач знаходить перерахунок проєкту
        // (`GET /jobs?projectId=&kind=projectRecalculation`), і сторінки відновлюють банер прогресу після переходу.
        // Злиття, а не нова задача поруч: повторне «Перерахувати», поки розклад ще чекає, — та сама робота.
        var jobId = await jobs
            .EnqueueCoalescedAsync<IRecalculationJob>(
                ProjectTargetOf(projectId, periodKey),
                new
                {
                    projectId,
                    periodKey,
                    triggeredByUserId = userId,
                    requestedAt = clock.UtcNow,
                },
                ct,

                // ⛔ Автор задачі: без нього батько не потрапляв у «Мої задачі» (`mine=true`), хоча 92 його діти —
                // потрапляли (їх ставить `FanOutAsync` з `TriggeredByUserId`).
                userId)
            .AskedByAsync(jobs, userId, ct)
            .ConfigureAwait(false);

        return new RecalculationRequestOutcome(jobId, skipped, truncated);
    }

    /// <summary>
    /// Ціль перерахунку проєкту: <c>project{id}-year</c> (повний рік) або <c>project{id}-p{periodKey}</c>.
    /// </summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="periodKey">Період; <c>null</c> — повний рік.</param>
    /// <remarks>
    /// ⚠ Префікс <c>project{id}-</c> — той, за яким перелік задач шукає перерахунок проєкту
    /// (<see cref="JobListKinds.ProjectTargetPrefix"/>); перерахунок після переносу версії
    /// (<c>MigrationRecalculation.TargetOf</c>, <c>project{id}-migrate-recalc</c>) має той самий префікс.
    /// </remarks>
    public static string ProjectTargetOf(int projectId, int? periodKey)
        => periodKey is { } key
            ? string.Create(CultureInfo.InvariantCulture, $"project{projectId}-p{key}")
            : string.Create(CultureInfo.InvariantCulture, $"project{projectId}-year");

    /// <summary>
    /// Пропущені аркуші проєкту — лише ті, що читач бачить: схований від нього аркуш (звуження ролі, Deny) не
    /// називається ні кодом, ні станом (S18).
    /// </summary>
    private async Task<(IReadOnlyList<SkippedSheet> Items, bool Truncated)> SkippedAsync(
        Security.AccessProfile profile, int projectId, int? periodKey, HashSet<int> excludedPeriods,
        CancellationToken ct)
    {
        var rows = await workflow
            .ListApprovedSheetsAsync(projectId, documentId: null, periodKey, RecalculationSkips.MaxListed + 1, ct)
            .ConfigureAwait(false);

        // Закриті періоди річного запиту поза скоупом узагалі — їхні аркуші не «пропущені як затверджені».
        if (excludedPeriods.Count > 0)
        {
            rows = [.. rows.Where(r => !excludedPeriods.Contains(r.PeriodKey))];
        }

        if (Documents.DocumentSheetVisibility.HasRestrictions(profile))
        {
            var visible = new List<SkippedSheet>(rows.Count);
            foreach (var group in rows.GroupBy(r => r.DocumentId))
            {
                var scope = await access.ReadScopeAsync(profile, group.Key, ct).ConfigureAwait(false);
                visible.AddRange(group.Where(r =>
                    scope.InPeriod(new Domain.ValueObjects.PeriodKey(r.PeriodKey)).CanReadSheet(r.SheetDefId)));
            }

            rows = visible;
        }

        return RecalculationSkips.Cap(rows);
    }

    /// <summary>
    /// Завершує прогін: пише профіль і робить його актуальним.
    /// </summary>
    /// <param name="calculationRunId">Прогін.</param>
    /// <param name="profile">Профіль по модулях.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="carryOver">
    /// RC14 (P2-4): прогін області аркуша — результати методологій інших аркушів, які переносяться з
    /// попереднього актуального прогону; <c>null</c> — прогін повний.
    /// </param>
    /// <param name="beforeSwitch">
    /// D2-03: перевірка, що виконується першою в транзакції перемикання; виняток відкочує все.
    /// <c>null</c> — без перевірки.
    /// </param>
    /// <remarks>
    /// ⚠ Обидві дії — ОДНИМ викликом сховища і однією транзакцією (ФВ-9.11).
    /// Між зняттям актуальності зі старого прогону і встановленням новому
    /// існує стан, у якому актуальних прогонів нуль або два; звіт, побудований
    /// у цю мить, не має правильної відповіді.
    /// <para>
    /// Профіль пишеться ЗАВЖДИ, зокрема порожній: бюджет 10 хвилин — вимога,
    /// і прогін без профілю нічого не каже про те, куди пішов час (J-1).
    /// </para>
    /// <para>
    /// ⛔ Fencing видимості (MI-02, правка «Аудиту» 1). Задачу з черги в базі
    /// (<see cref="IJobLeaseContext.Current"/> задано) могли перехопити, поки
    /// вона рахувала: оренду прострочено, інший виконавець уже рахує те саме.
    /// Тоді перемикання актуальності — у ТІЙ САМІЙ транзакції, що й
    /// <see cref="IJobQueue.FenceAsync"/>: X-лок на рядок задачі до коміту, і
    /// втрачена оренда (<c>false</c>) відкочує все — результат виконавця без
    /// оренди НЕ стає видимим (<see cref="JobLeaseLostException"/>).
    /// Шлях Quartz/HTTP (оренди немає) — як і був.
    /// </para>
    /// </remarks>
    /// <para>
    /// ⛔ D2-03: <paramref name="beforeSwitch"/> — перевірка викликача (стан аркушів і
    /// періоду), що виконується ПЕРШОЮ в тій самій транзакції, що й перемикання.
    /// Рішення «що рахувати» задача ухвалила на старті, а методологічна фаза триває
    /// хвилини; відмова тут відкочує все, і попередній прогін лишається актуальним.
    /// </para>
    /// <exception cref="JobLeaseLostException">Оренду задачі втрачено; нічого не записано.</exception>
    /// <param name="purgeLater">
    /// ✎ L1b / D5: куди скласти прогони, які перемикання зняло з актуальності, ЗАМІСТЬ прибрати їх тут (викликач прибере
    /// сам — <see cref="PurgeSupersededAsync"/> — коли звільнить документ); <c>null</c> — прибрати одразу після коміту, як доти.
    /// </param>
    public async Task CompleteAsync(
        long calculationRunId, ModuleProfile profile, CancellationToken ct,
        IReadOnlyCollection<ResultCarryOver>? carryOver = null,
        Func<CancellationToken, Task>? beforeSwitch = null,
        ICollection<SupersededRun>? purgeLater = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (lease?.Current is not { } claim || queue is null)
        {
            // ⛔ Транзакція й без оренди: сховище знімає актуальність зі старих
            // прогонів ОКРЕМИМ UPDATE до того, як зробити актуальним цей
            // (`SwitchCurrentRunAsync` — порядок явний, не на порядку UPDATE EF).
            // Без спільної транзакції між двома кроками був би коміт, після якого
            // актуальних прогонів нуль (ФВ-9.11).
            IReadOnlyList<SupersededRun> unleased = [];
            await uow.ExecuteInTransactionAsync(
                    async token => unleased = await SwitchAsync(calculationRunId, profile, carryOver, beforeSwitch, token)
                        .ConfigureAwait(false),
                    ct)
                .ConfigureAwait(false);
            await PurgeOrDeferAsync(unleased, purgeLater, ct).ConfigureAwait(false);
            return;
        }

        IReadOnlyList<SupersededRun> superseded = [];
        await uow.ExecuteInTransactionAsync(
                async token =>
                {
                    if (!await queue.FenceAsync(claim, token).ConfigureAwait(false))
                    {
                        throw new JobLeaseLostException(claim.JobId);
                    }

                    superseded = await SwitchAsync(calculationRunId, profile, carryOver, beforeSwitch, token)
                        .ConfigureAwait(false);
                },
                ct)
            .ConfigureAwait(false);
        await PurgeOrDeferAsync(superseded, purgeLater, ct).ConfigureAwait(false);
    }

    private async Task PurgeOrDeferAsync(
        IReadOnlyList<SupersededRun> superseded, ICollection<SupersededRun>? purgeLater, CancellationToken ct)
    {
        if (purgeLater is null)
        {
            await PurgeSupersededAsync(superseded, ct).ConfigureAwait(false);
            return;
        }

        foreach (var run in superseded)
        {
            purgeLater.Add(run);
        }
    }

    /// <summary>
    /// ✎ B79: де новий прогін змінив числа методологій проти актуальних
    /// (<see cref="ICalculationResultStore.ChangedResultsAsync"/>). Викликається з <c>beforeSwitch</c>
    /// <see cref="CompleteAsync"/> — до переносу й перемикання, у тій самій транзакції.
    /// </summary>
    /// <param name="calculationRunId">Новий прогін.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="methodologyIds">Методології, які прогін перерахував для документа.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Пари «методологія × екземпляр таблиці» зі зміненими числами.</returns>
    public Task<IReadOnlyList<ChangedResultScope>> ChangedResultsAsync(
        long calculationRunId, long documentId, IReadOnlyCollection<int> methodologyIds, CancellationToken ct)
        => results.ChangedResultsAsync(calculationRunId, documentId, methodologyIds, ct);

    /// <summary>H20: see <see cref="ICalculationResultStore.CompareWithPresentAsync"/>.</summary>
    /// <param name="calculationRunId">The run that is calculated.</param>
    /// <param name="presentRunId">The present run of the same document and month.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task CompareWithPresentAsync(long calculationRunId, long presentRunId, CancellationToken ct)
        => results.CompareWithPresentAsync(calculationRunId, presentRunId, ct);

    /// <summary>H20: see <see cref="ICalculationResultStore.SettleUnchangedAsync"/>; called in <c>beforeSwitch</c>.</summary>
    /// <param name="calculationRunId">The run that is calculated.</param>
    /// <param name="mayStay">The last question of the caller, asked only if all rows are the same.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> SettleUnchangedAsync(long calculationRunId, Func<CancellationToken, Task<bool>> mayStay, CancellationToken ct)
        => results.SettleUnchangedAsync(calculationRunId, mayStay, ct);

    /// <summary>
    /// Q-17 (рішення людини 28.10): після коміту перемикання прибирає рядки прогонів, що перестали бути актуальними.
    /// </summary>
    /// <remarks>
    /// ⛔ ПІСЛЯ коміту й поза транзакцією: до коміту ті прогони ще актуальні для читачів, а видалення десятків тисяч
    /// рядків усередині перемикання тримало б замок рядка задачі й відкотило б саме перемикання при збої. Збій
    /// прибирання прогін НЕ валить: перемикання вже правильне (рядки неактуальних прогонів не читає ніхто), решту
    /// доїсть нічна задача <c>SupersededResultsSweepJob</c>. Скасування проходить нагору.
    /// <para>
    /// ✎ L1b / D5: публічний для задачі перерахунку, що відкладає прибирання (<c>purgeLater</c> у <see cref="CompleteAsync"/>)
    /// за межі лока документа: семантика та сама — лише передані прогони, власна стеля швидкого шляху.
    /// </para>
    /// </remarks>
    /// <param name="superseded">Прогони, які перемикання зняло з актуальності.</param>
    /// <param name="ct">Скасування.</param>
    public async Task PurgeSupersededAsync(IReadOnlyList<SupersededRun> superseded, CancellationToken ct)
    {
        if (superseded is not { Count: > 0 })
        {
            return;
        }

        try
        {
            await results.PurgeSupersededRunsAsync(superseded, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Сховище само пише збій у журнал і не кидає; сюди дійде лише непередбачене. Прогін уже актуальний.
        }
    }

    private async Task<IReadOnlyList<SupersededRun>> SwitchAsync(
        long calculationRunId, ModuleProfile profile, IReadOnlyCollection<ResultCarryOver>? carryOver,
        Func<CancellationToken, Task>? beforeSwitch, CancellationToken ct)
    {
        if (beforeSwitch is not null)
        {
            await beforeSwitch(ct).ConfigureAwait(false);
        }

        // RC14 (P2-4): прогін області не перераховував інші аркуші — їхні результати переносяться з
        // попереднього актуального прогону ДО перемикання актуальності, у тій самій транзакції.
        // RC15 (P2-C): так само для пропущених (поданих/затверджених) аркушів перерахунку документа; на кожен
        // документ прогону — окремий запис (послідовний прогін кількох документів).
        foreach (var item in carryOver ?? [])
        {
            if (item.MethodologyIds.Count > 0)
            {
                await results
                    .CarryOverResultsAsync(calculationRunId, item.DocumentId, item.MethodologyIds, ct, item.TableInstanceIds)
                    .ConfigureAwait(false);
            }
        }

        var superseded = await results
            .SwitchCurrentRunAsync(calculationRunId, profile.ToJson(), ct)
            .ConfigureAwait(false);

        // H20: the present run stayed. The issues and the outcomes of the rows are of this calculation, but they belong to that run.
        calculationRunId = await results.PresentRunOfAsync(calculationRunId, ct).ConfigureAwait(false) ?? calculationRunId;

        // AN-69: поточні проблеми проходу - у ТІЙ САМІЙ транзакції, що й результати й перемикання. Прогін, відмовлений
        // як старіший за актуальний (`Superseded`), нічого не замінює: його прохід застарів.
        if (issues is not null && !superseded.Any(s => s.RunId == calculationRunId))
        {
            _ = await issues
                .ReplaceAsync(
                    calculationRunId,
                    [.. profile.EvaluatedTables],
                    [
                        .. profile.UnmatchedRows.Select(r => new CalculationIssueInput(
                            r.TableInstanceId, r.RowNumber, r.RowKey, r.MethodologyId)),
                        // ✎ 10.11 (doc 95): відхилений правилом категорії рядок — теж проблема рядка, а не лише повідомлення задачі.
                        .. profile.RejectedRows
                            .DistinctBy(r => (r.TableInstanceId, r.RowKey, r.MethodologyId))
                            .Select(r => new CalculationIssueInput(
                                r.TableInstanceId, r.RowNumber, r.RowKey, r.MethodologyId,
                                ICalculationIssueStore.CategoryRuleRejected)),
                        // AN-164: рядок без значення через відсутні аргументи формул — проблема рядка, а не тихий нуль.
                        .. profile.MissingInputRows
                            .DistinctBy(r => (r.TableInstanceId, r.RowKey, r.MethodologyId))
                            .Select(r => new CalculationIssueInput(
                                r.TableInstanceId, r.RowNumber, r.RowKey, r.MethodologyId,
                                ICalculationIssueStore.MissingInputs)),
                        // B66: помилка кроку методики (#VALUE, #ARG…) — одна проблема на рядок з першим кроком і кодом.
                        .. profile.StepErrorRows
                            .DistinctBy(e => (e.Row.TableInstanceId, e.Row.RowKey, e.Row.MethodologyId))
                            .Select(e => new CalculationIssueInput(
                                e.Row.TableInstanceId, e.Row.RowNumber, e.Row.RowKey, e.Row.MethodologyId,
                                ICalculationIssueStore.StepError, e.StepCode, e.ErrorCode, e.FailedSteps)),
                        // B66: рядки, відсіяні фільтром активності (D-425), — ОДИН підсумок на таблицю з кількістю.
                        .. profile.InactiveTables
                            .DistinctBy(t => t.TableInstanceId)
                            .Select(t => new CalculationIssueInput(
                                t.TableInstanceId, t.FirstRowNumber, t.FirstRowKey, t.MethodologyId,
                                ICalculationIssueStore.RowInactive, AffectedCount: t.Count)),
                        .. profile.HeldYearColumns.Select(c => new CalculationIssueInput(
                            c.TableInstanceId, RowNumber: 0, c.FirstRowKey.Length == 0 ? c.ColumnCode : c.FirstRowKey, c.MethodologyId,
                            ICalculationIssueStore.YearResultHeld, c.ColumnCode, c.MonthDigits, c.Rows)),
                        .. profile.CompositionReads.Select(CompositionIssues.ToStore),
                        .. profile.HiddenOwners.Select(n => n.ToStore()),
                    ],
                    ct)
                .ConfigureAwait(false);

            // ✎ P-1124: проблеми неперерахованих таблиць (перенесені аркуші, пропущені подані/затверджені) — на новий прогін,
            // у тій самій транзакції: знятий прогін прибирається після коміту разом зі своїми проблемами (FK_CIssue_Run).
            if (superseded.Count > 0)
            {
                _ = await issues
                    .CarryOverAsync(calculationRunId, [.. superseded.Select(s => s.RunId)], ct)
                    .ConfigureAwait(false);
            }
        }

        // ✎ R3 F2 (AC-8/AC-9): row × methodology outcomes — one bulk write in the same transaction; rows of tables this run
        // did not evaluate (approved sheets, carried-over sheets) move from the superseded runs, as issues do.
        if (rowStatuses is not null && !superseded.Any(s => s.RunId == calculationRunId))
        {
            _ = await rowStatuses
                .WriteAsync(
                    calculationRunId, profile.RowStatuses, profile.EvaluatedTables,
                    [.. superseded.Select(s => s.RunId)], ct)
                .ConfigureAwait(false);
        }

        // ✎ P-1124-3 (D-609): позначка «зріз звітності застарів» (ФВ-10.5) і її запис у журнал прибрані разом
        // зі зрізами — звітність лише SSRS над сирим шаром rpt.*.
        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        return superseded;
    }
}
