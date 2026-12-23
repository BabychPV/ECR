// src/Ecr.Infrastructure/Jobs/SourceDocumentChangeHook.cs
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Що зробити після УСПІШНОГО прогону <see cref="RecalculationJob"/> чи <see cref="FormulaRecalculationJob"/>.</summary>
public interface IRecalculationCompletionHook
{
    /// <summary>Прогін завершився успішно; його записи вже закомічено.</summary>
    /// <param name="periodsByDocument">Документи прогону і періоди, які він рахував (чи в які записала правка).</param>
    /// <param name="sourceHop">
    /// B179 L2: ланка ланцюжка джерел, з якою поставлено прогін (0 — правка людини чи власний перерахунок документа).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task OnSucceededAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, CancellationToken ct);

    /// <summary>
    /// B179 L2b: успішний прохід <see cref="FormulaRecalculationJob"/> з НАСІННЯМ — правка комірок (PATCH, імпорт,
    /// видалення рядка, пермітів…). На відміну від <see cref="OnSucceededAsync"/>, результати методологій документа ще
    /// старі: документ-джерело спершу має перерахувати ВЛАСНІ методології.
    /// </summary>
    /// <param name="periodsByDocument">Документ правки і періоди, в які вона записала.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task OnCellsEditedAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct);

    /// <summary>
    /// The last call could not queue the dependents, repeats included. The numbers of the document are written, so its job
    /// succeeds, but it says so (<see cref="DependentsNotQueued"/>).
    /// </summary>
    public bool QueueingFailed => false;
}

/// <summary>The summary of a job whose dependents could not be queued: which document, and what to do.</summary>
internal static class DependentsNotQueued
{
    /// <summary>Catalog key.</summary>
    public const string Key = "jobs.dependentsNotQueued";

    /// <summary>Catalog key when the job has a summary of its own: it follows as <c>{message}</c>.</summary>
    public const string WithMoreKey = "jobs.dependentsNotQueuedMore";

    /// <summary>Longest document name the summary shows: the column of the message is short.</summary>
    private const int NameShown = 60;

    /// <summary>Writes the summary into the job, in front of the one it has.</summary>
    /// <param name="progress">Progress of the job.</param>
    /// <param name="own">The summary the job has anyway; <c>null</c> - none. Left out only if both do not fit the column.</param>
    /// <param name="name">Name of the document.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task ReportAsync(IJobProgress progress, JobProgressMessageEnvelope? own, string name, CancellationToken ct)
    {
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["document"] = name.Length <= NameShown ? name : string.Concat(name.AsSpan(0, NameShown - 1), "…"),
        };
        var both = JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(own is null ? Key : WithMoreKey, parameters, own));
        return progress.ReportAsync(
            100,
            both.Length <= JobProgressMessageCodec.MaxEncodedLength ? both : JobProgressMessageCodec.Encode(new JobProgressMessageEnvelope(Key, parameters)),
            ct);
    }
}

/// <summary>
/// B179 L2 (perf): документи й періоди прогону РАЗОМ із версіями шаблонів їхніх екземплярів, уже прочитаними прогоном
/// (<see cref="FormulaRecalculationJob"/>): хук відсіює не-джерело без звернення до бази.
/// </summary>
/// <remarks>Без версій (звичайний словник, <see cref="RecalculationJob"/>) хук читає шаблони документа сам, як доти.</remarks>
public sealed class ChangedPeriodsDictionary : Dictionary<long, int[]>
{
    /// <summary>
    /// integ-recalc-queue: the change comes from a person's edit; the cascade it causes is not a system one for the queue
    /// (<see cref="Ecr.Application.Ports.QueueYieldRule"/>).
    /// </summary>
    public bool PersonEdit { get; set; }

    /// <summary>Версії шаблонів екземплярів документів у змінених періодах; <c>null</c> — невідомо.</summary>
    public IReadOnlySet<int>? TemplateVersionIds { get; init; }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): колонки, які змінив прохід формул (насіння й похідні) за періодом; <c>null</c> — невідомо.
    /// З них хук виводить місяці правки річного/квартального джерела (усі колонки — місячні; інакше — увесь рік).
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlySet<int>>? ChangedColumns { get; init; }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): місяці правки річного/квартального джерела за періодом, які власний перерахунок джерела
    /// (<c>-auto</c>) довів: його методології й формули не переносять зміну в інші місяці. <c>null</c> чи немає періоду —
    /// увесь рік.
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlySet<int>>? SourceMonths { get; init; }
}

/// <summary>
/// ✎ hse400-direct-ref P2 (DESIGN §3): джерело — ШАБЛОН (<see cref="SourceLink"/>: зв'язка B80 до P4 або пряме посилання
/// <c>DOCVALUE</c>); ціль задачі — шаблон-джерело, рік, місяць і проєкт документа-джерела (споживачі прямого посилання — лише
/// цього проєкту). Нижче — опис B179 у термінах зв'язки, правила ті самі.
/// B179 L2 (рішення людини P-0118-33, Q1/Q2): після успішного перерахунку документа, шаблон якого — ДЖЕРЕЛО прямого посилання (✎ P4: зв'язку
/// <c>cfg.DocumentSourceBinding</c> знято, налаштування — на шаблоні, <c>cfg.Template.Source*</c>) у стані <see cref="DocumentSourceState.Any"/> з бітом <c>RecalculateDependents</c>,
/// — одна злита задача <see cref="IRegistryImpactRecalculationJob"/> на (зв'язку, рік, місяць); споживачів вона бере з
/// графа залежностей у момент виконання.
/// </summary>
/// <remarks>
/// <para>
/// Замінює <c>Hse400LandDependentsTrigger</c> (HSE400 3b): той був лише для коду HSE400, лише після повного
/// перерахунку і за ключем <c>Calculations:Hse400RecalculateLandDependents</c>, який постачався <c>false</c> і вимикав
/// біт зв'язки (корінь дефекту live, B179 §1). Тепер — будь-яка зв'язка, обидві задачі перерахунку (правка комірки дає
/// лише <see cref="FormulaRecalculationJob"/>), без ключа; аварійний вимикач — лише біт зв'язки.
/// </para>
/// <para>
/// ⛔ Злиття: ціль <see cref="RegistryImpactRecalculationTarget.ForDirectSourceChange"/> — сплеск правок одного місяця, поки
/// задача чекає, дає ОДНУ задачу; виконувана не переривається (нова — позаду неї).
/// </para>
/// <para>
/// ⚠ За <see cref="DocumentSourceState.ApprovedOnly"/> мовчить: споживачі читають лише затверджені місяці, а
/// затверджений аркуш перерахунком не змінюється — тригер там Approve/Reopen/видалення (<see cref="SourceApprovalChangeTrigger"/>).
/// Читання з документа вимкнене (біт зв'язки <c>ReadFromDocument</c>; ключ конфігурації виведено, P-0118-31/33) —
/// споживачі джерела не бачать, ставити нічого.
/// </para>
/// <para>
/// ⚠ Збій постановки не валить перерахунок джерела (його записи вже закомічено): помилка — у журнал.
/// </para>
/// <para>
/// ✎ B179 L2b (рішення людини Q1: «тригер на кожну правку джерела»): правка комірки дає лише задачу формул, а споживачі
/// (Land) читають і РЕЗУЛЬТАТИ МЕТОДОЛОГІЙ джерела (рядки складу <c>F_&lt;X&gt;</c>, <c>SourceDocumentCompositionReader</c>).
/// Тому для правки (<see cref="OnCellsEditedAsync"/>) за тими самими воротами хук ставить ВЛАСНИЙ перерахунок
/// документа-джерела за період (<see cref="ICalculationTrigger.RequestAsync(long, PeriodKey, CancellationToken)"/>: злита ціль <c>doc{id}-p{період}-auto</c>
/// — 50 правок місяця дають одну задачу; затверджений/закритий період — відмова), а не батьківську задачу споживачів:
/// споживачі зі старими <c>F_</c> рахувалися б марно. Успіх того перерахунку кличе <see cref="OnSucceededAsync"/> —
/// звідти вже батьківська задача. Петлі немає: <see cref="OnSucceededAsync"/> (шлях <see cref="RecalculationJob"/>)
/// власного перерахунку джерела не ставить ніколи. Період, де тригер відмовив, — батьківська задача одразу (як у L2).
/// </para>
/// </remarks>
public sealed partial class SourceDocumentChangeHook(
    EcrDbContext db,
    IBackgroundJobScheduler jobs,
    // B179 L2b: у DI завжди є; без нього (ручна збірка в тестах L2) правка поводиться як у L2 — одразу батьківська задача.
    ICalculationTrigger? sourceRecalculation = null,
    ILogger<SourceDocumentChangeHook>? logger = null,
    // B179 L2 (perf): у DI завжди є (singleton); без нього (ручна збірка в тестах) ворота читаються з бази щоразу.
    SourceBindingGateCache? gateCache = null) : IRecalculationCompletionHook, IOwnRecalculationClaims
{
    /// <summary>Pauses before the queueing is repeated: a short outage of the database or the scheduler.</summary>
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <inheritdoc />
    public bool QueueingFailed { get; private set; }

    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    // ✎ Огляд H1: (документ, період), куди правка вже поставила власний перерахунок (з місяцями правки, D-572).
    private readonly Dictionary<long, HashSet<int>> _ownQueued = [];

    /// <inheritdoc />
    public IReadOnlySet<int> OwnRecalculationQueued(long documentId)
        => _ownQueued.TryGetValue(documentId, out var periods) ? periods : new HashSet<int>();

    /// <inheritdoc />
    public Task OnSucceededAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, CancellationToken ct)
        => HandleAsync(periodsByDocument, sourceHop, cellsEdited: false, ct);

    /// <inheritdoc />
    public Task OnCellsEditedAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct)
        => HandleAsync(periodsByDocument, sourceHop: 0, cellsEdited: true, ct);

    private async Task HandleAsync(
        IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, bool cellsEdited, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodsByDocument);
        QueueingFailed = false;
        if (periodsByDocument.Count == 0)
        {
            return;
        }

        // Every target is coalesced, so repeating all of it queues nothing twice.
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await QueueAsync(periodsByDocument, sourceHop, cellsEdited, ct).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                if (attempt >= RetryDelays.Length)
                {
                    QueueingFailed = true;
                    LogEnqueueFailed(_logger, string.Join(", ", periodsByDocument.Keys), ex);
                    return;
                }
            }

            await Task.Delay(RetryDelays[attempt], ct).ConfigureAwait(false);
        }
    }

    private async Task QueueAsync(
        IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, bool cellsEdited, CancellationToken ct)
    {
        // ⛔ perf («perf max», FormulaJobFixedCostTests): ворота — з процесного кешу (0 звернень); задача формул
        // НЕ-джерела далі не звертається до бази взагалі, джерела — одне звернення (екземпляри оригіналу нижче).
        var versions = (periodsByDocument as ChangedPeriodsDictionary)?.TemplateVersionIds;
        var personEdit = (periodsByDocument as ChangedPeriodsDictionary)?.PersonEdit == true;
        var gate = gateCache is null
            ? await SourceBindingGate.LoadAsync(db, ct).ConfigureAwait(false)
            : await gateCache.GetAsync(db, ct).ConfigureAwait(false);
        if (gateCache is not null && gate.Links.Count > 0 && versions is not null
            && versions.Any(v => v > gate.MaxVersionId))
        {
            // Нова версія шаблону після знімка (могла бути версією джерела) — перечитати один раз.
            gate = await gateCache.ReloadAsync(db, ct).ConfigureAwait(false);
        }

        // ✎ hse400-direct-ref P2: джерело — шаблон (пряме посилання DOCVALUE).
        var links = gate.Links;
        if (links.Count == 0)
        {
            return;
        }

        var templates = links.Select(b => b.SourceTemplateId).Distinct().ToList();

        // Версії шаблонів, уже прочитані прогоном: жодна не належить шаблону-джерелу — документ не джерело.
        if (versions is not null
            && !versions.Any(v => gate.SourceTemplateOfVersion.TryGetValue(v, out var t) && templates.Contains(t)))
        {
            return;
        }

        if (sourceHop >= RegistryImpactRecalculationRequest.MaxHops)
        {
            LogHopCap(_logger, string.Join(", ", periodsByDocument.Keys), sourceHop);
            return;
        }

        var documentIds = periodsByDocument.Keys.ToList();
        var periodKeys = periodsByDocument.Values.SelectMany(p => p).Distinct().ToList();

        // Документ × період × шаблон: екземпляри оригіналу аркуша (як у завантажувачі складу).
        var found = await (
                from i in db.TableInstances.AsNoTracking()
                where documentIds.Contains(i.DocumentId) && periodKeys.Contains(i.PeriodKeyValue) && i.SheetCopyId == null
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where templates.Contains(v.TemplateId)
                join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new { i.DocumentId, i.PeriodKeyValue, v.TemplateId, p.PeriodKind, d.ProjectId })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var matched = found.Where(f => periodsByDocument[f.DocumentId].Contains(f.PeriodKeyValue)).ToList();

        // B179 L2b: правка джерела — спершу ВЛАСНИЙ перерахунок документа за період (злита ціль), споживачі — після
        // його успіху. Лишаються лише періоди, де тригер відмовив (затверджено все, закритий, архів): там одразу як у L2.
        if (cellsEdited && sourceRecalculation is not null)
        {
            // ✎ PERF-06b (D-572): річне/квартальне джерело — місяці правки (усі змінені колонки місячні) їдуть крізь `-auto`.
            // Черга, що не зливає місяці, їх однаково не несе — колонок не читаємо (жодного звернення понад доти).
            // ✎ PERF-06b live: Quartz теж зливає місяці (QuartzSourceMonths) — CarriesSourceMonths, а не злиття періодів.
            var editedMonths = sourceRecalculation.CarriesSourceMonths
                ? await EditedMonthsAsync(
                        matched.Where(f => f.PeriodKind != PeriodKind.Monthly).Select(f => (f.DocumentId, f.PeriodKeyValue, f.PeriodKind)),
                        (periodsByDocument as ChangedPeriodsDictionary)?.ChangedColumns, ct)
                    .ConfigureAwait(false)
                : new Dictionary<(long DocumentId, int PeriodKey), int[]>();

            var declined = new HashSet<(long DocumentId, int PeriodKey)>();
            foreach (var (documentId, periodKey) in matched.Select(f => (f.DocumentId, f.PeriodKeyValue)).Distinct())
            {
                var months = editedMonths.GetValueOrDefault((documentId, periodKey));
                var enqueued = personEdit
                    ? await sourceRecalculation.RequestAfterPersonEditAsync(documentId, new PeriodKey(periodKey), months, ct).ConfigureAwait(false)
                    : months is null
                    ? await sourceRecalculation.RequestAsync(documentId, new PeriodKey(periodKey), ct).ConfigureAwait(false)
                    : await sourceRecalculation.RequestAsync(documentId, new PeriodKey(periodKey), months, ct).ConfigureAwait(false);
                if (enqueued is null)
                {
                    declined.Add((documentId, periodKey));
                }
                else
                {
                    if (!_ownQueued.TryGetValue(documentId, out var own))
                    {
                        _ownQueued[documentId] = own = [];
                    }

                    own.Add(periodKey);
                }
            }

            matched = [.. matched.Where(f => declined.Contains((f.DocumentId, f.PeriodKeyValue)))];
        }

        // ✎ PERF-06b (D-572): місяці, які довів власний перерахунок річного/квартального джерела (шлях RecalculationJob).
        var provenMonths = cellsEdited ? null : (periodsByDocument as ChangedPeriodsDictionary)?.SourceMonths;

        // ✎ hse400-direct-ref P2: ціль — джерело (зв'язка чи пряме посилання), рік, місяць; пряме — і ПРОЄКТ документа-джерела
        // (споживачі лише цього проєкту, P-1130-HSE400-PROJ).
        var targets = new SortedSet<(int EdgeKey, int Year, int Month, int ProjectId)>();
        foreach (var f in matched)
        {
            // Місяць — лише місячного проєкту (0 — увесь рік): період іншої довжини володіє кількома місяцями.
            // ✎ PERF-06b (D-572): річний/квартальний — місяці, доведені `-auto` джерела (у межах місяців періоду), кожен
            // своєю задачею зв'язки; каскад споживача зливає їх об'єднанням. Не доведено — увесь рік, як доти.
            int[] months = f.PeriodKind == PeriodKind.Monthly
                ? [f.PeriodKeyValue % 100]
                : OwnedProvenMonths(f.PeriodKind, f.PeriodKeyValue, provenMonths) ?? [0];
            foreach (var link in links.Where(l => l.SourceTemplateId == f.TemplateId))
            {
                foreach (var month in months)
                {
                    targets.Add((link.EdgeKey, f.PeriodKeyValue / 100, month, f.ProjectId));
                }
            }
        }

        foreach (var (edgeKey, year, month, projectId) in targets)
        {
            var link = links.First(l => l.EdgeKey == edgeKey);
            int? targetMonth = month == 0 ? null : month;
            int? project = projectId == 0 ? null : projectId;
            await jobs
                .EnqueueCoalescedAsync<IRegistryImpactRecalculationJob>(
                    link.Target(year, targetMonth, sourceProjectId: project),
                    link.Request(
                        string.Create(CultureInfo.InvariantCulture, $"{link.Describe}: {year}/{month} changed"),
                        year,
                        targetMonth,
                        sourceHop,
                        project) with { PersonEdit = personEdit },
                    ct,
                    createdByUserId: null)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): місяці, у межах періоду річного/квартального джерела, які довів його власний перерахунок;
    /// <c>null</c> — увесь рік (не доведено, порожньо чи місяць поза періодом).
    /// </summary>
    internal static int[]? OwnedProvenMonths(
        PeriodKind kind, int periodKey, IReadOnlyDictionary<int, IReadOnlySet<int>>? proven)
    {
        if (proven is null || !proven.TryGetValue(periodKey, out var months) || months.Count == 0)
        {
            return null;
        }

        var owned = DocumentSourceGate.OwnedMonths(kind, periodKey % 100).ToHashSet();
        return months.All(owned.Contains) ? [.. months.Order()] : null;
    }

    /// <summary>
    /// ✎ PERF-06b (<c>D-572</c>): місяці правки за (документ, період) річного/квартального джерела — коли КОЖНА колонка, яку
    /// змінив прохід формул у періоді (насіння й похідні), місячна (<c>IsMonthColumn</c> з номером) і в межах місяців періоду.
    /// Не-місячна колонка (рядок видалено — сіються всі колонки), невідома колонка чи колонок немає — періоду в результаті
    /// немає (увесь рік). Одне звернення до бази — лише коли є такі періоди й відомі колонки.
    /// </summary>
    private async Task<Dictionary<(long DocumentId, int PeriodKey), int[]>> EditedMonthsAsync(
        IEnumerable<(long DocumentId, int PeriodKey, PeriodKind Kind)> periods,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? changedColumns,
        CancellationToken ct)
    {
        var result = new Dictionary<(long, int), int[]>();
        var wanted = periods.Distinct().Where(p => changedColumns?.GetValueOrDefault(p.PeriodKey) is { Count: > 0 }).ToList();
        if (wanted.Count == 0)
        {
            return result;
        }

        var ids = wanted.SelectMany(p => changedColumns![p.PeriodKey]).Distinct().ToList();
        var columns = await db.ColumnDefs.AsNoTracking()
            .Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.IsMonthColumn, c.MonthNumber })
            .ToDictionaryAsync(c => c.Id, ct)
            .ConfigureAwait(false);

        foreach (var (documentId, periodKey, kind) in wanted)
        {
            var owned = DocumentSourceGate.OwnedMonths(kind, periodKey % 100).ToHashSet();
            var months = new SortedSet<int>();
            var known = true;
            foreach (var id in changedColumns![periodKey])
            {
                if (columns.TryGetValue(id, out var column) && column.IsMonthColumn && column.MonthNumber is { } m && owned.Contains(m))
                {
                    months.Add(m);
                }
                else
                {
                    known = false;
                    break;
                }
            }

            if (known && months.Count > 0)
            {
                result[(documentId, periodKey)] = [.. months];
            }
        }

        return result;
    }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "B179: не вдалось поставити перерахунок залежних після перерахунку документів-джерел {DocumentIds}.")]
    private static partial void LogEnqueueFailed(ILogger logger, string documentIds, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "B179: ланцюжок документів-джерел дійшов ланки {Hop} (документи {DocumentIds}) — стеля, залежних не поставлено.")]
    private static partial void LogHopCap(ILogger logger, string documentIds, int hop);
}
