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

    /// <summary>
    /// F104: the months of the edit that are known when others are not (<see cref="SourceDocumentChangeHook.OtherMonths"/>, or a source that
    /// carries a month into another one). Only a page of a month asks: it adds the months it holds.
    /// </summary>
    public IReadOnlyDictionary<int, IReadOnlySet<int>>? SomeSourceMonths { get; init; }

    /// <summary>
    /// F104: the calculation was asked for because something was written, and nobody says in which months. What was written may be the removal of
    /// a number, and no cell is left to tell its month, so the readers of the whole year are told.
    /// </summary>
    public bool SourceMonthsUnknown { get; set; }

    /// <summary>
    /// F247: the runs this calculation has put out of use; their results are still stored. A page that has lost a number of another month does not
    /// hold that month any more, so only they can say it.
    /// </summary>
    public IReadOnlyList<SupersededRun> ReplacedRuns { get; set; } = [];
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
/// One exception: a page of a month may hold a number of another month that is approved, and the readers take it while its own page has none. Such a
/// change is told as in the other state, for these months only (<see cref="OtherApprovedMonthsAsync"/>).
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
    SourceBindingGateCache? gateCache = null,
    // F104: which month a changed column holds, without a command: the job has read the structure already. Without it the database is asked.
    IMetadataCache? metadata = null) : IRecalculationCompletionHook, IOwnRecalculationClaims
{
    /// <summary>Pauses before the queueing is repeated: a short outage of the database or the scheduler.</summary>
    private static readonly TimeSpan[] RetryDelays =
        [TimeSpan.FromMilliseconds(200), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(3)];

    /// <summary>
    /// F104: stands among the months of an edit on the page of a month (<c>sourceMonths</c> of a job) and says that they may not be all. As one
    /// more number of the list it survives the merging of two jobs with the known months of both.
    /// </summary>
    internal const int OtherMonths = 0;

    /// <summary>F104: the months of a write that has taken no number away: whatever it has changed is still on the page.</summary>
    internal static readonly int[] NothingTaken = [OtherMonths];

    /// <summary>
    /// F104: the months of a write that has cleared cells or removed rows with them: of what is gone the page itself no longer tells the month.
    /// One command, and none without such columns.
    /// </summary>
    /// <param name="db">Database.</param>
    /// <param name="columns">Columns a value was taken from.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<int[]> MonthsTakenAsync(EcrDbContext db, IReadOnlyCollection<int> columns, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(columns);
        if (columns.Count == 0)
        {
            return NothingTaken;
        }

        var ids = columns.Distinct().ToList();
        var months = await db.ColumnDefs.AsNoTracking()
            .Where(c => ids.Contains(c.Id) && c.IsMonthColumn && c.MonthNumber != null)
            .Select(c => (int)c.MonthNumber!.Value)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [OtherMonths, .. months.Order()];
    }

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
                await QueueAsync(periodsByDocument, sourceHop, cellsEdited, lastAttempt: attempt >= RetryDelays.Length, ct).ConfigureAwait(false);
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
        IReadOnlyDictionary<long, int[]> periodsByDocument, int sourceHop, bool cellsEdited, bool lastAttempt, CancellationToken ct)
    {
        // ⛔ perf («perf max», FormulaJobFixedCostTests): ворота — з процесного кешу (0 звернень); задача формул
        // НЕ-джерела далі не звертається до бази взагалі, джерела — одне звернення (екземпляри оригіналу нижче).
        var versions = (periodsByDocument as ChangedPeriodsDictionary)?.TemplateVersionIds;
        var personEdit = (periodsByDocument as ChangedPeriodsDictionary)?.PersonEdit == true;
        var gate = gateCache is null
            ? await SourceBindingGate.LoadAsync(db, ct).ConfigureAwait(false)
            : await gateCache.GetAsync(db, ct).ConfigureAwait(false);
        if (gateCache is not null && gate.Links.Count + gate.ApprovedLinks.Count > 0 && versions is not null
            && versions.Any(v => v > gate.MaxVersionId))
        {
            // Нова версія шаблону після знімка (могла бути версією джерела) — перечитати один раз.
            gate = await gateCache.ReloadAsync(db, ct).ConfigureAwait(false);
        }

        // ✎ hse400-direct-ref P2: джерело — шаблон (пряме посилання DOCVALUE).
        List<SourceLink> links = [.. gate.Links, .. gate.ApprovedLinks];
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
                select new
                {
                    i.DocumentId, i.PeriodKeyValue, v.TemplateId, p.PeriodKind, v.Layout, d.ProjectId,
                    MonthColumns = db.ColumnDefs.Any(c => c.TableDefId == t.Id && c.IsMonthColumn && !c.IsDeleted),
                })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var matched = found.Where(f => periodsByDocument[f.DocumentId].Contains(f.PeriodKeyValue)).ToList();

        // A source of approved months only: just the pages that may hold a number of another month that is approved.
        var approvedOnly = gate.ApprovedLinks.Select(l => l.SourceTemplateId).ToHashSet();
        var otherApproved = await OtherApprovedMonthsAsync(
                [
                    .. matched.Where(f => approvedOnly.Contains(f.TemplateId) && HoldsOtherMonths(f.PeriodKind, f.Layout, f.MonthColumns))
                        .Select(f => (f.DocumentId, f.PeriodKeyValue)).Distinct(),
                ],
                ct)
            .ConfigureAwait(false);
        matched.RemoveAll(f => approvedOnly.Contains(f.TemplateId) && !otherApproved.ContainsKey((f.DocumentId, f.PeriodKeyValue)));

        var changedColumns = (periodsByDocument as ChangedPeriodsDictionary)?.ChangedColumns;
        var pages = matched.Where(f => HoldsOtherMonths(f.PeriodKind, f.Layout, f.MonthColumns)).Select(f => (f.DocumentId, f.PeriodKeyValue)).Distinct().ToList();
        var pageEdits = cellsEdited || changedColumns is not null
            ? await PageEditsAsync(pages, changedColumns, versions, lastAttempt, ct).ConfigureAwait(false)
            : CompletedMonths(pages, periodsByDocument as ChangedPeriodsDictionary);

        if (cellsEdited)
        {
            // An edit that has not touched an approved month concerns no reader of approved months.
            matched.RemoveAll(f => otherApproved.TryGetValue((f.DocumentId, f.PeriodKeyValue), out var seen)
                && !pageEdits[(f.DocumentId, f.PeriodKeyValue)].Any(m => m == OtherMonths || seen.Contains(m)));
        }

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
                        changedColumns, versions, ct)
                    .ConfigureAwait(false)
                : new Dictionary<(long DocumentId, int PeriodKey), int[]>();

            var declined = new HashSet<(long DocumentId, int PeriodKey)>();
            foreach (var (documentId, periodKey) in matched.Select(f => (f.DocumentId, f.PeriodKeyValue)).Distinct())
            {
                var months = sourceRecalculation.CarriesSourceMonths && pageEdits.TryGetValue((documentId, periodKey), out var ofPage)
                    ? ofPage
                    : editedMonths.GetValueOrDefault((documentId, periodKey));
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

        var left = matched.Select(f => (f.DocumentId, f.PeriodKeyValue)).ToHashSet();
        var pageMonths = await PageMonthsAsync(
                [.. pages.Where(left.Contains)], pageEdits, (periodsByDocument as ChangedPeriodsDictionary)?.ReplacedRuns ?? [], lastAttempt, ct)
            .ConfigureAwait(false);

        // ✎ hse400-direct-ref P2: ціль — джерело (зв'язка чи пряме посилання), рік, місяць; пряме — і ПРОЄКТ документа-джерела
        // (споживачі лише цього проєкту, P-1130-HSE400-PROJ).
        var targets = new SortedSet<(int EdgeKey, int Year, int Month, int ProjectId)>();
        foreach (var f in matched)
        {
            // Місяць — лише місячного проєкту (0 — увесь рік): період іншої довжини володіє кількома місяцями.
            // ✎ PERF-06b (D-572): річний/квартальний — місяці, доведені `-auto` джерела (у межах місяців періоду), кожен
            // своєю задачею зв'язки; каскад споживача зливає їх об'єднанням. Не доведено — увесь рік, як доти.
            int[] months = f.PeriodKind == PeriodKind.Monthly
                ? pageMonths.GetValueOrDefault((f.DocumentId, f.PeriodKeyValue)) ?? [f.PeriodKeyValue % 100]
                : OwnedProvenMonths(f.PeriodKind, f.PeriodKeyValue, provenMonths) ?? [0];
            if (otherApproved.TryGetValue((f.DocumentId, f.PeriodKeyValue), out var approved))
            {
                months = months is [0] ? [.. approved] : [.. months.Where(approved.Contains)];
            }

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
    /// The months of the same year, other than its own, in which a sheet of the document of a page is approved. A page without any is left out. The own month is
    /// never one of them: what is written on an approved sheet comes with its approval. By document, not by sheet: with sheets approved apart a reader may
    /// be calculated once too often. One command, and none without pages.
    /// </summary>
    private async Task<Dictionary<(long DocumentId, int PeriodKey), HashSet<int>>> OtherApprovedMonthsAsync(
        List<(long DocumentId, int PeriodKey)> pages, CancellationToken ct)
    {
        if (pages.Count == 0)
        {
            return [];
        }

        var documents = pages.Select(p => p.DocumentId).Distinct().ToList();
        var years = pages.Select(p => p.PeriodKey / 100).Distinct().ToList();
        var approved = (await db.ApprovalStates.AsNoTracking()
                .Where(s => documents.Contains(s.DocumentId) && years.Contains(s.PeriodKey / 100)
                    && s.SheetCopyId == null && s.Status == DocumentStatus.Approved)
                .Select(s => new { s.DocumentId, s.PeriodKey })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(s => (s.DocumentId, s.PeriodKey / 100), s => s.PeriodKey % 100);
        return pages
            .Select(p => (Page: p, Months: approved[(p.DocumentId, p.PeriodKey / 100)].Where(m => m != p.PeriodKey % 100).ToHashSet()))
            .Where(p => p.Months.Count > 0)
            .ToDictionary(p => p.Page, p => p.Months);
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
    /// F104: whether a page of a month can hold numbers of other months that the readers take. In a monthly template with a page for each month
    /// every page has all month columns, and October may stand on the page of January; in a yearly layout a number is written to the instance of
    /// its own month, and that one is calculated.
    /// </summary>
    /// <param name="kind">Length of the periods of the project.</param>
    /// <param name="layout">Layout of the template version.</param>
    /// <param name="monthColumns">Whether a table of the page has month columns; without them it has no place for another month.</param>
    internal static bool HoldsOtherMonths(PeriodKind kind, TemplateLayout layout, bool monthColumns)
        => kind == PeriodKind.Monthly && layout == TemplateLayout.PerMonthCopies && monthColumns;

    /// <summary>The same for a page of a document whose project is monthly. One command.</summary>
    /// <param name="db">Database.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the page.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<bool> HoldsOtherMonthsAsync(EcrDbContext db, long documentId, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var layouts = await (
                from i in db.TableInstances.AsNoTracking()
                where i.DocumentId == documentId && i.PeriodKeyValue == periodKey && i.SheetCopyId == null
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                select new { v.Layout, MonthColumns = db.ColumnDefs.Any(c => c.TableDefId == t.Id && c.IsMonthColumn && !c.IsDeleted) })
            .Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        return layouts.Exists(l => HoldsOtherMonths(PeriodKind.Monthly, l.Layout, l.MonthColumns));
    }

    /// <summary>
    /// F104: the months an edit of a page has changed, always with the month of the page; with <see cref="OtherMonths"/> among them when a changed
    /// column has no month and may reach any. Without the columns nothing is known: all twelve.
    /// </summary>
    private async Task<Dictionary<(long DocumentId, int PeriodKey), int[]>> PageEditsAsync(
        List<(long DocumentId, int PeriodKey)> pages,
        IReadOnlyDictionary<int, IReadOnlySet<int>>? changedColumns,
        IReadOnlySet<int>? versions,
        bool lastAttempt,
        CancellationToken ct)
    {
        var result = pages.ToDictionary(p => p, _ => WholeYear);
        var known = pages.Where(p => changedColumns?.GetValueOrDefault(p.PeriodKey) is { Count: > 0 }).ToList();
        if (known.Count == 0)
        {
            return result;
        }

        try
        {
            var columns = await ColumnMonthsAsync([.. known.SelectMany(p => changedColumns![p.PeriodKey]).Distinct()], versions, ct).ConfigureAwait(false);
            var totals = columns.Values.Where(c => !c.IsMonth && c.Formula).Select(c => c.Code).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            var totalsAreRead = totals.Count > 0 && await MethodologiesNameAsync(db, known, totals, ct).ConfigureAwait(false);
            foreach (var page in known)
            {
                var months = new SortedSet<int> { page.PeriodKey % 100 };
                foreach (var id in changedColumns![page.PeriodKey])
                {
                    if (columns.TryGetValue(id, out var column) && column is { IsMonth: true, Month: >= 1 and <= 12 })
                    {
                        months.Add(column.Month.Value);
                    }
                    else if (column is not { IsMonth: false, Formula: true } || totalsAreRead)
                    {
                        // A formula without a month (the total of the year) is no reason: the readers do not take it, and the month columns that
                        // follow from it are among the changed ones.
                        months.Add(OtherMonths);
                    }
                }

                result[page] = [.. months];
            }
        }
        catch (Exception ex) when (lastAttempt && ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            LogMonthsNotRead(_logger, string.Join(", ", pages), ex);
        }

        return result;
    }

    /// <summary>F104: what the finished calculation of a page says about its months; <see cref="OtherMonths"/> - the ones the page holds as well.</summary>
    private static Dictionary<(long DocumentId, int PeriodKey), int[]> CompletedMonths(
        List<(long DocumentId, int PeriodKey)> pages, ChangedPeriodsDictionary? completed)
    {
        var result = new Dictionary<(long DocumentId, int PeriodKey), int[]>();
        foreach (var page in pages)
        {
            if (completed?.SourceMonths?.GetValueOrDefault(page.PeriodKey) is { Count: > 0 } proven)
            {
                result[page] = [.. proven];
            }
            else if (completed?.SomeSourceMonths?.GetValueOrDefault(page.PeriodKey) is { } some)
            {
                result[page] = [.. some, OtherMonths];
            }
            else
            {
                // A calculation nobody's writing has asked for (by hand, a step of a chain) changes only what is there.
                result[page] = completed?.SourceMonthsUnknown == true ? WholeYear : [OtherMonths];
            }
        }

        return result;
    }

    /// <summary>
    /// F104: the months whose readers are told about a page: the known ones, that of the page, and those it holds when there may be more
    /// (<see cref="HeldMonthsAsync"/>). A month the calculation took a number of is told in any case, also when all months of the edit are known
    /// (<see cref="DroppedMonthsAsync"/>): the calculation may be the first one after a change of its settings. All twelve are one job for the
    /// year (0). When the months cannot be read at the last attempt, the year.
    /// </summary>
    private async Task<Dictionary<(long DocumentId, int PeriodKey), int[]>> PageMonthsAsync(
        List<(long DocumentId, int PeriodKey)> pages, Dictionary<(long DocumentId, int PeriodKey), int[]> known,
        IReadOnlyList<SupersededRun> replacedRuns, bool lastAttempt, CancellationToken ct)
    {
        var result = new Dictionary<(long DocumentId, int PeriodKey), int[]>();
        var open = pages.Where(p => known[p].Contains(OtherMonths)).ToList();
        var replaced = ReplacedOf(pages, replacedRuns);
        ILookup<(long DocumentId, int PeriodKey), int>? held = null;
        ILookup<(long DocumentId, int PeriodKey), int>? dropped = null;
        try
        {
            if (open.Count > 0)
            {
                held = await HeldMonthsAsync(db, open, ct).ConfigureAwait(false);
            }

            if (replaced.Count > 0)
            {
                dropped = await DroppedMonthsAsync(
                        db, replaced, p => [p.PeriodKey % 100, .. known[p], .. held?[p] ?? []], ct)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (lastAttempt && ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            LogMonthsNotRead(_logger, string.Join(", ", pages), ex);
        }

        var ofReplaced = replaced.Select(r => (r.DocumentId, r.PeriodKey)).ToHashSet();
        foreach (var page in pages)
        {
            var notRead = (held is null && known[page].Contains(OtherMonths)) || (dropped is null && ofReplaced.Contains(page));
            int[] months = notRead ? WholeYear : [.. held?[page] ?? [], .. dropped?[page] ?? [], .. known[page]];
            var told = months.Where(m => m != OtherMonths).Append(page.PeriodKey % 100).Distinct().Order().ToArray();
            result[page] = told.Length >= WholeYear.Length ? [0] : told;
        }

        return result;
    }

    private static readonly int[] WholeYear = [1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    /// <summary>
    /// F104: whether a methodology of these pages may take one of the columns: its script or the choice of its rows names it. Formulas and
    /// imported libraries are not looked into, they may. One command, and only when such a column has changed.
    /// </summary>
    /// <param name="db">Database.</param>
    /// <param name="pages">Document and period.</param>
    /// <param name="columns">Codes of the columns.</param>
    /// <param name="ct">Cancellation token.</param>
    internal static async Task<bool> MethodologiesNameAsync(
        EcrDbContext db, IReadOnlyCollection<(long DocumentId, int PeriodKey)> pages, IReadOnlyCollection<string> columns, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var asked = System.Text.Json.JsonSerializer.Serialize(pages.Select(p => new { d = p.DocumentId, p = p.PeriodKey }));
        var names = System.Text.Json.JsonSerializer.Serialize(columns.Select(c => c.ToUpperInvariant()));
        return (await db.Database.SqlQuery<int>($"""
                SELECT CASE WHEN EXISTS (
                    SELECT 1
                      FROM (SELECT DISTINCT i.TableDefId
                              FROM OPENJSON({asked}) WITH (D bigint '$.d', P int '$.p') AS j
                             INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                   ON i.PeriodKey = j.P AND i.DocumentId = j.D AND i.SheetCopyId IS NULL) AS a
                      JOIN cfg.CalculationBinding AS b ON b.TableDefId = a.TableDefId AND b.IsActive = 1
                      LEFT JOIN calc.MethodologyVersion AS v ON v.MethodologyId = b.MethodologyId
                     CROSS JOIN OPENJSON({names}) WITH (C nvarchar(200) '$') AS n
                     WHERE v.Engine <> {(byte)MethodologyEngine.Script} OR v.ScriptText IS NULL
                        OR EXISTS (SELECT 1 FROM calc.MethodologyImport AS mi WHERE mi.MethodologyVersionId = v.Id)
                        OR CHARINDEX(n.C, UPPER(v.ScriptText) COLLATE Latin1_General_BIN2) > 0
                        OR CHARINDEX(n.C, UPPER(b.MatchJson) COLLATE Latin1_General_BIN2) > 0) THEN 1 ELSE 0 END AS [Value]
                """)
            .ToListAsync(ct).ConfigureAwait(false))[0] == 1;
    }

    /// <summary>
    /// F104: the months, other than its own, that a page has a cell or a result of its calculation for, whatever the cell holds: one of a deleted
    /// row counts too, since the change may be just that. A cleared number leaves no cell: the edit itself has to name its month. One command for
    /// any number of pages; it reads these pages only.
    /// </summary>
    /// <param name="db">Database.</param>
    /// <param name="pages">Document and period.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Each page with its months; empty - it holds its own month only.</returns>
    internal static async Task<ILookup<(long DocumentId, int PeriodKey), int>> HeldMonthsAsync(
        EcrDbContext db, IReadOnlyCollection<(long DocumentId, int PeriodKey)> pages, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var asked = System.Text.Json.JsonSerializer.Serialize(pages.Select(p => new { d = p.DocumentId, p = p.PeriodKey }));
        var held = await db.Database.SqlQuery<HeldMonth>($"""
                SELECT DISTINCT a.D AS DocumentId, a.P AS PeriodKey, CAST(cd.MonthNumber AS int) AS MonthNumber
                  FROM (SELECT DISTINCT j.D, j.P, x.ColumnDefId
                          FROM OPENJSON({asked}) WITH (D bigint '$.d', P int '$.p') AS j
                         INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                               ON i.PeriodKey = j.P AND i.DocumentId = j.D AND i.SheetCopyId IS NULL
                         INNER LOOP JOIN doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId)))
                               ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id
                         INNER LOOP JOIN doc.CellValue AS x WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                               ON x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id) AS a
                 INNER JOIN cfg.ColumnDef AS cd ON cd.Id = a.ColumnDefId
                 WHERE cd.IsMonthColumn = 1 AND cd.IsDeleted = 0 AND cd.MonthNumber <> a.P % 100
                UNION
                SELECT j.D, j.P, CAST(cd.MonthNumber AS int)
                  FROM OPENJSON({asked}) WITH (D bigint '$.d', P int '$.p') AS j
                 INNER LOOP JOIN doc.Document AS d ON d.Id = j.D
                 INNER LOOP JOIN calc.CalculationRun AS cr WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                       ON cr.Status = N'Current' AND cr.ProjectId = d.ProjectId AND cr.PeriodKey = j.P AND (cr.DocumentId = j.D OR cr.DocumentId IS NULL)
                 INNER LOOP JOIN calc.CalculationResult AS res WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                       ON res.PeriodKey = j.P AND res.DocumentId = j.D AND res.CalculationRunId = cr.Id
                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (PK_TableInstance (PeriodKey, Id)))
                       ON i.PeriodKey = res.PeriodKey AND i.Id = res.TableInstanceId AND i.SheetCopyId IS NULL
                 INNER LOOP JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef (TableDefId, Code)))
                       ON cd.TableDefId = i.TableDefId AND cd.Code = res.OutputCode
                 WHERE cd.IsMonthColumn = 1 AND cd.IsDeleted = 0 AND cd.MonthNumber <> j.P % 100
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        return held.ToLookup(h => (h.DocumentId, h.PeriodKey), h => h.MonthNumber);
    }

    /// <summary>F247: the replaced runs of each page: its own ones, and those of a calculation of the whole project.</summary>
    private static List<(long DocumentId, int PeriodKey, long RunId)> ReplacedOf(
        List<(long DocumentId, int PeriodKey)> pages, IReadOnlyList<SupersededRun> runs)
    {
        if (runs.Count == 0 || pages.Count == 0)
        {
            return [];
        }

        var own = runs.ToLookup(r => (r.DocumentId, r.PeriodKey), r => r.RunId);
        return
        [
            .. pages.SelectMany(p => own[(p.DocumentId, p.PeriodKey)].Concat(own[(null, p.PeriodKey)]).Distinct(), (p, run) => (p.DocumentId, p.PeriodKey, run)),
        ];
    }

    /// <summary>
    /// F247: the months, not told yet, of which a page had a result in one of the runs that are out of use now and has none for the same row,
    /// output and substance in the current run. One command for any number of pages; none when every month of the pages is told already.
    /// </summary>
    /// <param name="db">Database.</param>
    /// <param name="replaced">Document, period and the replaced run.</param>
    /// <param name="told">The months of a page that are told anyway.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Each page with the months it has lost a number of; empty - none.</returns>
    /// <remarks>
    /// It runs in the lock of the document. The few month columns go first and the results are only passed by them: of a page that has its own month
    /// alone nothing is kept in memory, and the current run is not read. The numbers are compared by a hash join on purpose: for
    /// <c>EXCEPT</c> and <c>NOT EXISTS</c> the server, which can't tell how many results a run has, may take nested loops (minutes for 100 000).
    /// A current run of the whole project counts as current for each of its documents, also when it is older than the runs of the document: while such
    /// a run of former days holds the number, the month is not a lost one.
    /// </remarks>
    internal static async Task<ILookup<(long DocumentId, int PeriodKey), int>> DroppedMonthsAsync(
        EcrDbContext db, IReadOnlyCollection<(long DocumentId, int PeriodKey, long RunId)> replaced,
        Func<(long DocumentId, int PeriodKey), IEnumerable<int>> told, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(replaced);
        ArgumentNullException.ThrowIfNull(told);

        // The months to look for, a bit for each.
        var asked = replaced.Select(r => (r.DocumentId, r.PeriodKey)).Distinct()
            .ToDictionary(p => p, p => WholeYear.Except(told(p)).Sum(m => 1 << m));
        var open = asked.Where(p => p.Value != 0).ToList();
        if (open.Count == 0)
        {
            return Array.Empty<HeldMonth>().ToLookup(h => (h.DocumentId, h.PeriodKey), h => h.MonthNumber);
        }

        var pages = System.Text.Json.JsonSerializer.Serialize(open.Select(p => new { d = p.Key.DocumentId, p = p.Key.PeriodKey, k = p.Value }));
        var before = System.Text.Json.JsonSerializer.Serialize(
            replaced.Where(r => asked[(r.DocumentId, r.PeriodKey)] != 0).Select(r => new { d = r.DocumentId, p = r.PeriodKey, r = r.RunId }));
        var dropped = await db.Database.SqlQuery<HeldMonth>($"""
                SELECT DISTINCT g.DocumentId, g.PeriodKey, CAST(g.MonthNumber AS int) AS MonthNumber
                  FROM (SELECT m.DocumentId, m.PeriodKey, m.MonthNumber, res.TableInstanceId, res.OutputCode, res.SourceRowKey, res.SubstanceEntryId
                          FROM (SELECT i.PeriodKey, i.DocumentId, i.Id, cd.Code, cd.MonthNumber
                                  FROM OPENJSON({pages}) WITH (D bigint '$.d', P int '$.p', K int '$.k') AS a
                                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                       ON i.PeriodKey = a.P AND i.DocumentId = a.D AND i.SheetCopyId IS NULL
                                 INNER LOOP JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef (TableDefId)))
                                       ON cd.TableDefId = i.TableDefId AND cd.IsMonthColumn = 1 AND cd.IsDeleted = 0
                                      AND a.K & POWER(2, cd.MonthNumber) <> 0) AS m
                         INNER HASH JOIN
                               (SELECT r.PeriodKey, r.TableInstanceId, r.OutputCode, r.SourceRowKey, r.SubstanceEntryId
                                  FROM OPENJSON({before}) WITH (D bigint '$.d', P int '$.p', R bigint '$.r') AS j
                                 INNER LOOP JOIN calc.CalculationResult AS r
                                       WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                                       ON r.PeriodKey = j.P AND r.DocumentId = j.D AND r.CalculationRunId = j.R) AS res
                               ON res.PeriodKey = m.PeriodKey AND res.TableInstanceId = m.Id AND res.OutputCode = m.Code) AS g
                  LEFT HASH JOIN
                       (SELECT m.DocumentId, m.PeriodKey, m.MonthNumber, res.TableInstanceId, res.OutputCode, res.SourceRowKey, res.SubstanceEntryId
                          FROM (SELECT i.PeriodKey, i.DocumentId, i.Id, cd.Code, cd.MonthNumber
                                  FROM OPENJSON({pages}) WITH (D bigint '$.d', P int '$.p', K int '$.k') AS a
                                 INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                                       ON i.PeriodKey = a.P AND i.DocumentId = a.D AND i.SheetCopyId IS NULL
                                 INNER LOOP JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef (TableDefId)))
                                       ON cd.TableDefId = i.TableDefId AND cd.IsMonthColumn = 1 AND cd.IsDeleted = 0
                                      AND a.K & POWER(2, cd.MonthNumber) <> 0) AS m
                         INNER HASH JOIN
                               (SELECT r.PeriodKey, r.TableInstanceId, r.OutputCode, r.SourceRowKey, r.SubstanceEntryId
                                  FROM OPENJSON({pages}) WITH (D bigint '$.d', P int '$.p') AS j
                                 INNER LOOP JOIN doc.Document AS d ON d.Id = j.D
                                 INNER LOOP JOIN calc.CalculationRun AS cr WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                                       ON cr.Status = N'Current' AND cr.ProjectId = d.ProjectId AND cr.PeriodKey = j.P
                                      AND (cr.DocumentId = j.D OR cr.DocumentId IS NULL)
                                 INNER LOOP JOIN calc.CalculationResult AS r
                                       WITH (FORCESEEK (IX_CalculationResult_DocRun (DocumentId, PeriodKey, CalculationRunId)))
                                       ON r.PeriodKey = j.P AND r.DocumentId = j.D AND r.CalculationRunId = cr.Id) AS res
                               ON res.PeriodKey = m.PeriodKey AND res.TableInstanceId = m.Id AND res.OutputCode = m.Code) AS n
                       ON n.TableInstanceId = g.TableInstanceId AND n.OutputCode = g.OutputCode
                      AND ISNULL(n.SourceRowKey, N'') = ISNULL(g.SourceRowKey, N'') AND ISNULL(n.SubstanceEntryId, 0) = ISNULL(g.SubstanceEntryId, 0)
                 WHERE n.TableInstanceId IS NULL
                """)
            .ToListAsync(ct).ConfigureAwait(false);
        return dropped.ToLookup(h => (h.DocumentId, h.PeriodKey), h => h.MonthNumber);
    }

    /// <summary>A month of a page.</summary>
    private sealed record HeldMonth(long DocumentId, int PeriodKey, int MonthNumber);

    /// <summary>A changed column: its month, or whether a formula fills it.</summary>
    private sealed record ChangedColumn(string Code, bool IsMonth, int? Month, bool Formula);

    /// <summary>The changed columns with their months: from the structure the job has read, or one command.</summary>
    private async Task<Dictionary<int, ChangedColumn>> ColumnMonthsAsync(
        List<int> ids, IReadOnlySet<int>? versions, CancellationToken ct)
    {
        if (metadata is not null && versions is not null)
        {
            var known = new Dictionary<int, ChangedColumn>();
            foreach (var version in versions)
            {
                var columns = (await metadata.GetAsync(version, ct).ConfigureAwait(false)).ColumnsById;
                foreach (var id in ids)
                {
                    if (columns.TryGetValue(id, out var column))
                    {
                        known[id] = new(column.Code, column.IsMonthColumn, column.MonthNumber, column.DataType == CellDataType.Formula);
                    }
                }
            }

            if (ids.TrueForAll(known.ContainsKey))
            {
                return known;
            }
        }

        return (await db.ColumnDefs.AsNoTracking()
                .Where(c => ids.Contains(c.Id))
                .Select(c => new { c.Id, c.Code, c.IsMonthColumn, c.MonthNumber, c.DataType })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToDictionary(c => c.Id, c => new ChangedColumn(c.Code, c.IsMonthColumn, c.MonthNumber, c.DataType == CellDataType.Formula));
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
        IReadOnlySet<int>? versions,
        CancellationToken ct)
    {
        var result = new Dictionary<(long, int), int[]>();
        var wanted = periods.Distinct().Where(p => changedColumns?.GetValueOrDefault(p.PeriodKey) is { Count: > 0 }).ToList();
        if (wanted.Count == 0)
        {
            return result;
        }

        var ids = wanted.SelectMany(p => changedColumns![p.PeriodKey]).Distinct().ToList();
        var columns = await ColumnMonthsAsync(ids, versions, ct).ConfigureAwait(false);

        foreach (var (documentId, periodKey, kind) in wanted)
        {
            var owned = DocumentSourceGate.OwnedMonths(kind, periodKey % 100).ToHashSet();
            var months = new SortedSet<int>();
            var known = true;
            foreach (var id in changedColumns![periodKey])
            {
                if (columns.TryGetValue(id, out var column) && column.IsMonth && column.Month is { } m && owned.Contains(m))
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
        Level = LogLevel.Warning,
        Message = "F104: the months that the pages {Pages} of source documents hold were not read; the readers of the whole year are told.")]
    private static partial void LogMonthsNotRead(ILogger logger, string pages, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "B179: ланцюжок документів-джерел дійшов ланки {Hop} (документи {DocumentIds}) — стеля, залежних не поставлено.")]
    private static partial void LogHopCap(ILogger logger, string documentIds, int hop);
}
