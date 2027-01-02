// src/Ecr.Application/Documents/CalcStatus/GetDocumentCalcStatusHandler.cs
using System.Diagnostics;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Application.Documents.CalcStatus;

/// <summary>
/// ✎ D-577 (L3): стан розрахунку документа для чипа рядка стану — <c>GET /documents/{id}/calc-status?periodKey=</c>.
/// Право й видимість — ті самі, що в «Перерахувати» (<see cref="RecalculateDocumentHandler"/>): <c>Document.View</c> у проєкті
/// документа і видимий документ (інакше 404).
/// </summary>
/// <remarks>
/// ⛔ BUG-3/BUG-4 (UX-огляд): стан перерахунку жив у пам'яті вкладки — перезавантаження, інша вкладка, чужа чи нічна
/// задача давали «Recalculate», хоча задача вже йде, а провал був лише тостом. Тепер стан — із сервера.
/// <para>
/// ⚠ Видимість застарілості — як у картці (R-7, D-446): читач, якому в проєкті документа сховано аркуш, таблицю чи
/// колонку, застарілості не отримує (<c>resultsStale = null</c>, причина <c>PartiallyHidden</c>), а імен авторів задач —
/// теж. Стан задач (у черзі, рахується, провал) лишається: він нічого схованого не розкриває.
/// </para>
/// <para>
/// ⚠ Ціна: без застарілості й задач — 3 вузькі запити (застарілі місяці, задачі документа за фільтрованим індексом
/// <c>IX_JobProgress_Document_Active</c>, актуальні прогони за <c>IX_CalculationRun</c>…Current) + провал за добу
/// (<c>IX_JobProgress_State_UpdatedAt</c>, лише <c>Failed</c>). Стани періодів і аркушів — лише коли є застарілий місяць.
/// Клієнт опитує цей ресурс, поки є задача в черзі чи в роботі.
/// </para>
/// <para>
/// F199: which calculations are owed is decided in one place, the gate of submission. When no job can be named, it is asked: the screen never
/// says "calculated" about a month the server refuses to submit because its calculation is still owed. Everybody who has the document open
/// asks, and it may be owed for hours, so the answer is kept for <see cref="CacheLifetime"/>; the submission asks the gate itself.
/// </para>
/// </remarks>
public sealed class GetDocumentCalcStatusHandler(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IDocumentCalcStatusStore store,
    Issues.SheetMonthState state,
    IClock clock,
    IJobQueuePosition? queuePosition = null,
    ITemplateLayoutRegistry? layouts = null,
    IProjectVersionTimeline? timeline = null,
    // ✎ D-577 (огляд M7): короткий кеш застарілості, актуального прогону й провалу на документ і період; без нього — щоразу.
    IMemoryCache? cache = null,
    // ✎ B2 L0 (A-1): шаблон документа для шкали пари (проєкт, шаблон); без нього (тести) — основний шаблон проєкту.
    IDocumentStore? documents = null,
    ISourceRefreshStore? refreshes = null,
    ISourceCascadePendingGate? gate = null,
    IPeriodStore? periods = null)    // `null` - tests.
{
    /// <summary>
    /// ✎ Огляд M7: скільки живе кеш частини «застарілість + провал». Ключ несе склад живих задач документа (JobId і стан) і
    /// кінець актуального прогону (вузький запит щоразу): старт, завершення чи провал задачі й новий прогін — новий ключ, тож
    /// чип не відстає від них; правка без задачі видна щонайпізніше через це вікно.
    /// </summary>
    public static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(4);

    /// <summary>How long it is remembered when a job was seen: longer than a question to the gate can last.</summary>
    private static readonly TimeSpan QuestionLifetime = TimeSpan.FromMinutes(1);

    /// <summary>Право — як у перерахунку свого документа.</summary>
    public const string Permission = RecalculateDocumentHandler.Permission;

    /// <summary>Наскільки давній провал ще показується (новіший успішний прогін знімає його раніше).</summary>
    public static readonly TimeSpan FailureWindow = TimeSpan.FromHours(24);

    /// <summary>Стан розрахунку документа.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період на екрані.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="afterJob">A job of the document has just ended: what it has left behind is asked anew, not taken from a moment ago.</param>
    /// <exception cref="Errors.NotFoundException"><c>ECR-DOC-0404</c> — документ невидимий чи не існує.</exception>
    public async Task<DocumentCalcStatusDto> HandleAsync(long documentId, int periodKey, CancellationToken ct, bool afterJob = false)
    {
        var key = PeriodKey.Parse(periodKey);
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);
        // ✎ b30: роль, звужена місяцями, поза своїм місяцем документа не бачить (404, як картка).
        await DocumentVisibility.RequireVisibleInPeriodAsync(access, profile, documentId, key.Value, Permission, ct).ConfigureAwait(false);

        var projectId = await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false)
                        ?? throw DocumentVisibility.NotFound(documentId);

        var year = await YearOfAsync(documentId, projectId, key, ct).ConfigureAwait(false);

        // ✎ b30 (role-scope-lows AC-2): у річній розкладці застарілі місяці й час прогону — по ВСЬОМУ року, тож читач, якому
        // схований хоч один місяць року (роль, звужена місяцями), їх не отримує — як і читач зі схованим у місяці запиту.
        var hidden = false;
        DocumentReadScope? scope = null;
        if (DocumentSheetVisibility.HasRestrictions(profile))
        {
            scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
            hidden = DocumentSheetVisibility.IsProjectNarrowed(scope.InPeriod(key))
                     || (year is { } y && DocumentSheetVisibility.NarrowedInYear(scope, y));
        }

        var me = currentUser.UserId;
        // The first reading of the state: everything below is read after its moment.
        var found = await store.ActiveAsync(documentId, key.Year, ct).ConfigureAwait(false);
        var jobs = found.Jobs
            .OrderBy(j => j.State == "Running" ? 0 : 1)
            .ThenBy(j => j.QueuedAt)
            .ToList();
        // ✎ P-1204-ISSUES-ONE-SOURCE: адміністратор усього перераховує й закритий місяць (AC-45) — для нього він «перерахується».
        var bypassClosed = !hidden && profile.AdministersAll; // показ: слід лишає сама дія (RecalculateDocumentHandler)
        var (months, calculatedAt, failures) = await FactsAsync(documentId, projectId, key, year, hidden, bypassClosed, jobs, ct, profile).ConfigureAwait(false);
        var recalculable = months.Where(m => m.Recalculable).ToList();

        var failure = failures.Count > 0 ? failures[0] : null;

        // Jobs and the last failure are named for the months the reader sees only; one that belongs to no month - to its author only, when
        // some month is closed to the reader. The cache of the facts is shared by the readers, so this comes after it.
        if (scope is { } limits)
        {
            // A month opened for a sheet this document was made without shows nothing, so it is not named.
            var sheets = await NamedMonths.SheetsAsync(documents, documentId, ct).ConfigureAwait(false);
            var monthsClosed = profile.ProjectsSeenWithinScope().Any()
                               || !Enumerable.Range(1, 12).All(m => NamedMonths.MonthOfSheets(limits, (key.Year * 100) + m, sheets));
            bool Shown(int? period, int? author)
                => period is { } p ? NamedMonths.MonthOfSheets(limits, p, sheets) : !monthsClosed || (me is not null && author == me);
            jobs = [.. jobs.Where(j => Shown(j.CurrentPeriodKey, j.CreatedByUserId))];
            failure = failures.FirstOrDefault(f => Shown(f.PeriodKey, f.CreatedByUserId));
        }

        var active = new List<CalcActiveJobDto>();
        foreach (var job in jobs)
        {
            var position = job.State == "Queued" && queuePosition is not null
                ? await queuePosition.GetAsync(job.JobId, ct).ConfigureAwait(false)
                : null;
            active.Add(new CalcActiveJobDto(
                job.JobId, job.State, CalcJobKinds.Of(job.TargetKey ?? job.JobId, job.CreatedByUserId), job.Percent,
                position?.Position, position?.EstimatedStartAt, job.StepDone, job.StepTotal, job.CurrentPeriodKey,
                Utc(job.QueuedAt), Utc(job.StartedAt), Own: me is not null && job.CreatedByUserId == me,
                StartedByDisplayName: hidden ? null : job.CreatedByDisplayName));
        }

        // A job that is seen changes what is owed after it: what was asked about before this moment is not kept any more.
        if (afterJob || active.Count > 0)
        {
            cache?.Set(OwedKey(documentId, key.Value), new OwedAnswer(Stopwatch.GetTimestamp(), found.ReadAt, null), QuestionLifetime);
        }

        // What the gate has said may be known from a moment ago. The answer is as old as that then, or the page would keep it instead of one that
        // was read in between (F80).
        var readAt = found.ReadAt;
        if (active.Count == 0)
        {
            var (owed, knownSince) = await IsOwedAsync(documentId, key.Value, found.ReadAt, ct).ConfigureAwait(false);
            readAt = knownSince < readAt ? knownSince : readAt;
            if (owed)
            {
                active.Add(new CalcActiveJobDto(
                    CalcJobKinds.Owed, "Queued", CalcJobKinds.Owed, 0, null, null, null, null, null, null, null, Own: false, StartedByDisplayName: null));
            }
        }

        var refresh = refreshes is null ? null : await RefreshAsync(documentId, key.Value, year is not null, hidden, ct).ConfigureAwait(false);
        return new DocumentCalcStatusDto(
            documentId,
            key.Value,
            year,
            ResultsStale: hidden ? null : recalculable.Count > 0,
            ResultsStaleSince: hidden ? null : recalculable.Min(m => m.Since),
            ResultsStaleUndetermined: hidden ? ResultsStaleUndeterminedReason.PartiallyHidden : null,
            months,
            active,
            calculatedAt,
            failure is null
                ? null
                : new CalcFailureDto(
                    failure.JobId, Utc(failure.FailedAt)!.Value, failure.ErrorCode, failure.CorrelationId,
                    CalcJobKinds.Of(failure.TargetKey ?? failure.JobId, failure.CreatedByUserId),
                    Own: me is not null && failure.CreatedByUserId == me),
            refresh,
            Utc(readAt));
    }

    /// <summary>
    /// Whether the gate holds the month for a calculation. A refresh from the sources is told by <see cref="DocumentCalcStatusDto.SourceRefresh"/>;
    /// a stored recalculation that could not be read for too long holds nothing. One answer for all readers: it says nothing about whose
    /// calculation it is, or of which month. With it goes the moment since when it is known, by the clock of the database.
    /// </summary>
    private async Task<(bool Owed, DateTime KnownSince)> IsOwedAsync(long documentId, int periodKey, DateTime now, CancellationToken ct)
    {
        if (gate is null)
        {
            return (false, now);
        }

        var cacheKey = OwedKey(documentId, periodKey);
        if (cache is not null && cache.TryGetValue(cacheKey, out OwedAnswer? known) && known?.Owed is { } answer)
        {
            return (answer, known.ReadAt);
        }

        var askedAt = Stopwatch.GetTimestamp();
        var owed = await gate.GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false)
            is not (CascadePendingReason.None or CascadePendingReason.NotQueuedOverdue or CascadePendingReason.SourceRefresh);

        // Answers do not come in the order of the questions: one asked before a job has ended does not take the place of a newer one.
        if (cache is not null && !(cache.TryGetValue(cacheKey, out OwedAnswer? newer) && newer?.AskedAt > askedAt))
        {
            cache.Set(cacheKey, new OwedAnswer(askedAt, now, owed), CacheLifetime);
        }

        return (owed, now);
    }

    /// <summary>
    /// What the gate said and when it was asked: <c>AskedAt</c> orders the questions of this server, <c>ReadAt</c> is of the clock of the
    /// database. Without <c>Owed</c> - a job was seen then, and nothing was asked since.
    /// </summary>
    private sealed record OwedAnswer(long AskedAt, DateTime ReadAt, bool? Owed);

    private static string OwedKey(long documentId, int periodKey)
        => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"calc-owed:{documentId}:{periodKey}");

    /// <summary>The refresh from the sources of the month on the screen: everybody who has the sheet open sees that approval waits for it.</summary>
    private async Task<SourceRefreshStateDto?> RefreshAsync(
        long documentId, int periodKey, bool yearLayout, bool hidden, CancellationToken ct)
    {
        var cacheKey = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"source-refresh-failure:{documentId}:{periodKey}");

        // The failure is asked for together with the refresh that runs, but only when it is not known from a moment ago.
        SourceRefreshFailure? failure = null;
        var known = cache is not null && cache.TryGetValue(cacheKey, out failure);
        SourceRefreshLive? running;
        if (known)
        {
            running = await refreshes!.FindLiveAsync(documentId, periodKey, wholeYear: true, ct).ConfigureAwait(false);
        }
        else
        {
            (running, failure) = await refreshes!
                .FindLiveAndLastFailureAsync(documentId, periodKey, yearLayout, clock.UtcNow - FailureWindow, ct).ConfigureAwait(false);
        }

        if (running is { } live)
        {
            // Its end is news: a failure from before it is not shown again after it.
            cache?.Remove(cacheKey);
            return new SourceRefreshStateDto(live.Step.ToString(), live.Percent, hidden ? null : live.Sources, null);
        }

        if (!known)
        {
            cache?.Set(cacheKey, failure, CacheLifetime);
        }

        return failure is null ? null : new SourceRefreshStateDto("Failed", 0, hidden ? null : failure.Sources, failure.FailedAt);
    }

    /// <summary>
    /// Застарілі місяці (порожньо для звуженого читача), актуальний прогін і останній провал — з короткого кешу (огляд M7),
    /// ключ якого несе склад живих задач документа.
    /// </summary>
    private async Task<(IReadOnlyList<CalcStaleMonthDto> Months, DateTime? CalculatedAt, IReadOnlyList<RecalculationFailureFact> Failures)> FactsAsync(
        long documentId, int projectId, PeriodKey key, int? year, bool hidden, bool bypassClosed, IReadOnlyList<ActiveRecalculationFact> jobs,
        CancellationToken ct, AccessProfile? viewer = null)
    {
        // ✎ b30: звуженому читачу час прогону — лише за період запиту (інші місяці року можуть бути схованими).
        int[] runPeriods = year is { } y && !hidden
            ? [.. Enumerable.Range(1, 12).Select(m => (y * 100) + m)]
            : [key.Value];
        var calculatedAt = Utc(await store.CalculatedAtAsync(documentId, projectId, runPeriods, ct).ConfigureAwait(false));

        var cacheKey = cache is null
            ? null
            : string.Create(
                System.Globalization.CultureInfo.InvariantCulture,
                $"calc-status:{documentId}:{key.Value}:{hidden}:{bypassClosed}:{viewer?.UserId}:{calculatedAt?.Ticks}:{string.Join(',', jobs.Select(j => j.JobId + "/" + j.State))}");
        if (cacheKey is not null
            && cache!.TryGetValue(cacheKey, out (IReadOnlyList<CalcStaleMonthDto>, DateTime?, IReadOnlyList<RecalculationFailureFact>) known))
        {
            return known;
        }

        IReadOnlyList<CalcStaleMonthDto> months = hidden
            ? []
            : await state
                .CalcStaleMonthsAsync(
                    documentId, key.Value, year, bypassClosed, ct, viewer,
                    await store.ApprovedReadsChangedAsync(documentId, ct).ConfigureAwait(false))
                .ConfigureAwait(false);

        // F12: which methodology has another version is for those who may see methodologies; the others are told that something has changed.
        if (viewer?.Has(CalculationYear.GetCalculationYearHandler.Permission, projectId) != true)
        {
            months = [.. months.Select(m => m.Cause is null ? m : m with { Cause = null })];
        }

        var floor = clock.UtcNow - FailureWindow;
        // F46: in a year layout a failure belongs to its month, a newer calculation of another month does not take it away.
        var failures = year is { } ofYear
            ? await store.LastFailuresOfYearAsync(documentId, projectId, ofYear, floor, ct).ConfigureAwait(false)
            : await store
                .LastFailuresAsync(documentId, calculatedAt is { } at && at > floor ? at : floor, ct)
                .ConfigureAwait(false);

        var facts = (months, calculatedAt, failures);
        if (cacheKey is not null)
        {
            cache!.Set(cacheKey, facts, CacheLifetime);
        }

        return facts;
    }

    /// <summary>
    /// Рік, якщо версія ПЕРІОДУ має річну розкладку — те саме правило, що в «Перерахувати» (<see cref="RecalculateDocumentHandler"/>):
    /// натискання на такому документі рахує місяці року, тож і стан — за місяцями року.
    /// </summary>
    private async Task<int?> YearOfAsync(long documentId, int projectId, PeriodKey key, CancellationToken ct)
    {
        if (layouts is not { HasAny: true } || timeline is null)
        {
            return null;
        }

        var templateId = documents is null
            ? null
            : await documents.FindTemplateIdAsync(documentId, ct).ConfigureAwait(false);
        // A quarter keeps its own copy of the document, whatever the layout: another quarter says nothing about it, as on the card.
        return layouts.IsYearVersion(await timeline.VersionOfAsync(projectId, templateId, key.Value, ct).ConfigureAwait(false))
               && (periods is null
                   || await periods.FindPeriodKindAsync(documentId, ct).ConfigureAwait(false) is null or Domain.Enums.PeriodKind.Monthly)
            ? key.Year
            : null;
    }

    private static DateTime? Utc(DateTime? value)
        => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
