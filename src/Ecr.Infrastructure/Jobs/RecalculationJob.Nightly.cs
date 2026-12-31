// src/Ecr.Infrastructure/Jobs/RecalculationJob.Nightly.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ PSS-15 (<c>D-562</c>, рішення людини 21.11): нічний перерахунок проєкту — лише документи, входи яких змінилися
/// після їхнього актуального прогону. ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 6): роки —
/// кожен рік проєкту, поки відкрите ВІКНО ПРОЄКТУ, відлічене від <c>Project.PeriodEnd</c> (<see cref="NightlyYears"/>),
/// а не «поточний і попередній за 31.12».
/// </summary>
/// <remarks>
/// <para>
/// Доти нічний розклад (<c>NightlyRecalculationScheduling</c>) переписував усі відкриті періоди всіх років кожного документа
/// кожного активного проєкту, навіть коли не змінилось нічого: на ~250 документів замовника — сотні прогонів за ніч, кожен із
/// трасою, що лише витісняє попередній (PSS-01). Тепер батьківська задача розкладу (<see cref="NightlyFanOutAsync"/>) для
/// кожного документа вирішує окремо (<see cref="NightlyDecisionAsync"/>) і ставить у чергу лише тих, кого треба рахувати.
/// </para>
/// <para>
/// ⛔ Правило пропуску — консервативне («сумніваєшся — рахуй»), рівнем ДОКУМЕНТА за рік, а не періоду: документ пропускається,
/// лише коли в КОЖНОГО відкритого періоду року рішення є актуальний прогін і жодного входу не змінено після найстаршого з них
/// (мінус <see cref="NightlyInputsSkew"/>); інакше документ рахується весь (усі відкриті періоди року за зростанням, як доти).
/// Рівень документа, бо формули й скрипти читають інші періоди того самого документа (<c>[Period:-1]</c>, <c>[Period:#k]</c>,
/// якір річної розкладки): правка лютого після прогону березня — вхід березня. Перелік входів —
/// <see cref="NightlyInputChangeQuery"/>; що не видно жодному з них (збій інкрементної задачі формул після прогону області
/// аркуша, правка бази в обхід застосунку), закриває вік: прогін старший за <see cref="NightlyMaxBaselineAge"/> — рахуємо.
/// </para>
/// <para>
/// ⚠ Затверджені аркуші — як у будь-якому системному прогоні (<c>D-493</c>/<c>D-510</c>, <c>D-557</c>): нічна дитина не
/// несе <c>IncludeApproved</c>, тож затверджені пропускаються з журналом, подані перераховуються з позначкою за зміною чисел
/// (B79). Повернення затвердженого аркуша в роботу (подія з <c>FromStatus = Approved</c>) — вхід: аркуш, пропущений поки був
/// затверджений, наступної ночі отримує перерахунок.
/// </para>
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>Код задачі в журналі обслуговування (<c>itg.MaintenanceRun</c>): один рядок на проєкт за ніч.</summary>
    public const string NightlyMaintenanceCode = "nightly-recalculation";

    /// <summary>Ключ каталогу підсумку батьківської задачі нічного розкладу («рік, поставлено, пропущено»).</summary>
    public const string NightlyFannedOutKey = "jobs.recalcNightlyFannedOut";

    /// <summary>
    /// Запас «до» актуального прогону: зміна, датована трохи РАНІШЕ за його старт, однаково вважається новою.
    /// </summary>
    /// <remarks>
    /// ⛔ Мітки часу ставить застосунок до коміту (правка комірки, довідник), тож транзакція, що комітиться ПІСЛЯ старту
    /// прогону, має мітку, ранішу за нього, — прогін її не бачив (RCSI). ✎ Огляд M1: довгі транзакції — імпорт книги,
    /// матеріалізація збору — ставлять <c>aud.CellChange.ChangedAt</c> на ПОЧАТКУ й комітяться за хвилини, тож запас —
    /// година (з запасом і на розбіжність годинників вузлів Api/воркера). Ціна — щонайбільше одна зайва ніч для документа,
    /// який правили в останню годину перед його прогоном: наступної ночі актуальний прогін пізніший за правку на години.
    /// </remarks>
    public static readonly TimeSpan NightlyInputsSkew = TimeSpan.FromMinutes(60);

    /// <summary>
    /// Найстарший актуальний прогін, який ще дозволяє пропуск: старший — документ рахується, навіть якщо входи «не змінились».
    /// </summary>
    /// <remarks>
    /// Страховка від входів, яких перелік <see cref="NightlyInputChangeQuery"/> не бачить (збій інкрементної задачі формул після
    /// прогону області аркуша, правка бази в обхід застосунку, логіка, що залежить від дати): щонайбільше 1–2 тижні
    /// застарілості, а повний нічний перерахунок кожного документа — раз на 8–14 ночей замість щоночі.
    /// <para>
    /// ✎ Огляд M2(c): межа документа — <see cref="NightlyMaxBaselineAgeOf"/> = 7 днів + (<c>Id % 7</c>) днів. Без розкиду
    /// перша (повна) ніч після оновлення повторювалась би для ВСІХ документів разом кожну восьму ніч.
    /// </para>
    /// <para>
    /// ✎ Огляд M3: вік міряється від <c>StartedAt</c> прогону, а не від <c>COALESCE(InputsAsOfUtc, StartedAt)</c>: прогін, що
    /// переніс результати затвердженого аркуша (<c>InputsAsOfUtc</c> далеко в минулому), інакше «старів» щоночі. Межа змін
    /// <c>since</c> — і далі від <c>COALESCE</c> (перенесені числа бачили довідник старого прогону).
    /// </para>
    /// </remarks>
    public static readonly TimeSpan NightlyMaxBaselineAge = TimeSpan.FromDays(7);

    /// <summary>Межа віку актуального прогону документа: <see cref="NightlyMaxBaselineAge"/> + (<c>Id % 7</c>) днів.</summary>
    /// <param name="documentId">Документ.</param>
    public static TimeSpan NightlyMaxBaselineAgeOf(long documentId)
        => NightlyMaxBaselineAge + TimeSpan.FromDays((int)(Math.Abs(documentId) % 7));

    /// <summary>Стеля документів-джерел (B179) у перевірці одного споживача; більше — «невідомо», документ рахується.</summary>
    private const int MaxNightlySourceDocuments = 500;

    /// <summary>Стеля версій шаблону документа в перевірці (поза нею — «невідомо», документ рахується).</summary>
    private const int MaxNightlyTemplateVersions = 64;

    /// <summary>
    /// ✎ Огляд L1: ціль черги документної задачі нічного розкладу — <c>doc{id}-y{year}-nightly</c>.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="year">Рік розкладу.</param>
    /// <remarks>
    /// Власна, а не <c>YearTargetOf</c> (<c>doc{id}-year</c>, діти перерахунку проєкту без року — інший обсяг, можливе
    /// перекриття затверджених) і не <c>YearScopedTargetOf</c> (кнопка «увесь рік» людини): злиття з тією, що чекає, лишає
    /// payload наявної задачі, тож нічна задача під чужою ціллю отримала б чужий обсяг чи <c>IncludeApproved</c>. Зливаються
    /// лише нічні задачі того самого документа й року (повторний запуск, поки перша ще в черзі).
    /// </remarks>
    public static string NightlyTargetOf(long documentId, int year)
        => string.Create(CultureInfo.InvariantCulture, $"doc{documentId}-y{year}-nightly");

    /// <summary>Поточний рік проєкту: календарний рік <paramref name="utcNow"/> у поясі майданчика проєкту.</summary>
    /// <param name="timeZoneId">Пояс проєкту (IANA, <c>Project.TimeZoneId</c>).</param>
    /// <param name="utcNow">Момент запуску (UTC).</param>
    public static int NightlyYear(string timeZoneId, DateTime utcNow)
        => NightlyToday(timeZoneId, utcNow).Year;

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 6): роки нічного розкладу проєкту за зростанням —
    /// кожен календарний рік проєкту (не пізніший за поточний), поки відкрите вікно проєкту.
    /// </summary>
    /// <param name="project">Поля проєкту (межі, пояс).</param>
    /// <param name="window">Вікно проєкту з <see cref="IProjectWindowResolver"/>.</param>
    /// <param name="utcNow">Момент запуску (UTC).</param>
    /// <remarks>
    /// Доти (PSS-15, уточнення 21.11): «поточний рік і попередній, поки <c>сьогодні ≤ 31.12 + зміщення</c>» — рік проєкту з
    /// хвостом понад рік (зміщення 400 днів) випадав із розкладу 1 січня позанаступного року, хоча його дані ще правили й
    /// перераховували. Тепер відлік — від <c>Project.PeriodEnd</c>: рік у обсязі рівно доти, доки відкрите вікно
    /// (<c>[…; PeriodEnd + зміщення)</c>, той самий момент, що в гейті перерахунку); зміщення понад 365 днів дає три роки
    /// проєктів у розкладі однієї ночі. Після кінця вікна — порожньо (перерахунок поза вікном однаково відмовляє).
    /// Майбутній рік проєкту (ще не настав у поясі майданчика) не рахується: відкритих періодів у ньому немає.
    /// </remarks>
    public static IReadOnlyList<int> NightlyYears(ProjectWindowFacts project, ProjectWindow window, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(project);
        var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        if (utc >= window.EndsAtUtc)
        {
            return [];
        }

        var currentYear = NightlyToday(project.TimeZoneId, utc).Year;
        return
        [
            .. Enumerable
                .Range(project.PeriodStart.Year, Math.Max(0, project.PeriodEnd.Year - project.PeriodStart.Year + 1))
                .Where(year => year <= currentYear),
        ];
    }

    private static DateOnly NightlyToday(string timeZoneId, DateTime utcNow)
    {
        var utc = utcNow.Kind == DateTimeKind.Utc ? utcNow : DateTime.SpecifyKind(utcNow, DateTimeKind.Utc);
        return DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(utc, SiteTimeZone.Create(timeZoneId).ToTimeZoneInfo()));
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Нічний перерахунок проєкту {ProjectId} за рік(и) {Years}: поставлено документних задач {Queued}, пропущено "
                  + "незмінних {Skipped}, без відкритих періодів року {NoScope}.")]
    private static partial void LogNightlyFannedOut(ILogger logger, int projectId, string years, int queued, int skipped, int noScope);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Нічний перерахунок проєкту {ProjectId}: рішення про документ {DocumentId} не вдалося — документ рахується "
                  + "(причина decisionError); решта розкладу йде далі.")]
    private static partial void LogNightlyDecisionFailed(ILogger logger, int projectId, long documentId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Nightly recalculation: the question what changed for {Documents} documents failed; each of them is asked alone.")]
    private static partial void LogNightlyQuestionFailed(ILogger logger, int documents, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Nightly recalculation: the changes shared by all documents could not be read; all {Documents} documents are recalculated "
                  + "(reason decisionError).")]
    private static partial void LogNightlySharedChangesFailed(ILogger logger, int documents, Exception exception);

    /// <summary>
    /// Лише тести: виклик на початку рішення про документ (кинути — змоделювати збій рішення, огляд H2).
    /// </summary>
    internal Func<RecalculationRequest, Task>? NightlyDecisionProbe { get; init; }

    /// <summary>Поточний рік проєкту для нічного завдання без року (шлях без планувальника).</summary>
    private async Task<int?> NightlyYearOfProjectAsync(int projectId, CancellationToken ct)
    {
        var zone = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.TimeZoneId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return zone is null ? null : NightlyYear(zone, clock.UtcNow);
    }

    /// <summary>
    /// Нічний розклад проєкту: документні задачі кожного року проєкту, поки відкрите його вікно (<see cref="NightlyYears"/>),
    /// й лише для документів, які треба рахувати; рішення — на документ і рік.
    /// </summary>
    /// <param name="scheduler">Планувальник.</param>
    /// <param name="request">Завдання розкладу (<see cref="RecalculationRequest.Nightly"/>) з визначеним <c>ProjectId</c>.</param>
    /// <param name="progress">Канал прогресу батьківської задачі.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Дитина — СИСТЕМНА робота черги: без автора й з позначкою батька (<see cref="RecalculationRequest.FanOutParentJobId"/>)
    /// ЗАВЖДИ, навіть коли канал прогресу не знає свого ідентифікатора: стеля дітей розкладу (<c>D-561</c>,
    /// <c>Jobs:Recalculation:FanOutMaxConcurrency</c>) і резерв останнього місця виконавця для ручних і авто тримаються саме на
    /// цій позначці (черга в базі — <c>FanOutParentJobId IS NOT NULL</c>, Quartz — <see cref="IsFanOutChild"/>).
    /// <para>
    /// Підсумок — і в рядку задачі (<see cref="NightlyFannedOutKey"/>: сторінка задач), і в журналі обслуговування
    /// (<see cref="NightlyMaintenanceCode"/>, подробиці з причинами).
    /// </para>
    /// </remarks>
    private async Task NightlyFanOutAsync(
        IBackgroundJobScheduler scheduler,
        RecalculationRequest request,
        IJobProgress progress,
        CancellationToken ct)
    {
        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == request.ProjectId)
            .Select(p => new { p.TimeZoneId, p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // ✎ recalc-window (план §6 п. 6): роки — кожен рік проєкту, поки відкрите вікно проєкту (резолвер; системне типове
        // читається раз на прогін розкладу й лише коли проєкт його успадковує). Явний Year у завданні — лише він (ручний
        // запуск, тести).
        var facts = project is null
            ? null
            : new ProjectWindowFacts(project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId);
        // Поточний рік проєкту — лише для підсумку прогону (журнал обслуговування, повідомлення), як доти.
        var current = project is null ? clock.UtcNow.Year : NightlyYear(project.TimeZoneId, clock.UtcNow);
        IReadOnlyList<int> window = request.Year is { } explicitYear
            ? [explicitYear]
            : facts is null
                ? []
                : NightlyYears(
                    facts,
                    await Application.Projects.ProjectWindowResolution
                        .ResolveAsync(windowResolver, windowDefaults, facts, ct)
                        .ConfigureAwait(false),
                    clock.UtcNow);

        // Роки, яких межі проєкту не зачіпають (явний Year поза проєктом), — нічого рахувати, без запитів по документах.
        List<int> years = project is null
            ? []
            : [.. window.Where(y => project.PeriodStart.Year <= y && project.PeriodEnd.Year >= y)];
        var parentId = (progress as IJobIdentity)?.JobId
                       ?? string.Create(CultureInfo.InvariantCulture, $"{nameof(IRecalculationJob)}-nightly-p{request.ProjectId}");

        var run = new MaintenanceRun(NightlyMaintenanceCode, clock.UtcNow);
        db.MaintenanceRuns.Add(run);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);

        try
        {
            var outcome = new NightlyOutcome();

            if (years.Count > 0)
            {
                var asked = new List<NightlyAsked>();

                // Контекст (кеш зв'язок джерел) — на рік: документи джерела шукаються в межах року.
                var contexts = years.ToDictionary(
                    y => y, y => new NightlyContext(request.ProjectId, y, request.NightlySkipUnchanged));

                foreach (var documentId in await ProjectDocumentIdsAsync(request.ProjectId, ct).ConfigureAwait(false))
                {
                    // Рішення — на документ І рік: попередній рік у пільговому строку — окрема документна задача зі своїм
                    // Year і своєю ціллю черги (doc{id}-y{year}-nightly), тож дві задачі документа не зливаються.
                    foreach (var year in years)
                    {
                        var child = request with
                        {
                            DocumentId = documentId,
                            PeriodKey = null,
                            Year = year,
                            FanOutParentJobId = parentId,
                            TriggeredByUserId = null,
                            IncludeApproved = false,
                            OverrideUserId = null,
                            OverrideReason = null,
                        };

                        // ✎ Огляд H2: збій рішення про ОДИН документ не зриває розклад решти проєкту — документ рахується
                        // («сумніваєшся — рахуй»), причина в журналі обслуговування — decisionError.
                        try
                        {
                            asked.Add(await NightlyDecisionAsync(child, contexts[year], ct).ConfigureAwait(false));
                        }
#pragma warning disable CA1031 // Рішення — оптимізація: будь-який збій означає «рахувати», а не «пропустити» чи «впасти».
                        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
                        {
                            asked.Add(new NightlyAsked(child, FailedDecision(child, ex), null));
                        }
                    }
                }

                // F27: what changed is asked once, for all documents that are left.
                foreach (var (child, decision) in await NightlyAnswersAsync(asked, ct).ConfigureAwait(false))
                {
                    outcome.Count(child.Year!.Value, decision);
                    if (decision.Verdict == NightlyVerdict.Archived && logger is not null)
                    {
                        LogArchivedProjectSkipped(logger, request.ProjectId, child.DocumentId);
                    }

                    if (decision.Verdict != NightlyVerdict.Recalculate)
                    {
                        continue;
                    }

                    await scheduler
                        .EnqueueCoalescedAsync<IRecalculationJob>(NightlyTargetOf(child.DocumentId, child.Year.Value), child, ct)
                        .ConfigureAwait(false);
                }
            }

            run.Complete(
                "Succeeded",
                outcome.ToJson(request.ProjectId, current, years, request.NightlySkipUnchanged),
                clock.UtcNow);
            await db.SaveChangesAsync(ct).ConfigureAwait(false);

            var yearsText = years.Count == 0
                ? current.ToString(CultureInfo.InvariantCulture)
                : string.Join(", ", years.Select(y => y.ToString(CultureInfo.InvariantCulture)));
            if (logger is not null)
            {
                LogNightlyFannedOut(logger, request.ProjectId, yearsText, outcome.Queued, outcome.Skipped, outcome.NoScope);
            }

            await progress
                .ReportAsync(
                    100,
                    JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(
                        NightlyFannedOutKey,
                        new Dictionary<string, string>(StringComparer.Ordinal)
                        {
                            ["year"] = yearsText,
                            ["count"] = outcome.Queued.ToString(CultureInfo.InvariantCulture),
                            ["skipped"] = (outcome.Skipped + outcome.NoScope).ToString(CultureInfo.InvariantCulture),
                        })),
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await MaintenanceRunFailure.RecordAsync(db, run, ex, clock.UtcNow).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Рішення нічного розкладу для одного документа: рахувати, пропустити (входи не змінились), нема чого (жодного відкритого
    /// періоду року) чи архів.
    /// </summary>
    /// <param name="child">Документна задача розкладу (рік — у <see cref="RecalculationRequest.Year"/>).</param>
    /// <param name="context">Спільне на проєкт за ніч.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// Правило (D-562): (1) періоди — ті самі, що порахувала б дитина: <see cref="RefusedPeriodsAsync"/> +
    /// <see cref="ScopePeriodsAsync"/> року; порожньо — нема чого. (2) У кожного з них, крім закритих якорів річної розкладки
    /// (методологій за ними немає), — актуальний прогін документа (документний або всього проєкту, найбільший <c>Id</c>);
    /// бракує хоч одного — рахуємо. (3) Межа <c>since</c> — найстарший із моментів входів цих прогонів
    /// (<c>COALESCE(InputsAsOfUtc, StartedAt)</c>, як у карті застарілості) мінус <see cref="NightlyInputsSkew"/> (60 хв);
    /// найстарший <c>StartedAt</c> старший за <see cref="NightlyMaxBaselineAgeOf"/> (7–13 днів) — рахуємо. (4) Будь-яка зміна
    /// входу після <c>since</c>
    /// (<see cref="NightlyInputChangeQuery"/>, зв'язки джерел) — рахуємо; інакше — пропуск. ✎ F27: step (4) is not answered here: the
    /// document gets the question, and <see cref="NightlyAnswersAsync"/> asks it for all documents together.
    /// </remarks>
    internal async Task<NightlyAsked> NightlyDecisionAsync(
        RecalculationRequest child, NightlyContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(child);
        ArgumentNullException.ThrowIfNull(context);

        if (NightlyDecisionProbe is { } probe)
        {
            await probe(child).ConfigureAwait(false);
        }

        IReadOnlySet<int> refused;
        try
        {
            refused = await RefusedPeriodsAsync(child, ct).ConfigureAwait(false);
        }
        catch (Ecr.Application.Errors.BusinessRuleException archived)
            when (archived.Details is { } details
                  && details.TryGetValue("denial", out var denial)
                  && denial as string == nameof(Ecr.Application.Calculations.RecalculationWriteDenial.ProjectArchived))
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Archived, NightlyReason.None), null);
        }

        var periods = await ScopePeriodsAsync(child, refused, ct).ConfigureAwait(false);
        if (periods.Count == 0)
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.NoOpenPeriods, NightlyReason.None), null);
        }

        if (!context.SkipUnchanged)
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.Forced), null);
        }

        var measured = periods.ToList();
        if (measured.Count == 0)
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.NoBaseline), null);
        }

        var documentId = child.DocumentId;
        var setting = (context.HiddenSetting ??= new(await HiddenSettingAsync(ct).ConfigureAwait(false))).Value;
        var runs = await NightlyBaselinesAsync(db, child.ProjectId, documentId, measured, setting, ct).ConfigureAwait(false);

        // Найбільший Id на період — перший у порядку вище.
        var baseline = runs.GroupBy(r => r.Period).ToDictionary(g => g.Key, g => g.First());
        if (measured.Exists(p => !baseline.ContainsKey(p)))
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.NoBaseline), null);
        }

        // F400: calculated with the other position of the switch, wholly or in part. The baselines are of open months only.
        if (baseline.Values.Any(b => b.GaveReason != HiddenOwnerRules.IsOn(setting)))
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.Configuration), null);
        }

        // ✎ Огляд M3: вік — від старту прогону (перенесення результатів затвердженого аркуша не «старить» його щоночі);
        // M2(c): межа з розкидом за документом.
        var oldestStart = DateTime.SpecifyKind(baseline.Values.Min(b => b.StartedAt), DateTimeKind.Utc);
        if (clock.UtcNow - oldestStart > NightlyMaxBaselineAgeOf(documentId))
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.BaselineAged), null);
        }

        var since = DateTime.SpecifyKind(baseline.Values.Min(b => b.Inputs), DateTimeKind.Utc) - NightlyInputsSkew;

        // Версії шаблону документа (структура, формули, прив'язки цих версій) і шаблони — для зв'язок джерел.
        var versions = (await DocumentTablesAsync(db, documentId, ct).ConfigureAwait(false))
            .Select(t => new { t.TemplateVersionId, t.TemplateId })
            .Distinct()
            .OrderBy(x => x.TemplateVersionId)
            .ToList();
        if (versions.Count > MaxNightlyTemplateVersions)
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.Configuration), null);
        }

        var sources = new List<NightlySource>();
        foreach (var templateId in versions.Select(v => v.TemplateId).Distinct())
        {
            sources.AddRange(await NightlySourcesOfAsync(templateId, context, ct).ConfigureAwait(false));
        }

        if (sources.Exists(s => s.UpdatedAt is { } updated && updated >= since))
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.Source), null);
        }

        var sourceDocuments = sources.SelectMany(s => s.DocumentIds).Where(id => id != documentId).Distinct().ToList();
        if (sources.Exists(s => s.Overflow) || sourceDocuments.Count > MaxNightlySourceDocuments)
        {
            return new NightlyAsked(child, new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.Source), null);
        }

        // ⚠ Версії ДОКУМЕНТА (за екземплярами), не Project.TemplateVersionId (B74, зникає в P6): записи журналу періодів, що
        // пишуться під версією проєкту, ловить і так гілка станів періодів (doc.Period.StateChangedAt).
        int[] templateVersionIds = [.. versions.Select(v => v.TemplateVersionId).Distinct()];
        return new NightlyAsked(
            child, null, new NightlyInputProbe(child.ProjectId, documentId, since, templateVersionIds, [.. sourceDocuments]));
    }

    /// <summary>The current runs of the months of a document, its own and those of the whole project; the newest of a month first.</summary>
    /// <param name="db">Context.</param>
    /// <param name="projectId">Project.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="months">Months.</param>
    /// <param name="setting">The switch of hidden owners as it stands (<see cref="HiddenSettingAsync"/>); <c>null</c> - it has no row.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The profile of a run is a large text. ⛔ Without a row of the switch the command does not name it: a condition inside the command does not help, the server
    /// reads the text all the same.
    /// </remarks>
    internal static Task<List<NightlyBaseline>> NightlyBaselinesAsync(
        Persistence.EcrDbContext db, int projectId, long documentId, IReadOnlyCollection<int> months, string? setting, CancellationToken ct)
    {
        var runs = db.CalculationRuns
            .AsNoTracking()
            .Where(r => r.ProjectId == projectId
                        && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus
                        && r.PeriodKey != null
                        && months.Contains(r.PeriodKey.Value)
                        && (r.DocumentId == null || r.DocumentId == documentId))
            .OrderBy(r => r.PeriodKey)
            .ThenByDescending(r => r.Id)
            .Take(MaxPeriods * 4);
        return (setting is null
                ? runs.Select(r => new NightlyBaseline(r.PeriodKey!.Value, r.StartedAt, r.InputsAsOfUtc ?? r.StartedAt, false))
                : runs.Select(r => new NightlyBaseline(
                    r.PeriodKey!.Value, r.StartedAt, r.InputsAsOfUtc ?? r.StartedAt,
                    r.ModulesProfileJson != null && r.ModulesProfileJson.Contains(ModuleProfile.HiddenGivesReasonOn))))
            .ToListAsync(ct);
    }

    /// <summary>The switch of hidden owners as it stands; <c>null</c> - it has no row, so it was never turned on.</summary>
    private async Task<string?> HiddenSettingAsync(CancellationToken ct)
        => (await db.Database
            .SqlQuery<string>($"SELECT s.Value AS [Value] FROM sys_ecr.SystemSetting AS s WHERE s.[Key] = {HiddenOwnerRules.SettingKey}")
            .ToListAsync(ct)
            .ConfigureAwait(false)).FirstOrDefault();

    /// <summary>The decisions in the order of the documents: one question about the changes for all that need it.</summary>
    /// <param name="asked">The documents with what is known without that question.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// If the question about the documents fails (a deadlock, a timeout), every document is asked alone, and only the ones whose own
    /// question fails as well are recalculated without an answer. The changes shared by all are read once, before that: if that fails, it is
    /// not asked again for each document - a timeout would be waited for as many times - and all are recalculated.
    /// </remarks>
    private async Task<IReadOnlyList<(RecalculationRequest Child, NightlyDecision Decision)>> NightlyAnswersAsync(
        List<NightlyAsked> asked, CancellationToken ct)
    {
        var open = asked.Where(a => a.Probe is not null).ToList();
        if (open.Count == 0)
        {
            return [.. asked.Select(a => (a.Child, a.Decision!))];
        }

        var probes = open.Select(a => a.Probe!).ToList();
        IReadOnlyList<NightlyPassChanges.SharedChange> shared;
        try
        {
            shared = await NightlyPassChanges.SharedChangesAsync(db, probes, ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The decision only saves work: without an answer the documents are recalculated, never skipped.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                LogNightlySharedChangesFailed(logger, open.Count, ex);
            }

            var unknown = new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.DecisionError);
            return [.. asked.Select(a => (a.Child, a.Decision ?? unknown))];
        }

        var answers = new Dictionary<NightlyAsked, NightlyDecision>(ReferenceEqualityComparer.Instance);
        try
        {
            var reasons = await NightlyPassChanges.FirstChangesAsync(db, probes, shared, ct).ConfigureAwait(false);
            for (var i = 0; i < open.Count; i++)
            {
                answers[open[i]] = DecisionOf(reasons[i]);
            }
        }
#pragma warning disable CA1031 // The decision only saves work: whatever fails is asked again or recalculated, never skipped.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            if (logger is not null)
            {
                LogNightlyQuestionFailed(logger, open.Count, ex);
            }

            foreach (var one in open)
            {
                answers[one] = await NightlyAnswerAloneAsync(one, shared, ct).ConfigureAwait(false);
            }
        }

        return [.. asked.Select(a => (a.Child, a.Decision ?? answers[a]))];
    }

    private async Task<NightlyDecision> NightlyAnswerAloneAsync(
        NightlyAsked asked, IReadOnlyList<NightlyPassChanges.SharedChange> shared, CancellationToken ct)
    {
        try
        {
            return DecisionOf((await NightlyPassChanges.FirstChangesAsync(db, [asked.Probe!], shared, ct).ConfigureAwait(false))[0]);
        }
#pragma warning disable CA1031 // As above.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            return FailedDecision(asked.Child, ex);
        }
    }

    private static NightlyDecision DecisionOf(NightlyReason? change)
        => change is { } reason
            ? new NightlyDecision(NightlyVerdict.Recalculate, reason)
            : new NightlyDecision(NightlyVerdict.Unchanged, NightlyReason.None);

    /// <summary>The decision about a document that could not be taken: it is recalculated, and the reason is logged.</summary>
    private NightlyDecision FailedDecision(RecalculationRequest child, Exception exception)
    {
        if (logger is not null)
        {
            LogNightlyDecisionFailed(logger, child.ProjectId, child.DocumentId, exception);
        }

        return new NightlyDecision(NightlyVerdict.Recalculate, NightlyReason.DecisionError);
    }

    /// <summary>
    /// Джерела «документ-джерело → споживач» (✎ P4: шаблони-джерела прямого посилання, <c>cfg.Template.Source*</c>), де шаблон
    /// <paramref name="consumerTemplateId"/> — споживач, з документами джерела в поточному році (і попередньому: читання
    /// минулого місяця з січня).
    /// </summary>
    /// <remarks>
    /// Кеш на шаблон за ніч (<see cref="NightlyContext.SourcesByConsumer"/>): документи одного шаблону — один запит зв'язок;
    /// шаблон без зв'язок — один запит і порожньо. Документи джерела — за екземплярами таблиць версій шаблону-джерела (як у
    /// хуку джерела, <c>SourceDocumentChangeHook</c>); понад стелю — «переповнено», і споживач рахується.
    /// ✎ B179 L7 (D-574): споживача зв'язки називає граф залежностей (<see cref="IDependencyGraphProvider"/>), як у воротах
    /// і перевірці <c>STALE_APPROVED_DEPENDENT</c>; ручну таблицю споживачів знято. Без графа (ручна збірка задачі в тесті)
    /// джерел немає — як у <c>ConsistencyCheckJob</c>; контейнер Api і воркера граф дає завжди (тест складання воркера).
    /// </remarks>
    private async Task<IReadOnlyList<NightlySource>> NightlySourcesOfAsync(
        int consumerTemplateId, NightlyContext context, CancellationToken ct)
    {
        if (context.SourcesByConsumer.TryGetValue(consumerTemplateId, out var cached))
        {
            return cached;
        }

        if (dependencyGraph is null)
        {
            context.SourcesByConsumer[consumerTemplateId] = [];
            return [];
        }

        // ✎ hse400-direct-ref P2: ключ — шаблон-джерело (зв'язка B80 до P4 і пряме посилання DOCVALUE).
        var dependencies = (await dependencyGraph.GetAsync(ct).ConfigureAwait(false)).TemplateDependencies
            .Where(d => d.ConsumerTemplateId == consumerTemplateId)
            .ToList();
        if (dependencies.Count == 0)
        {
            context.SourcesByConsumer[consumerTemplateId] = [];
            return [];
        }

        var wanted = dependencies.Select(d => d.EdgeKey).ToHashSet();
        var bindings = (await Persistence.SourceLinks
                .LoadAsync(db, ct, [.. dependencies.Where(d => d.Direct).Select(d => d.SourceTemplateId).Distinct()])
                .ConfigureAwait(false))
            .Where(l => wanted.Contains(l.EdgeKey))
            .ToList();

        var fromKey = ((context.Year - 1) * 100) + 1;
        var toKey = (context.Year * 100) + 99;
        var result = new List<NightlySource>(bindings.Count);
        foreach (var binding in bindings)
        {
            // Лише пряме посилання — документи-джерела лише ПРОЄКТУ споживача (P-1130-HSE400-PROJ).
            int? project = context.ProjectId;
            var documents = await (
                    from i in db.TableInstances.AsNoTracking()
                    where i.PeriodKeyValue >= fromKey && i.PeriodKeyValue <= toKey
                    join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                    join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                    join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                    where v.TemplateId == binding.SourceTemplateId
                    join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                    where project == null || d.ProjectId == project
                    select i.DocumentId)
                .Distinct()
                .OrderBy(id => id)
                .Take(MaxNightlySourceDocuments + 1)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            result.Add(new NightlySource(
                binding.UpdatedAt,
                documents,
                documents.Count > MaxNightlySourceDocuments,
                binding.EdgeKey));
        }

        context.SourcesByConsumer[consumerTemplateId] = result;
        return result;
    }

    /// <summary>Лічильники нічного розкладу проєкту — для журналу обслуговування і рядка задачі.</summary>
    private sealed class NightlyOutcome
    {
        private readonly SortedDictionary<string, int> reasons = new(StringComparer.Ordinal);

        private readonly SortedDictionary<string, int[]> byYear = new(StringComparer.Ordinal);

        public int Queued { get; private set; }

        public int Skipped { get; private set; }

        public int NoScope { get; private set; }

        public int Archived { get; private set; }

        public void Count(int year, NightlyDecision decision)
        {
            var yearKey = year.ToString(CultureInfo.InvariantCulture);
            if (!byYear.TryGetValue(yearKey, out var counts))
            {
                byYear[yearKey] = counts = new int[4];
            }

            counts[(int)decision.Verdict]++;
            switch (decision.Verdict)
            {
                case NightlyVerdict.Recalculate:
                    Queued++;
                    var key = JsonNamingPolicy.CamelCase.ConvertName(decision.Reason.ToString());
                    reasons[key] = reasons.GetValueOrDefault(key) + 1;
                    break;
                case NightlyVerdict.Unchanged:
                    Skipped++;
                    break;
                case NightlyVerdict.NoOpenPeriods:
                    NoScope++;
                    break;
                default:
                    Archived++;
                    break;
            }
        }

        /// <summary>
        /// Підсумок: <c>year</c> — поточний рік проєкту, <c>years</c> — роки розкладу (з попереднім у пільговому строку),
        /// лічильники — документні рішення за всі роки разом, <c>byYear</c> — розбивка за роком.
        /// </summary>
        public string ToJson(int projectId, int year, IReadOnlyList<int> years, bool skipUnchanged)
            => JsonSerializer.Serialize(new
            {
                projectId,
                year,
                years,
                skipUnchanged,
                queued = Queued,
                skippedUnchanged = Skipped,
                noOpenPeriods = NoScope,
                archived = Archived,
                reasons,
                byYear = byYear.ToDictionary(
                    p => p.Key,
                    p => new
                    {
                        queued = p.Value[(int)NightlyVerdict.Recalculate],
                        skippedUnchanged = p.Value[(int)NightlyVerdict.Unchanged],
                        noOpenPeriods = p.Value[(int)NightlyVerdict.NoOpenPeriods],
                        archived = p.Value[(int)NightlyVerdict.Archived],
                    },
                    StringComparer.Ordinal),
            });
    }
}

/// <summary>✎ PSS-15: що нічний розклад вирішив про документ.</summary>
public enum NightlyVerdict
{
    /// <summary>Поставити документну задачу (усі відкриті періоди року рішення).</summary>
    Recalculate,

    /// <summary>Входи не змінились після актуального прогону кожного відкритого періоду — пропуск.</summary>
    Unchanged,

    /// <summary>У році рішення немає відкритого періоду (усе закрито, затверджено, або документ без року).</summary>
    NoOpenPeriods,

    /// <summary>Проєкт архівований чи архівується (B69/B81) — архівні дані не перераховуються.</summary>
    Archived,
}

/// <summary>✎ PSS-15: чому документ рахується (перше знайдене; журнал обслуговування, <c>reasons</c>).</summary>
public enum NightlyReason
{
    /// <summary>Не рахується.</summary>
    None = 0,

    /// <summary>Правка комірки (будь-яке походження, крім перерахунку й подій помилки формули) чи рядка документа.</summary>
    CellEdits = 1,

    /// <summary>Нові чи змінені екземпляри таблиць документа (перенос версії шаблону, нова таблиця).</summary>
    Instances = 2,

    /// <summary>
    /// Data of a registry the document reads (<c>cfg.RegistryDef.DataChangedAt</c>), or of any registry if what it reads is not known.
    /// </summary>
    Registry = 3,

    /// <summary>Публікація версії методології чи шаблону, перемикання рушія (<c>aud.PublicationEvent</c>).</summary>
    Publication = 4,

    /// <summary>
    /// Зміна конфігурації (<c>aud.StructureChange</c>): формули, структура версій документа, прив'язки методологій, довідники,
    /// періоди проєкту; або версій документа понад стелю перевірки.
    /// </summary>
    Configuration = 5,

    /// <summary>Перехід стану періоду проєкту (зокрема Reopen) чи виняток «місяць відкрито для документа».</summary>
    PeriodState = 6,

    /// <summary>Затверджений аркуш повернуто в роботу (подія з <c>FromStatus = Approved</c>).</summary>
    Unapproved = 7,

    /// <summary>Документ-джерело (B179) змінено, перераховано чи змінено його погодження; змінено саму зв'язку.</summary>
    Source = 8,

    /// <summary>
    /// ✎ Огляд H1: документ торкнуто (<c>doc.Document.ModifiedAt</c>) — шапка, склад копій аркушів, видалення рядка синком подій:
    /// зміни, яких немає в журналах правок комірок і рядків.
    /// </summary>
    Document = 9,

    /// <summary>✎ Огляд H2: рішення про документ впало винятком — документ рахується (див. журнал застосунку).</summary>
    DecisionError = 23,

    /// <summary>Нема з чим порівнювати: у відкритого періоду немає актуального прогону документа.</summary>
    NoBaseline = 20,

    /// <summary>Актуальний прогін старший за <see cref="RecalculationJob.NightlyMaxBaselineAge"/>.</summary>
    BaselineAged = 21,

    /// <summary>Пропуск незмінних вимкнено (<c>Jobs:NightlyRecalculation:SkipUnchanged = false</c>).</summary>
    Forced = 22,
}

/// <summary>✎ PSS-15: рішення про документ і його причина.</summary>
/// <param name="Verdict">Що робити.</param>
/// <param name="Reason">Чому рахувати; <see cref="NightlyReason.None"/> — не рахувати.</param>
public sealed record NightlyDecision(NightlyVerdict Verdict, NightlyReason Reason);

/// <summary>✎ PSS-15: спільне для всіх документів проєкту за ніч.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="Year">Рік рішення (поточний чи попередній у пільговому строку).</param>
/// <param name="SkipUnchanged">Пропускати незмінні.</param>
internal sealed record NightlyContext(int ProjectId, int Year, bool SkipUnchanged)
{
    /// <summary>Зв'язки джерел за шаблоном-споживачем (кеш на ніч).</summary>
    public Dictionary<int, IReadOnlyList<NightlySource>> SourcesByConsumer { get; } = [];

    /// <summary>F400: the switch of hidden owners, asked once for all documents of the year.</summary>
    public HiddenSetting? HiddenSetting { get; set; }
}

/// <summary>F400: the switch of hidden owners as a night has read it.</summary>
/// <param name="Value">Its value; <c>null</c> - it has no row.</param>
internal sealed record HiddenSetting(string? Value);

/// <summary>A current run a night compares with.</summary>
/// <param name="Period">Month.</param>
/// <param name="StartedAt">Its start.</param>
/// <param name="Inputs">What it has read is of this moment.</param>
/// <param name="GaveReason">Calculated with the switch of hidden owners on; <c>false</c> also when the switch has no row.</param>
internal sealed record NightlyBaseline(int Period, DateTime StartedAt, DateTime Inputs, bool GaveReason);

/// <summary>F27: a document of the night: decided already, or with the question what changed.</summary>
/// <param name="Child">The job of the document.</param>
/// <param name="Decision">The decision; <c>null</c> - it depends on the answer to <paramref name="Probe"/>.</param>
/// <param name="Probe">The question; <c>null</c> - none is needed.</param>
internal sealed record NightlyAsked(RecalculationRequest Child, NightlyDecision? Decision, NightlyInputProbe? Probe);

/// <summary>✎ PSS-15: зв'язка документа-джерела для перевірки споживача.</summary>
/// <param name="UpdatedAt">Коли змінено стан чи біти зв'язки.</param>
/// <param name="DocumentIds">Документи шаблону-джерела.</param>
/// <param name="Overflow">Документів понад стелю — перелік неповний.</param>
/// <param name="EdgeKey">
/// ✎ PERF-06b (<c>D-572</c>): ребро графа (обсяг для помісячної гілки джерел детектора кнопки): зв'язка або (✎ hse400-direct-ref
/// P2) від'ємний шаблон-джерело прямого посилання.
/// </param>
internal sealed record NightlySource(DateTime? UpdatedAt, IReadOnlyList<long> DocumentIds, bool Overflow, int EdgeKey = 0);
