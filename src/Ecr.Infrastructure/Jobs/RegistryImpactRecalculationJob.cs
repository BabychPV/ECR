// src/Ecr.Infrastructure/Jobs/RegistryImpactRecalculationJob.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Розкладає запуск «перерахувати зачеплені правкою довідника» на перерахунки документів (RT-25).
/// </summary>
/// <remarks>
/// ⛔ Набір звіряється з ПОТОЧНИМ станом <see cref="IRegistryImpactStore"/>, а не береться з payload
/// як є: між постановкою й виконанням період міг закритись, а прогін — втратити залежність. Закритий
/// період сюди не потрапить навіть з payload (<c>D-39</c>), і <see cref="ICalculationTrigger"/>
/// повторно перевіряє політику запису (закритий період; ✎ B63 — пропуск лише затверджених аркушів,
/// <see cref="ICalculationTrigger.RequestDependentsAsync(long, Ecr.Domain.ValueObjects.PeriodKey, CancellationToken)"/>).
/// <para>
/// ⚠ Право перевірено ПРИ ПОСТАНОВЦІ (<c>RecalculateImpactedHandler</c>); тут задача працює від імені
/// системи, як і будь-який автоперерахунок. Завершення — «поставлено», не «перераховано»: кожен
/// документ рахує власна <see cref="IRecalculationJob"/> зі злиттям без витіснення.
/// </para>
/// <para>
/// ⚠ Журнал у конструкторі необов'язковий лише для прямого конструювання в тестах; у DI
/// <c>ILogger&lt;T&gt;</c> зареєстрований завжди, тож причина кожного збою постановки йде в журнал.
/// </para>
/// </remarks>
public sealed partial class RegistryImpactRecalculationJob(
    IRegistryImpactStore impact,
    ICalculationTrigger trigger,
    ILogger<RegistryImpactRecalculationJob>? logger = null,
    IDependencyGraphProvider? graph = null,
    // ✎ fx-calc-subject-recalc-triggers (AC-2): у DI завжди є; без нього (ручна збірка в тестах) розрахунки-суб'єкти підбере розклад.
    IBackgroundJobScheduler? jobs = null) : IRegistryImpactRecalculationJob
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    /// <summary>Код задачі в черзі.</summary>
    public static string Code => "registry-impact-recalculation";

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = RegistryImpactRecalculationRequest.Parse(payload);
        var wanted = request.DocumentIds.ToHashSet();

        if (request.IsSourceDocumentChange)
        {
            await EnqueueSubjectSweepAsync(request, ct).ConfigureAwait(false);
        }

        await progress.ReportKeyAsync(10, "jobs.registryImpactReading", ct).ConfigureAwait(false);

        // Набір уже перевірено правами людини в обробнику, задача лише звіряє його зі станом.
        //
        // ⛔ D2-04: звіряються саме ВИБРАНІ документи, а не перша тисяча рядків довідника по всіх
        // проєктах. Доти документ із більшим Id (пізніший проєкт) за спільним довідником не потрапляв у
        // `MaxRows` глобального переліку, рахувався «зниклим» (`gone`), і задача завершувалась
        // `Succeeded` з `queued = 0` — результати лишались на старому довіднику.
        //
        // HSE400 3b: зміна документа-джерела — системна постановка без переліку людини; набір — усі залежні
        // документи року, тим самим запитом сховища (методологія читає довідник).
        IReadOnlyList<RegistryImpactRow> rows;
        if (request.IsSourceDocumentChange)
        {
            // B179 L2: споживачі — з графа залежностей (формули шаблонів і методології, що читають довідник зв'язки),
            // а не з актуальних результатів: документ-споживач без жодного прогону теж залежний (дизайн §1.3, §4).
            rows = await SourceDocumentConsumersAsync(request, ct).ConfigureAwait(false);
            wanted = [.. rows.Select(r => r.DocumentId)];
        }
        else if (request.IsSourceChange)
        {
            // FLERT F6 (і задачі старої форми «довідник × рік» у черзі): залежні — за результатами методологій року.
            // ✎ SGF-flaring AC-3: правка складу газу — ОДНА постановка на рік для кейсу й складу; залежні — об'єднання по всіх
            // довідниках постановки, документ × період нижче ставиться раз (Distinct), а не раз на довідник.
            var union = new List<RegistryImpactRow>();
            foreach (var registryDefId in request.AllRegistryDefIds)
            {
                union.AddRange(await impact
                    .ListImpactedForYearAsync(registryDefId, request.Year!.Value, ct)
                    .ConfigureAwait(false));
            }

            rows = union;
            wanted = [.. rows.Select(r => r.DocumentId)];
        }
        else
        {
            rows = await impact
                .ListImpactedForDocumentsAsync(request.RegistryDefId, [.. wanted], ct)
                .ConfigureAwait(false);
        }

        // Документ × період: одна методологія — один рядок, а перерахунок від неї не залежить.
        var targets = rows
            .Where(r => wanted.Contains(r.DocumentId))
            .Select(r => (r.DocumentId, r.PeriodKey))
            .Distinct()
            .ToList();

        var queued = 0;
        var failed = 0;
        var failedDocuments = new SortedSet<long>();
        var errors = new List<Exception>();

        // ✎ PERF-06 (D-566, рішення людини 22.11): каскад від правки документа-джерела — ОДНА задача на документ-споживач і рік
        // з періодами, які читають змінений місяць (обсяг ребра графа вище); правки за вікно каскаду зливаються об'єднанням
        // періодів, ланцюжок, що вже йде, дописує нові. Перекриття адміністратора (затверджені) — поперіодно, як доти.
        // ✎ PERF-06b (D-572): і на черзі без об'єднання (Quartz, live InProcess) — через ту саму постановку на документ і рік:
        // вона ставить поперіодно (payload першої, як до D-566), але читання документа — пакетом на всі його періоди.
        // A registry change goes the same way: a call per document and month made 2,400 of them for 200 documents.
        var cascade = !(request.IsSourceDocumentChange && request.IncludeApproved);
        var hop = request.IsSourceDocumentChange ? request.Hop + 1 : 0;
        if (cascade)
        {
            // One document that cannot be queued does not stop the rest; it is named at the end.
            var enqueued = await SourceCascadeRequests
                .RequestAsync(
                    trigger,
                    [
                        .. targets.GroupBy(t => (t.DocumentId, Year: t.PeriodKey / 100)).OrderBy(g => g.Key)
                            .Select(g => new SourceCascadeRequest(g.Key.DocumentId, g.Key.Year, [.. g.Select(t => t.PeriodKey)])),
                    ],
                    hop, request.Origins,
                    (document, ex) =>
                    {
                        LogCascadeFailed(_logger, document.DocumentId, document.Year, ex);
                        failed += document.PeriodKeys.Count;
                        failedDocuments.Add(document.DocumentId);
                        errors.Add(ex);
                    },
                    (count, ex) => LogPortionFailed(_logger, count, ex),
                    ct)
                .ConfigureAwait(false);
            queued = enqueued.Where(e => e.JobId is not null).Sum(e => e.Periods.Count);
        }

        foreach (var (documentId, periodKey) in targets.Where(_ => !cascade))
        {
            // ⛔ Збій одного документа (гонитва, тимчасова помилка БД) не перериває решту набору:
            // решту все одно ставимо, а про збої — гучно в кінці. Скасування не ковтаємо.
            try
            {
                // ⛔ B63: залежні — по аркушу (пропуск лише затверджених), а не «будь-який поданий знімає документ».
                // B179 L2: зміна джерела несе ланку далі — споживач, що сам є джерелом, поставить наступну.
                // ✎ B80 N5: перекриття адміністратора (затверджені теж) несе хто й чому — у журнал записів аркушів.
                var jobId = await trigger
                    .RequestDependentsAsync(
                        documentId, new PeriodKey(periodKey), hop,
                        new ApprovedRecalculationOverride(
                            request.OverrideUserId ?? 0, request.OverrideReason ?? string.Empty, ConfirmedAt: request.OverrideConfirmedAt),
                        ct)
                    .ConfigureAwait(false);
                if (jobId is not null)
                {
                    queued++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // P3 (аудит ent3): причина збою — у журнал і в InnerException, а не лише номер документа.
                LogRequestFailed(_logger, documentId, periodKey, ex);
                failed++;
                failedDocuments.Add(documentId);
                errors.Add(ex);
            }
        }

        await progress
            .ReportKeyAsync(
                100,
                request.ApprovedDropped ? "jobs.registryImpactDoneWithoutApproved" : "jobs.registryImpactDone",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["queued"] = queued.ToString(CultureInfo.InvariantCulture),
                    // Провалені — окремо: «пропущено» означає закритий період чи затверджені всі аркуші, а не збій.
                    ["skipped"] = (targets.Count - queued - failed).ToString(CultureInfo.InvariantCulture),
                    ["failed"] = failed.ToString(CultureInfo.InvariantCulture),
                    ["gone"] = (wanted.Count - targets.Select(t => t.DocumentId).Distinct().Count())
                        .ToString(CultureInfo.InvariantCulture),
                },
                ct)
            .ConfigureAwait(false);

        // Задача не вдає успіх, коли частину документів не поставлено: людина бачить збій, а решта вже в черзі.
        if (failed > 0)
        {
            throw new InvalidOperationException(
                $"Could not enqueue recalculation for documents: {string.Join(", ", failedDocuments)}; the rest enqueued ({queued}).",
                new AggregateException(errors));
        }
    }

    /// <summary>
    /// B179 L2: документи × періоди споживачів зв'язки за графом залежностей і обсягом ребра (<see cref="PeriodScope"/>).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    /// <item><c>Month</c> — лише період, що володіє місяцем зміни (без місяця — увесь рік);</item>
    /// <item><c>Year</c> — усі періоди року; з літеральними місяцями (<c>MonthMask</c>) — лише коли маска містить
    /// місяць зміни;</item>
    /// <item><c>All</c> — усі періоди.</item>
    /// </list>
    /// ⛔ Ланка ≥ <see cref="RegistryImpactRecalculationRequest.MaxHops"/> — нічого (журнал помилки): ланцюжок джерел
    /// глибший за стелю — це цикл чи помилка налаштування, а не робота. Споживач у тій самій компоненті циклу графа,
    /// що й джерело (зокрема саме джерело), не ставиться зовсім (журнал): ланку циклу можна скинути правкою формули в
    /// іншому періоді (задача формул не несе ланки), тож стеля сама цикл не зупинила б. Відмову публікації циклу дає L3.
    /// </remarks>
    private async Task<IReadOnlyList<RegistryImpactRow>> SourceDocumentConsumersAsync(
        RegistryImpactRecalculationRequest request, CancellationToken ct)
    {
        // Payload до P4 теж несе шаблон-джерело — ключ завжди він.
        var edgeKey = -request.SourceTemplateId!.Value;
        var sourceKey = string.Create(CultureInfo.InvariantCulture, $"t{-edgeKey}");
        if (request.Hop >= RegistryImpactRecalculationRequest.MaxHops)
        {
            LogHopCapReached(_logger, sourceKey, request.Hop);
            return [];
        }

        if (graph is null)
        {
            return [];
        }

        var snapshot = await graph.GetAsync(ct).ConfigureAwait(false);

        var year = request.Year!.Value;
        var month = request.Month is >= 1 and <= 12 ? request.Month : null;
        var routed = await SourceCascadeRouting
            .ConsumersAsync(
                snapshot, impact, edgeKey, year, month,
                (from, consumer) => LogCycleSkipped(_logger, sourceKey, from, consumer), ct,
                sourceProjectId: request.SourceProjectId)
            .ConfigureAwait(false);

        var rows = new List<RegistryImpactRow>();
        foreach (var consumer in routed)
        {
            if (_logger.IsEnabled(LogLevel.Information))
            {
                var monthScope = consumer.Scope.Kind == PeriodScopeKind.Month;
                var monthText = month?.ToString(CultureInfo.InvariantCulture) ?? "-";
                var why = consumer.WholeYearReason
                          ?? (monthScope ? "edge scope is month" : "owned versions " + string.Join(",", consumer.RoutedVersions!));
                var periods = string.Join(",", consumer.Rows.Select(r => r.PeriodKey).Distinct().Order());
                LogRouting(
                    _logger, sourceKey, consumer.ConsumerTemplateId, year, monthText,
                    consumer.WholeYearReason is null ? "month owner" : "whole year", why, consumer.Rows.Count, periods);
            }

            rows.AddRange(consumer.Rows);
        }

        return rows;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "PERF-06b: source {Source} → consumer template {ConsumerTemplateId}, year {Year}, edited month {Month}: {Decision} ({Reason}); consumer rows {Count}, periods {Periods}.")]
    private static partial void LogRouting(
        ILogger logger, string source, int consumerTemplateId, int year, string month, string decision, string reason, int count,
        string periods);

    /// <summary>
    /// ✎ fx-calc-subject-recalc-triggers (AC-2): змінився чи затверджений/повернений документ-джерело (будь-який шаблон-джерело
    /// <c>DOCVALUE</c>, той самий шлях для правки, затвердження, повернення й видалення) — прохід штампів розрахунків-суб'єктів
    /// (злита ціль). Розрахунки-суб'єкти не документи, тож графа споживачів вище не бачать; які з них застаріли, вирішує
    /// штамп періоду (значення джерела проєкту суб'єкта за місяць), погоджені не ставляться. Збій постановки — лише журнал:
    /// розклад (10 хв) підбере зміну.
    /// </summary>
    private async Task EnqueueSubjectSweepAsync(RegistryImpactRecalculationRequest request, CancellationToken ct)
    {
        if (jobs is null)
        {
            return;
        }

        try
        {
            await jobs.EnqueueCoalescedAsync<Application.Calculations.Subjects.ICalcSubjectCompositionJob>(
                    Application.Calculations.Subjects.CalcSubjectCompositionSweep.Target, null, ct, createdByUserId: null)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogSubjectSweepFailed(_logger, request.SourceTemplateId ?? 0, ex);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Документ-джерело (шаблон {SourceTemplateId}) змінився, але прохід розрахунків-суб'єктів не поставлено; його підбере розклад.")]
    private static partial void LogSubjectSweepFailed(ILogger logger, int sourceTemplateId, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Перерахунок зачеплених довідником: не вдалось поставити документ {DocumentId}, період {PeriodKey}.")]
    private static partial void LogRequestFailed(ILogger logger, long documentId, int periodKey, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "PERF-06: каскад від правки джерела — не вдалось поставити документ-споживач {DocumentId} за рік {Year}.")]
    private static partial void LogCascadeFailed(ILogger logger, long documentId, int year, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Dependent documents: {Count} recalculations could not be queued together; they are queued one by one.")]
    private static partial void LogPortionFailed(ILogger logger, int count, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "B179: ланцюжок документів-джерел {Source} дійшов ланки {Hop} — стеля, залежних не поставлено (цикл чи помилка налаштування).")]
    private static partial void LogHopCapReached(ILogger logger, string source, int hop);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "B179: джерело {Source}: шаблон-споживач {ConsumerTemplateId} у циклі з джерелом {SourceTemplateId} — не ставиться.")]
    private static partial void LogCycleSkipped(ILogger logger, string source, int sourceTemplateId, int consumerTemplateId);
}
