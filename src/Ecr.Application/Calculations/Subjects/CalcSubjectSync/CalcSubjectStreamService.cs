// src/Ecr.Application/Calculations/Subjects/CalcSubjectSync/CalcSubjectStreamService.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Errors;

namespace Ecr.Application.Calculations.Subjects.CalcSubjectSync;

/// <summary>
/// ✎ integ-calc-pi-1 (AC-6): конфігурація потоків розрахунку з PI — читання, створення, зміна (з перевіркою на 20 рядках
/// вʼюхи), постановка синку, стан синку, ланцюг стану й перегляд вʼюхи.
/// </summary>
/// <remarks>
/// Права: перегляд вʼюхи — <see cref="ManagePermission"/>; запис і синк — <see cref="ManagePermission"/> І
/// <see cref="SourceBindingPermission"/> (✎ SRC-4/AZ-4); читання конфігурації, стану й ланцюга —
/// <see cref="CalcSubjectService.ViewPermission"/>, запит потоку в конфігурації — лише з правом інтеграції.
/// ⛔ Жодного імені потоку в коді: усе — з цієї конфігурації.
/// </remarks>
public sealed class CalcSubjectStreamService(
    ICalcSubjectStreamAdminStore admin,
    ICalcSubjectSyncStore syncStore,
    IEnumerable<IExternalTableSource> tables,
    IEnumerable<IExternalEventIdSource> eventIds,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IBackgroundJobScheduler jobs,
    Domain.Abstractions.IClock clock,
    CalcSubjectViewRefresh? views = null,
    ICalcSubjectViewGenerator? viewData = null,
    Integration.SourceCatalogPolicy? catalogPolicy = null,
    Integration.SourceReadGate? readGate = null,
    IUiStringCatalog? strings = null)
{
    private readonly Integration.SourceCatalogPolicy policy =
        catalogPolicy ?? new(TimeSpan.FromSeconds(Integration.SourceCatalogPolicy.DefaultTimeoutSeconds));

    private readonly Integration.SourceReadGate gate = readGate ?? Integration.SourceReadGate.Shared;

    /// <summary>✎ integ-pi-sync-b71 (AC-2): каталог рядків — повідомлення стану синку мовою читача.</summary>
    private readonly IUiStringCatalog? catalog = strings;

    /// <summary>✎ SRC-6: перегляд вʼюхи зайнятий — усі місця читання (процесу чи користувача) зайняті.</summary>
    public const string PreviewBusyKey = "err.ECR-INT-0503.streamPreviewBusy";

    /// <summary>✎ SRC-6: джерело не віддало рядки перегляду/перевірки за межу.</summary>
    public const string PreviewTimeoutKey = "err.ECR-INT-0503.streamPreviewTimeout";

    /// <summary>Право запису конфігурації, синку й перегляду вʼюхи.</summary>
    public const string ManagePermission = "Integration.Manage";

    /// <summary>
    /// ✎ SRC-4/AZ-4 (рішення власника 12.12): право прив'язки джерел до розрахунків — друге, крім
    /// <see cref="ManagePermission"/>, для запису й синку потоку.
    /// </summary>
    public const string SourceBindingPermission = "Calculation.ManageSourceBinding";

    /// <summary>✎ SRC-4/AZ-4: право перегляду джерел — відкриває текст запиту потоку в <see cref="GetAsync"/>.</summary>
    public const string IntegrationViewPermission = "Integration.View";

    /// <summary>Рядків перевірки/перегляду вʼюхи.</summary>
    public const int PreviewRows = 20;

    /// <summary>Вікно перегляду вʼюхи за замовчуванням, днів до «зараз».</summary>
    public const int PreviewDays = 31;

    /// <summary>Ключ: конфігурація потоку неправильна.</summary>
    public const string InvalidKey = "err.ECR-CALC-0422.calcSubjectStreamInvalid";

    /// <summary>
    /// SRC-5: найчастіший дозволений розклад синку потоку. Кожен прохід читає зовнішнє джерело службовим обліковим
    /// записом і ставить перерахунки змінених розрахунків; частіше п'яти хвилин — навантаження на PI й чергу без користі
    /// (дані джерела подієві, не потокові).
    /// </summary>
    public static readonly TimeSpan MinSyncInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// ✎ огляд #1118 LOW-3: ключ читання при перевірці конфігурації — свідомо НЕ <c>Sql:CalcSubject:&lt;код&gt;</c>, щоб
    /// перевизначення з налаштувань сервера не підмінило збережуваний запит. Налаштуванням цей ключ не задається.
    /// </summary>
    public const string ValidateQueryKey = "Sql:CalcSubjectStreamValidate";

    /// <summary>Ключ: код зайнятий.</summary>
    public const string CodeTakenKey = "err.ECR-CALC-0409.calcSubjectCodeTaken";

    /// <summary>D04: the code of a stream does not change after its creation.</summary>
    public const string CodeFixedKey = "err.ECR-CALC-0422.calcSubjectCodeFixed";

    /// <summary>✎ project-window (етап 4, §7.3): дати проєктів прив'язок потоку перетинаються.</summary>
    public const string ProjectOverlapKey = "err.ECR-CALC-0409.calcSubjectStreamProjectOverlap";

    /// <summary>✎ project-window (етап 4, §7.3): проєкти прив'язок потоку в різних часових поясах.</summary>
    public const string ProjectTimeZoneKey = "err.ECR-CALC-0409.calcSubjectStreamProjectTimeZone";

    /// <summary>F198: a stream cannot be a shadow of itself.</summary>
    public const string ShadowOfItselfKey = "err.ECR-CALC-0422.calcSubjectShadowOfItself";

    /// <summary>F198: the chosen calculation is itself a shadow.</summary>
    public const string ShadowOfShadowKey = "err.ECR-CALC-0422.calcSubjectShadowOfShadow";

    /// <summary>F198: the stream has a shadow, so it cannot become one.</summary>
    public const string ShadowHasShadowKey = "err.ECR-CALC-0422.calcSubjectShadowHasShadow";

    /// <summary>F198: the chosen calculation does not exist or is deleted.</summary>
    public const string ShadowBaseMissingKey = "err.ECR-CALC-0422.calcSubjectShadowBaseMissing";

    /// <summary>F198: published datasets read the stream; as a shadow it has no view, and theirs would break.</summary>
    public const string ShadowInDatasetKey = "err.ECR-CALC-0422.calcSubjectShadowInDataset";

    /// <summary>F198: the stream has approved months; as a shadow they would leave the reports.</summary>
    public const string ShadowHasApprovedKey = "err.ECR-CALC-0422.calcSubjectShadowHasApproved";

    /// <summary>F198: the shadow and its calculation have the same approved months; without the mark they would be counted twice.</summary>
    public const string ShadowSameApprovedKey = "err.ECR-CALC-0422.calcSubjectShadowSameApproved";

    /// <summary>F198: the kind of the object in the audit of a change of the mark.</summary>
    public const string ShadowAuditEntityType = "CalcSubject";

    /// <summary>F198: the operation in the audit of a change of the mark.</summary>
    public const string ShadowAuditOperation = "ShadowOf";

    /// <summary>Sources of a Permit view column: the matching fields of <c>rpt.usp_GenerateCalcSubjectViews</c> (Kind 3).</summary>
    private static readonly HashSet<string> PermitViewSources = new(
        ["PermitNumber", "PermitValidFrom", "PermitValidTo", "PermitLabel", "PermitFlagField", "PermitUnknown", "PermitFormValue"],
        StringComparer.OrdinalIgnoreCase);

    /// <summary>Sources of a Service view column: the row fields of <c>rpt.usp_GenerateCalcSubjectViews</c> (Kind 4).</summary>
    private static readonly HashSet<string> ServiceViewSources = new(
        ["RowKey", "EventId", "SourceTime", "RowDate", "PeriodKey", "SubjectCode"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Конфігурація потоку.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ✎ SRC-4/AZ-4: <see cref="CalcSubjectService.ViewPermission"/> відкриває сторінку розрахунку, але не джерело: текст
    /// запиту потоку (імена вʼюх, шляхи AF, умови) бачать лише власники <see cref="IntegrationViewPermission"/> чи
    /// <see cref="ManagePermission"/> — як решту адміністрування джерел. Решта полів (колонки, правила, проєкти) —
    /// опис самого розрахунку, їх показує екран потоку.
    /// </remarks>
    public async Task<CalcSubjectStreamDto> GetAsync(int id, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, CalcSubjectService.ViewPermission, ct).ConfigureAwait(false);
        var dto = await WithOverrideAsync(await admin.LoadAsync(id, ct).ConfigureAwait(false) ?? throw NotStream(id), ct).ConfigureAwait(false);
        return PermissionCheck.IsGranted(profile, IntegrationViewPermission) || PermissionCheck.IsGranted(profile, ManagePermission)
            ? dto
            : dto with { Query = null, QueryOverridden = false };
    }

    /// <summary>Створює потік.</summary>
    /// <param name="config">Конфігурація.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectStreamDto> CreateAsync(CalcSubjectStreamDto config, CancellationToken ct)
    {
        _ = await RequireWriteAsync(ct).ConfigureAwait(false);
        await ValidateAsync(null, config, ct).ConfigureAwait(false);
        var id = await admin.SaveAsync(null, config, ct).ConfigureAwait(false);
        await ApplyScheduleAsync(id, config, ct).ConfigureAwait(false);
        await RefreshViewAsync(id, ct).ConfigureAwait(false);
        return await WithOverrideAsync((await admin.LoadAsync(id, ct).ConfigureAwait(false))!, ct).ConfigureAwait(false);
    }

    /// <summary>Змінює потік цілком.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="config">Конфігурація.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectStreamDto> UpdateAsync(int id, CalcSubjectStreamDto config, CancellationToken ct)
    {
        _ = await RequireWriteAsync(ct).ConfigureAwait(false);
        var stored = await admin.LoadAsync(id, ct).ConfigureAwait(false) ?? throw NotStream(id);
        if (!string.Equals(config.Code?.Trim(), stored.Code, StringComparison.Ordinal))
        {
            // The store never writes the code of a stream that exists: "Saved" with the old code would be untrue.
            throw new BusinessRuleException(
                "ECR-CALC-0422",
                $"The code of stream {stored.Code} cannot be changed.",
                new Dictionary<string, object?> { ["messageKey"] = CodeFixedKey, ["field"] = "code", ["code"] = stored.Code });
        }

        await ValidateAsync(id, config, ct).ConfigureAwait(false);
        await admin.SaveAsync(id, config, ct).ConfigureAwait(false);
        await ApplyScheduleAsync(id, config, ct).ConfigureAwait(false);
        await RefreshViewAsync(id, ct).ConfigureAwait(false);
        return await WithOverrideAsync((await admin.LoadAsync(id, ct).ConfigureAwait(false))!, ct).ConfigureAwait(false);
    }

    /// <summary>Ставить синк потоку: 202 з <c>jobId</c>.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<string> StartSyncAsync(int id, CancellationToken ct)
    {
        var profile = await RequireWriteAsync(ct).ConfigureAwait(false);
        _ = await admin.LoadAsync(id, ct).ConfigureAwait(false) ?? throw NotStream(id);

        // fx-source-entity-active-toggle (огляд #1280): сутність джерела вимкнено — відмова одразу, а не задача, що впаде пізніше.
        if (await syncStore.FindStreamAsync(id, ct).ConfigureAwait(false) is { SourceEntityActive: false } stream)
        {
            throw CalcSubjectSyncHandler.SourceEntityInactive(stream.Subject.Code, stream.ViewName);
        }

        // ✎ integ-pi-sync-b71 (AC-3; live b71: другий клік — друга задача після першої): синк потоку, що чекає чи виконується, —
        // та сама задача; нова не ставиться. ✎ огляд L (MED): пошук і постановка — не одна дія. Вікно між ними — мілісекунди, і
        // друга задача в ньому можлива лише так: інший клієнт поставив задачу І виконавець уже забрав її. Тоді наша стане за нею
        // в чергу — одна, бо постановка зливається з тією, що чекає (UX_JobProgress_Target_Queued), — і нешкідлива: синк
        // ідемпотентний (дельта від водяного знаку й підпису, звірка), а лок джерела не дає двом синкам читати одночасно.
        if (await jobs.FindActiveAsync<ICalcSubjectSyncJob>(CalcSubjectSyncHandler.TargetKey(id), ct).ConfigureAwait(false) is { Length: > 0 } active)
        {
            await jobs.MarkAskedAsync(active, profile.UserId, ct).ConfigureAwait(false);
            return active;
        }

        return await jobs
            .EnqueueCoalescedAsync<ICalcSubjectSyncJob>(
                CalcSubjectSyncHandler.TargetKey(id), new CalcSubjectSyncRequest(id, profile.UserId), ct, profile.UserId)
            .AskedByAsync(jobs, profile.UserId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Стан синку.</summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectSyncStateDto> SyncStateAsync(int id, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, CalcSubjectService.ViewPermission, ct).ConfigureAwait(false);
        var config = await admin.LoadAsync(id, ct).ConfigureAwait(false) ?? throw NotStream(id);
        var links = await admin.ProjectsAsync(id, ct).ConfigureAwait(false);
        var state = await syncStore.FindSyncStateAsync(id, ct).ConfigureAwait(false);
        // ✎ project-window (етап 4c): той самий діапазон, що читає синк, — без архівних проєктів під новими правилами
        // (інакше підпис стану ніколи не збігався б із чинним, і стан показував би «діапазон змінився»).
        var range = SyncRange.Union(StreamFreeze.Readable(links));

        // ✎ integ-pi-sync-own-query: той самий підпис, що пише синк (SyncSignature: діапазон + мітка UTC транспорту + відбиток
        // конфігурації). Раніше тут збирався лише діапазон — для транспорту з міткою UTC «змінився» було істиною завжди.
        // Незавершений помісячний синк того ж підпису — не зміна. Примітки режиму читання запиту (ділиться на місяці чи ні,
        // немає @Modified) рахуються з конфігурації й видно одразу після збереження, ще до синку.
        var stream = await syncStore.FindStreamAsync(id, ct).ConfigureAwait(false);
        var setup = stream is null ? null : await SyncSignature.ForAsync(stream, tables, eventIds, ct).ConfigureAwait(false);
        return new CalcSubjectSyncStateDto(
            config.Id ?? id,
            state?.LastStatus ?? "Never",
            state?.LastSyncAt,
            state?.LastReconcileAt,
            state?.WatermarkModified,
            [.. range.Select(r => new CalcSubjectRangeDto(r.FromUtc, r.ToUtc))],
            state is not null && setup is not null && !SyncSignature.IsCurrent(state.RangeSignature, setup.Signature(range)),
            state?.SourceRows ?? 0,
            state?.DeletedRows ?? 0,
            state?.SkippedDeletes ?? 0,
            state?.DroppedSlots ?? 0,
            state?.ApprovedConflicts ?? 0,
            setup is null ? await LocalizedAsync(state?.Message, ct).ConfigureAwait(false) : setup.Mode.WithNotes(await LocalizedAsync(state?.Message, ct).ConfigureAwait(false)),
            state?.DirtyPeriods ?? [],
            state?.DeferredPeriods ?? []);
    }

    /// <summary>
    /// Ланцюг стану потоку (людина 10.12): джерело → збережені рядки → по проєктах → поза проєктами → періоди → результати.
    /// </summary>
    /// <param name="id">Потік.</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectPipelineDto> PipelineAsync(int id, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, CalcSubjectService.ViewPermission, ct).ConfigureAwait(false);
        // ✎ fx-live-b64-meds (AC-2): розрахунок без потоку — 200 з порожнім ланцюгом, а не 404 (клієнт питає по кожному рядку списку).
        if (await admin.LoadAsync(id, ct).ConfigureAwait(false) is not { } config)
        {
            return new CalcSubjectPipelineDto(id, []);
        }

        // ✎ integ-pi-sync-own-query: крок «Джерело» показує режим читання запиту (ділиться на місяці чи ні) і попередження про
        // @Modified — з конфігурації, тож одразу після збереження потоку.
        var mode = await QueryModeAsync(config, ct).ConfigureAwait(false);

        var links = await admin.ProjectsAsync(id, ct).ConfigureAwait(false);
        var rows = await admin.ReadAllRowsAsync(id, ct).ConfigureAwait(false);
        var state = await syncStore.FindSyncStateAsync(id, ct).ConfigureAwait(false);
        var counts = await admin.PeriodCountsAsync(id, ct).ConfigureAwait(false);

        // ✎ calc-pi-2b (AC-4): крок «Дозвіл» — зіставлено / Unknown permit за полем-прапорцем правила (rpt.v_CalcSubjectRow), і
        // «Звітна вʼюха» — чи є rpt.cs_<Code> для SSRS.
        IReadOnlyList<CalcSubjectPermitCount> permits = viewData is null ? [] : await viewData.PermitCountsAsync(id, ct).ConfigureAwait(false);
        var view = viewData is null ? null : await viewData.ExistingViewAsync(id, ct).ConfigureAwait(false);

        // ✎ project-window (етап 4d, §7.5): лічильники вікна проєкту — лише коли хоч одна прив'язка під новими правилами
        // (StreamEnforcement = 1); без таких кроків у відповіді немає, як доти.
        var window = links.Any(l => l.Enforced) ? await WindowStepsAsync(id, config, links, ct).ConfigureAwait(false) : [];

        var perProject = links.ToDictionary(l => l.ProjectId, _ => 0);
        var outside = 0;
        foreach (var row in rows)
        {
            var values = RowUnpacker.Lookup(CalcSubjectValues.FromJson(row.ValuesJson));
            var projects = ProjectScope.ProjectsOf(row.RowDate, row.SourceTime, values, links);
            if (projects.Count == 0)
            {
                outside++;
            }

            foreach (var p in projects)
            {
                perProject[p]++;
            }
        }

        return new CalcSubjectPipelineDto(
            id,
            [
                new CalcSubjectPipelineStepDto(
                    "source", state?.SourceRows ?? 0, state?.LastStatus ?? "Never", mode.WithNotes(await LocalizedAsync(state?.Message, ct).ConfigureAwait(false))),
                new CalcSubjectPipelineStepDto("stored", rows.Count, null, null),
                .. links.Select(l => new CalcSubjectPipelineStepDto("project", perProject[l.ProjectId], l.ProjectCode, null)),
                new CalcSubjectPipelineStepDto("outsideProjects", outside, OutsideMonths(rows, state, links), null),
                new CalcSubjectPipelineStepDto("deletesSkipped", state?.SkippedDeletes ?? 0, null, null),
                new CalcSubjectPipelineStepDto("slotsDropped", state?.DroppedSlots ?? 0, null, null),
                new CalcSubjectPipelineStepDto("approvedConflicts", state?.ApprovedConflicts ?? 0, null, null),
                .. window,
                new CalcSubjectPipelineStepDto("openPeriods", counts.OpenPeriods, null, null),
                new CalcSubjectPipelineStepDto("calculatedPeriods", counts.CalculatedPeriods, null, null),
                new CalcSubjectPipelineStepDto("approvedPeriods", counts.ApprovedPeriods, null, null),
                new CalcSubjectPipelineStepDto("rejectedRows", counts.Rejected, null, null),
                new CalcSubjectPipelineStepDto("results", counts.ResultRows, null, null),
                .. permits.OrderBy(p => p.PermitFlagField, StringComparer.OrdinalIgnoreCase).SelectMany(p => new[]
                {
                    new CalcSubjectPipelineStepDto("permitMatched", p.Matched, p.PermitFlagField, null),
                    new CalcSubjectPipelineStepDto("permitUnknown", p.Unknown, p.PermitFlagField, p.PermitFlagField is null ? "no permit rule matched" : null),
                }),
                new CalcSubjectPipelineStepDto("reportView", view is null ? 0 : 1, view, view is null ? "rpt view not generated" : null),
            ]);
    }

    /// <summary>
    /// ✎ sync-months-outside-project: months (<c>yyyyMM,…</c>) that have rows or an uncalculated change and lie in no linked project;
    /// <c>null</c> — none.
    /// </summary>
    private static string? OutsideMonths(
        IReadOnlyList<StoredCalcSubjectRow> rows, CalcSubjectSyncStateInfo? state, IReadOnlyList<CalcSubjectProjectLink> links)
    {
        var months = rows.Select(r => r.PeriodKey).OfType<int>().Concat(state?.DirtyPeriods ?? []).Distinct()
            .Where(p => StreamOwner.OutsideProjects(p, links))
            .Order()
            .ToList();
        return months.Count == 0 ? null : string.Join(',', months);
    }

    /// <summary>
    /// ✎ project-window (етап 4d, §7.5): кроки стану потоку під вікном проєкту — <c>withoutProject</c> (рядків у місяцях
    /// без проєкту: не рахуються й не йдуть у звіти; довідковий потік — 0, його рядки у звітах завжди), <c>frozenPeriods</c>
    /// (місяців зі збереженими рядками, заморожених погодженням, закритим вікном чи архівом проєкту) і
    /// <c>deferredChanges</c> (відкритих розбіжностей заморожених місяців — застосуються після розмороження).
    /// </summary>
    private async Task<IReadOnlyList<CalcSubjectPipelineStepDto>> WindowStepsAsync(
        int id, CalcSubjectStreamDto config, IReadOnlyList<CalcSubjectProjectLink> links, CancellationToken ct)
    {
        var heads = await syncStore.ListRowHeadsAsync(id, ct).ConfigureAwait(false);
        var approved = await syncStore.ApprovedPeriodsAsync(id, ct).ConfigureAwait(false);
        var frozen = StreamFreeze.Of(links, clock.UtcNow).With(approved);
        var reference = config.MethodologyId is null && config.RowMethodologies.All(r => r.MethodologyId is null);
        var months = heads.Select(h => h.PeriodKey).Distinct().ToList();
        var orphan = reference ? [] : months.Where(m => StreamOwner.WithoutProject(m, links)).ToHashSet();
        return
        [
            new CalcSubjectPipelineStepDto("withoutProject", heads.Count(h => orphan.Contains(h.PeriodKey)), null, null),
            new CalcSubjectPipelineStepDto("frozenPeriods", months.Count(frozen.Contains), null, null),
            new CalcSubjectPipelineStepDto(
                "deferredChanges", await syncStore.OpenStreamIssueCountAsync(id, ct).ConfigureAwait(false), null, null),
        ];
    }

    /// <summary>Перші рядки вʼюхи джерела за вікно часу (типово — останні <see cref="PreviewDays"/> днів).</summary>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="view">Вʼюха.</param>
    /// <param name="rangeColumn">Колонка часу; <c>null</c> — типова адаптера.</param>
    /// <param name="fromUtc">Від; <c>null</c> — «зараз» мінус вікно.</param>
    /// <param name="toUtc">До; <c>null</c> — «зараз».</param>
    /// <param name="ct">Скасування.</param>
    public async Task<CalcSubjectViewPreviewDto> PreviewAsync(
        int dataSourceId, string view, string? rangeColumn, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        _ = await PermissionCheck.RequireAsync(access, currentUser, ManagePermission, ct).ConfigureAwait(false);
        var transport = await admin.FindTransportAsync(dataSourceId, ct).ConfigureAwait(false)
                        ?? throw Invalid($"Джерела {dataSourceId} не існує.", "dataSourceId");
        var table = await ReadPreviewAsync(transport, dataSourceId, view, rangeColumn, fromUtc, toUtc, ct).ConfigureAwait(false);
        return new CalcSubjectViewPreviewDto(table.Columns, table.Rows, table.Truncated);
    }

    private async Task<ExternalTable> ReadPreviewAsync(
        Domain.Enums.ExternalTransport transport, int dataSourceId, string view, string? rangeColumn, DateTime? fromUtc, DateTime? toUtc,
        CancellationToken ct)
    {
        var table = tables.FirstOrDefault(t => t.Transport == transport);
        var ids = eventIds.FirstOrDefault(t => t.Transport == transport);
        if (table is null || ids is null)
        {
            throw Invalid($"Транспорт {transport} не читає вʼюх.", "dataSourceId");
        }

        var to = toUtc ?? clock.UtcNow;
        var from = fromUtc ?? to.AddDays(-PreviewDays);
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal) { ["PeriodStart"] = from, ["PeriodEnd"] = to };
        var query = ids.ViewQuery(view, rangeColumn ?? ids.DefaultRangeColumn, null);
        return await BoundedAsync(
                dataSourceId, t => table.ReadTableAsync(dataSourceId, "Sql:CalcSubjectPreview", query, parameters, PreviewRows, t), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ fx-calc-streams-live-ready (AC-1): перші рядки ТОГО САМОГО запиту, яким читатиме синк (ключ налаштувань потоку →
    /// збережений запит → типовий запит вʼюхи), — колонки конфігурації перевіряються на ньому, а не на сирій вʼюсі (у ній
    /// немає псевдонімів запиту, напр. <c>ID AS EFID</c>).
    /// </summary>
    private async Task<ExternalTable> ReadStreamPreviewAsync(
        Domain.Enums.ExternalTransport transport, CalcSubjectStreamDto config, string view, CancellationToken ct)
    {
        var table = tables.FirstOrDefault(t => t.Transport == transport);
        var ids = eventIds.FirstOrDefault(t => t.Transport == transport);
        if (table is null || ids is null)
        {
            throw Invalid($"Транспорт {transport} не читає вʼюх.", "dataSourceId");
        }

        var to = clock.UtcNow;
        var parameters = CalcSubjectSyncHandler.QueryParameters(to.AddDays(-PreviewDays), to, CalcSubjectSyncHandler.NoWatermark);
        var fallback = string.IsNullOrWhiteSpace(config.Query)
            ? ids.ViewQuery(view, config.RangeColumn ?? ids.DefaultRangeColumn, null)
            : config.Query.Trim();
        // ✎ огляд #1118 LOW-3: перевіряється ЗБЕРЕЖУВАНИЙ запит, а не перевизначення Sql:CalcSubject:<код> з налаштувань сервера.
        return await BoundedAsync(
                config.DataSourceId, t => table.ReadTableAsync(config.DataSourceId, ValidateQueryKey, fallback, parameters, PreviewRows, t), ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// ✎ integ-pi-sync-b71 (AC-2): повідомлення стану синку — конверт ключа каталогу (тайм-аут місяця, межа синку) мовою читача;
    /// готовий текст і без каталогу — як є.
    /// </summary>
    private Task<string?> LocalizedAsync(string? message, CancellationToken ct)
        => catalog is null ? Task.FromResult(message) : Integration.JobProgressMessageResolver.ResolveAsync(catalog, currentUser.Language, message, ct);

    /// <summary>
    /// ✎ SRC-4/AZ-4 (аудит джерел 2026-12): потік — не лише з'єднання з джерелом. Конфігурація задає методологію, правила
    /// рядків, дозволи й проєкти розрахунку, а синк ставить перерахунки змінених періодів (<c>ICalcSubjectRunJob</c>) —
    /// тобто прив'язує джерело до розрахунку. Тому запис і синк вимагають, крім <see cref="ManagePermission"/>, права
    /// <see cref="SourceBindingPermission"/> (рішення власника 12.12: те саме право, що прив'язки джерел документів):
    /// адміністратор інтеграцій сам по собі не перевизначає розрахунки. Раніше рішенням як навмисне це не записано (D-202 —
    /// про синк реєстру).
    /// </summary>
    private async Task<AccessProfile> RequireWriteAsync(CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireAsync(access, currentUser, ManagePermission, ct).ConfigureAwait(false);
        _ = await PermissionCheck.RequireAsync(access, currentUser, SourceBindingPermission, ct).ConfigureAwait(false);
        return profile;
    }

    /// <summary>
    /// ✎ SRC-6: перегляд і перевірка потоку читали PI напряму — без межі очікування й без стелі одночасних читань, тож кожен
    /// запит (чи збереження) міг тримати потік пулу, доки драйвер не поверне керування. Тепер — той самий
    /// <see cref="Integration.SourceReadGate"/>, що майстер «Add PI data» (спільна стеля процесу, стеля на користувача), і та
    /// сама межа перегляду (не менше <see cref="Integration.SourceObjectCatalogHandler.MinPreviewTimeout"/>). Кодовані й
    /// некодовані відмови адаптера летять як і раніше — змінюються лише «зайнято» і «не відповіло вчасно» (503).
    /// </summary>
    private Task<ExternalTable> BoundedAsync(int dataSourceId, Func<CancellationToken, Task<ExternalTable>> read, CancellationToken ct)
    {
        var timeout = policy.Timeout > Integration.SourceObjectCatalogHandler.MinPreviewTimeout
            ? policy.Timeout
            : Integration.SourceObjectCatalogHandler.MinPreviewTimeout;
        return gate.RunAsync(
            currentUser.UserId,
            timeout,
            policy.Time,
            read,
            refusal => new BusinessRuleException(
                ErrorCodes.SourceUnavailable,
                refusal == Integration.SourceReadRefusal.Busy
                    ? $"Джерело {dataSourceId}: усі місця читання зайняті попередніми переглядами — спробуйте пізніше."
                    : $"Джерело {dataSourceId} не віддало рядки за {(int)timeout.TotalSeconds} с.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = refusal == Integration.SourceReadRefusal.Busy ? PreviewBusyKey : PreviewTimeoutKey,
                    ["dataSourceId"] = dataSourceId,
                    ["timeoutSeconds"] = (int)timeout.TotalSeconds,
                }),
            translateFailures: false,
            ct);
    }

    /// <summary>✎ integ-pi-sync-own-query: режим читання запиту потоку з його конфігурації (як у синку — <see cref="SyncSignature.ForAsync"/>).</summary>
    private async Task<StreamQueryMode> QueryModeAsync(CalcSubjectStreamDto dto, CancellationToken ct)
    {
        var view = await admin.FindViewAsync(dto.DataSourceId, dto.SourceEntityId, ct).ConfigureAwait(false);
        var ids = view is { } found ? eventIds.FirstOrDefault(t => t.Transport == found.Transport) : null;
        var overridden = ids is not null
                         && await ids.HasQueryOverrideAsync(dto.DataSourceId, RunCalcSubjectHandler.QueryKeyPrefix + dto.Code, ct).ConfigureAwait(false);
        return StreamQueryMode.Of(dto.Query, dto.RangeColumn ?? ids?.DefaultRangeColumn ?? string.Empty, dto.ModifiedColumn, overridden);
    }

    /// <summary>✎ огляд #1118 LOW-3: позначка «запит перевизначено налаштуваннями сервера» для екрана.</summary>
    private async Task<CalcSubjectStreamDto> WithOverrideAsync(CalcSubjectStreamDto dto, CancellationToken ct)
    {
        var view = await admin.FindViewAsync(dto.DataSourceId, dto.SourceEntityId, ct).ConfigureAwait(false);
        var ids = view is { } found ? eventIds.FirstOrDefault(t => t.Transport == found.Transport) : null;
        var overridden = ids is not null
                         && await ids.HasQueryOverrideAsync(dto.DataSourceId, RunCalcSubjectHandler.QueryKeyPrefix + dto.Code, ct).ConfigureAwait(false);
        return dto with { QueryOverridden = overridden };
    }

    /// <summary>Перевіряє конфігурацію: обовʼязкове, довідки, cron, колонки — на перших рядках вʼюхи.</summary>
    private async Task ValidateAsync(int? id, CalcSubjectStreamDto config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(config);
        Require(!string.IsNullOrWhiteSpace(config.Code) && config.Code.Trim().Length <= CalcSubject.MaxCodeLength, "code");
        Require(!string.IsNullOrWhiteSpace(config.Name) && config.Name.Trim().Length <= CalcSubject.MaxNameLength, "name");
        Require(config.KeyColumns.Count > 0 && config.KeyColumns.All(k => !string.IsNullOrWhiteSpace(k)), "keyColumns");
        Require(!string.IsNullOrWhiteSpace(config.EventIdColumn), "eventIdColumn");
        Require(Enum.TryParse<CalcSubjectGrain>(config.Grain, true, out _), "grain");
        Require(Enum.TryParse<CalcSubjectUnpackKind>(config.UnpackKind, true, out var unpack), "unpackKind");
        Require(unpack != CalcSubjectUnpackKind.SplitSlots
                || (!string.IsNullOrWhiteSpace(config.UnpackColumnPattern) && !string.IsNullOrEmpty(config.UnpackSeparator) && config.Slots.Count > 0),
            "unpack");
        Require(config.Slots.Select(s => s.Name.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == config.Slots.Count, "slots");
        Require(config.ViewColumns.Select(c => c.ColumnName.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).Count() == config.ViewColumns.Count, "viewColumns");
        Require(config.Projects.Select(p => p.ProjectId).Distinct().Count() == config.Projects.Count, "projects");
        Require(config.ViewColumns.All(c => Enum.TryParse<CalcSubjectViewColumnKind>(c.Kind, true, out var kind) && Enum.IsDefined(kind)), "viewColumns.kind");
        Require(config.ViewColumns.All(ViewSourceKnown), "viewColumns.sourceName");

        // ✎ fx-calc-streams-live-ready (AC-1): власний запит потоку читає межі періоду — без них синк читав би все джерело, а
        // ID-звірка не мала б меж.
        Require(string.IsNullOrWhiteSpace(config.Query) || CalcSubjectSyncHandler.HasPeriodBounds(config.Query), "query");
        Require(config.Projects.All(p => p.OffsetBeforeDays is >= 0 and <= CalcSubjectProject.MaxOffsetDays
                                         && p.OffsetAfterDays is >= 0 and <= CalcSubjectProject.MaxOffsetDays), "projects.offset");
        foreach (var rule in config.RowMethodologies.Concat(config.Projects.SelectMany(p => p.Filter)))
        {
            Require(Enum.TryParse<CalcSubjectRuleOp>(rule.Op, true, out var op) && Enum.IsDefined(op), "rules.op");
            Require(!string.IsNullOrWhiteSpace(rule.Column), "rules.column");
            RuleValue(op, rule.Value);
        }

        foreach (var rule in config.PermitRules)
        {
            Require(Enum.TryParse<CalcSubjectRuleOp>(rule.Op, true, out var op) && Enum.IsDefined(op), "permitRules.op");
            Require(!string.IsNullOrWhiteSpace(rule.PermitFlagField), "permitRules.permitFlagField");
            RuleValue(op, rule.Value);
        }

        if (config.ScheduleCron is { Length: > 0 } cron && !jobs.IsValidCron(cron, out var cronError))
        {
            throw Invalid($"Розклад «{cron}» неправильний: {cronError}", "scheduleCron");
        }

        // SRC-5: Quartz приймає й «* * * * * ?» — синк щосекунди читав би джерело й ставив перерахунки без упину.
        if (config.ScheduleCron is { Length: > 0 } frequent
            && jobs.ShortestCronInterval(frequent.Trim()) is { } shortest && shortest < MinSyncInterval)
        {
            throw Invalid(
                $"Розклад «{frequent}» спрацьовує кожні {shortest.TotalSeconds:0} с — частіше ніж раз на {MinSyncInterval.TotalMinutes:0} хв.",
                "scheduleCron");
        }

        if (await admin.CodeTakenAsync(config.Code.Trim(), id, ct).ConfigureAwait(false))
        {
            throw new BusinessRuleException(
                ErrorCodes.MethodologyConflict,
                $"Код {config.Code} уже зайнятий.",
                new Dictionary<string, object?> { ["messageKey"] = CodeTakenKey, ["code"] = config.Code });
        }

        var view = await admin.FindViewAsync(config.DataSourceId, config.SourceEntityId, ct).ConfigureAwait(false)
                   ?? throw Invalid($"Сутності {config.SourceEntityId} немає в джерелі {config.DataSourceId}.", "sourceEntityId");

        // ✎ calc-pi-2b (AC-L): без методології потоку — правило рядка мусить назвати свою (інакше рядок нічим рахувати).
        Require(config.MethodologyId is not null || config.RowMethodologies.All(r => r.MethodologyId is not null), "methodologyId");
        var methodologies = config.RowMethodologies.Select(r => r.MethodologyId ?? config.MethodologyId).Append(config.MethodologyId)
            .OfType<int>().Distinct().ToList();
        if (await admin.MissingMethodologiesAsync(methodologies, ct).ConfigureAwait(false) is { Count: > 0 } missingM)
        {
            throw Invalid($"Методологій {string.Join(',', missingM)} немає.", "methodologyId");
        }

        if (await admin.MissingProjectsAsync([.. config.Projects.Select(p => p.ProjectId)], ct).ConfigureAwait(false) is { Count: > 0 } missingP)
        {
            throw Invalid($"Проєктів {string.Join(',', missingP)} немає.", "projects");
        }

        await EnsureOneObjectAsync(config, ct).ConfigureAwait(false);

        // Колонки — на перших рядках вʼюхи: назва колонки з конфігурації, якої вʼюха не має, — відмова до запису.
        var preview = await ReadStreamPreviewAsync(view.Transport, config, view.ViewName, ct).ConfigureAwait(false);
        var columns = preview.Columns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var produced = new HashSet<string>(columns, StringComparer.OrdinalIgnoreCase);
        if (unpack == CalcSubjectUnpackKind.SplitSlots)
        {
            var packed = RowUnpacker.Pattern(config.UnpackColumnPattern!);
            Require(preview.Columns.Any(packed), "unpackColumnPattern");
            produced.UnionWith(config.Slots.Select(s => s.Name.Trim()));
            produced.Add(RowUnpacker.SourceColumnName);
        }

        var needed = new List<(string Column, string Field)> { (config.EventIdColumn, "eventIdColumn") };
        needed.AddRange(config.KeyColumns.Select(k => (k, "keyColumns")));
        AddIf(needed, config.ModifiedColumn, "modifiedColumn");
        AddIf(needed, config.RangeColumn, "rangeColumn");
        AddIf(needed, config.DateColumn, "dateColumn");
        AddIf(needed, config.PermitFormColumn, "permitFormColumn");
        needed.AddRange(config.RowMethodologies.Select(r => (r.Column!, "rowMethodologies.column")));
        needed.AddRange(config.Projects.SelectMany(p => p.Filter).Select(r => (r.Column!, "projects.filter.column")));
        needed.AddRange(config.ViewColumns
            .Where(c => Enum.Parse<CalcSubjectViewColumnKind>(c.Kind, true) == CalcSubjectViewColumnKind.Input)
            .Select(c => (c.SourceName, "viewColumns.sourceName")));
        if (needed.FirstOrDefault(n => !produced.Contains(n.Column.Trim())) is { Column: not null } absent)
        {
            throw Invalid(
                string.IsNullOrWhiteSpace(config.Query)
                    ? $"Вʼюха {view.ViewName} не має колонки {absent.Column}."
                    : $"Запит потоку не повертає колонки {absent.Column}.",
                absent.Field);
        }
    }

    /// <summary>
    /// ✎ project-window (етап 4, §7.3; рішення 12-A): «один потік — один об'єкт». Перевіряються лише пари проєктів, де хоча б
    /// один має <c>StreamEnforcement = 1</c> (типово 0 — як доти); довідковий потік — без методології потоку й без
    /// методологій у правилах рядка (рядки не рахуються) — не перевіряється.
    /// </summary>
    private async Task EnsureOneObjectAsync(CalcSubjectStreamDto config, CancellationToken ct)
    {
        var reference = config.MethodologyId is null && config.RowMethodologies.All(r => r.MethodologyId is null);
        if (reference || config.Projects.Count < 2)
        {
            return;
        }

        var projects = await admin.BindingProjectsAsync([.. config.Projects.Select(p => p.ProjectId)], ct).ConfigureAwait(false);
        if (StreamBindingRule.FirstViolation(projects) is not { } violation)
        {
            return;
        }

        var overlap = violation.Kind == StreamBindingViolationKind.DatesOverlap;
        throw new BusinessRuleException(
            ErrorCodes.MethodologyConflict,
            overlap
                ? $"Потік не можна прив'язати до проєктів {violation.First.ProjectCode} і {violation.Second.ProjectCode}: їхні дати перетинаються."
                : $"Потік не можна прив'язати до проєктів {violation.First.ProjectCode} і {violation.Second.ProjectCode}: вони в різних часових поясах.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = overlap ? ProjectOverlapKey : ProjectTimeZoneKey,
                ["field"] = "projects",
                ["projectA"] = violation.First.ProjectCode,
                ["projectB"] = violation.Second.ProjectCode,
            });
    }

    private async Task RefreshViewAsync(int id, CancellationToken ct)
    {
        if (views is not null)
        {
            _ = await views.RefreshAsync(id, ct).ConfigureAwait(false);
        }
    }

    private async Task ApplyScheduleAsync(int id, CalcSubjectStreamDto config, CancellationToken ct)
    {
        var payload = new CalcSubjectSyncRequest(id);

        // fx-source-entity-active-toggle (огляд #1280): потік вимкненої сутності не ставиться — його поставить увімкнення сутності.
        var sourceActive = await syncStore.FindStreamAsync(id, ct).ConfigureAwait(false) is not { SourceEntityActive: false };
        if (sourceActive && config.IsActive && !string.IsNullOrWhiteSpace(config.ScheduleCron))
        {
            await jobs.ScheduleAsync<ICalcSubjectSyncJob>(config.ScheduleCron.Trim(), payload, ct).ConfigureAwait(false);
        }
        else
        {
            await jobs.UnscheduleAsync<ICalcSubjectSyncJob>(payload, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// fx-stream-clone-viewcolumns-422: the source of a non-Input view column is not a column of the stream rows. Output names a
    /// methodology output; Permit and Service name the fixed fields that <c>rpt.usp_GenerateCalcSubjectViews</c> knows (the same
    /// lists as there). Input is checked against the first rows of the stream query.
    /// </summary>
    private static bool ViewSourceKnown(CalcSubjectViewColumnDto column)
        => !string.IsNullOrWhiteSpace(column.SourceName)
           && Enum.Parse<CalcSubjectViewColumnKind>(column.Kind, true) switch
           {
               CalcSubjectViewColumnKind.Permit => PermitViewSources.Contains(column.SourceName.Trim()),
               CalcSubjectViewColumnKind.Service => ServiceViewSources.Contains(column.SourceName.Trim()),
               _ => true,
           };

    private static void AddIf(List<(string, string)> list, string? column, string field)
    {
        if (!string.IsNullOrWhiteSpace(column))
        {
            list.Add((column, field));
        }
    }

    private static void RuleValue(CalcSubjectRuleOp op, string? value)
    {
        try
        {
            CalcSubjectRules.Require(op, value);
        }
        catch (ArgumentException ex)
        {
            throw Invalid(ex.Message, "rules.value");
        }
    }

    private static void Require(bool ok, string field)
    {
        if (!ok)
        {
            throw Invalid($"Поле {field} потоку заповнено неправильно.", field);
        }
    }

    private static BusinessRuleException Invalid(string message, string field)
        => new(
            ErrorCodes.MethodologyInvalid,
            message,
            new Dictionary<string, object?> { ["messageKey"] = InvalidKey, ["field"] = field });

    private static NotFoundException NotStream(int id)
        => new(
            ErrorCodes.MethodologyVersionNotFound,
            $"Потоку розрахунку {id} не існує.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = CalcSubjectSyncHandler.NotStreamKey,
                ["calcSubjectId"] = id.ToString(CultureInfo.InvariantCulture),
            });
}

/// <summary>Конфігурація потоку (DESIGN calc-universal-pi §2).</summary>
/// <param name="Id">Id; при створенні — <c>null</c>.</param>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва.</param>
/// <param name="DataSourceId">Джерело.</param>
/// <param name="SourceEntityId">Сутність джерела (вʼюха).</param>
/// <param name="KeyColumns">Колонки ключа рядка.</param>
/// <param name="DateColumn">Колонка дати рядка.</param>
/// <param name="MethodologyId">Методологія за замовчуванням; ✎ calc-pi-2b (AC-L) <c>null</c> — довідковий потік (рядки без розрахунку) або методологія лише з правил рядка.</param>
/// <param name="Grain">Event, Day, Month.</param>
/// <param name="IsActive">Активний.</param>
/// <param name="EventIdColumn">Колонка ID події.</param>
/// <param name="ModifiedColumn">Колонка водяного знаку.</param>
/// <param name="RangeColumn">Колонка часу діапазону.</param>
/// <param name="ScheduleCron">Розклад синку.</param>
/// <param name="PermitFormColumn">Колонка форми дозволу.</param>
/// <param name="PermitTypeCode">Тип дозволу.</param>
/// <param name="UnpackKind">None, SplitSlots.</param>
/// <param name="UnpackColumnPattern">Шаблон колонок.</param>
/// <param name="UnpackSeparator">Роздільник.</param>
/// <param name="UnpackDropWithoutSeparator">Відкидати значення без роздільника.</param>
/// <param name="UnpackKeySlots">Ключові слоти через <c>;</c>.</param>
/// <param name="Slots">Слоти.</param>
/// <param name="RowMethodologies">Правила методології.</param>
/// <param name="PermitRules">Правила дозволу.</param>
/// <param name="ViewColumns">Колонки вигляду.</param>
/// <param name="Projects">Звʼязки з проєктами.</param>
/// <param name="Query">Запит рядків потоку: один SELECT з межами <c>@PeriodStart</c>/<c>@PeriodEnd</c>, зберігається в <c>calc.CalcSubject.SourceQuery</c>; <c>null</c> — типовий запит вʼюхи (fx-calc-streams-live AC-1).</param>
/// <param name="QueryOverridden">Лише читання: запит перевизначено ключем налаштувань сервера <c>Sql:CalcSubject:&lt;код&gt;</c> — синк читає його, а не <c>Query</c> (огляд #1118 LOW-3).</param>
/// <param name="ShadowOfCode">Read only: the code of that calculation.</param>
public sealed record CalcSubjectStreamDto(
    int? Id,
    string Code,
    string Name,
    int DataSourceId,
    int SourceEntityId,
    IReadOnlyList<string> KeyColumns,
    string? DateColumn,
    int? MethodologyId,
    string Grain,
    bool IsActive,
    string EventIdColumn,
    string? ModifiedColumn,
    string? RangeColumn,
    string? ScheduleCron,
    string? PermitFormColumn,
    string? PermitTypeCode,
    string UnpackKind,
    string? UnpackColumnPattern,
    string? UnpackSeparator,
    bool UnpackDropWithoutSeparator,
    string? UnpackKeySlots,
    IReadOnlyList<CalcSubjectSlotDto> Slots,
    IReadOnlyList<CalcSubjectRuleDto> RowMethodologies,
    IReadOnlyList<CalcSubjectPermitRuleDto> PermitRules,
    IReadOnlyList<CalcSubjectViewColumnDto> ViewColumns,
    IReadOnlyList<CalcSubjectProjectLinkDto> Projects,
    string? Query = null,
    bool QueryOverridden = false,
    string? ShadowOfCode = null)
{
    private int? _shadowOfId;
    private bool _shadowOfIdSpecified;

    /// <summary>The calculation this stream repeats only to compare the numbers; none - an ordinary stream.</summary>
    /// <remarks>
    /// Not a parameter of the constructor on purpose: <c>System.Text.Json</c> calls the init accessor only for a field that was sent, <c>null</c>
    /// included, so "not sent" (the mark stays) is not "sent empty" (the mark is taken off) - <see cref="ShadowOfIdSpecified"/>.
    /// </remarks>
    public int? ShadowOfId
    {
        get => _shadowOfId;
        init
        {
            _shadowOfId = value;
            _shadowOfIdSpecified = true;
        }
    }

    /// <summary>Whether <see cref="ShadowOfId"/> was sent, empty or not.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ShadowOfIdSpecified => _shadowOfIdSpecified;
}

/// <summary>Слот.</summary>
/// <param name="Name">Ім'я.</param>
/// <param name="DataType">Text, Number, Date.</param>
public sealed record CalcSubjectSlotDto(string Name, string DataType);

/// <summary>Правило (методології чи фільтра проєкту).</summary>
/// <param name="Column">Колонка.</param>
/// <param name="Op">Equals, StartsWith, Contains, IsEmpty, Any.</param>
/// <param name="Value">Значення.</param>
/// <param name="MethodologyId">Методологія (правило методології); <c>null</c> — методологія потоку.</param>
public sealed record CalcSubjectRuleDto(string? Column, string Op, string? Value, int? MethodologyId = null);

/// <summary>Правило дозволу.</summary>
/// <param name="Op">Операція над колонкою форми.</param>
/// <param name="Value">Значення.</param>
/// <param name="PermitFlagField">Поле-прапорець дозволу.</param>
public sealed record CalcSubjectPermitRuleDto(string Op, string? Value, string PermitFlagField);

/// <summary>Колонка вигляду.</summary>
/// <param name="Kind">Input, Output, Permit, Service.</param>
/// <param name="SourceName">Колонка рядка / вихід методології.</param>
/// <param name="ColumnName">Ім'я колонки вигляду.</param>
/// <param name="DataType">Text, Number, Date.</param>
/// <param name="IsVisible">Видима.</param>
public sealed record CalcSubjectViewColumnDto(string Kind, string SourceName, string ColumnName, string DataType, bool IsVisible);

/// <summary>Звʼязок із проєктом.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="OffsetBeforeDays">Зміщення до початку, днів.</param>
/// <param name="OffsetAfterDays">Зміщення після кінця (понад пільговий строк проєкту), днів.</param>
/// <param name="Filter">Фільтр обʼєкта; порожньо — усі рядки.</param>
public sealed record CalcSubjectProjectLinkDto(int ProjectId, short OffsetBeforeDays, short OffsetAfterDays, IReadOnlyList<CalcSubjectRuleDto> Filter);

/// <summary>Інтервал діапазону синку.</summary>
/// <param name="FromUtc">Від.</param>
/// <param name="ToUtc">До (виключно).</param>
public sealed record CalcSubjectRangeDto(DateTime FromUtc, DateTime ToUtc);

/// <summary>Стан синку.</summary>
/// <param name="SubjectId">Потік.</param>
/// <param name="LastStatus">Never, Succeeded, Failed.</param>
/// <param name="LastSyncAt">Останній синк.</param>
/// <param name="LastReconcileAt">Остання звірка.</param>
/// <param name="WatermarkModified">Водяний знак.</param>
/// <param name="Range">Чинний діапазон (з проєктів).</param>
/// <param name="RangeChanged">Діапазон змінився після останнього синку — наступний читатиме повністю.</param>
/// <param name="SourceRows">Рядків у діапазоні.</param>
/// <param name="DeletedRows">Видалено останнім синком.</param>
/// <param name="SkippedDeletes">Пропущено видалень (накопичувально).</param>
/// <param name="DroppedSlots">Відкинуто слотів.</param>
/// <param name="ApprovedConflicts">Змін у погоджених періодах.</param>
/// <param name="Message">Повідомлення.</param>
/// <param name="DirtyPeriods">review MED-1: змінені періоди, прогін яких ще не поставлено (наступний синк поставить).</param>
/// <param name="DeferredPeriods">review MED-4: погоджені періоди зі змінами джерела — підхопляться після повторного відкриття.</param>
public sealed record CalcSubjectSyncStateDto(
    int SubjectId,
    string LastStatus,
    DateTime? LastSyncAt,
    DateTime? LastReconcileAt,
    DateTime? WatermarkModified,
    IReadOnlyList<CalcSubjectRangeDto> Range,
    bool RangeChanged,
    int SourceRows,
    int DeletedRows,
    int SkippedDeletes,
    int DroppedSlots,
    int ApprovedConflicts,
    string? Message,
    IReadOnlyList<int> DirtyPeriods,
    IReadOnlyList<int> DeferredPeriods);

/// <summary>Ланцюг стану потоку.</summary>
/// <param name="SubjectId">Потік.</param>
/// <param name="Steps">Кроки.</param>
public sealed record CalcSubjectPipelineDto(int SubjectId, IReadOnlyList<CalcSubjectPipelineStepDto> Steps);

/// <summary>Крок ланцюга.</summary>
/// <param name="Step">source, stored, project, outsideProjects, deletesSkipped, slotsDropped, approvedConflicts, (✎ project-window 4d, лише під новими правилами потоків: withoutProject, frozenPeriods, deferredChanges), openPeriods, calculatedPeriods, approvedPeriods, rejectedRows, results; ✎ calc-pi-2b: permitMatched, permitUnknown (Label — поле-прапорець; <c>null</c> — жодне правило не збіглося), reportView (Label — ім'я вʼюхи rpt.cs_*).</param>
/// <param name="Count">Кількість.</param>
/// <param name="Label">Підпис (код проєкту, стан джерела; outsideProjects — the months, <c>yyyyMM,…</c>).</param>
/// <param name="Message">Повідомлення.</param>
public sealed record CalcSubjectPipelineStepDto(string Step, int Count, string? Label, string? Message);

/// <summary>Перегляд вʼюхи.</summary>
/// <param name="Columns">Колонки.</param>
/// <param name="Rows">Рядки.</param>
/// <param name="Truncated">Є ще рядки.</param>
public sealed record CalcSubjectViewPreviewDto(IReadOnlyList<string> Columns, IReadOnlyList<IReadOnlyList<object?>> Rows, bool Truncated);
