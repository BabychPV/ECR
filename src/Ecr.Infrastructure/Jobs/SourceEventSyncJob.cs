// src/Ecr.Infrastructure/Jobs/SourceEventSyncJob.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Documents;
using Ecr.Application.Errors;
using Ecr.Application.Integration.SourceEvents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Sources;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Entities.Integration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Domain.Errors;
using Ecr.Domain.Entities.Workflow;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Синхронізація подій джерела (PI Event Frames) у рядки динамічних таблиць
/// (HSE301 A5b, FEATURE-HSE301-VIEW §4.7.4).
/// </summary>
/// <remarks>
/// ⛔ Що вирішує ПЛАНУВАЛЬНИК (<see cref="SourceEventSyncPlanner"/>), а що ВИКОНАВЕЦЬ: план — чиста
/// функція (природний ключ, кореневі події, закритий період, <c>Missing</c> лише без <c>Truncated</c>),
/// тут — читання джерела, запис рядків тим самим шляхом, що й ручна правка
/// (<see cref="ICellPatcher.ApplyIntegrationRowsAsync"/> від <c>svc-integration</c>: аудит, валідація,
/// D-118, <c>MaxDynamicRows</c>) і стани <see cref="SourceEventLink"/>.
/// <para>
/// ⚠ Два етапи на мапінг: спершу ВЕСЬ запис рядків, потім усі зміни зв'язків одним збереженням. Патчер
/// зберігає контекст у власній транзакції — зв'язок, доданий ДО нього, поїхав би в ній і відкотився б
/// разом із відмовленим записом.
/// </para>
/// <para>
/// ⚠ Зв'язок кладеться лише для рядка, який ІСНУЄ після запису (перевірка читанням, не віра в
/// <c>Applied</c>): подія без рядка не повинна виглядати синхронізованою. Збій між записом рядків і
/// збереженням зв'язків не лишає дубля: наступний прогін бачить рядок за ключем <c>EF-…</c>
/// і оновлює його.
/// </para>
/// <para>
/// ⚠ Крок 7 §4.7.4 (A4): записане (<c>Applied &gt; 0</c>) ставить автоперерахунок документа за
/// період (<see cref="ICalculationTrigger"/>) — один раз на зачеплений період за прогін мапінгу.
/// <c>recalculation</c> необов'язковий лише для прямого конструювання в тестах; контейнер його
/// завжди передає.
/// </para>
/// </remarks>
public sealed partial class SourceEventSyncJob(
    EcrDbContext db,
    IEnumerable<IExternalDataSource> sources,
    ICellPatcher patcher,
    ICoverageJournal coverage,
    IntegrationActor actor,
    IClock clock,
    ICalculationTrigger? recalculation = null,
    ILogger<SourceEventSyncJob>? logger = null,

    // Permits PRMG: автопідбір запису для колонки-групи - з реєстрів-членів складу. `null` - груп немає.
    Application.Permits.Groups.ILookupTargetResolver? groups = null,

    // D-464: стеля сторінок і нарізка читання подій; `null` — типові (прямі тести).
    SourceEventSyncOptions? options = null,

    // Whether the installation keeps the values of ALL tables with months in columns once a year (the old flag).
    IMonthColumnRouter? monthRouter = null,

    // What a removal of rows makes old, stored in its transaction when the queue is in memory. `null` - direct constructors in tests.
    IRecalcOutbox? outbox = null,

    // Values held back by an approved month: those of events the source has no longer are settled here.
    Application.Documents.Waiting.WaitingValueRecorder? waiting = null,

    // The same job again after a conflict at every attempt. `null` (a direct constructor in tests) - only the journal tells.
    IBackgroundJobScheduler? jobs = null,

    // fx-common-column-freshness: a removed row of a year took values that other months read; without it they are not marked.
    ReaderMonthMarks? readerMonths = null) : ISourceEventSyncJob
{
    private readonly ILogger _logger = (ILogger?)logger ?? NullLogger.Instance;

    private readonly SourceEventSyncOptions _options = options ?? SourceEventSyncOptions.Default;

    /// <summary>Stored by the removals of this run; closed when their recalculation is queued.</summary>
    private readonly List<RecalcIntentTicket> _removalIntents = [];

    /// <summary>F104: columns whose values went with the removed rows, by document and month of the rows, until the recalculation is queued.</summary>
    private readonly HashSet<(long DocumentId, int PeriodKey, int ColumnDefId)> _taken = [];

    // Of ONE run, as the state below: null - the source had nothing waiting when the run began.
    private long? _mark;

    // Стан ОДНОГО прогону (екземпляр задачі — scoped, на прогін новий).
    private string _runId = string.Empty;
    /// <summary>
    /// What a person has confirmed, by mapping: beyond the limit the job removes only in these mappings, and only exactly the rows that were shown.
    /// <c>null</c> - nothing was confirmed for this run.
    /// </summary>
    private Dictionary<int, SourceEventRemovalConfirmation>? _confirmedRemovals;
    private int _actorUserId;

    /// <summary>Code of the source of this run, for the journal of changes.</summary>
    private string? _sourceCode;

    // D-465: зв'язки, зняті цим мапінгом без рядка (передача братньому шаблону, зниклі без рядка) — їхні значення
    // атрибутів знімаються разом із записом значень мапінгу.
    private readonly List<long> _droppedLinkIds = [];

    // Of ONE run: a row was changed at every attempt, and the values of its event are not written.
    private readonly HashSet<SourceEventBusyRows> _busy = [];

    /// <summary>Код задачі в черзі.</summary>
    public static string Code => "source-event-sync";

    /// <summary>Скільки днів перекривати, коли розкладу немає (як у <c>CollectionJob</c>).</summary>
    public const int DefaultLookbackDays = 7;

    /// <summary>Ключ каталогу відмови «рядок не вмістився в <c>MaxDynamicRows</c>».</summary>
    public const string RowLimitKey = "err.ECR-ROW-0409.dynamicRowLimit";

    /// <summary>Ключ каталогу підсумку «шаблон — добова копія `_Day`, синк пропущено» (Q-1).</summary>
    public const string DayCopySkippedKey = "jobs.sourceEventsDayCopySkipped";

    private const string SourceUnavailable = "ECR-INT-0503";

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "SourceEventSyncJob: шаблон {Template} — добова копія (_Day, рішення Q-1): синк не виконується, події беруться лише з кореневих _Auto/_Manual.")]
    private static partial void LogDayCopySkipped(ILogger logger, string template);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    /// <inheritdoc />
    public async Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);

        var request = SourceEventSyncRequest.Parse(payload);

        // ⛔ Автор — svc-integration, як у матеріалізації: патчер без автора відмовляє ECR-AUTH-0401.
        using var author = await actor.EnterAsync(ct).ConfigureAwait(false);

        // Прогін, його автор і підтвердження масового видалення — для журналу складу видалених (Б1) і ліміту (Б3).
        _runId = Guid.NewGuid().ToString("N");
        _busy.Clear();
        _notBegun.Clear();
        _confirmedRemovals = request.ConfirmRemoval
            ? (request.ConfirmedRemovals ?? []).Where(c => c.MapId > 0 && c.Candidates > 0)
                .GroupBy(c => c.MapId)
                .ToDictionary(g => g.Key, g => g.First())
            : null;
        _actorUserId = await db.Users
            .AsNoTracking()
            .Where(u => u.UserName == IntegrationActor.UserName)
            .Select(u => u.Id)
            .FirstAsync(ct)
            .ConfigureAwait(false);

        var entity = await db.SourceEntities
                         .AsNoTracking()
                         .FirstOrDefaultAsync(e => e.Id == request.SourceEntityId && e.IsActive, ct)
                         .ConfigureAwait(false)
                     ?? throw Unavailable(
                         $"Source entity {request.SourceEntityId} does not exist or is disabled: nothing to synchronize.",
                         "err.ECR-INT-0503.sourceEntityUnavailable",
                         ("sourceEntityId", request.SourceEntityId.ToString(CultureInfo.InvariantCulture)));

        _sourceCode = entity.Code;

        // ⛔ Q-1 (людина 06.11, «а»): шаблон `…_Day` — добова КОПІЯ кореневих подій із власними ID. Його події не
        // пишуться ніколи — ні як свої (подвоєння рядків), ні як братні (передача рядка копії, яка не синхронізується).
        // Нічого не читаємо й нічого не видаляємо: рядки, записані копією до рішення, прибирає людина.
        if (SourceEventTemplateOrder.IsDayCopy(entity.Code))
        {
            LogDayCopySkipped(_logger, entity.Code);
            await progress.ReportKeyAsync(100, DayCopySkippedKey, ct).ConfigureAwait(false);
            return;
        }

        var dataSource = await db.DataSources
                             .AsNoTracking()
                             .FirstOrDefaultAsync(s => s.Id == entity.DataSourceId && s.IsActive, ct)
                             .ConfigureAwait(false)
                         ?? throw Unavailable(
                             $"Source {entity.DataSourceId} does not exist or is disabled.",
                             "err.ECR-INT-0503.sourceMissing",
                             ("dataSourceId", entity.DataSourceId.ToString(CultureInfo.InvariantCulture)));

        var adapter = sources.FirstOrDefault(s => s.Transport == dataSource.Transport)
                      ?? throw Unavailable(
                          $"Transport {dataSource.Transport} is not registered.",
                          "err.ECR-INT-0503.transportNotRegistered",
                          ("transport", dataSource.Transport.ToString()));

        var maps = await db.SourceEventMaps
            .AsNoTracking()
            .Include(m => m.Fields)
            .ThenInclude(f => f.Values)
            .Where(m => m.SourceEntityId == entity.Id && m.IsActive)
            .OrderBy(m => m.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (maps.Count == 0)
        {
            await progress.ReportKeyAsync(100, "jobs.sourceEventsNoMaps", ct).ConfigureAwait(false);
            return;
        }

        var now = clock.UtcNow;
        var to = request.ToUtc ?? now;

        // ⚠ Початок — з LookbackDays розкладу, як у збору: пізні правки EF у PI доходять самі
        // (ER-I-03), а незакрита подія, що тягнеться довше, перетинає вікно й перечитується.
        var lookback = await db.CollectionSchedules
            .AsNoTracking()
            .Where(s => s.SourceEntityId == entity.Id && s.IsEnabled)
            .Select(s => (int?)s.LookbackDays)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        // ⛔ «Повна звірка за період»: без явного вікна читаємо від початку найранішого НЕ закритого періоду
        // (Open/Grace) мапінгів — ID подій у PI нестабільні, тож відсутність події ловиться лише повним
        // прочитанням періоду, а не «останніх N днів».
        var from = request.FromUtc
                   ?? await ReconcileFromAsync(maps, to.AddDays(-(lookback ?? DefaultLookbackDays)), to, entity.Code, ct).ConfigureAwait(false);

        await progress.ReportKeyAsync(10, "jobs.sourceEventsReading", ct).ConfigureAwait(false);

        // ⛔ Одне читання на сутність: мапінги (документи ділянок) ділять відповідь, а Truncated —
        // ознака саме цього читання. Відмова джерела — виняток адаптера, задача стає Failed.
        // D-464: читання — одним запитом на вікно або помісячно (`PiSqlClient:EventQueryChunk`).
        // Before the reading: what another run finds waiting from now on, this run does not remove.
        _mark = waiting is null ? null : await waiting.BeginIfWaitingAsync(entity.Id, ct).ConfigureAwait(false);

        SourceEventResult read;
        EventsTruncation? truncatedAfterPaging;
        // ✎ integ-pi-source-wizard lane 3: сутність з ролями колонок читається за ролями; дельта — лише з межею від розкладу.
        var roles = SourceRoleRead.Of(entity, request.ChangedSinceUtc);
        try
        {
            (read, truncatedAfterPaging) = await ReadEventWindowAsync(
                    adapter, QueryOf(entity, dataSource.Id, from, to, AttributesOf(maps), roles), ct)
                .ConfigureAwait(false);
        }
        catch (BusinessRuleException failure) when (SourceViewMissingEvent.IsViewMissing(failure, out var view))
        {
            // PI-FLOW-C2 (AC-9): вʼюхи немає — подія покриття й відмова задачі; рядки документів не чіпаються.
            await SourceViewMissingEvent.RecordAsync(db, clock, entity.Id, view, ct).ConfigureAwait(false);
            throw;
        }

        // PI-FLOW-C2 (AC-8): ключ події — значення атрибута ключа; подія без нього пропускається, і прогін не
        // судить про зниклі (як обрізане читання).
        // ⛔ Огляд #1104 (MED-1): події з одним значенням ключа відкинуто всі (вони в keyMissing — читання неповне);
        // кожен дубль — подія покриття з ключем і ID AF.
        // ✎ integ-pi-source-wizard lane 3: вʼюха / запит за ролями вже дає ID = значення колонки Key — повторно не ключуємо.
        var beforeRekey = read.Events;
        (read, var keyMissing, var duplicates) = SourceRowKeys.RekeyEvents(read, KeyAttributeOf(entity, roles));
        foreach (var duplicate in duplicates)
        {
            await RecordKeyDuplicateAsync(entity, duplicate, ct).ConfigureAwait(false);
        }

        // Дублі вже названо подіями покриття; у підказці «без ключа» — лише рядки без значення ключа.
        var duplicateIds = duplicates.SelectMany(d => d.SourceIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var withoutKey = keyMissing - beforeRekey.Count(e => duplicateIds.Contains(e.EventId));
        if (withoutKey > 0)
        {
            await progress
                .ReportKeyAsync(
                    10,
                    KeyMissingProgressKey,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["count"] = Text(withoutKey),
                        ["attribute"] = entity.KeyAttribute!,
                    },
                    ct)
                .ConfigureAwait(false);
        }
        if (truncatedAfterPaging is not null)
        {
            LogEventsTruncated(_logger, entity.Code, truncatedAfterPaging.Count, truncatedAfterPaging.Pages, _options.MaxEventPages);
        }

        await progress.ReportKeyAsync(40, "jobs.sourceEventsWriting", ct).ConfigureAwait(false);

        // ⛔ Братні шаблони (Auto/Auto_Day/Manual/Manual_Day) тієї самої таблиці — одна множина подій: дедуплікація
        // за ID, перекриття з різними значеннями — попередження, збій читання будь-якого — пропуск видалення.
        var sibling = await ReadSiblingsAsync(adapter, dataSource.Id, entity, maps, from, to, read, ct).ConfigureAwait(false);
        // Q-1: подія з шаблоном `…_Day` у відповіді (перевизначений запит подій може об'єднувати view) — копія, не пишеться.
        var own = new SourceEventResult(
            [.. read.Events.Where(e => !SourceEventTemplateOrder.IsDayCopy(e.TemplateName))],
            // ✎ integ-pi-source-wizard lane 3: дельта бачить лише змінене — відсутності не доводить (як обрізане читання).
            read.Truncated || sibling.Incomplete || keyMissing > 0 || roles?.IsDelta == true,
            read.ErrorCode);

        // ⛔ F13-p192 (P3): ID, які у відповіді є ЛИШЕ як копія `…_Day`, — поза звіркою: подія не додається (вище), а її
        // наявний зв'язок не стає кандидатом на видалення (`Gone`/`Missing`) і не перехоплюється перепривʼязкою. Без
        // цього перевизначений запит кореня, що повертає й `_Day`, видаляв рядки, записані копією до рішення Q-1.
        // ID, що є і в корені, — звичайна звірка (зв'язок кореня).
        var rootIds = read.Events
            .Where(e => !SourceEventTemplateOrder.IsDayCopy(e.TemplateName))
            .Select(e => e.EventId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var dayCopyOnlyIds = read.Events
            .Where(e => SourceEventTemplateOrder.IsDayCopy(e.TemplateName) && !rootIds.Contains(e.EventId))
            .Select(e => e.EventId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var totals = new Totals();
        foreach (var map in maps)
        {
            // F105: who leads an event is a question of the table and of the filters of its mappings, not of the templates alone.
            var leaders = LeadersOf(entity, map, maps, read, sibling);
            await SyncMapAsync(
                    map,
                    leaders.Outranked.Count == 0 ? own : own with { Events = [.. own.Events.Where(e => !leaders.Outranked.Contains(e.EventId))] },
                    sibling, leaders, dayCopyOnlyIds, from, to, now, totals, truncatedAfterPaging, ct)
                .ConfigureAwait(false);
        }

        // With a mapping that was not begun the next run reads everything again: a part would miss what this one has not written.
        if (_notBegun.Count == 0)
        {
            await AdvanceWatermarkAsync(entity.Id, roles, read, truncatedAfterPaging, now, ct).ConfigureAwait(false);
        }

        // Queued before this job ends: whoever waits for the events of these documents (a refresh) sees a live job all the time. It has the target
        // of the ordinary run and names the documents, so that the others do not wait for it. A repeat never removes in bulk: what a person has
        // confirmed was for this run. Only what was confirmed for a mapping this run could not begin goes along, with the target of such a run.
        SourceEventRepeat? left = null;
        if (_busy.Count > 0 && jobs is not null)
        {
            List<SourceEventRemovalConfirmation> unused = request.ConfirmRemoval
                ? [.. (request.ConfirmedRemovals ?? []).Where(c => _notBegun.Contains(c.MapId))]
                : [];
            var again = await jobs
                .EnqueueCoalescedDelayedAsync<ISourceEventSyncJob>(
                    unused.Count > 0 ? SourceEventSyncTarget.OfConfirmed(entity.Id) : SourceEventSyncTarget.Of(entity.Id),
                    request with
                    {
                        ConfirmRemoval = unused.Count > 0, ConfirmedRemovals = unused.Count > 0 ? unused : null, ChangedSinceUtc = null, Repeat = request.Repeat + 1, Busy = [.. _busy], Left = null,
                    },
                    MaterializeCollectedDataJob.ConflictRetryDelay(request.Repeat), ct, createdByUserId: null)
                .ConfigureAwait(false);
            left = new SourceEventRepeat(again, [.. _busy]);
        }

        // The repeat may fail before a refresh looks again: this job tells whose values it still owes, else its good end would mean "done".
        if (progress is IJobIdentity self && (left is not null || request != new SourceEventSyncRequest(request.SourceEntityId)))
        {
            await SourceJobLookup.LeaveAsync(db, self.JobId, request, left, ct).ConfigureAwait(false);
        }

        if (totals.Removed > 0 || totals.RemovalSkipped > 0)
        {
            await progress
                .ReportKeyAsync(
                    90,
                    "jobs.sourceEventsRemoved",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["removed"] = Text(totals.Removed),
                        ["skipped"] = Text(totals.RemovalSkipped),
                    },
                    ct)
                .ConfigureAwait(false);
        }

        var done = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["created"] = Text(totals.Created),
            ["updated"] = Text(totals.Updated),
            ["keptManual"] = Text(totals.KeptManual),
            ["missing"] = Text(totals.Missing),
            ["open"] = Text(totals.Open),
            ["unmapped"] = Text(totals.Unmapped),
            ["closed"] = Text(totals.Closed),
            ["pending"] = Text(totals.Pending),

            // D-464: поданий аркуш і заблоковане масове видалення — для кнопки «Підтвердити видалення»
            // (`JobStatus.EventRemovalBlocked` читає їх із сирого конверта).
            [SourceEventSyncOutcome.SheetLockedParam] = Text(totals.SheetLocked),
            [SourceEventSyncOutcome.RemovalBlockedParam] = Text(totals.RemovalBlocked),
            [SourceEventSyncOutcome.RemovalCountParam] = Text(totals.BlockedCandidates),
            [SourceEventSyncOutcome.RemovalLimitParam] = Text(totals.BlockedLimit),
            [SourceEventSyncOutcome.RemovalLinkedParam] = Text(totals.BlockedLinked),
        };

        // ✎ Аудит 31.10 (G3): заблоковані мапінги поіменно — підтвердження прив'язується саме до них.
        SourceEventSyncOutcome.AddMaps(
            done, totals.BlockedMaps,
            (SourceEventSyncOutcome.RemovalChangedParam, totals.RemovalChanged),
            (SourceEventSyncOutcome.RemovalWithoutRowsParam, totals.RemovalWithoutRows),
            (SourceEventSyncOutcome.RemovalNotConfirmedParam, totals.RemovalNotConfirmed));
        await progress.ReportKeyAsync(100, SourceEventSyncOutcome.DoneKey, done, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Вікно повної звірки довше за стільки днів — попередження в журнал сервера (D-464): відкритий період, якого
    /// ніхто не закрив, розтягує читання КОЖНОГО прогону.
    /// </summary>
    public const int ReconcileWarnDays = 400;

    /// <summary>
    /// Початок вікна повної звірки: найраніший початок Open/Grace-періоду, у якому ДОКУМЕНТ мапінгу має екземпляр
    /// таблиці мапінгу; не пізніше lookback.
    /// </summary>
    /// <remarks>
    /// ⛔ D-464 (P3-8): раніше бралися всі Open/Grace-періоди ПРОЄКТІВ мапінгів — забутий відкритим період старого
    /// року, до якого документ мапінгу не має жодного стосунку, розтягував читання кожного прогону на роки. Тепер —
    /// лише періоди, де таблиця мапінгу в документі справді існує (екземпляр є): подію періоду без екземпляра синк
    /// однаково не записує (<c>PeriodNotOpen</c>), тож вікно нічого не губить. Звуження безпечне й для видалення:
    /// зв'язок поза вікном не стає кандидатом (<c>Gone</c> лише у вікні). Документ має екземпляр у давньому
    /// відкритому періоді — вікно лишається широким (запис туди законний), але журнал сервера попереджає.
    /// </remarks>
    private async Task<DateTime> ReconcileFromAsync(
        IReadOnlyList<SourceEventMap> maps, DateTime lookbackFrom, DateTime to, string entityCode, CancellationToken ct)
    {
        var from = lookbackFrom;
        var open = db.OpenForDocument(clock.UtcNow);
        var pairs = maps.Select(m => (m.DocumentId, m.TableDefId)).ToHashSet();
        var documentIds = pairs.Select(p => p.DocumentId).Distinct().ToList();
        var tableIds = pairs.Select(p => p.TableDefId).Distinct().ToList();

        var direct =
            from i in db.TableInstances.AsNoTracking().OriginalOnly() // RS (Q5): події джерел — лише в оригінал
            join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
            join p in db.Periods.AsNoTracking()
                on new { d.ProjectId, i.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
            join project in db.Projects.AsNoTracking() on d.ProjectId equals project.Id
            where documentIds.Contains(i.DocumentId)
                  && tableIds.Contains(i.TableDefId)
                  && (p.State == PeriodState.Open || p.State == PeriodState.Grace
                      || open.Any(x => x.DocumentId == i.DocumentId && x.PeriodKeyValue == i.PeriodKeyValue))
            select new { i.DocumentId, i.TableDefId, p.PeriodStart, p.PeriodEnd, project.TimeZoneId };

        // ⛔ B2 (знахідка 16): відкритий період «до X» живе на таблиці СТАРОЇ версії — його екземпляр теж розширює вікно
        // (ключ пари — таблиця МАПІНГУ, тож рядок несе її, а не таблицю екземпляра). Тією самою командою (UNION ALL).
        var foreign =
            from k in MappingTargetResolver.Correspondences(db)
            where tableIds.Contains(k.MapTableDefId)
            join i in db.TableInstances.AsNoTracking().OriginalOnly() on k.TableDefId equals i.TableDefId
            join d in db.Documents.AsNoTracking() on i.DocumentId equals d.Id
            join p in db.Periods.AsNoTracking()
                on new { d.ProjectId, i.PeriodKeyValue } equals new { p.ProjectId, p.PeriodKeyValue }
            join project in db.Projects.AsNoTracking() on d.ProjectId equals project.Id
            where documentIds.Contains(i.DocumentId)
                  && (p.State == PeriodState.Open || p.State == PeriodState.Grace
                      || open.Any(x => x.DocumentId == i.DocumentId && x.PeriodKeyValue == i.PeriodKeyValue))
                  && db.ProjectTemplateVersions.Any(v => v.ProjectId == d.ProjectId
                                                         && v.TemplateVersionId == k.MapVersionId
                                                         && v.FromPeriodKey > i.PeriodKeyValue)
            select new { i.DocumentId, TableDefId = k.MapTableDefId, p.PeriodStart, p.PeriodEnd, project.TimeZoneId };

        var live = await direct.Concat(foreign)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var period in live.Where(x => pairs.Contains((x.DocumentId, x.TableDefId))))
        {
            var tz = SiteTimeZone.Create(period.TimeZoneId).ToTimeZoneInfo();
            var start = Domain.Entities.Documents.Period.UtcBounds(period.PeriodStart, period.PeriodEnd, tz).StartUtc;
            if (start < from)
            {
                from = start;
            }
        }

        from = DateTime.SpecifyKind(from, DateTimeKind.Utc);
        if ((to - from).TotalDays > ReconcileWarnDays)
        {
            LogReconcileWindowWide(_logger, entityCode, from, to);
        }

        return from;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: шаблон {Template} — вікно повної звірки з {FromUtc} до {ToUtc} довше за рік: документ мапінгу має екземпляр таблиці у давньому відкритому періоді; закрийте період, якщо він більше не звітний, — інакше кожен прогін перечитує його події.")]
    private static partial void LogReconcileWindowWide(ILogger logger, string template, DateTime fromUtc, DateTime toUtc);

    /// <summary>Ключ прогресу «подій без значення атрибута ключа пропущено» (AC-8).</summary>
    public const string KeyMissingProgressKey = "jobs.sourceRowsKeyMissing";

    /// <summary>Ключ тексту події покриття «одне значення ключа в кількох подіях AF» (огляд #1104, MED-1).</summary>
    public const string KeyDuplicateCoverageKey = "coverageEvents.sourceRowKeyDuplicate";

    /// <summary>
    /// Подія покриття «дубль ключа»: ключ, атрибут і ID AF усіх подій, що його ділять; рядок відмови — у журналі
    /// сервера. Дедуп — у межах години, як у <see cref="SourceViewMissingEvent"/>.
    /// </summary>
    private async Task RecordKeyDuplicateAsync(SourceEntity entity, SourceKeyDuplicate duplicate, CancellationToken ct)
    {
        var attribute = entity.KeyAttribute ?? "ID";
        LogKeyDuplicate(_logger, entity.Code, SourceRowKeys.RejectionOf(duplicate, attribute));

        var now = clock.UtcNow;
        var slot = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc);
        await new CollectionStore(db, clock)
            .RecordCoverageEventAsync(
                entity.Id,
                sourcePath: duplicate.Key,
                slot,
                slot,
                CollectionCoverage.SourceDataRefused,
                "sourceRowKeyDuplicate",
                new JobProgressMessageEnvelope(
                    KeyDuplicateCoverageKey,
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["key"] = duplicate.Key,
                        ["attribute"] = attribute,
                        ["ids"] = string.Join(", ", duplicate.SourceIds),
                    }),
                ct)
            .ConfigureAwait(false);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: шаблон {Template} — одне значення ключа в кількох подіях AF, усі відкинуто, зниклі не визначаються: {Rejection}")]
    private static partial void LogKeyDuplicate(ILogger logger, string template, string rejection);

    /// <summary>
    /// Запит подій сутності: вид (PI-FLOW-C2 — вʼюха чи запит за шаблоном) і атрибут ключа серед атрибутів (AC-8).
    /// </summary>
    internal static SourceEventQuery QueryOf(
        SourceEntity entity, int dataSourceId, DateTime from, DateTime to, List<SourceEventAttributeRef> attributes,
        SourceRoleRead? roles = null)
    {
        if (roles is not null)
        {
            // ✎ integ-pi-source-wizard lane 3: атрибути — з ролей (обрані колонки) І з полів/звуження мапінгів (огляд #1144
            // MED-1: без них наявні SourceEventMap тихо отримували «невідомо»); адаптер читає обидва набори.
            return new SourceEventQuery(dataSourceId, entity.Id, entity.NameInSource(), from, to, attributes, EntityKind: entity.Kind, Roles: roles);
        }

        if (entity.KeyAttribute is { } key
            && attributes.Count > 0
            && !attributes.Any(a => string.Equals(a.Name, key, StringComparison.OrdinalIgnoreCase)))
        {
            attributes = [.. attributes, new SourceEventAttributeRef(key, SourceEventAttributeScope.Event)];
        }

        return new SourceEventQuery(dataSourceId, entity.Id, entity.NameInSource(), from, to, attributes, EntityKind: entity.Kind);
    }

    /// <summary>
    /// ✎ integ-pi-source-wizard lane 3: атрибут ключа для повторного ключування подій — вʼюха й запит за ролями вже дали
    /// ID = значення колонки Key (<c>null</c>); шаблон за ролями й наявні сутності — <see cref="SourceEntity.KeyAttribute"/>.
    /// </summary>
    internal static string? KeyAttributeOf(SourceEntity entity, SourceRoleRead? roles)
        => roles?.Method is SourceReadMethod.View or SourceReadMethod.Sql ? null : entity.KeyAttribute;

    /// <summary>Запас на розбіжність годинників PI і ECR: межа дельти — момент повного читання мінус запас.</summary>
    internal static readonly TimeSpan FullReadClockMargin = TimeSpan.FromHours(1);

    /// <summary>
    /// ✎ integ-pi-source-wizard lane 3 (огляд #1144 MED-2): нова межа дельти — момент початку УСПІШНОГО ПОВНОГО читання
    /// мінус <see cref="FullReadClockMargin"/>: усе, змінене раніше, це читання бачило. Лише коли читання не дельта, повне
    /// за стелею й гортанням, без відмови і з визначеними зниклими (<paramref name="read"/> — власний результат із
    /// позначками братніх шаблонів і ключів); <c>null</c> — не рухати (наступний плановий прогін теж читає повністю).
    /// </summary>
    internal static DateTime? NextWatermark(SourceRoleRead? roles, SourceEventResult read, bool pagingTruncated, DateTime readStartedUtc)
        => roles?.ColumnOf(SourceColumnRole.ChangedAt) is not null
           && !roles.IsDelta
           && !read.Truncated && !pagingTruncated && read.ErrorCode is null
            ? readStartedUtc - FullReadClockMargin
            : null;

    /// <summary>Просуває межу дельти в розкладі сутності (<see cref="NextWatermark"/>); розкладу немає — нічого.</summary>
    private async Task AdvanceWatermarkAsync(
        int sourceEntityId, SourceRoleRead? roles, SourceEventResult read, EventsTruncation? truncated, DateTime readStartedUtc,
        CancellationToken ct)
    {
        if (NextWatermark(roles, read, truncated is not null, readStartedUtc) is not { } mark)
        {
            return;
        }

        var schedule = await db.CollectionSchedules
            .FirstOrDefaultAsync(s => s.SourceEntityId == sourceEntityId, ct)
            .ConfigureAwait(false);
        if (schedule is null)
        {
            return;
        }

        schedule.AdvanceWatermark(mark);
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Атрибути для запиту: усі поля мапінгів і атрибути звуження, без зарезервованих.</summary>
    private static List<SourceEventAttributeRef> AttributesOf(IReadOnlyList<SourceEventMap> maps)
        => [.. maps
            .SelectMany(m => m.Fields
                .Where(f => !f.SourceAttribute.StartsWith('$'))
                .Select(f => new SourceEventAttributeRef(f.SourceAttribute, f.AttributeScope))
                .Concat(m.FilterAttribute is { } name && m.FilterScope is { } scope
                    ? [new SourceEventAttributeRef(name, scope)]
                    : []))
            .DistinctBy(a => (a.Name.ToUpperInvariant(), a.Scope))];

    private async Task<SiblingContext> ReadSiblingsAsync(
        IExternalDataSource adapter,
        int dataSourceId,
        SourceEntity entity,
        IReadOnlyList<SourceEventMap> maps,
        DateTime from,
        DateTime to,
        SourceEventResult read,
        CancellationToken ct)
    {
        var pairs = maps.Select(m => (m.DocumentId, m.TableDefId)).ToHashSet();
        var documentIds = pairs.Select(p => p.DocumentId).Distinct().ToList();

        var candidates = (await db.SourceEventMaps
                .AsNoTracking()
                .Include(m => m.Fields)
                .Where(m => m.IsActive && m.SourceEntityId != entity.Id && documentIds.Contains(m.DocumentId))
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Where(m => pairs.Contains((m.DocumentId, m.TableDefId)))
            .GroupBy(m => m.SourceEntityId)
            .ToList();
        if (candidates.Count == 0)
        {
            return SiblingContext.Empty;
        }

        var ids = candidates.Select(g => g.Key).ToList();
        var entities = await db.SourceEntities
            .AsNoTracking()
            .Where(e => ids.Contains(e.Id) && e.IsActive && e.DataSourceId == entity.DataSourceId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Q-1: копії `…_Day` не синхронізуються — і братніми не рахуються: інакше подія, що є і в корені, і в копії,
        // передавалась би копії (`HandedOff`), а та рядка не веде.
        entities.RemoveAll(e => SourceEventTemplateOrder.IsDayCopy(e.Code));
        if (entities.Count == 0)
        {
            return SiblingContext.Empty;
        }

        var ownById = read.Events
            .Where(e => string.IsNullOrWhiteSpace(e.ParentId))
            .GroupBy(e => e.EventId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var otherIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var templates = new List<SiblingTemplate>(entities.Count);
        var incomplete = false;

        foreach (var sibling in entities.OrderBy(e => SourceEventTemplateOrder.Rank(e.Code)).ThenBy(e => e.Code, StringComparer.OrdinalIgnoreCase))
        {
            SourceEventResult result;
            List<SourceEventMap> siblingMaps = [.. candidates.First(g => g.Key == sibling.Id)];
            try
            {
                (result, _) = await ReadEventWindowAsync(
                        adapter,
                        QueryOf(sibling, dataSourceId, from, to, AttributesOf(siblingMaps)),
                        ct)
                    .ConfigureAwait(false);
                (result, var siblingKeyMissing, _) = SourceRowKeys.RekeyEvents(result, sibling.KeyAttribute);
                incomplete |= siblingKeyMissing > 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                LogSiblingReadFailed(_logger, sibling.Code, entity.Code, ex);
                incomplete = true;
                continue;
            }

            incomplete |= result.Truncated || result.ErrorCode is not null;

            var first = SourceEventTemplateOrder.Outranks(sibling.Code, entity.Code);
            var events = new Dictionary<string, SourceEvent>(StringComparer.OrdinalIgnoreCase);
            var differs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ev in result.Events.Where(e => string.IsNullOrWhiteSpace(e.ParentId)))
            {
                otherIds.Add(ev.EventId);
                events.TryAdd(ev.EventId, ev);
                if (!first && ownById.TryGetValue(ev.EventId, out var mine) && SourceEventTemplateOrder.AttributesDiffer(mine, ev))
                {
                    differs.Add(ev.EventId);
                }
            }

            templates.Add(new SiblingTemplate(sibling.Code, siblingMaps, events, first, differs));
        }

        return new SiblingContext(otherIds, templates, incomplete);
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: братній шаблон {Sibling} (сутність {Entity}) не прочитано — видалення подій цього прогону пропущено.")]
    private static partial void LogSiblingReadFailed(ILogger logger, string sibling, string entity, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: подія {EventId} є в шаблонах {Template} і {Other} з різними значеннями атрибутів; береться перший за порядком шаблонів.")]
    private static partial void LogTemplateOverlap(ILogger logger, string eventId, string template, string other);

    /// <summary>
    /// Типова стеля сторінок подій за одне читання шаблону (L3-07); з D-464 налаштовується
    /// (<see cref="SourceEventSyncOptions.MaxEventPagesKey"/>).
    /// </summary>
    public const int MaxEventPages = SourceEventSyncOptions.DefaultMaxEventPages;

    /// <summary>Читання подій обрізане й після сторінкування: скільки прочитано і де зупинились.</summary>
    private sealed record EventsTruncation(int Count, int Pages, DateTime LastStartUtc);

    /// <summary>
    /// D-464: читає вікно — одним читанням або помісячно (<see cref="SourceEventSyncOptions.EventQueryChunk"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ Помісячно: подія, що перетинає межу місяця, і незакрита подія (запит — за перетином вікна) приходять у
    /// кількох шматках — злиття за <c>EventId</c>, лишається ПІЗНІШЕ прочитане (свіжіший стан), порядок — першої
    /// появи. Одна ознака <c>Truncated</c> на весь прогін: обрізаний будь-який шматок — обрізане все, і так само
    /// перша відмова (<c>ErrorCode</c>) — тоді планувальник не ставить ні <c>Missing</c>, ні <c>Gone</c>: зникнення
    /// доводить лише повне прочитання ВСІХ шматків. Виняток адаптера в будь-якому шматку валить прогін, як і раніше.
    /// </remarks>
    private async Task<(SourceEventResult Result, EventsTruncation? Truncation)> ReadEventWindowAsync(
        IExternalDataSource adapter, SourceEventQuery query, CancellationToken ct)
    {
        var events = new List<SourceEvent>();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var truncated = false;
        string? error = null;
        EventsTruncation? truncation = null;

        foreach (var (chunkFrom, chunkTo) in Chunks(query.FromUtc, query.ToUtc, _options.EventQueryChunk))
        {
            var (page, pages) = await ReadEventPagesAsync(adapter, query with { FromUtc = chunkFrom, ToUtc = chunkTo }, ct)
                .ConfigureAwait(false);

            foreach (var ev in page.Events)
            {
                if (index.TryGetValue(ev.EventId, out var at))
                {
                    events[at] = ev;
                }
                else
                {
                    index[ev.EventId] = events.Count;
                    events.Add(ev);
                }
            }

            truncated |= page.Truncated;
            error ??= page.ErrorCode;
            if (truncation is null && page.Truncated && page.ErrorCode is null && page.Events.Count > 0)
            {
                truncation = new EventsTruncation(page.Events.Count, pages, page.Events.Max(e => e.StartUtc));
            }
        }

        return (new SourceEventResult(events, truncated, error), truncation);
    }

    /// <summary>Шматки вікна: усе вікно або календарні місяці UTC (перший і останній — обрізані межами вікна).</summary>
    /// <param name="fromUtc">Початок вікна, включно.</param>
    /// <param name="toUtc">Кінець вікна, виключно.</param>
    /// <param name="mode">Нарізка.</param>
    internal static IEnumerable<(DateTime From, DateTime To)> Chunks(DateTime fromUtc, DateTime toUtc, SourceEventQueryChunk mode)
    {
        if (mode != SourceEventQueryChunk.Month || toUtc <= fromUtc)
        {
            yield return (fromUtc, toUtc);
            yield break;
        }

        var cursor = fromUtc;
        while (cursor < toUtc)
        {
            var monthStart = new DateTime(cursor.Year, cursor.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var next = monthStart.AddMonths(1);
            var end = next < toUtc ? next : toUtc;
            yield return (DateTime.SpecifyKind(cursor, DateTimeKind.Utc), DateTime.SpecifyKind(end, DateTimeKind.Utc));
            cursor = end;
        }
    }

    /// <summary>
    /// Читає події вікна сторінками: наступна — від найпізнішого прочитаного початку (включно), дублікати —
    /// за <c>EventId</c>; до <see cref="MaxEventPages"/> сторінок.
    /// </summary>
    /// <remarks>
    /// ⛔ L3-07: одне читання зі стелею <see cref="SourceEventQuery.DefaultMaxEvents"/> від найранішого відкритого
    /// періоду (повна звірка) щоразу віддавало ті самі найраніші події — найсвіжіші не синхронізувалися ніколи,
    /// доки старий період не закриють. Запит упорядкований за початком (контракт адаптерів). Сторінка, що не
    /// зрушила курсор (усі події з одним початком), зупиняє читання як обрізане. Обрізана сторінка з НЕупорядкованими
    /// початками (запит подій перевизначено) теж зупиняє читання як обрізане: курсор там нічого не гарантує.
    /// </remarks>
    private async Task<(SourceEventResult Result, int Pages)> ReadEventPagesAsync(
        IExternalDataSource adapter, SourceEventQuery query, CancellationToken ct)
    {
        var events = new List<SourceEvent>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursor = query.FromUtc;
        var pages = 0;

        while (true)
        {
            var page = await adapter.ReadEventsAsync(query with { FromUtc = cursor }, ct).ConfigureAwait(false);
            pages++;

            // ⛔ L3-07: порядок сторінки перевіряємо за кореневими подіями (дочірні — вкладення, їх початок
            // порядку не задає). Запит подій можна перевизначити (`PiSqlClient:{код}:EventQuery`), тож контракт
            // «ORDER BY StartTime» ніде інде не гарантований.
            var roots = page.Events.Where(e => string.IsNullOrWhiteSpace(e.ParentId)).ToList();
            var ordered = roots.Zip(roots.Skip(1)).All(p => p.First.StartUtc <= p.Second.StartUtc);
            events.AddRange(page.Events.Where(e => seen.Add(e.EventId)));

            if (!ordered && page.Truncated)
            {
                // ⛔ L3-07: курсор Max(StartUtc) правдивий лише для ORDER BY StartTime; інакше пропущені події
                // стали б «Gone» (остання сторінка не обрізана) і рядки видалилися б жорстко. Обрізане → без
                // Missing/видалення, а непрочитані події лишаються наступному прогону.
                return (new SourceEventResult(events, true, null), pages);
            }

            if (!page.Truncated || page.ErrorCode is not null || page.Events.Count == 0)
            {
                return (new SourceEventResult(events, page.Truncated, page.ErrorCode), pages);
            }

            var next = page.Events.Max(e => e.StartUtc);
            if (next <= cursor || pages >= _options.MaxEventPages)
            {
                return (new SourceEventResult(events, true, null), pages);
            }

            cursor = next;
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: шаблон {Template} — подій у вікні більше, ніж дочитано ({Count} за {Pages} сторінок, стеля {MaxPages} сторінок); пізніші цим прогоном не синхронізовано, видалення пропущено. Підніміть Collection:MaxEventPages або увімкніть PiSqlClient:EventQueryChunk = Month.")]
    private static partial void LogEventsTruncated(ILogger logger, string template, int count, int pages, int maxPages);

    private async Task SyncMapAsync(
        SourceEventMap map,
        SourceEventResult read,
        SiblingContext sibling,
        TableLeaders leaders,
        HashSet<string> dayCopyOnlyIds,
        DateTime from,
        DateTime to,
        DateTime now,
        Totals totals,
        EventsTruncation? truncation,
        CancellationToken ct)
    {
        var document = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == map.DocumentId)
            .Select(d => new { d.ProjectId, d.BusinessKey })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var projectId = document?.ProjectId;
        if (document is null || projectId is null)
        {
            // Документа мапінгу немає: писати нікуди, а події лишаються нечитаними цим мапінгом.
            return;
        }

        // ⛔ Б1: проєкт під маркером «міграція в процесі» (діапазони комірок частково перенесені) — не пишемо: вставки пішли
        // б повз стару/нову версію, а видалення рядків подій — повз структуру. Події лишаються нечитаними цим мапінгом і
        // підуть наступним прогоном, коли перенос завершиться (так само, як для відсутнього документа).
        if (await db.Projects.AsNoTracking()
                .AnyAsync(p => p.Id == projectId && p.ExternalSettingsJson != null && p.ExternalSettingsJson.Contains("\"migratingTo\""), ct)
                .ConfigureAwait(false))
        {
            return;
        }

        var timeZoneId = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => p.TimeZoneId)
            .FirstAsync(ct)
            .ConfigureAwait(false);
        var tz = SiteTimeZone.Create(timeZoneId).ToTimeZoneInfo();

        var open = db.OpenForDocument(clock.UtcNow).Where(x => x.DocumentId == map.DocumentId);
        var periods = (await db.Periods
                .AsNoTracking()
                .Where(p => p.ProjectId == projectId)
                .Select(p => new { p.PeriodKeyValue, p.State, p.PeriodStart, p.PeriodEnd, ForDocument = open.Any(x => x.PeriodKeyValue == p.PeriodKeyValue) })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .Select(p => new SourceEventPeriod(
                p.PeriodKeyValue, Domain.Services.DocumentPeriodReopenRule.Apply(p.State, p.ForDocument),
                Domain.Entities.Documents.Period.UtcBounds(p.PeriodStart, p.PeriodEnd, tz)))
            .ToList();

        // RS (Q5): лише оригінал аркуша — інакше ToDictionary за періодом падав би на копії.
        // ⛔ B2 (знахідка 16): після переносу «з місяця X» мапінг вказує на таблицю НОВОЇ версії, а екземпляр періоду < X
        // — на таблиці старої. Той самий запит бере й такий екземпляр (та сама таблиця іншої версії, версія мапінгу в
        // шкалі проєкту починається пізніше за період); колонки його версії дає MappingTargetResolver при записі.
        var mapTable = map.TableDefId;
        var documentProject = projectId.Value;
        var correspondences = MappingTargetResolver.Correspondences(db);
        var instanceRows = await (
                from t in db.TableInstances.AsNoTracking().OriginalOnly()
                where t.DocumentId == map.DocumentId
                      && (t.TableDefId == mapTable
                          || correspondences.Any(k => k.MapTableDefId == mapTable
                                                      && k.TableDefId == t.TableDefId
                                                      && db.ProjectTemplateVersions.Any(v => v.ProjectId == documentProject
                                                                                             && v.TemplateVersionId == k.MapVersionId
                                                                                             && v.FromPeriodKey > t.PeriodKeyValue)))
                join td in db.TableDefs.AsNoTracking() on t.TableDefId equals td.Id
                select new { t.PeriodKeyValue, t.Id, t.TableDefId, td.SheetDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var byPeriod = instanceRows
            .GroupBy(t => t.PeriodKeyValue)
            .ToDictionary(g => g.Key, g => g.OrderBy(t => t.TableDefId == mapTable ? 0 : 1).ThenBy(t => t.Id).First());
        var instances = byPeriod.ToDictionary(p => p.Key, p => p.Value.Id);

        // Екземпляри СТАРОЇ версії (періоди «до X»): таблиця й аркуш їхньої версії.
        var foreign = byPeriod.Values
            .Where(t => t.TableDefId != mapTable)
            .ToDictionary(t => t.Id, t => (t.TableDefId, t.SheetDefId, Period: t.PeriodKeyValue));
        var foreignSheets = foreign.Values.ToDictionary(f => f.Period, f => f.SheetDefId);

        // ⛔ D-464: стан аркуша таблиці мапінгу за ВСІ періоди — одним запитом. Поданий/затверджений аркуш —
        // без запису й без видалення (планувальник: SheetLocked), а в журнал — ОДНА подія на період за прогін.
        // B2: період «до X» — стан аркуша СТАРОЇ версії (стани погодження перенос «з місяця» не переписує).
        var table = await db.TableDefs
            .AsNoTracking()
            .Where(t => t.Id == map.TableDefId)
            .Select(t => new { t.SheetDefId, t.Code })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var sheetDefId = table?.SheetDefId;
        var lockedSheets = sheetDefId is { } sheet
            ? await LockedSheetsAsync(map.DocumentId, sheet, foreignSheets, ct).ConfigureAwait(false)
            : [];
        var report = new MapReport();

        // F106: from here to the end of the method no other run reads or writes the links and rows of this table.
        await using var held = await HoldRowsAsync(map, now, ct).ConfigureAwait(false);
        if (held is null)
        {
            LeaveToRepeat(map, periods, instances);
            return;
        }

        // Зв'язки — відстежувані: змінюємо їх на місці у другому етапі.
        var links = await db.SourceEventLinks
            .Where(l => l.SourceEventMapId == map.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var linkByEventId = links.ToDictionary(l => l.SourceEventId, StringComparer.OrdinalIgnoreCase);
        held.Newer.UnionWith(links.Where(l => l.LastSyncAt > now).Select(l => l.SourceEventId));
        List<SourceEvent> led = [.. read.Events.Where(e => !held.Newer.Contains(e.EventId))];
        var elsewhere = await TakeOverRowsAsync(map, led, sibling.OtherIds, instances, links, linkByEventId, ct).ConfigureAwait(false);

        var plan = WithoutNewer(SourceEventSyncPlanner.Plan(new SourceEventSyncInput(
            from,
            to,
            read.Events,
            read.Truncated,
            read.ErrorCode,
            [.. links.Where(l => !dayCopyOnlyIds.Contains(l.SourceEventId)).Select(State)],
            start =>
            {
                var period = SourceEventPeriods.Locate(start, periods);
                return period is null
                    ? null
                    : new SourceEventPeriodTarget(
                        period.PeriodKey,
                        period.State,
                        instances.TryGetValue(period.PeriodKey, out var instanceId) ? instanceId : null,
                        lockedSheets.TryGetValue(period.PeriodKey, out var status) && SourceMonthRule.Keeps(status),
                        lockedSheets.ContainsKey(period.PeriodKey));
            },
            map.FilterAttribute,
            map.FilterScope,
            map.FilterValue,
            sibling.OtherIds)), held.Newer);

        var fields = await FieldPlansAsync(map, ct).ConfigureAwait(false);

        // ⛔ L3-06: каталог потрібен і полю з ОДНІЄЮ одиницею джерела (без цільової): звірка фактичної одиниці
        // атрибута з оголошеною (SourceEventRowBuilder) при units == null пропускалась мовчки.
        UnitCatalogSnapshot? units = fields.Any(f => f.SourceUnitId is not null)
            ? await new UnitCatalog(db).GetAsync(ct).ConfigureAwait(false)
            : null;

        // ── Етап 1: запис рядків.
        var appliedPeriods = new HashSet<int>();
        var waitingRows = await SettleGoneEventsAsync(map, plan, periods, (from, to), now, dayCopyOnlyIds, linkByEventId, ct).ConfigureAwait(false);
        var writes = await WriteRowsAsync(
                map, [.. plan.Items.Where(i => i.Action == SourceEventAction.Write)], hold: false, fields, foreign, tz, units, appliedPeriods, ct)
            .ConfigureAwait(false);

        // ⛔ L3-03: патчер ділить із задачею scoped-контекст і на гонці за рядок робить
        // ChangeTracker.Clear() — зв'язки відчеплено, і зміни етапу 2 (Written, Missing, Rekey…)
        // SaveChangesAsync мовчки не бачив. Відчеплені — перечитуємо відстежуваними.
        if (links.Any(l => db.Entry(l).State == EntityState.Detached))
        {
            links = await db.SourceEventLinks
                .Where(l => l.SourceEventMapId == map.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            linkByEventId = links.ToDictionary(l => l.SourceEventId, StringComparer.OrdinalIgnoreCase);
        }

        // ── Етап 2: зв'язки.
        var events = new List<CoverageEvent>();

        // L3-07: подій більше, ніж дочитали сторінками, — людині видно в журналі покриття, а не лише
        // мовчазним вимкненням Missing/видалення.
        if (truncation is not null && SourceEventPeriods.Locate(truncation.LastStartUtc, periods) is { } truncatedPeriod)
        {
            // D-464: повідомлення називає стелю і ключ, яким її підняти (раніше — лише «прочитано N»).
            events.Add(new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(truncatedPeriod.PeriodKey),
                CollectionCoverage.SourceDataRefused,
                CoverageDetails.EventsTruncatedCap(
                    truncation.Count,
                    truncation.Pages,
                    truncation.LastStartUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                    _options.MaxEventPages,
                    SourceEventQuery.DefaultMaxEvents)));
        }
        foreach (var item in plan.Items)
        {
            var link = item.Link is { } state ? linkByEventId[state.SourceEventId] : null;
            ApplyItem(map, item, link, writes.GetValueOrDefault(item.RowKey), now, totals, events, links, linkByEventId, report);
        }

        // ── Повна звірка: подія зникла з джерела. Спершу РІШЕННЯ (гарди, ліміт) — лише читання; видалення
        // й журнал — одним ADO-коміттом нижче (атомарно: комірки + рядок + зв'язок + запис складу).
        var decision = await DecideRemovalsAsync(map, plan, periods, lockedSheets, links, linkByEventId, from, to, totals, events, report, ct)
            .ConfigureAwait(false);

        // D-464: зведені події журналу — по одній на період за прогін, а не по одній на подію.
        foreach (var (periodKey, counts) in report.SheetLocked.OrderBy(p => p.Key))
        {
            events.Add(new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(periodKey),
                CollectionCoverage.SkippedPeriodClosed,
                CoverageDetails.EventSheetLocked(counts.Writes, counts.Removals, lockedSheets[periodKey])));
        }

        if (sheetDefId is { } mapSheet)
        {
            await NoteWaitingRowsAsync(map.DocumentId, mapSheet, foreignSheets, report, lockedSheets, ct).ConfigureAwait(false);
        }

        foreach (var (periodKey, count) in report.OpenAtPeriodClose.OrderBy(p => p.Key))
        {
            events.Add(new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(periodKey),
                CollectionCoverage.SkippedPeriodClosed,
                CoverageDetails.EventOpenAtPeriodClose(count)));
        }

        // ⛔ Борг перерахунку (enterprise-2 P2): рядки вже ЗАКОМІЧЕНО патчером у етапі 1, тож збій
        // збереження зв'язків чи журналу покриття не повинен лишити документ без перерахунку — наступний
        // прогін бачить рядок без змін і нічого не запише, тобто перерахунок уже ніхто б не поставив.
        // ⛔ Збій постановки не маскує початковий виняток: є початковий — постановка лише логується й
        // летить початковий; початкового немає — збій постановки летить сам (задача має впасти видимо).
        Exception? initial = null;
        var requestedInTransaction = new HashSet<int>();
        try
        {
            var removed = await ApplyRemovalsAsync(
                    map, decision, foreignSheets, appliedPeriods, requestedInTransaction, links, linkByEventId, totals, events, ct)
                .ConfigureAwait(false);

            // The event moved to a sibling template (or is in both): the ROW stays, the sibling mapping leads it. The link goes
            // only when that mapping has a link of its own (HandOver).
            var withoutLeader = new List<SourceEventLink>();
            foreach (var handed in plan.HandedOff ?? [])
            {
                var link = linkByEventId[handed.SourceEventId];
                if (HandOver(map, link, elsewhere, events))
                {
                    Drop(link, links, linkByEventId, removed);
                    totals.HandedOff++;
                }
                else if (leaders.NobodyTakes(link.SourceEventId))
                {
                    withoutLeader.Add(link);
                }
            }

            events.AddRange(await RowsWithoutLeaderAsync(map, withoutLeader, leaders, document.BusinessKey, table?.Code, ct).ConfigureAwait(false));

            // Одна подія в кількох шаблонах з різними значеннями: беремо перший за порядком, а розбіжність — у журнал.
            foreach (var (overlapEvent, otherTemplate) in leaders.Overlaps)
            {
                if (SourceEventPeriods.Locate(overlapEvent.StartUtc, periods) is { } overlapPeriod)
                {
                    events.Add(new CoverageEvent(
                        map.SourceEntityId,
                        new PeriodKey(overlapPeriod.PeriodKey),
                        CollectionCoverage.SourceDataRefused,
                        CoverageDetails.EventTemplateOverlap(overlapEvent.EventId, overlapEvent.TemplateName, otherTemplate)));
                }

                LogTemplateOverlap(_logger, overlapEvent.EventId, overlapEvent.TemplateName, otherTemplate);
            }

            foreach (var lost in plan.Missing)
            {
                if (removed.Contains(lost.SourceEventId))
                {
                    continue;
                }

                linkByEventId[lost.SourceEventId].MarkMissing(now);
                totals.Missing++;
            }

            SeparateSharedKeys(map, links, periods, events);

            // ✎ Аудит 31.10 (G7, D-465): зв'язки, зняті без рядка (`Drop`), і ЇХНІ значення атрибутів — одним комітом.
            // Доти значення знімав пізніший крок (`WriteAttributeValuesAsync`), і збій між ними лишав сирітки
            // `ext.SourceEventAttributeValue` без зв'язку (ключів-FK немає). Команда та сама, що й доти, — лише раніше.
            if (_droppedLinkIds.Count > 0)
            {
                var dropped = _droppedLinkIds.ToList();
                await new UnitOfWork(db, clock).ExecuteInTransactionAsync(
                    async innerCt =>
                    {
                        await SourceEventAttributeValueWriter.DropAsync(db, dropped, innerCt).ConfigureAwait(false);
                        await db.SaveChangesAsync(innerCt).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);
                _droppedLinkIds.Clear();
            }
            else
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            if (events.Count > 0)
            {
                await coverage.RecordManyAsync(events, ct).ConfigureAwait(false);
            }

            // D-465: значення атрибутів за цим прочитанням — лише змінене, одним MERGE на сторінку зв'язків (після
            // збереження: новий зв'язок уже має Id). Зняті без рядка зв'язки забирають свої значення тим самим кроком.
            await WriteAttributeValuesAsync(plan, linkByEventId, now, ct).ConfigureAwait(false);

            // Events of an approved month: which of their values wait for its return. After the attributes are stored: they tell which
            // events have changed since they were written, also when this step fails and the next run has to do it.
            await HoldLockedEventsAsync(map, plan, linkByEventId, waitingRows, fields, foreign, tz, units, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            initial = ex;
            throw;
        }
        finally
        {
            try
            {
                await RequestRecalculationAsync(map.DocumentId, appliedPeriods, requestedInTransaction, ct).ConfigureAwait(false);
                if (initial is null && recalculation is not null)
                {
                    // After a failure some written month may be missing in appliedPeriods: its intent stays for the dispatcher.
                    await patcher.RecalculationQueuedAsync(ct).ConfigureAwait(false);
                    if (outbox is not null && _removalIntents.Count > 0)
                    {
                        await outbox.DoneByCallerAsync(_removalIntents, ct).ConfigureAwait(false);
                        _removalIntents.Clear();
                    }
                }
            }
            catch (Exception ex) when (initial is not null)
            {
                LogRecalculationNotRequested(_logger, map.DocumentId, map.Id, ex);
            }
        }
    }

    /// <summary>Стеля масового видалення за прогін мапінгу: абсолютна (Б3 рев'ю «Аудита»).</summary>
    public const int MaxRemovalsPerRun = 200;

    /// <summary>Мінімум, який дозволено видалити за прогін мапінгу без підтвердження, хоч би яким малим був відсоток.</summary>
    public const int MinRemovalsAllowed = 10;

    /// <summary>Частка зв'язків-з-рядками у вікні, яку дозволено видалити за прогін без підтвердження.</summary>
    public const double MaxRemovalFraction = 0.2;

    /// <summary>
    /// Чи перевищує масове видалення ліміт: більше за <c>max(10, 20 % зв'язків-з-рядками у вікні)</c> АБО більше за
    /// 200 абсолютно, АБО (✎ аудит 31.10, G2) зникли б УСІ зв'язки-з-рядками вікна, хоч би скільки їх було: малий мапінг
    /// (≤ 10 рядків) доти стирався цілком без підтвердження.
    /// </summary>
    /// <param name="candidates">Скільки рядків було б видалено після гардів.</param>
    /// <param name="linkedWithRows">Зв'язків з рядком, чий початок у вікні прогону.</param>
    /// <param name="limit">Дозволена кількість (для повідомлення).</param>
    /// <remarks>
    /// ✎ Q-3 (людина 06.11: EF факела — «тисячі» на місяць): абсолютна стеля росте з обсягом —
    /// <c>max(200, 10 % зв'язків-з-рядками)</c>. Плоскі 200 при 5 000 подій вікна блокували б уже 4 % звичайної чистки
    /// (перестворені в AF події, виправлений шаблон), і кожен такий прогін чекав би людину. Масове зникнення (≥ 20 %
    /// вікна, усе вікно, порожня відповідь) блокується, як і доти.
    /// </remarks>
    public static bool ExceedsRemovalLimit(int candidates, int linkedWithRows, out int limit)
    {
        var percent = Math.Max(MinRemovalsAllowed, linkedWithRows * MaxRemovalFraction);
        var absolute = Math.Max(MaxRemovalsPerRun, Math.Floor(linkedWithRows * MaxRemovalAbsoluteFraction));
        limit = (int)Math.Min(absolute, Math.Floor(percent));
        return candidates > percent || candidates > absolute || (candidates > 0 && candidates >= linkedWithRows);
    }

    /// <summary>Частка зв'язків-з-рядками вікна, до якої росте абсолютна стеля понад <see cref="MaxRemovalsPerRun"/> (Q-3).</summary>
    public const double MaxRemovalAbsoluteFraction = 0.1;

    /// <summary>Видалення, яке РІШЕНО виконати: подія зникла, гарди пройдено.</summary>
    private sealed record PendingRemoval(SourceEventLinkState State, SourceEventLink Link, bool SharedRow);

    /// <summary>Рішення «повної звірки» за мапінгом: що видаляти, а що лише розчепити.</summary>
    private sealed record RemovalDecision(
        List<PendingRemoval> Rows, List<SourceEventLink> NoRowLinks, bool Blocked);

    /// <summary>
    /// ⛔ «Повна звірка за період» (рішення людини 2026-10-01: ID EventFrame нестабільні, подію можуть видалити чи
    /// перестворити): подія вікна, якої немає в ПОВНІЙ відповіді, видаляється разом із рядком і зв'язком, а період
    /// ставиться на перерахунок. Гарди — видалення не відбувається, коли: читання обрізане/з відмовою (план дає
    /// порожній <c>Gone</c>); джерело віддало нуль подій; період рядка не Open/Grace (закритий, Scheduled);
    /// аркуш рядка поданий чи затверджений (Б4: видалення йде повз <c>PatchCellsHandler</c>, тож гард тут);
    /// рядок має правку людини (D-118) — тоді зв'язок лишається позначкою Missing і пишеться подія покриття;
    /// кількість кандидатів перевищує ліміт (Б3) — тоді мапінг не видаляє нічого до ручного підтвердження.
    /// D-259: подія, що перестала проходити звуження мапінгу чи стала не кореневою, не повертається планувальником
    /// у <c>roots</c>, тож теж потрапляє в <c>Gone</c> і видаляється тут.
    /// </summary>
    /// <remarks>Лише читання (і рішення в пам'яті): жодного запису в БД — його робить <see cref="ApplyRemovalsAsync"/>.</remarks>
    private async Task<RemovalDecision> DecideRemovalsAsync(
        SourceEventMap map,
        SourceEventSyncPlan plan,
        IReadOnlyList<SourceEventPeriod> periods,
        Dictionary<int, DocumentStatus> lockedSheets,
        List<SourceEventLink> links,
        Dictionary<string, SourceEventLink> linkByEventId,
        DateTime from,
        DateTime to,
        Totals totals,
        List<CoverageEvent> events,
        MapReport report,
        CancellationToken ct)
    {
        var none = new RemovalDecision([], [], false);
        if (plan.Gone is not { Count: > 0 } gone)
        {
            return none;
        }

        if (plan.SourceEmpty)
        {
            // Нуль подій при N > 0 прив'язаних — ознака збою читання, а не «усе видалили».
            var withRows = gone.Where(g => g.HasRow).ToList();
            if (withRows.Count > 0)
            {
                events.Add(new CoverageEvent(
                    map.SourceEntityId,
                    new PeriodKey(withRows[0].PeriodKey!.Value),
                    CollectionCoverage.SourceDataRefused,
                    CoverageDetails.EventRemovalSourceEmpty(withRows.Count)));
                totals.RemovalSkipped += withRows.Count;
            }

            return none;
        }

        var manualByGroup = new Dictionary<(long Instance, int Period), HashSet<string>>();
        var rows = new List<PendingRemoval>();
        var noRow = new List<SourceEventLink>();

        foreach (var state in gone)
        {
            var link = linkByEventId[state.SourceEventId];
            if (!state.HasRow)
            {
                noRow.Add(link);
                continue;
            }

            var periodKey = state.PeriodKey!.Value;
            var instance = state.TableInstanceId!.Value;
            var period = periods.FirstOrDefault(p => p.PeriodKey == periodKey);
            if (period is null || period.State is not (PeriodState.Open or PeriodState.Grace))
            {
                events.Add(new CoverageEvent(
                    map.SourceEntityId,
                    new PeriodKey(periodKey),
                    CollectionCoverage.SkippedPeriodClosed,
                    CoverageDetails.PeriodNotOpen(period?.State)));
                totals.RemovalSkipped++;
                continue;
            }

            // ⛔ Б4: поданий/затверджений аркуш не змінюється — а видалення йде повз PatchCellsHandler (прямий
            // ADO), тож гард, який там стоїть для правок, тут треба повторити. D-464: стан аркуша — зі знімка
            // прогону (одним запитом), а в журнал — одна зведена подія на період (MapReport), не по одній на подію;
            // транзакція видалення все одно перевіряє аркуш повторно (L3-04).
            if (lockedSheets.ContainsKey(periodKey))
            {
                report.LockedRemoval(periodKey);
                totals.RemovalSkipped++;
                continue;
            }

            if (!manualByGroup.TryGetValue((instance, periodKey), out var manual))
            {
                manual = await ManualRowKeysAsync(map.DocumentId, instance, periodKey, ct).ConfigureAwait(false);
                manualByGroup[(instance, periodKey)] = manual;
            }

            if (manual.Contains(state.RowKey!) || link.KeptManualJson is not null)
            {
                events.Add(new CoverageEvent(
                    map.SourceEntityId,
                    new PeriodKey(periodKey),
                    CollectionCoverage.ConflictKeptManual,
                    CoverageDetails.EventRemovalKeptManual(state.SourceEventId, state.RowKey!)));
                totals.RemovalSkipped++;
                continue;
            }

            // Рядок веде й зв'язок братнього мапінгу: знімаємо лише свій зв'язок, рядок видалить останній.
            var sharedRow = await db.SourceEventLinks
                .AsNoTracking()
                .AnyAsync(
                    l => l.SourceEventMapId != map.Id && l.TableInstanceId == instance && l.PeriodKey == periodKey
                         && l.RowKey == state.RowKey,
                    ct)
                .ConfigureAwait(false);
            rows.Add(new PendingRemoval(state, link, sharedRow));
        }

        // ⛔ Б3: масове видалення — ознака збою джерела чи зміни шаблону, а не «усе щойно видалили». Кандидати —
        // рядки, які ПІСЛЯ гардів справді були б видалені; база — зв'язки-з-рядками вікна. Перший синк (зв'язків ще
        // немає) Gone не має, тож ліміт його не зачіпає.
        var linkedWithRows = links.Count(l => l.HasRow && l.StartUtc >= from && l.StartUtc < to);
        var exceeds = ExceedsRemovalLimit(rows.Count, linkedWithRows, out var limit);

        // ⛔ F373: a confirmation is for the rows a person has seen in this mapping. A run that comes again, after a failure or a restart, may find
        // others missing, and as many of them: then the ordinary limits hold, and it asks again and says why.
        var shown = new SourceEventRemovalConfirmation(
            map.Id, rows.Count, SourceEventSyncOutcome.RowsOf(rows.Select(r => (r.Link.Id, r.State.PeriodKey!.Value, r.State.RowKey!))));
        var confirmed = _confirmedRemovals?.GetValueOrDefault(map.Id);
        var confirmedHere = confirmed == shown;
        if (exceeds && !confirmedHere)
        {
            events.Add(new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(rows[0].State.PeriodKey!.Value),
                CollectionCoverage.SourceDataRefused,
                CoverageDetails.EventRemovalLimit(rows.Count, limit, linkedWithRows)));
            totals.RemovalSkipped += rows.Count;
            totals.RemovalBlocked++;
            totals.BlockedCandidates += rows.Count;
            totals.BlockedLimit += limit;
            totals.BlockedLinked += linkedWithRows;
            totals.BlockedMaps.Add(shown);
            _ = (_confirmedRemovals, confirmed) switch
            {
                (null, _) => 0,
                (_, { Rows: null }) or ({ Count: 0 }, _) => totals.RemovalWithoutRows++,
                (_, null) => totals.RemovalNotConfirmed++,
                _ => totals.RemovalChanged++,
            };
            LogRemovalLimit(_logger, map.Id, rows.Count, linkedWithRows, MaxRemovalsPerRun);
            return new RemovalDecision([], [], true);
        }

        if (exceeds)
        {
            LogRemovalConfirmed(_logger, map.Id, rows.Count, linkedWithRows);
        }

        return new RemovalDecision(rows, noRow, false);
    }

    /// <summary>
    /// Виконує рішення: зв'язки без рядка знімаються через EF (зберігаються разом з рештою), а рядки видаляються
    /// ОДНІЄЮ ADO-транзакцією на мапінг — запис складу в <c>aud.StructureChange</c>, комірки, рядок і зв'язок.
    /// </summary>
    /// <remarks>
    /// ⛔ Б1/Б2: журнал пишеться ДО видалення і в тій самій транзакції (журнал, що може розійтися з видаленим, не
    /// доказ); відкат скасовує все разом. ⛔ F2-04: транзакція — контексту задачі (<c>UnitOfWork.ExecuteInTransactionAsync</c>:
    /// стратегія повторів + відновлення трекера), тож черга в базі ставить автоперерахунок у ТУ САМУ транзакцію.
    /// Видалений зв'язок відчіплюється від трекера, щоб <c>SaveChanges</c> його не видаляв удруге.
    /// </remarks>
    private async Task<HashSet<string>> ApplyRemovalsAsync(
        SourceEventMap map,
        RemovalDecision decision,
        Dictionary<int, int> foreignSheets,
        HashSet<int> appliedPeriods,
        HashSet<int> requestedInTransaction,
        List<SourceEventLink> links,
        Dictionary<string, SourceEventLink> linkByEventId,
        Totals totals,
        List<CoverageEvent> events,
        CancellationToken ct)
    {
        var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var link in decision.NoRowLinks)
        {
            Drop(link, links, linkByEventId, removed);
            totals.Removed++;
        }

        // ⚠ R7-Y2-02: за зростанням періоду — ключ `sheet-edit` береться в тому самому порядку, що в інших
        // багатоаркушевих писарів (`sheet-edit[↑]`); чекає лише перший, решта — без черги (нижче).
        var physical = decision.Rows.Where(r => !r.SharedRow).OrderBy(r => r.State.PeriodKey!.Value).ToList();
        foreach (var shared in decision.Rows.Where(r => r.SharedRow))
        {
            Drop(shared.Link, links, linkByEventId, removed);
            appliedPeriods.Add(shared.State.PeriodKey!.Value);
            totals.Removed++;
        }

        if (physical.Count == 0)
        {
            return removed;
        }

        // ⛔ F2-04 (аудит R11): видалення рядків і постановка перерахунку — ОДНІЄЮ транзакцією (черга в базі).
        // Доти видалення комітилось власним ADO-підключенням, а перерахунок ставився окремо ПІСЛЯ (у `finally`
        // прогону): kill чи збій між ними лишав документ із видаленими рядками й без задачі, а наступний
        // прогін уже не бачить ні подій, ні рядків — перерахунок ніхто б не поставив.
        //
        // ⚠ Транзакція — контексту задачі (`UnitOfWork.ExecuteInTransactionAsync`: стратегія повторів плюс
        // відновлення трекера перед повтором, L6-15/N1-03), а не окреме підключення: черга в базі ставить
        // задачу сирим SQL саме в поточну транзакцію контексту. Раніше окреме підключення було потрібне, бо
        // замикання повторилося б над зміненим трекером; тепер `ChangeTrackerCheckpoint` це закриває.
        // Лічильники й події збираються локально й переносяться ПІСЛЯ коміту — повтор замикання їх не подвоює.
        var deleted = new List<PendingRemoval>();
        var skipped = 0;
        var refused = new List<CoverageEvent>();
        var requested = new HashSet<int>();
        IReadOnlyList<RecalcIntentTicket> held = [];
        HashSet<(long DocumentId, int PeriodKey, int ColumnDefId)> takenColumns = [];

        await new UnitOfWork(db, clock).ExecuteInTransactionAsync(
            async innerCt =>
            {
                deleted.Clear();
                skipped = 0;
                refused.Clear();
                requested.Clear();
                held = [];
                takenColumns = [];

                var connection = (Microsoft.Data.SqlClient.SqlConnection)db.Database.GetDbConnection();
                var tx = (Microsoft.Data.SqlClient.SqlTransaction)db.Database.CurrentTransaction!.GetDbTransaction();

                // ⛔ L6-02 (писар): структуру документа пишуть під `doc-structure` (спільно — писарі, виключно — перенос
                // версії). Видалення рядків подій брало лише `sheet-edit`: у вікні переносу воно видаляло за екземплярами
                // старої версії. Порядок блокувань: `doc-structure` → (`doc-header`) → `sheet-edit`, структура — ПЕРШОЮ
                // дією транзакції. Не взято за таймаут — видалення лишається наступному прогону.
                if (!await TryAppLockAsync(connection, tx, SheetEditGate.StructureResourceOf(map.DocumentId), wait: true, innerCt).ConfigureAwait(false))
                {
                    skipped += physical.Count;
                    return;
                }

                // ⛔ L6-02: аркуш таблиці читається ПІСЛЯ блокування структури, у цій транзакції (RCSI бере знімок на
                // початку оператора, тож бачить перенос, що зафіксувався, поки чекали). Таблиці немає — структура
                // змінилась: нічого не видаляємо.
                if (await ReadSheetDefIdAsync(connection, tx, map.TableDefId, innerCt).ConfigureAwait(false) is not { } sheetDefId)
                {
                    skipped += physical.Count;
                    return;
                }

                var locked = new Dictionary<int, bool>();
                var emptied = new HashSet<(long DocumentId, int PeriodKey, int ColumnDefId)>();

                foreach (var item in physical)
                {
                    // ⛔ L3-04: рішення (DecideRemovalsAsync) читало стан аркуша й правки людини ПОЗА цією
                    // транзакцією — подання чи правка між рішенням і видаленням інакше губилися б. Як правка в
                    // PatchCellsHandler: спільне блокування аркуша, далі гарди повторно — у тій самій транзакції.
                    // ⛔ R7-Y2-02 (X6-02): чекати дозволено лише ПЕРШИЙ аркуш-період, поки транзакція ще не тримає
                    // жодного `sheet-edit`. Наступні періоди — без черги (`@LockTimeout = 0`): черга `sp_getapplock`
                    // FIFO, і видалення, що чекало період N (його саме подають), тримаючи S на періодах 1…N-1 та
                    // `doc.Period`/`doc.TableRow` під HOLDLOCK, ставило за собою подання тих періодів, автозбереження
                    // їхніх редакторів і `PeriodStateJob`. Не взято — видалення цього періоду лишається наступному прогону.
                    var periodKey = item.State.PeriodKey!.Value;

                    // B2: період «до X» — аркуш СТАРОЇ версії (його замок і його стан погодження).
                    var periodSheet = foreignSheets.TryGetValue(periodKey, out var oldSheet) ? oldSheet : sheetDefId;
                    if (!locked.TryGetValue(periodKey, out var taken))
                    {
                        taken = await TryAppLockAsync(
                                connection,
                                tx,
                                SheetEditGate.ResourceOf(map.DocumentId, periodSheet, periodKey),
                                wait: locked.Count == 0,
                                innerCt)
                            .ConfigureAwait(false);
                        locked[periodKey] = taken;
                    }

                    if (!taken)
                    {
                        skipped++;
                        continue;
                    }

                    if (await RecheckRemovalAsync(connection, tx, map, periodSheet, item, monthRouter?.AllVersions == true, clock.UtcNow, innerCt).ConfigureAwait(false) is { } refusal)
                    {
                        refused.Add(refusal);
                        skipped++;
                        continue;
                    }

                    var columns = await JournalAndDeleteAsync(connection, tx, map, item, innerCt).ConfigureAwait(false);
                    emptied.UnionWith(columns.Select(column => (map.DocumentId, periodKey, column)));
                    deleted.Add(item);
                }

                takenColumns = emptied;

                // The journal of a removed row is of its month only. Its common columns belonged to the whole year.
                if (readerMonths is not null)
                {
                    await readerMonths.OnInputsWrittenAsync(emptied, innerCt).ConfigureAwait(false);
                }

                // ⛔ F2-04: постановка перерахунку — останнім оператором транзакції, за кожен зачеплений період
                // (черга зливає дублікати, `EnqueueCoalescedAsync`). Черга поза базою (Quartz) тут НЕ ставить —
                // її задача стартувала б до коміту; для неї лишається постановка після коміту (`finally` прогону).
                if (deleted.Count > 0 && recalculation is { EnlistsInCallerTransaction: true })
                {
                    foreach (var periodKey in deleted.Select(d => d.State.PeriodKey!.Value).Distinct().Order())
                    {
                        await RequestMonthAsync(recalculation, map.DocumentId, periodKey, takenColumns, innerCt).ConfigureAwait(false);
                        requested.Add(periodKey);
                    }
                }
                else if (deleted.Count > 0 && recalculation is not null && outbox is not null)
                {
                    // Until then the intent holds submit and approval; when the run ends before, the dispatcher takes it.
                    held = await outbox
                        .HoldForCallerAsync(
                            [
                                .. deleted.Select(d => d.State.PeriodKey!.Value).Distinct().Order()
                                    .Select(p => new CalculationTarget(map.DocumentId, new PeriodKey(p))),
                            ],
                            innerCt)
                        .ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);

        // Після коміту: трекер і лічильники (до коміту збій не лишає хибного «видалено»).
        totals.RemovalSkipped += skipped;
        events.AddRange(refused);
        requestedInTransaction.UnionWith(requested);
        _taken.UnionWith(takenColumns);
        _removalIntents.AddRange(held);

        foreach (var item in deleted)
        {
            db.Entry(item.Link).State = EntityState.Detached;
            links.Remove(item.Link);
            linkByEventId.Remove(item.Link.SourceEventId);
            removed.Add(item.Link.SourceEventId);
            appliedPeriods.Add(item.State.PeriodKey!.Value);
            totals.Removed++;
            LogEventRemoved(_logger, item.State.SourceEventId, map.Id, item.State.RowKey!, item.State.PeriodKey.Value);
        }

        return removed;
    }

    /// <summary>
    /// D-465: значення атрибутів подій мапінгу за цим прочитанням (<see cref="SourceEventAttributeValueWriter"/>):
    /// кожна подія плану, чий зв'язок пережив прогін, — навіть не записана (поданий аркуш, закритий період), бо
    /// перегляд пояснює саме розбіжність «PI каже / у комірці».
    /// </summary>
    private async Task WriteAttributeValuesAsync(
        SourceEventSyncPlan plan, Dictionary<string, SourceEventLink> linkByEventId, DateTime now, CancellationToken ct)
    {
        var readings = new List<SourceEventReading>();
        foreach (var item in plan.Items)
        {
            if (linkByEventId.TryGetValue(item.Event.EventId, out var link) && link.Id > 0)
            {
                readings.Add(new SourceEventReading(link.Id, item.Event));
            }
        }

        var dropped = _droppedLinkIds.ToList();
        _droppedLinkIds.Clear();
        if (readings.Count == 0 && dropped.Count == 0)
        {
            return;
        }

        await SourceEventAttributeValueWriter.WriteAsync(db, readings, dropped, _runId, now, ct).ConfigureAwait(false);
    }

    private void Drop(
        SourceEventLink link,
        List<SourceEventLink> links,
        Dictionary<string, SourceEventLink> linkByEventId,
        HashSet<string> removed)
    {
        if (link.Id > 0)
        {
            _droppedLinkIds.Add(link.Id);
        }

        db.SourceEventLinks.Remove(link);
        links.Remove(link);
        linkByEventId.Remove(link.SourceEventId);
        removed.Add(link.SourceEventId);
    }

    /// <summary>Аркуш таблиці, прочитаний у транзакції видалення; <c>null</c> — таблиці вже немає.</summary>
    private static async Task<int?> ReadSheetDefIdAsync(
        Microsoft.Data.SqlClient.SqlConnection connection,
        Microsoft.Data.SqlClient.SqlTransaction tx,
        int tableDefId,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = "SELECT SheetDefId FROM cfg.TableDef WHERE Id = @table;";
        command.Parameters.Add("@table", System.Data.SqlDbType.Int).Value = tableDefId;
        return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is int sheet ? sheet : null;
    }

    /// <summary>
    /// Спільне блокування <c>sp_getapplock</c> у транзакції видалення: структура документа
    /// (<see cref="SheetEditGate.StructureResourceOf"/>) чи аркуш (<see cref="SheetEditGate.ResourceOf"/>) —
    /// ті самі ресурси, що й у <c>SheetEditGate</c>.
    /// </summary>
    /// <param name="connection">З'єднання транзакції видалення.</param>
    /// <param name="tx">Транзакція видалення.</param>
    /// <param name="resource">Ресурс блокування.</param>
    /// <param name="wait">
    /// <c>false</c> — без черги (<c>@LockTimeout = 0</c>), для ресурсу, коли транзакція вже тримає інші
    /// <c>sheet-edit</c> (R7-Y2-02 / X6-02).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>false</c> — ресурс зайнятий довше за таймаут: видалення лишається наступному прогону.</returns>
    private static async Task<bool> TryAppLockAsync(
        Microsoft.Data.SqlClient.SqlConnection connection,
        Microsoft.Data.SqlClient.SqlTransaction tx,
        string resource,
        bool wait,
        CancellationToken ct)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandType = System.Data.CommandType.StoredProcedure;
        command.CommandText = "sp_getapplock";
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@Resource", System.Data.SqlDbType.NVarChar, 255)
        {
            Value = resource,
        });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@LockMode", System.Data.SqlDbType.VarChar, 32) { Value = "Shared" });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@LockOwner", System.Data.SqlDbType.VarChar, 32) { Value = "Transaction" });
        command.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@LockTimeout", System.Data.SqlDbType.Int)
        {
            Value = wait ? SheetEditGatePolicy.DefaultLockTimeoutSeconds * 1000 : 0,
        });
        var result = new Microsoft.Data.SqlClient.SqlParameter("@Result", System.Data.SqlDbType.Int)
        {
            Direction = System.Data.ParameterDirection.ReturnValue,
        };
        command.Parameters.Add(result);
        command.CommandTimeout = SheetEditGatePolicy.DefaultLockTimeoutSeconds + 15;

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        return (int)result.Value! >= 0;
    }

    /// <summary>
    /// Гарди видалення ще раз — під блокуванням аркуша, періоду, станів і рядка (саме в цьому порядку), у транзакції видалення (L3-04):
    /// стан періоду, стан аркуша, правка людини.
    /// </summary>
    /// <returns>Подія покриття, якщо рядок видаляти вже не можна; <c>null</c> — можна.</returns>
    /// <remarks>
    /// The states come before the row, as in the return of a month. The first event of a year sheet holds the approved states of the whole year,
    /// so the next ones have none left to wait for; an event of an ordinary month reads the state of its own month only, which the lock of the sheet
    /// keeps as it is, and no return of another month wants its row.
    /// Рядок береться <c>UPDLOCK, HOLDLOCK</c>: правка людини, що ще не закомітилась, дочекається видалення
    /// (і відмовить), а закомічена — видна наступному оператору (RCSI бере знімок на початку оператора).
    /// </remarks>
    private static async Task<CoverageEvent?> RecheckRemovalAsync(
        Microsoft.Data.SqlClient.SqlConnection connection,
        Microsoft.Data.SqlClient.SqlTransaction tx,
        SourceEventMap map,
        int? sheetDefId,
        PendingRemoval item,
        bool allMonthTablesAreYear,
        DateTime now,
        CancellationToken ct)
    {
        var state = item.State;
        var periodKey = state.PeriodKey!.Value;

        await using var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = $"""
            -- ⛔ L3-04: стан ПЕРІОДУ — теж під блокуванням у цій транзакції (HOLDLOCK тримає рядок doc.Period до
            -- коміту: PeriodStateJob/Reopen з UPDLOCK дочекаються видалення, а закриття, що вже закомітилось
            -- після рішення, видно цьому оператору — RCSI бере знімок на початку оператора).
            SELECT TOP (1) p.State
              FROM doc.Period AS p WITH (HOLDLOCK)
              JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
             WHERE d.Id = @document AND p.PeriodKey = @period
               AND p.State NOT IN (@open, @grace)
               AND NOT (p.State = @closed AND EXISTS (
                    SELECT 1 FROM doc.DocumentPeriodReopen AS x WITH (HOLDLOCK)
                     WHERE x.DocumentId = @document AND x.PeriodKey = @period AND x.ClosedAt IS NULL AND x.OpenUntil > @now));

            -- fx-integration-approved-month: the row of a YEAR sheet holds shared values of all months, so an approved month of
            -- the sheet, or of a sheet whose formula reads a value of the row, keeps the row too. An approval older than the row
            -- doesn't: the row wasn't a part of it. HOLDLOCK: an approval of these months waits for this transaction.
            DECLARE @yearTable int = (
                SELECT t.Id
                  FROM doc.TableInstance AS i
                  JOIN cfg.TableDef AS t ON t.Id = i.TableDefId
                  JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
                  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
                 WHERE i.PeriodKey = @period AND i.Id = @instance AND v.WorkflowMode <> @noWorkflow
                   AND (v.Layout = @yearLayout OR (@allMonthTables = 1 AND t.LayoutKind = @monthsInColumns)));

            SELECT TOP (1) x.Status FROM (
                SELECT Status, 0 AS Rank FROM wf.ApprovalState
                 WHERE @sheet IS NOT NULL AND DocumentId = @document AND SheetDefId = @sheet AND PeriodKey = @period
                   AND SheetCopyId IS NULL -- RS: події джерел пишуть лише в оригінал; стан копії його не замикає
                   AND Status IN ({SourceMonthRule.RowKeepingStatesSql})
                UNION ALL
                SELECT a.Status, 1 FROM wf.ApprovalState AS a WITH (HOLDLOCK)
                 WHERE @yearTable IS NOT NULL AND a.DocumentId = @document AND a.Status = @approved
                   AND a.PeriodKey BETWEEN @yearFirst AND @yearLast
                   AND ((a.SheetDefId = @sheet AND a.SheetCopyId IS NULL)
                        OR (a.SheetDefId <> @sheet AND EXISTS (
                            SELECT 1
                              FROM cfg.FormulaDependency AS d
                              JOIN cfg.FormulaDef AS f ON f.Id = d.FormulaDefId AND f.IsDeleted = 0
                              JOIN cfg.TableDef AS rt ON rt.Id = f.TableDefId AND rt.SheetDefId = a.SheetDefId
                              JOIN doc.TableRow AS r ON r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.RowKey = @rowKey
                              JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                                                     AND (d.ColumnDefId IS NULL OR d.ColumnDefId = c.ColumnDefId)
                             WHERE d.TableDefId = @yearTable AND d.DependsOnKind IN (0, 3, 5))))
                   AND NOT EXISTS (
                        SELECT 1
                          FROM aud.RowChange AS rc
                          JOIN doc.TableRow AS r ON r.PeriodKey = rc.PeriodKey AND r.Id = rc.TableRowId
                         WHERE rc.DocumentId = @document AND rc.PeriodKey = @period AND rc.Action = @added
                           AND rc.ChangedAt > a.ApprovedAt
                           AND r.TableInstanceId = @instance AND r.RowKey = @rowKey)) AS x
             ORDER BY x.Rank;

            -- After the states: the return of a month holds its state and then takes the rows of the year.
            -- F424: IsDeleted is read so that the row itself is locked: a count is answered by the index of row keys, and an edit
            -- of a person, which holds the row by its Id, did not wait and was not seen.
            SELECT MAX(CAST(IsDeleted AS tinyint)) FROM doc.TableRow WITH (UPDLOCK, HOLDLOCK)
             WHERE PeriodKey = @period AND TableInstanceId = @instance AND RowKey = @rowKey;

            -- ⛔ R5-Q1-01: c.DocumentId = @document — провідна колонка IX_CellChange_Cell; без неї скан УСЬОГО
            -- журналу аудиту під HOLDLOCK на doc.Period/doc.TableRow вище (екземпляри мапи — лише її документа).
            -- ✎ Q-3 (тисячі EF на місяць): рядок — ЗМІННОЮ, а не з'єднанням: з'єднання виконувалось сканом усіх змін
            -- документа на КОЖНЕ видалення (≈ 10 тис. читань на рядок при 5 000 подій; звірка −300 росла з 5 до 100 с
            -- разом із журналом); тепер — пошук за (DocumentId, TableRowId) того самого IX_CellChange_Cell.
            DECLARE @rowId bigint = (SELECT MAX(Id) FROM doc.TableRow
                                      WHERE PeriodKey = @period AND TableInstanceId = @instance AND RowKey = @rowKey);
            WITH last_change AS (
                SELECT c.Origin,
                       ROW_NUMBER() OVER (PARTITION BY c.ColumnDefId ORDER BY c.ChangedAt DESC, c.Id DESC) AS rn
                  FROM aud.CellChange AS c
                 WHERE c.DocumentId = @document
                   AND c.TableRowId = @rowId
                   AND c.PeriodKey = @period
                   AND c.RowKey = @rowKey
            )
            SELECT COUNT(*) FROM last_change WHERE rn = 1 AND Origin IN ({CellChangeOrigins.HumanOriginsSql});
            """;
        command.Parameters.AddWithValue("@period", periodKey);
        command.Parameters.AddWithValue("@instance", state.TableInstanceId!.Value);
        command.Parameters.AddWithValue("@rowKey", state.RowKey!);
        command.Parameters.AddWithValue("@document", map.DocumentId);
        command.Parameters.Add("@sheet", System.Data.SqlDbType.Int).Value = (object?)sheetDefId ?? DBNull.Value;
        command.Parameters.Add("@allMonthTables", System.Data.SqlDbType.Bit).Value = allMonthTablesAreYear;
        command.Parameters.Add("@monthsInColumns", System.Data.SqlDbType.TinyInt).Value = (byte)TableLayoutKind.MonthsInColumns;
        command.Parameters.Add("@yearLayout", System.Data.SqlDbType.TinyInt).Value = (byte)TemplateLayout.YearWithMonthColumns;
        command.Parameters.Add("@noWorkflow", System.Data.SqlDbType.TinyInt).Value = (byte)WorkflowMode.None;
        command.Parameters.Add("@yearFirst", System.Data.SqlDbType.Int).Value = (periodKey / 100 * 100) + 1;
        command.Parameters.Add("@yearLast", System.Data.SqlDbType.Int).Value = (periodKey / 100 * 100) + 12;
        command.Parameters.Add("@added", System.Data.SqlDbType.TinyInt).Value = (byte)RowChangeAction.Added;
        command.Parameters.Add("@open", System.Data.SqlDbType.TinyInt).Value = (byte)PeriodState.Open;
        command.Parameters.Add("@grace", System.Data.SqlDbType.TinyInt).Value = (byte)PeriodState.Grace;
        command.Parameters.Add("@closed", System.Data.SqlDbType.TinyInt).Value = (byte)PeriodState.Closed;
        command.Parameters.Add("@now", System.Data.SqlDbType.DateTime2).Value = now;
        command.Parameters.Add("@approved", System.Data.SqlDbType.TinyInt).Value = (byte)DocumentStatus.Approved;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            return new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(periodKey),
                CollectionCoverage.SkippedPeriodClosed,
                CoverageDetails.PeriodNotOpen((PeriodState)reader.GetByte(0)));
        }

        await reader.NextResultAsync(ct).ConfigureAwait(false);

        if (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var status = (DocumentStatus)reader.GetByte(0);
            return new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(periodKey),
                CollectionCoverage.SkippedPeriodClosed,
                CoverageDetails.EventRemovalSheetSubmitted(state.SourceEventId, state.RowKey!, status));
        }

        // The set of the lock of the row, then that of the changes made by people.
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        await reader.NextResultAsync(ct).ConfigureAwait(false);
        await reader.ReadAsync(ct).ConfigureAwait(false);
        if (reader.GetInt32(0) > 0)
        {
            return new CoverageEvent(
                map.SourceEntityId,
                new PeriodKey(periodKey),
                CollectionCoverage.ConflictKeptManual,
                CoverageDetails.EventRemovalKeptManual(state.SourceEventId, state.RowKey!));
        }

        return null;
    }

    /// <summary>
    /// A submitted sheet keeps its set of rows: its history says how many rows of the source wait for the return, new ones and
    /// ones the source has no more. One command for all the months. A run repeats every few minutes, so the row is written only
    /// when more rows wait than the history of this submission has said already.
    /// </summary>
    private async Task NoteWaitingRowsAsync(
        long documentId, int sheetDefId, Dictionary<int, int> foreignSheets, MapReport report,
        Dictionary<int, DocumentStatus> lockedSheets, CancellationToken ct)
    {
        var waiting = report.SheetLocked
            .Where(p => lockedSheets.GetValueOrDefault(p.Key) == DocumentStatus.Submitted)
            .SelectMany(p => new[]
            {
                (Period: p.Key, Word: SourceRefreshWords.RowsWaitToAdd, Count: p.Value.Writes),
                (Period: p.Key, Word: SourceRefreshWords.RowsWaitToRemove, Count: p.Value.Removals),
            })
            .Where(w => w.Count > 0)
            .Select(w => new
            {
                p = w.Period,
                s = foreignSheets.TryGetValue(w.Period, out var old) ? old : sheetDefId,
                w = w.Word,
                n = w.Count,
            })
            .ToList();
        if (waiting.Count == 0)
        {
            return;
        }

        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO wf.ApprovalEvent (DocumentId, SheetDefId, PeriodKey, FromStatus, ToStatus, Action, ByUserId, [At], Reason)
            SELECT a.DocumentId, a.SheetDefId, a.PeriodKey, a.Status, a.Status, {0}, NULL, {1}, CONCAT(m.w, N'=', m.n)
              FROM OPENJSON({2}) WITH (p int, s int, w nvarchar(40), n int) AS m
              JOIN wf.ApprovalState AS a
                ON a.DocumentId = {3} AND a.SheetDefId = m.s AND a.PeriodKey = m.p AND a.SheetCopyId IS NULL
             WHERE a.Status = {4}
               AND NOT EXISTS (SELECT 1 FROM wf.ApprovalEvent AS e
                                WHERE e.DocumentId = a.DocumentId AND e.SheetDefId = a.SheetDefId AND e.PeriodKey = a.PeriodKey
                                  AND e.SheetCopyId IS NULL AND e.Action = {0} AND e.[At] >= a.SubmittedAt
                                  AND e.Reason LIKE CONCAT(m.w, N'=%') AND TRY_CAST(SUBSTRING(e.Reason, LEN(m.w) + 2, 20) AS int) >= m.n);
            """,
            [
                (byte)ApprovalAction.SourceRefreshed, clock.UtcNow, JsonSerializer.Serialize(waiting), documentId,
                (byte)DocumentStatus.Submitted,
            ],
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Жорстке видалення рядка, комірок і зв'язку (ключ <c>UQ_TableRow_Key</c> не знає IsDeleted: м'яке видалення
    /// блокувало б повернення події) з записом складу видаленого в <c>aud.StructureChange</c> ДО видалення.
    /// </summary>
    /// <returns>Columns that had a value in the row.</returns>
    private async Task<List<int>> JournalAndDeleteAsync(
        Microsoft.Data.SqlClient.SqlConnection connection,
        Microsoft.Data.SqlClient.SqlTransaction tx,
        SourceEventMap map,
        PendingRemoval item,
        CancellationToken ct)
    {
        var state = item.State;
        var periodKey = state.PeriodKey!.Value;
        var instance = state.TableInstanceId!.Value;
        var rowKey = state.RowKey!;

        long? rowId = null;
        var cells = new List<object>();
        var columnIds = new List<int>();

        await using (var read = connection.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = """
                SELECT r.Id, c.ColumnDefId, c.ValueString, c.ValueNumeric, c.ValueDate, c.ValueBool,
                       c.ValueRegistryEntryId, c.ValueUnitId
                  FROM doc.TableRow AS r
                  LEFT JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                 WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.RowKey = @rowKey
                 ORDER BY c.ColumnDefId;
                """;
            read.Parameters.AddWithValue("@period", periodKey);
            read.Parameters.AddWithValue("@instance", instance);
            read.Parameters.AddWithValue("@rowKey", rowKey);

            await using var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rowId = reader.GetInt64(0);
                if (reader.IsDBNull(1))
                {
                    continue;
                }

                columnIds.Add(reader.GetInt32(1));
                cells.Add(new
                {
                    column = reader.GetInt32(1),
                    text = reader.IsDBNull(2) ? null : reader.GetString(2),
                    number = reader.IsDBNull(3) ? (decimal?)null : reader.GetDecimal(3),
                    date = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
                    flag = reader.IsDBNull(5) ? (bool?)null : reader.GetBoolean(5),
                    registryEntryId = reader.IsDBNull(6) ? (long?)null : reader.GetInt64(6),
                    unitId = reader.IsDBNull(7) ? (int?)null : reader.GetInt32(7),
                });
            }
        }

        var now = clock.UtcNow;
        var oldJson = JsonSerializer.Serialize(
            new
            {
                eventId = state.SourceEventId,
                eventName = state.EventName,
                eventStartUtc = state.StartUtc,
                rowKey,
                rowId,
                periodKey,
                tableInstanceId = instance,
                documentId = map.DocumentId,
                mapId = map.Id,
                sourceEntityId = map.SourceEntityId,
                linkId = item.Link.Id,
                runId = _runId,
                cells,
            },
            JsonOptions);

        await using (var audit = connection.CreateCommand())
        {
            audit.Transaction = tx;
            audit.CommandText = """
                INSERT INTO aud.StructureChange
                    (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation,
                     OldJson, NewJson, ChangeReason, ChangedByUserId, CorrelationId)
                VALUES (@t, 0, N'ext.SourceEventLink', @entity, @cc, N'SourceEventRowRemoved',
                        @old, NULL, @reason, @user, @run);
                """;
            audit.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@t", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = now });
            audit.Parameters.AddWithValue("@entity", (int)Math.Min(item.Link.Id, int.MaxValue));
            audit.Parameters.Add("@cc", System.Data.SqlDbType.TinyInt).Value = (byte)Ecr.Domain.Enums.ChangeClass.Guarded;
            audit.Parameters.Add("@old", System.Data.SqlDbType.NVarChar, -1).Value = oldJson;
            audit.Parameters.Add("@reason", System.Data.SqlDbType.NVarChar, -1).Value =
                Ecr.Application.Sources.IntegrationAuditReason.Encode(
                    "integrationAudit.sourceEventReconcileRemoved",
                    ("event", state.SourceEventId),
                    ("map", map.Id),
                    ("row", rowKey),
                    ("period", periodKey),
                    ("run", _runId));
            audit.Parameters.Add("@user", System.Data.SqlDbType.Int).Value = _actorUserId;
            audit.Parameters.Add("@run", System.Data.SqlDbType.NVarChar, 64).Value = _runId;
            await audit.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var delete = connection.CreateCommand();
        delete.Transaction = tx;
        delete.CommandText = $"""
            {JournalOrder.Enter("SELECT @document AS DocumentId, @period AS PeriodKey, @now AS ChangedAt")}
            -- ⛔ D-11: позначки «ручне замість формули» (D-461) рядка — без FK на рядок, як і стилі.
            DELETE o
              FROM doc.CellFormulaOverride AS o
             WHERE o.PeriodKey = @period
               AND o.TableRowId IN (SELECT r.Id FROM doc.TableRow AS r
                                     WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.RowKey = @rowKey);
            -- CELL-STYLE L3b: користувацьке оформлення комірок рядка (без FK на рядок — див. CellStyle).
            DELETE s
              FROM doc.CellStyle AS s
             WHERE s.PeriodKey = @period
               AND s.TableRowId IN (SELECT r.Id FROM doc.TableRow AS r
                                     WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.RowKey = @rowKey);
            DELETE c
              FROM doc.CellValue AS c
             WHERE c.PeriodKey = @period
               AND c.TableRowId IN (SELECT r.Id FROM doc.TableRow AS r
                                     WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.RowKey = @rowKey);
            -- fx-stale-on-row-delete: the removed row is an input change of the stale predicate (StaleInputChanges) and of
            -- the submit gate - journal it in aud.RowChange in this transaction (Deleted, Integration), as DeleteRowHandler does.
            INSERT INTO aud.RowChange
                (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action,
                 ChangedByUserId, Origin, CorrelationId)
            SELECT {JournalOrder.Moment("@now", "@document", "@period")}, @document, r.PeriodKey, r.TableInstanceId, ti.TableDefId, r.Id, r.RowKey, @deleted, @user, @origin, @run
              FROM doc.TableRow AS r
              JOIN doc.TableInstance AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
             WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance AND r.RowKey = @rowKey;
            DELETE FROM doc.TableRow
             WHERE PeriodKey = @period AND TableInstanceId = @instance AND RowKey = @rowKey;
            DELETE FROM ext.SourceEventLink WHERE Id = @link;
            -- D-465: значення атрибутів події за останнім прочитанням — разом зі зв'язком (FK немає, усі ключі Restrict).
            DELETE FROM ext.SourceEventAttributeValue WHERE LinkId = @link;
            -- L3-13: провенанс вікна рядка (ключ — RowKey) знімається з чинних, історія лишається;
            -- інакше повернена подія з тим самим ID дає рядок, який RowWindowFetchJob вважає вже підтягнутим.
            UPDATE ext.RowWindowValue SET IsCurrent = 0
             WHERE PeriodKey = @period AND TableInstanceId = @instance AND RowKey = @rowKey AND IsCurrent = 1;
            -- ✎ PSS-15 (огляд H1): рядок із комірками видалено без aud.CellChange/aud.RowChange (журнал — aud.StructureChange
            -- з TemplateVersionId = 0, поза входами нічного перерахунку) — дотик документа і є вхід (D-562).
            -- (fx-stale-on-row-delete: the row itself is journalled in aud.RowChange above; the touch stays for D-562.)
            UPDATE doc.Document SET ModifiedAt = @now, ModifiedByUserId = @user WHERE Id = @document;
            """;
        delete.Parameters.Add(new Microsoft.Data.SqlClient.SqlParameter("@now", System.Data.SqlDbType.DateTime2) { Scale = 3, Value = now });
        delete.Parameters.Add("@user", System.Data.SqlDbType.Int).Value = _actorUserId;
        delete.Parameters.AddWithValue("@document", map.DocumentId);
        delete.Parameters.AddWithValue("@period", periodKey);
        delete.Parameters.AddWithValue("@instance", instance);
        delete.Parameters.AddWithValue("@rowKey", rowKey);
        delete.Parameters.AddWithValue("@link", item.Link.Id);
        delete.Parameters.Add("@deleted", System.Data.SqlDbType.TinyInt).Value = (byte)RowChangeAction.Deleted;
        delete.Parameters.Add("@origin", System.Data.SqlDbType.NVarChar, 32).Value = CellChangeOrigins.Integration;
        delete.Parameters.Add("@run", System.Data.SqlDbType.NVarChar, 64).Value = _runId;
        await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        return columnIds;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: мапінг {MapId} — {Candidates} подій до видалення з {Linked} зв'язків-з-рядками у вікні перевищує ліміт (20 %, мін. 10, макс. {Absolute}): нічого не видалено, потрібне підтвердження вручну.")]
    private static partial void LogRemovalLimit(ILogger logger, int mapId, int candidates, int linked, int absolute);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: мапінг {MapId} — {Candidates} подій до видалення з {Linked} зв'язків-з-рядками перевищує ліміт, але видалення ПІДТВЕРДЖЕНО вручну.")]
    private static partial void LogRemovalConfirmed(ILogger logger, int mapId, int candidates, int linked);

    /// <summary>Текст запиту <see cref="ManualRowKeysAsync"/> — бойовий, його ж міряє тест.</summary>
    /// <remarks>
    /// ⛔ R5-Q1-01: <c>c.DocumentId = @document</c> — провідна колонка <c>IX_CellChange_Cell</c>; без неї
    /// запит сканував увесь <c>aud.CellChange</c> (усі місячні партиції) на кожну групу видалень.
    /// </remarks>
    public const string ManualRowKeysSql = $"""
        WITH last_change AS (
            SELECT c.RowKey, c.Origin,
                   ROW_NUMBER() OVER (PARTITION BY c.RowKey, c.ColumnDefId
                                          ORDER BY c.ChangedAt DESC, c.Id DESC) AS rn
              FROM doc.TableRow AS r
              JOIN aud.CellChange AS c
                ON c.DocumentId = @document
               AND c.TableRowId = r.Id
               AND c.PeriodKey = r.PeriodKey
             WHERE r.PeriodKey = @period AND r.TableInstanceId = @instance
        )
        SELECT DISTINCT RowKey FROM last_change WHERE rn = 1 AND Origin IN ({CellChangeOrigins.HumanOriginsSql});
        """;

    /// <summary>Ключі рядків екземпляра, у яких остання зміна хоч однієї комірки — правка людини (як <c>ManualCellsAsync</c> патчера).</summary>
    /// <param name="documentId">Документ мапи — екземпляри мапи належать лише йому (R5-Q1-01).</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="ct">Токен скасування.</param>
    private async Task<HashSet<string>> ManualRowKeysAsync(
        long documentId, long tableInstanceId, int periodKey, CancellationToken ct)
    {
        var manual = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using var connection = new Microsoft.Data.SqlClient.SqlConnection(db.Database.GetConnectionString());
        await connection.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = ManualRowKeysSql;
        command.Parameters.AddWithValue("@period", periodKey);
        command.Parameters.AddWithValue("@instance", tableInstanceId);
        command.Parameters.Add("@document", System.Data.SqlDbType.BigInt).Value = documentId;

        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            manual.Add(reader.GetString(0));
        }

        return manual;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "SourceEventSyncJob: подію {EventId} (мапінг {MapId}) немає в джерелі — рядок {RowKey} періоду {PeriodKey} і зв'язок видалено.")]
    private static partial void LogEventRemoved(ILogger logger, string eventId, int mapId, string rowKey, int periodKey);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "SourceEventSyncJob: перерахунок документа {DocumentId} (мапінг {MapId}) не поставлено після збою збереження; пробрасується початковий збій.")]
    private static partial void LogRecalculationNotRequested(ILogger logger, long documentId, int mapId, Exception exception);

    /// <summary>
    /// ⛔ Автоперерахунок (§4.7.4 крок 7, A4): ОДИН виклик на зачеплений період за прогін мапінгу,
    /// не на подію й не на групу; нуль записаного — нуль викликів. Черга зливає дублікати без
    /// витіснення, тригер сам не ставить для закритого чи Scheduled періоду і повністю затвердженого документа
    /// (✎ B83: поданий перераховується з позначкою).
    /// </summary>
    private async Task RequestRecalculationAsync(
        long documentId, HashSet<int> appliedPeriods, HashSet<int> alreadyRequested, CancellationToken ct)
    {
        if (recalculation is null)
        {
            return;
        }

        // F2-04: періоди, для яких перерахунок уже поставлено в транзакції видалення, — не дублюємо.
        foreach (var periodKey in appliedPeriods.Where(k => !alreadyRequested.Contains(k)).Order())
        {
            await RequestMonthAsync(recalculation, documentId, periodKey, _taken, ct).ConfigureAwait(false);
        }

        _taken.RemoveWhere(t => t.DocumentId == documentId);
    }

    /// <summary>F104: the events only write; what the removed rows had is named by its months.</summary>
    private async Task RequestMonthAsync(
        ICalculationTrigger trigger, long documentId, int periodKey,
        HashSet<(long DocumentId, int PeriodKey, int ColumnDefId)> taken, CancellationToken ct)
    {
        var months = await SourceDocumentChangeHook
            .MonthsTakenAsync(db, [.. taken.Where(t => t.DocumentId == documentId && t.PeriodKey == periodKey).Select(t => t.ColumnDefId)], ct)
            .ConfigureAwait(false);
        await trigger.RequestAsync(documentId, new PeriodKey(periodKey), months, ct).ConfigureAwait(false);
    }

    private void ApplyItem(
        SourceEventMap map,
        SourceEventPlanItem item,
        SourceEventLink? link,
        RowOutcome? outcome,
        DateTime now,
        Totals totals,
        List<CoverageEvent> events,
        List<SourceEventLink> links,
        Dictionary<string, SourceEventLink> linkByEventId,
        MapReport report)
    {
        var ev = item.Event;
        var observation = new SourceEventObservation(ev.EventId, ev.Name, ev.StartUtc, ev.EndUtc, ev.ModifiedUtc, item.ElementToStore);

        if (link is not null && item.IsRekey)
        {
            linkByEventId.Remove(link.SourceEventId);
            link.RekeyTo(ev.EventId);
            linkByEventId[link.SourceEventId] = link;
        }

        switch (item.Action)
        {
            case SourceEventAction.KeepAsIs:
                totals.Open++;
                return;

            case SourceEventAction.Open:
                Unwritten(map, link, observation, SourceEventLinkStatus.Open, now, links, linkByEventId);
                totals.Open++;

                // D-464: подія ще триває, а її період уже закрито — рядка не буде ніколи; людині видно в журналі.
                if (item.Target is { State: PeriodState.Closed } closedPeriod)
                {
                    report.OpenAtClose(closedPeriod.PeriodKey);
                }

                return;

            case SourceEventAction.SheetLocked:
                // ⛔ D-464: аркуш поданий/затверджений — не пишемо й зв'язок не чіпаємо; запишеться після повернення
                // (негайний синк із повернення/відкликання/перевідкриття — SourceEventSyncTrigger).
                report.LockedWrite(item.Target!.PeriodKey);
                totals.SheetLocked++;
                return;

            case SourceEventAction.PeriodNotOpen:
                Unwritten(map, link, observation, SourceEventLinkStatus.PeriodNotOpen, now, links, linkByEventId);
                totals.Pending++;
                return;

            case SourceEventAction.PeriodClosed:
                // ⛔ Нуль записів: лише позначка в зв'язку.
                Unwritten(map, link, observation, SourceEventLinkStatus.PeriodClosed, now, links, linkByEventId);
                totals.Closed++;
                return;

            case SourceEventAction.PeriodChanged:
                // D-464: початок події переїхав в інший період — рядок лишається у старому (без автоматичного
                // переносу), а людині — подія журналу в момент переходу (не на кожен прогін).
                if (link!.Status != SourceEventLinkStatus.PeriodChanged && link.PeriodKey is { } rowPeriod)
                {
                    events.Add(new CoverageEvent(
                        map.SourceEntityId,
                        new PeriodKey(rowPeriod),
                        CollectionCoverage.SourceDataRefused,
                        CoverageDetails.EventPeriodChanged(ev.EventId, item.RowKey, rowPeriod, item.Target?.PeriodKey)));
                }

                link.RecordPeriodChanged(observation, now);
                totals.Pending++;
                return;
        }

        // Write.
        outcome ??= new RowOutcome();
        var periodKey = new PeriodKey(item.Target!.PeriodKey);

        if (outcome.WriteConflict)
        {
            _busy.Add(new SourceEventBusyRows(map.DocumentId, periodKey.Value));
        }

        if (outcome.WriteConflict || outcome.Awaiting || outcome.Failure is not null)
        {
            events.Add(new CoverageEvent(
                map.SourceEntityId,
                periodKey,
                outcome.Awaiting && !outcome.WriteConflict && outcome.Failure is null
                    ? CollectionCoverage.SkippedNeedsConfirmation
                    : CollectionCoverage.SkippedWriteConflict,
                outcome.Failure is { } failure
                    ? CoverageDetails.EventWriteFailed(ev.EventId, failure)
                    : CoverageDetails.EventWritePartial(ev.EventId, item.RowKey)));
        }

        events.AddRange(outcome.ApprovedMonth.Select(skip => new CoverageEvent(
            map.SourceEntityId,
            periodKey,
            CollectionCoverage.SkippedWriteConflict,
            CoverageDetails.ApprovedMonth(skip))));

        if (!outcome.RowExists)
        {
            if (outcome.RowLimit)
            {
                Unwritten(map, link, observation, SourceEventLinkStatus.RowLimit, now, links, linkByEventId);
                totals.Pending++;
            }
            else
            {
                // Рядка немає й винен не ліміт (усе відхилено чи запис відмовив): зв'язок не створюється.
                if (outcome.Failure is null && !outcome.WriteConflict && !outcome.Awaiting)
                {
                    events.Add(new CoverageEvent(
                        map.SourceEntityId,
                        periodKey,
                        CollectionCoverage.SkippedWriteConflict,
                        CoverageDetails.EventRowNotCreated(ev.EventId, item.RowKey)));
                }

                totals.Pending++;
            }

            return;
        }

        var row = new SourceEventRowRef(item.Target.PeriodKey, item.Target.TableInstanceId!.Value, item.RowKey);
        var kept = outcome.KeptManual.Count > 0 ? JsonSerializer.Serialize(outcome.KeptManual, JsonOptions) : null;
        var unmapped = outcome.Unmapped.Count > 0 ? JsonSerializer.Serialize(outcome.Unmapped, JsonOptions) : null;

        if (link is null)
        {
            var created = SourceEventLink.FirstSeenWritten(map.Id, observation, row, kept, unmapped, now);
            links.Add(created);
            db.SourceEventLinks.Add(created);
            linkByEventId[created.SourceEventId] = created;
        }
        else
        {
            link.RecordWritten(observation, row, kept, unmapped, now);
        }

        if (outcome.RowExistedBefore)
        {
            totals.Updated++;
        }
        else
        {
            totals.Created++;
        }

        if (kept is not null)
        {
            totals.KeptManual++;
        }

        if (unmapped is not null)
        {
            totals.Unmapped++;
        }
    }

    private void Unwritten(
        SourceEventMap map,
        SourceEventLink? link,
        SourceEventObservation observation,
        SourceEventLinkStatus status,
        DateTime now,
        List<SourceEventLink> links,
        Dictionary<string, SourceEventLink> linkByEventId)
    {
        if (link is not null)
        {
            link.RecordUnwritten(observation, status, now);
            return;
        }

        var created = SourceEventLink.FirstSeenUnwritten(map.Id, observation, status, now);
        links.Add(created);
        db.SourceEventLinks.Add(created);
        linkByEventId[created.SourceEventId] = created;
    }

    /// <summary>Етап 1: пише рядки подій по екземплярах таблиць і збирає наслідок на кожен ключ рядка.</summary>
    private async Task<Dictionary<string, RowOutcome>> WriteRowsAsync(
        SourceEventMap map,
        IReadOnlyList<SourceEventPlanItem> items,
        bool hold,
        IReadOnlyList<SourceEventFieldPlan> fields,
        Dictionary<long, (int TableDefId, int SheetDefId, int Period)> foreign,
        TimeZoneInfo tz,
        UnitCatalogSnapshot? units,
        HashSet<int> appliedPeriods,
        CancellationToken ct)
    {
        var outcomes = new Dictionary<string, RowOutcome>(StringComparer.OrdinalIgnoreCase);
        var ownColumnIds = fields.ToDictionary(f => f.ColumnCode, f => f.ColumnDefId, StringComparer.Ordinal);
        MappingTargetResolver? resolver = null;

        var groups = items
            .GroupBy(i => (Instance: i.Target!.TableInstanceId!.Value, i.Target.PeriodKey));

        foreach (var group in groups)
        {
            // ⛔ B2 (знахідка 16): екземпляр періоду «до X» — на таблиці СТАРОЇ версії: поля пишуться в колонки ЙОГО
            // версії (той самий шлях або родовід перейменувань). Колонки, якої у версії періоду немає, — без поля.
            var groupFields = fields;
            var columnIds = ownColumnIds;
            if (foreign.TryGetValue(group.Key.Instance, out var old))
            {
                resolver ??= new MappingTargetResolver(db);
                groupFields = await ForeignFieldsAsync(map, fields, old.TableDefId, group.Key.PeriodKey, resolver, ct).ConfigureAwait(false);
                columnIds = groupFields.ToDictionary(f => f.ColumnCode, f => f.ColumnDefId, StringComparer.Ordinal);
            }

            var rows = new List<IntegrationRowUpsert>();
            var cellsByRow = new Dictionary<string, IReadOnlyList<IntegrationRowCell>>(StringComparer.OrdinalIgnoreCase);

            foreach (var item in group)
            {
                if (outcomes.ContainsKey(item.RowKey))
                {
                    continue;
                }

                var built = SourceEventRowBuilder.Build(item.Event, groupFields, tz, units);
                var outcome = new RowOutcome();
                foreach (var miss in built.Unmapped)
                {
                    outcome.Unmapped.Add(new UnmappedEntry(miss.Column, miss.Value));
                }

                outcomes[item.RowKey] = outcome;
                cellsByRow[item.RowKey] = built.Cells;

                if (built.Cells.Count > 0)
                {
                    rows.Add(new IntegrationRowUpsert(item.RowKey, built.Cells)
                    {
                        Waiting = new WaitingValueSource(WaitingValueOrigin.Event, map.SourceEntityId, map.Id, _mark),
                        Source = _sourceCode,
                    });
                }
            }

            if (rows.Count == 0)
            {
                continue;
            }

            if (hold)
            {
                try
                {
                    await patcher
                        .HoldRowsAsync(map.DocumentId, group.Key.Instance, new PeriodKey(group.Key.PeriodKey), rows, ct)
                        .ConfigureAwait(false);
                }
                catch (EcrException refusal)
                {
                    // Busy, or the project moves to another version: the sync itself is done, and the next one records these events.
                    LogWaitingNotRecorded(_logger, refusal, map.DocumentId, group.Key.Instance, group.Key.PeriodKey);
                }

                continue;
            }

            var keys = rows.Select(r => r.RowKey).ToList();
            var before = await ExistingRowsAsync(group.Key.Instance, group.Key.PeriodKey, keys, ct).ConfigureAwait(false);

            var applied = await WriteGroupAsync(
                    map.DocumentId, group.Key.Instance, group.Key.PeriodKey, rows, outcomes, cellsByRow, columnIds, ct)
                .ConfigureAwait(false);
            if (applied > 0)
            {
                appliedPeriods.Add(group.Key.PeriodKey);
            }

            var after = await ExistingRowsAsync(group.Key.Instance, group.Key.PeriodKey, keys, ct).ConfigureAwait(false);
            foreach (var key in keys)
            {
                outcomes[key].RowExists = after.Contains(key);
                outcomes[key].RowExistedBefore = before.Contains(key);
            }
        }

        // ⚠ Рядки з подій зв'язку, що вже має рядок і НЕ пишеться цього разу, сюди не входять.
        return outcomes;
    }

    /// <summary>
    /// Пише групу одним пакетом; якщо обробник відхилив пакет (стеля рядків, валідація) — по одному рядку,
    /// щоб знати, котрий саме винен, і щоб один поганий рядок не блокував решту.
    /// </summary>
    /// <returns>Скільки комірок записано (для автоперерахунку).</returns>
    private async Task<int> WriteGroupAsync(
        long documentId,
        long tableInstanceId,
        int periodKey,
        List<IntegrationRowUpsert> rows,
        Dictionary<string, RowOutcome> outcomes,
        Dictionary<string, IReadOnlyList<IntegrationRowCell>> cellsByRow,
        Dictionary<string, int> columnIds,
        CancellationToken ct)
    {
        try
        {
            var result = await patcher
                .ApplyIntegrationRowsAsync(documentId, tableInstanceId, new PeriodKey(periodKey), rows, ct)
                .ConfigureAwait(false);
            Distribute(result, outcomes, cellsByRow, columnIds);
            return result.Applied;
        }
        catch (AccessDeniedException ex)
        {
            // Період закрили між планом і записом (чи екземпляр недоступний): усі рядки групи однаково
            // заборонені — по одному не розводимо; наступний прогін побачить закритий період у плані.
            foreach (var row in rows)
            {
                outcomes[row.RowKey].Failure = FailureReason.Of(ex);
            }

            return 0;
        }
        catch (Exception ex) when (ex is BusinessRuleException or DomainException)
        {
            // Пакет відхилено цілком (нічого не записано): розводимо по одному.
        }

        var applied = 0;
        foreach (var row in rows)
        {
            try
            {
                var result = await patcher
                    .ApplyIntegrationRowsAsync(documentId, tableInstanceId, new PeriodKey(periodKey), [row], ct)
                    .ConfigureAwait(false);
                Distribute(result, outcomes, cellsByRow, columnIds);
                applied += result.Applied;
            }
            catch (BusinessRuleException ex) when (ex.Details?.GetValueOrDefault("messageKey") as string == RowLimitKey)
            {
                outcomes[row.RowKey].RowLimit = true;
            }
            catch (Exception ex) when (ex is BusinessRuleException or DomainException)
            {
                outcomes[row.RowKey].Failure = FailureReason.Of(ex);
            }
        }

        return applied;
    }

    /// <summary>Розкладає результат патчера («ключ:колонка») по подіях.</summary>
    private static void Distribute(
        IntegrationWriteResult result,
        Dictionary<string, RowOutcome> outcomes,
        Dictionary<string, IReadOnlyList<IntegrationRowCell>> cellsByRow,
        Dictionary<string, int> columnIds)
    {
        foreach (var kept in result.KeptManual)
        {
            if (Split(kept) is { } parts && outcomes.TryGetValue(parts.RowKey, out var o))
            {
                o.KeptManual.Add(parts.Column);
            }
        }

        foreach (var rejected in result.Rejected ?? [])
        {
            if (Split(rejected) is { } parts && outcomes.TryGetValue(parts.RowKey, out var o))
            {
                // Значення патчер не повертає — беремо те, що послали (для Lookup це Id запису).
                o.Unmapped.Add(new UnmappedEntry(parts.Column, RejectedValue(cellsByRow, parts.RowKey, columnIds.GetValueOrDefault(parts.Column, -1))));
            }
        }

        foreach (var conflict in result.WriteConflicts ?? [])
        {
            if (Split(conflict) is { } parts && outcomes.TryGetValue(parts.RowKey, out var o))
            {
                o.WriteConflict = true;
            }
        }

        foreach (var approved in result.SkippedApprovedMonth ?? [])
        {
            if (Split(approved.Cell) is { } parts && outcomes.TryGetValue(parts.RowKey, out var o))
            {
                o.ApprovedMonth.Add(approved);
            }
        }

        foreach (var awaiting in result.AwaitingConfirmation ?? [])
        {
            if (Split(awaiting) is { } parts && outcomes.TryGetValue(parts.RowKey, out var o))
            {
                o.Awaiting = true;
            }
        }
    }

    // Код колонки — ідентифікатор, ключ рядка двокрапки не містить (RowKey.Pattern): ділимо по першій.
    private static (string RowKey, string Column)? Split(string entry)
    {
        var at = entry.IndexOf(':', StringComparison.Ordinal);
        return at <= 0 ? null : (entry[..at], entry[(at + 1)..]);
    }

    private static string? RejectedValue(
        Dictionary<string, IReadOnlyList<IntegrationRowCell>> cellsByRow, string rowKey, int columnDefId)
        => cellsByRow.TryGetValue(rowKey, out var cells)
           && cells.FirstOrDefault(c => c.ColumnDefId == columnDefId)?.Value.Raw is { } raw
            ? Convert.ToString(raw, CultureInfo.InvariantCulture)
            : null;

    private async Task<HashSet<string>> ExistingRowsAsync(long tableInstanceId, int periodKey, List<string> keys, CancellationToken ct)
        => (await db.TableRows
                .AsNoTracking()
                .Where(r => r.PeriodKeyValue == periodKey && r.TableInstanceId == tableInstanceId && !r.IsDeleted && keys.Contains(r.RowKeyValue))
                .Select(r => r.RowKeyValue)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// B2 (знахідка 16): стан аркуша за періодами — аркуш таблиці мапінгу, а для періоду «до X» — аркуш старої версії
    /// (<paramref name="foreignSheets"/>), бо стани погодження перенос «з місяця» не переписує. Один запит.
    /// </summary>
    private async Task<Dictionary<int, DocumentStatus>> LockedSheetsAsync(
        long documentId, int sheetDefId, IReadOnlyDictionary<int, int> foreignSheets, CancellationToken ct)
    {
        var sheetIds = foreignSheets.Values.Append(sheetDefId).Distinct().ToList();
        var states = await db.ApprovalStates
            .AsNoTracking()
            .OriginalOnly() // RS: стан КОПІЇ не замикає запис в оригінал
            .Where(a => a.DocumentId == documentId && sheetIds.Contains(a.SheetDefId)
                        && SourceMonthRule.RowKeepingStates.Contains(a.Status))
            .Select(a => new { a.PeriodKey, a.SheetDefId, a.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return states
            .Where(a => a.SheetDefId == (foreignSheets.TryGetValue(a.PeriodKey, out var old) ? old : sheetDefId))
            .GroupBy(a => a.PeriodKey)
            .ToDictionary(g => g.Key, g => g.First().Status);
    }

    /// <summary>
    /// B2 (знахідка 16): поля мапінгу, перекладені на колонки таблиці екземпляра старої версії; поле без колонки у версії
    /// періоду випадає (журнал сервера), решта пишеться.
    /// </summary>
    private async Task<IReadOnlyList<SourceEventFieldPlan>> ForeignFieldsAsync(
        SourceEventMap map,
        IReadOnlyList<SourceEventFieldPlan> fields,
        int tableDefId,
        int periodKey,
        MappingTargetResolver resolver,
        CancellationToken ct)
    {
        var resolved = await resolver
            .MapColumnsAsync([.. fields.Select(f => f.ColumnDefId)], tableDefId, map.DocumentId, ct)
            .ConfigureAwait(false);

        var result = new List<SourceEventFieldPlan>(fields.Count);
        foreach (var field in fields)
        {
            if (resolved.TryGetValue(field.ColumnDefId, out var column))
            {
                result.Add(field with { ColumnDefId = column.ColumnDefId, ColumnCode = column.Code });
            }
            else
            {
                LogFieldNotInPeriodVersion(_logger, map.Id, field.ColumnCode, periodKey);
            }
        }

        return result;
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "SourceEventSyncJob: мапінг подій {MapId} — колонки {Column} немає у версії шаблону періоду {PeriodKey} (B2, перенос «з місяця»): поле цьому періоду не пишеться.")]
    private static partial void LogFieldNotInPeriodVersion(ILogger logger, int mapId, string column, int periodKey);

    /// <summary>Поля мапінгу з колонками, записами довідників і явними відповідностями.</summary>
    /// <remarks>D-465: одне місце з переглядом — <see cref="SourceEventFieldPlans.LoadAsync"/>.</remarks>
    private async Task<IReadOnlyList<SourceEventFieldPlan>> FieldPlansAsync(SourceEventMap map, CancellationToken ct)
    {
        var set = await SourceEventFieldPlans.LoadAsync(db, map, groups, ct).ConfigureAwait(false);

        // D-465 (рішення власника продукту — варіант A): подія EF — окремий рядок, місячні підсумки рахують формули
        // шаблону. Новий мапінг на колонку місяця збереження відхиляє; наявний — лише попередження в журналі сервера
        // (поведінка запису не змінюється).
        var monthColumns = set.Columns.Values.Where(c => c.IsMonthColumn).Select(c => c.Code).ToList();
        if (monthColumns.Count > 0)
        {
            LogMonthColumnMap(_logger, map.Id, string.Join(", ", monthColumns));
        }

        return set.Plans;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "SourceEventSyncJob: мапінг подій {MapId} пише в колонки місяця ({Columns}). Подія EF записується окремим рядком, місячні підсумки рахуйте формулами шаблону (D-465); приберіть ці поля з мапінгу.")]
    private static partial void LogMonthColumnMap(ILogger logger, int mapId, string columns);

    private static SourceEventLinkState State(SourceEventLink link)
        => new(
            link.SourceEventId,
            link.EventName,
            DateTime.SpecifyKind(link.StartUtc, DateTimeKind.Utc),
            link.Status,
            link.PeriodKey,
            link.TableInstanceId,
            link.RowKey,
            link.PrimaryElement);

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Cut(string text)
        => text.Length > CollectionCoverage.MaxDetailsLength ? text[..CollectionCoverage.MaxDetailsLength] : text;

    private static BusinessRuleException Unavailable(string message, string messageKey, (string Key, string Value) extra)
        => new(
            SourceUnavailable,
            message,
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = messageKey,
                [extra.Key] = extra.Value,
            });

    /// <summary>Значення без відповідника в довіднику — елемент <c>UnmappedJson</c>.</summary>
    private sealed record UnmappedEntry(string Column, string? Value);

    /// <summary>Наслідок запису одного рядка події.</summary>
    private sealed class RowOutcome
    {
        public bool RowExists { get; set; }

        public bool RowExistedBefore { get; set; }

        public bool RowLimit { get; set; }

        public bool WriteConflict { get; set; }

        public bool Awaiting { get; set; }

        /// <summary>Shared columns of a year sheet left as they were because a month of the year is approved.</summary>
        public List<ApprovedMonthSkip> ApprovedMonth { get; } = [];

        public string? Failure { get; set; }

        public List<string> KeptManual { get; } = [];

        public List<UnmappedEntry> Unmapped { get; } = [];
    }

    /// <summary>Лічильники прогону (прогрес <c>jobs.sourceEventsDone</c>).</summary>
    private sealed class Totals
    {
        public int Created { get; set; }

        public int Updated { get; set; }

        public int KeptManual { get; set; }

        public int Missing { get; set; }

        public int Open { get; set; }

        public int Unmapped { get; set; }

        public int Closed { get; set; }

        public int Pending { get; set; }

        public int Removed { get; set; }

        public int HandedOff { get; set; }

        public int RemovalSkipped { get; set; }

        /// <summary>Скільки мапінгів заблоковано лімітом масового видалення (Б3).</summary>
        public int RemovalBlocked { get; set; }

        /// <summary>D-464: кандидати на видалення в заблокованих мапінгах.</summary>
        public int BlockedCandidates { get; set; }

        /// <summary>D-464: сума меж без підтвердження заблокованих мапінгів.</summary>
        public int BlockedLimit { get; set; }

        /// <summary>D-464: зв'язків-з-рядками у вікні заблокованих мапінгів.</summary>
        public int BlockedLinked { get; set; }

        /// <summary>✎ Аудит 31.10 (G3): заблоковані мапінги й їхні кандидати — для прив'язаного підтвердження.</summary>
        public List<SourceEventRemovalConfirmation> BlockedMaps { get; } = [];

        /// <summary>How many of them were confirmed for other rows.</summary>
        public int RemovalChanged { get; set; }

        /// <summary>Mappings that were confirmed without saying which rows: a client from before F373, or a job that was queued then.</summary>
        public int RemovalWithoutRows { get; set; }

        /// <summary>Mappings the confirmation of this run does not name.</summary>
        public int RemovalNotConfirmed { get; set; }

        /// <summary>D-464: подій не записано через поданий/затверджений аркуш.</summary>
        public int SheetLocked { get; set; }
    }

    /// <summary>
    /// D-464: зведення прогону за мапінгом для журналу покриття — по ОДНІЙ події на період, а не на подію.
    /// </summary>
    private sealed class MapReport
    {
        /// <summary>Поданий/затверджений аркуш: період → (пропущено записів, пропущено видалень).</summary>
        public Dictionary<int, (int Writes, int Removals)> SheetLocked { get; } = [];

        /// <summary>Закритий період: скільки подій ще тривають (рядка не буде ніколи).</summary>
        public Dictionary<int, int> OpenAtPeriodClose { get; } = [];

        public void LockedWrite(int periodKey)
        {
            var (writes, removals) = SheetLocked.GetValueOrDefault(periodKey);
            SheetLocked[periodKey] = (writes + 1, removals);
        }

        public void LockedRemoval(int periodKey)
        {
            var (writes, removals) = SheetLocked.GetValueOrDefault(periodKey);
            SheetLocked[periodKey] = (writes, removals + 1);
        }

        public void OpenAtClose(int periodKey)
            => OpenAtPeriodClose[periodKey] = OpenAtPeriodClose.GetValueOrDefault(periodKey) + 1;
    }
}
