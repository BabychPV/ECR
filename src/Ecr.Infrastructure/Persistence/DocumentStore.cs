using System.Globalization;
using System.Linq.Expressions;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IDocumentStore"/> над <see cref="EcrDbContext"/>.</summary>
public sealed class DocumentStore(
    EcrDbContext db,
    Microsoft.Extensions.Caching.Memory.IMemoryCache? staleCache = null,
    Ecr.Domain.Abstractions.IClock? staleClock = null,
    StaleCountsEpoch? staleEpoch = null,
    Microsoft.Extensions.Logging.ILogger<DocumentStore>? staleLog = null,
    Microsoft.Extensions.DependencyInjection.IServiceScopeFactory? staleScopeFactory = null,
    IDependencyGraphProvider? graph = null,
    DocumentDependencies.FormulaMentionCache? mentions = null,
    IRowExclusion? exclusion = null) : IDocumentStore
{
    /// <summary>Стеля карти періоду; у тестах зменшується, щоб довести деградацію без 200 тис. документів.</summary>
    internal int StaleMapMaxDocuments { get; init; } = StaleResultsMapCache.DefaultMaxDocuments;

    /// <summary>Карта застарілості періоду (LP-45, етап 2): кеш - якщо його передано.</summary>
    private StaleResultsMapCache StaleMap => new(db, staleCache, staleClock, staleEpoch, staleLog, StaleMapMaxDocuments, staleScopeFactory);

    /// <summary>Правило «усі аркуші групи обов'язкові».</summary>
    private const byte RequiresAll = 0;

    /// <summary>Правило «хоча б один аркуш групи».</summary>
    private const byte RequiresOne = 1;

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ `DAT-09`. Перед додаванням відчіплюється ПОПЕРЕДНІЙ документ, що
    /// лишився в трекері як <c>Added</c>. Це рівно шлях повтору після
    /// програної гонитви за <c>UQ_Document</c>: невдалий <c>SaveChanges</c>
    /// НЕ прибирає сутність із трекера, тож наступний <c>SaveChanges</c> у
    /// тому самому запиті повторив би ТОЙ САМИЙ конфліктний <c>INSERT</c> із
    /// тим самим ключем — скільки б ключів обробник не підбирав.
    ///
    /// ⚠ Аркуші складу відчіплюються ЯВНО: EF не відчіплює залежних разом із
    /// принципалом, і вони лишилися б <c>Added</c> із посиланням на сутність,
    /// якої в трекері вже немає (помилка зовнішнього ключа замість
    /// повторної вставки).
    ///
    /// ⚠ Область — один HTTP-запит (сховище <c>Scoped</c>), і в ньому
    /// створюється РІВНО один документ. Тому «попередній доданий документ»
    /// не може бути чиєюсь чужою незбереженою роботою.
    /// </remarks>
    public Task AddAsync(Document document, CancellationToken ct)
    {
        foreach (var stale in db.ChangeTracker.Entries<Document>()
                     .Where(e => e.State == EntityState.Added)
                     .ToList())
        {
            // ⚠ Знімок списку, а не сам список: відчеплення аркуша тягне
            // fixup EF, який ВИЛУЧАЄ його з навігації принципала — обхід
            // по живій колекції падає «Collection was modified».
            foreach (var sheet in stale.Entity.Sheets.ToList())
            {
                db.Entry(sheet).State = EntityState.Detached;
            }

            stale.State = EntityState.Detached;
        }

        db.Documents.Add(document);
        return Task.CompletedTask;
    }

    /// <summary>
    /// RPT-STABLE Part B: рідка карта «період → версія» для проєктів зі шкалою з кількох сегментів: лише періоди, версія яких
    /// відрізняється від чинної. Проєкт з одним сегментом (або без шкали) у результат не потрапляє.
    /// </summary>
    /// <remarks>
    /// ✎ B74 P3 (D-576): шкала — ПАРИ проєкт × шаблон документа (ключ результату — пара): у проєкті з кількома шаблонами
    /// рядки іншого шаблону не змішуються з цим, а «чинна» — версія пари (<c>doc.ProjectTemplate</c>); документ без
    /// шаблону (<c>NULL</c>) — основний шаблон, як доти.
    /// </remarks>
    private async Task<Dictionary<(int ProjectId, int? TemplateId), IReadOnlyDictionary<string, string>>> VersionByPeriodAsync(
        IReadOnlyCollection<(int ProjectId, int? TemplateId)> keys, CancellationToken ct)
    {
        var result = new Dictionary<(int ProjectId, int? TemplateId), IReadOnlyDictionary<string, string>>();
        var ids = keys.Select(k => k.ProjectId).Distinct().ToList();
        var entries = await db.ProjectTemplateVersions
            .AsNoTracking()
            .Where(t => ids.Contains(t.ProjectId))
            .Select(t => new { t.ProjectId, t.TemplateId, t.FromPeriodKey, t.TemplateVersionId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var key in keys.Distinct())
        {
            var group = entries
                .Where(e => e.ProjectId == key.ProjectId && (key.TemplateId == null || e.TemplateId == key.TemplateId))
                .ToList();
            if (group.Count <= 1)
            {
                continue;
            }

            var line = group.OrderBy(e => e.FromPeriodKey).Select(e => new TimelineEntry(e.FromPeriodKey, e.TemplateVersionId)).ToList();
            var current = await db.ProjectTemplates.AsNoTracking()
                              .Where(pt => pt.ProjectId == key.ProjectId && pt.TemplateId == key.TemplateId)
                              .Select(pt => (int?)pt.CurrentTemplateVersionId)
                              .FirstOrDefaultAsync(ct).ConfigureAwait(false)
                          ?? await db.Projects.AsNoTracking()
                              .Where(p => p.Id == key.ProjectId).Select(p => p.TemplateVersionId).FirstAsync(ct).ConfigureAwait(false);
            var periodKeys = await db.Periods.AsNoTracking()
                .Where(p => p.ProjectId == key.ProjectId).OrderBy(p => p.PeriodKeyValue).Select(p => p.PeriodKeyValue)
                .ToListAsync(ct).ConfigureAwait(false);
            var differing = periodKeys
                .Select(k => (Key: k, Version: ProjectVersionTimeline.VersionOf(line, k, current)))
                .Where(x => x.Version != current)
                .ToList();
            if (differing.Count == 0)
            {
                continue;
            }

            var versionIds = differing.Select(x => x.Version).Distinct().ToList();
            var labels = await db.TemplateVersions.AsNoTracking()
                .Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, v => v.Version, ct).ConfigureAwait(false);
            result[key] = differing.ToDictionary(
                x => x.Key.ToString(System.Globalization.CultureInfo.InvariantCulture),
                x => labels.GetValueOrDefault(x.Version, x.Version.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                StringComparer.Ordinal);
        }

        return result;
    }

    /// <inheritdoc />
    public Task<DocumentSummary?> FindAsync(long documentId, PeriodKeyFilter period, CancellationToken ct)
        => FindAsync(documentId, period, withStaleness: true, ct);

    /// <inheritdoc />
    public Task<DocumentSummary?> FindWithoutStalenessAsync(long documentId, PeriodKeyFilter period, CancellationToken ct)
        => FindAsync(documentId, period, withStaleness: false, ct);

    private async Task<DocumentSummary?> FindAsync(long documentId, PeriodKeyFilter period, bool withStaleness, CancellationToken ct)
    {
        // ✎ B147: період картки для режиму погодження; без періоду (0) значення не використовується.
        var modePeriod = period.Value ?? 0;

        var document = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new
            {
                d.Id, d.ProjectId, d.BusinessKey, d.CreatedAt, d.NameL10n, d.CreatedByUserId,
                // ✎ B147 (B75): режим погодження версії документа ЗА ПЕРІОД картки — те саме правило версії, що в переліку
                // (`WorkflowNoneScope`) і `GetWorkflowModeForPeriodAsync`: власний шаблон документа першим. У тому самому запиті.
                PeriodMode = db.TemplateVersions
                    .Where(v => v.Id == (d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, modePeriod)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, modePeriod)))
                    .Select(v => (WorkflowMode?)v.WorkflowMode)
                    .FirstOrDefault(),
                // EA-C: стан проєкту для canManageEditAccess — у тому самому запиті (без додаткового роундтрипу).
                ProjectReadOnly = db.Projects.Where(p => p.Id == d.ProjectId)
                    .Select(p => p.Status == ProjectStatus.Archived || p.IsArchiving).FirstOrDefault(),
                // ✎ PSS-19a: стан проєкту — у тому самому запиті; сторінка документа більше не читає заради нього
                // увесь перелік проєктів. (ProjectStatus?) — null, якщо проєкту немає.
                ProjectStatus = db.Projects.Where(p => p.Id == d.ProjectId).Select(p => (ProjectStatus?)p.Status).FirstOrDefault(),
                // D-12: картка читає «коли й ким змінено» так само, як перелік (`ListAsync`); раніше ці поля тут
                // не вибирались, і картка віддавала `null` усім. Звуженому читачеві їх знімає R-7 (`DocumentSheetVisibility.For`).
                d.ModifiedAt,
                // RC15: версія шаблону - у тому самому запиті (без додаткового роундтрипу).
                // ✎ B74 P3 (D-576): чинна версія ШАБЛОНУ ДОКУМЕНТА (пара doc.ProjectTemplate); без пари — версія проєкту, як доти.
                TemplateVersion = db.TemplateVersions
                    .Where(v => v.Id == (db.ProjectTemplates
                                             .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                             .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                         ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault()))
                    .Select(v => v.Version)
                    .FirstOrDefault(),
                // D-474: розкладка тієї самої версії - у тому самому запиті; ✎ B75: разом із режимом погодження (одне читання).
                VersionFacts = db.TemplateVersions
                    .Where(v => v.Id == (db.ProjectTemplates
                                             .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                             .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                         ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault()))
                    .Select(v => new { Layout = (TemplateLayout?)v.Layout, Mode = (WorkflowMode?)v.WorkflowMode })
                    .FirstOrDefault(),
                // ✎ B2 L1 (знахідка 3): розкладка версії документа ЗА ПЕРІОД картки — після переносу «з місяця» зі зміною
                // розкладки («по місяцях» → «рік») минулі роки відкриваються у СВОЇЙ розкладці. Без періоду (0) — `null`:
                // тоді розкладка типової версії (`VersionFacts.Layout`), як і доти. У тому самому запиті.
                PeriodLayout = modePeriod == 0
                    ? null
                    : db.TemplateVersions
                        .Where(v => v.Id == (d.TemplateId == null
                            ? EcrDbContext.VersionOf(d.ProjectId, modePeriod)
                            : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, modePeriod)))
                        .Select(v => (TemplateLayout?)v.Layout)
                        .FirstOrDefault(),
                // ✎ RPT-STABLE Part B: ознака «кілька версій за періодами» - у тому самому запиті (без зайвого звернення).
                // ✎ B74 P3: лише рядки шкали шаблону документа.
                Multi = db.ProjectTemplateVersions.Any(t => t.ProjectId == d.ProjectId
                    && (d.TemplateId == null || t.TemplateId == d.TemplateId)
                    && t.TemplateVersionId != (db.ProjectTemplates
                                                   .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                                   .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                               ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault())),
                // ✎ B74 P3 (D-576): шаблон документа — колонка «Template» переліку й картка.
                TemplateCode = db.Templates.Where(t => t.Id == d.TemplateId).Select(t => t.Code).FirstOrDefault(),
                d.TemplateId,
                // AN-63: періодичність проєкту - підзапит у тому самому запиті (без додаткового роундтрипу); (PeriodKind?) - null, якщо проєкту немає.
                ProjectPeriodKind = db.Projects.Where(p => p.Id == d.ProjectId).Select(p => (PeriodKind?)p.PeriodKind).FirstOrDefault(),
                ModifiedBy = db.Users.Where(u => u.Id == d.ModifiedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                Owner =db.Users.Where(u => u.Id == d.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                // К6: «хто затвердив» - у тому самому запиті (без додаткового роундтрипу).
                Approver = db.Users.Where(u => u.Id ==
                    (db.ApprovalEvents
                        .Where(e => e.DocumentId == d.Id && e.ByUserId != null
                                    && (e.Action == Domain.Entities.Workflow.ApprovalAction.Approve
                                        || e.Action == Domain.Entities.Workflow.ApprovalAction.ApproveStep)
                                    && (!db.ApprovalEvents.Any(r => r.DocumentId == d.Id && r.At >= e.At
                                        && (r.Action == Domain.Entities.Workflow.ApprovalAction.Reject
                                            || r.Action == Domain.Entities.Workflow.ApprovalAction.Reopen
                                            || r.Action == Domain.Entities.Workflow.ApprovalAction.Recall))))
                        .OrderByDescending(e => e.At)
                        .Select(e => e.ByUserId)
                        .FirstOrDefault()
                    ?? db.ApprovalStates
                        .Where(a => a.DocumentId == d.Id && a.Status == DocumentStatus.Approved && a.ApprovedByUserId != null)
                        .OrderByDescending(a => a.ApprovedAt)
                        .Select(a => a.ApprovedByUserId)
                        .FirstOrDefault()))
                .Select(u => u.DisplayName).FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (document is null)
        {
            return null;
        }

        var sheetCount = await db.DocumentSheets
            .CountAsync(s => s.DocumentId == documentId && s.IsIncluded, ct)
            .ConfigureAwait(false);

        // ✎ B147 (B75): з періодом — режим версії ЗА ПЕРІОД; без періоду — типової версії проєкту, як і доти.
        var workflowMode = period.Value is null
            ? document.VersionFacts?.Mode
            : document.PeriodMode ?? WorkflowMode.SubmitApprove;

        var sheets = await StatesAsync(documentId, period, ct).ConfigureAwait(false);
        if (workflowMode == WorkflowMode.None)
        {
            // Версія без подання й затвердження: старі стани аркушів (перенос версії) не діють — як у переліку.
            sheets = WithoutApprovalStates(sheets);
        }

        sheets = await MarkRecalculatedAfterSubmissionAsync(documentId, period, sheets, ct).ConfigureAwait(false);
        sheets = await MarkRecalculatedAfterInputClosedAsync(documentId, period, sheets, ct).ConfigureAwait(false);
        var late = await LateEditsBatchAsync([documentId], period, ct).ConfigureAwait(false);
        var included = await IncludedCodesBatchAsync([documentId], period, ct).ConfigureAwait(false);
        // ⛔ Картка одного документа - ВУЗЬКИЙ запит по одному id (форма для набору, StaleResultsByIdsQuery), а НЕ карта періоду:
        // після кожного PATCH кеш карти холодний, і повний запит періоду заради одного документа - зайвий.
        // ✎ LAND-YEAR B24: річна розкладка — картка показує рік (перегляд = якір), а результати методологій і правки
        // місячних входів лежать у місяцях-власниках: застарілість — АБО за 12 місяцями, «відколи» — найраніший момент.
        // ✎ B2 L1 (знахідка 3): розкладка версії ПЕРІОДУ картки; версії періоду немає (чи період не вказано) — типової версії.
        var templateLayout = document.PeriodLayout ?? document.VersionFacts?.Layout;
        var stale = !withStaleness
            ? null
            : templateLayout == TemplateLayout.YearWithMonthColumns
              && document.ProjectPeriodKind == PeriodKind.Monthly
              && period.Value is { } viewKey
            ? await StaleResultsYearCardAsync(documentId, document.ProjectId, viewKey / 100, ct).ConfigureAwait(false)
            : await StaleResultsDirectAsync([documentId], period, ct).ConfigureAwait(false);

        // ✎ L7c (F13 AU до L7ab): картка документа «рік» несе діючі винятки «місяць відкрито для документа» за рік
        // перегляду — банер сторінки показує КОЖЕН відкритий місяць року, а не лише якір. Той самий предикат, що в
        // переліку (`ActiveReopens`); один вузький запит лише для річної розкладки, місячна картка — як і доти (`null`).
        IReadOnlyList<DocumentReopenedPeriod>? reopened = null;
        if (templateLayout == TemplateLayout.YearWithMonthColumns && period.Value is { } yearViewKey)
        {
            var year = yearViewKey / 100;
            var all = await ReopenedPeriodsBatchAsync([documentId], new DocumentListFilter(null, null), ct).ConfigureAwait(false);
            reopened = [.. (all.GetValueOrDefault(documentId) ?? []).Where(r => r.PeriodKey / 100 == year)];
        }

        return new DocumentSummary(
            document.Id, document.ProjectId, document.BusinessKey, document.CreatedAt, sheetCount,
            ToStateMap(sheets), document.NameL10n,
            ModifiedAt: document.ModifiedAt, ModifiedByDisplayName: document.ModifiedBy,
            HasLateEdits: late.Contains(documentId),
            Sheets: sheets, IncludedSheetCodes: included.GetValueOrDefault(documentId),
            OwnerDisplayName: document.Owner,
            ApproverDisplayName: document.Approver,
            ResultsStale: stale is null ? null : stale.ContainsKey(documentId),
            ResultsStaleSince: stale?.GetValueOrDefault(documentId),
            TemplateVersion: document.TemplateVersion,
            TemplateVersionByPeriod: document.Multi
                ? (await VersionByPeriodAsync([(document.ProjectId, document.TemplateId)], ct).ConfigureAwait(false))
                    .GetValueOrDefault((document.ProjectId, document.TemplateId))
                : null,
            OwnerUserId: document.CreatedByUserId,
            ProjectIsReadOnly: document.ProjectReadOnly,
            PeriodKind: document.ProjectPeriodKind?.ToString(),
            TemplateLayout: templateLayout?.ToString(),
            ReopenedPeriods: reopened,
            WorkflowMode: workflowMode?.ToString(),
            ProjectStatus: document.ProjectStatus?.ToString(),
            TemplateCode: document.TemplateCode)
        {
            TemplateId = document.TemplateId,
        };
    }

    /// <summary>
    /// ✎ B147 (B75): аркуші документа версії без подання й затвердження — усі <c>Draft</c>: старі стани
    /// <c>wf.ApprovalState</c> (лишилися після переносу версії) для такої версії нічого не означають (B138), а замок
    /// редагування (<c>SheetEditGate</c>) бачить такий аркуш чернеткою. Одне місце для картки й рядка переліку.
    /// </summary>
    private static IReadOnlyList<DocumentSheetState> WithoutApprovalStates(IReadOnlyList<DocumentSheetState> sheets)
        => [.. sheets.Select(s => s with { State = nameof(DocumentStatus.Draft) })];

    /// <summary>
    /// ✎ recalc-window (рішення людини 12.12, план «вікно проєкту» §6 п. 4): позначка «перераховано після закриття вводу» —
    /// чернетка (не поданий і не затверджений аркуш), чиї числа перерахунок змінив у місяці, закритому для вводу.
    /// </summary>
    /// <remarks>
    /// ⚠ Окремого стовпця немає навмисно, як і для позначки поданих: факт лежить у журналі (<c>aud.StructureChange</c>,
    /// <c>SheetRecalc/RecalculatedAfterInputClosed</c>, пише <c>RecalculationJob</c> і каскад формул). Один запит на картку
    /// (GET документа за період) і лише коли є хоч один не поданий і не затверджений аркуш; шлях правки комірки картку
    /// не читає.
    /// </remarks>
    private async Task<IReadOnlyList<DocumentSheetState>> MarkRecalculatedAfterInputClosedAsync(
        long documentId, PeriodKeyFilter period, IReadOnlyList<DocumentSheetState> sheets, CancellationToken ct)
    {
        // A sheet settled in the month of the card may be a draft in another closed month of the year: the query looks at the state of each month.
        if (period.Value is not { } periodKey || sheets.Count == 0)
        {
            return sheets;
        }

        var marks = (await RecalculatedAfterSubmissionMark.InputClosedMarksAsync(db, documentId, periodKey / 100, ct).ConfigureAwait(false))
            .ToLookup(m => m.Code, m => new InputClosedMark(m.PeriodKey, m.Kind, m.CausePeriodKey), StringComparer.Ordinal);
        return marks.Count == 0 ? sheets : [.. sheets.Select(s => marks.Contains(s.Code)
            ? s with { RecalculatedAfterInputClosed = Unsettled(s) && marks[s.Code].Any(m => m.PeriodKey == periodKey), InputClosedMarks = [.. marks[s.Code]] }
            : s)];

        static bool Unsettled(DocumentSheetState s)
            => s.State is not (nameof(DocumentStatus.Submitted) or nameof(DocumentStatus.Approved));
    }

    /// <summary>
    /// ✎ UAT-recalc-ux: позначка «перераховано після подання» — поданий аркуш-оригінал, для якого в журналі змін є
    /// запис <c>SheetRecalc/RecalculatedAfterSubmission</c> ПІЗНІШИЙ за останнє подання (<c>SubmittedAt</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремого стовпця немає навмисно: факт уже лежить у журналі (його пише <c>RecalculationJob</c>), а правило
    /// зникнення — саме порівняння з <c>SubmittedAt</c>: повторне подання зсуває <c>SubmittedAt</c>, затвердження
    /// знімає стан <c>Submitted</c>. Запит лише тоді, коли є поданий аркуш (один на картку).
    /// </remarks>
    private async Task<IReadOnlyList<DocumentSheetState>> MarkRecalculatedAfterSubmissionAsync(
        long documentId, PeriodKeyFilter period, IReadOnlyList<DocumentSheetState> sheets, CancellationToken ct)
    {
        if (period.Value is not { } periodKey
            || !sheets.Any(s => string.Equals(s.State, nameof(DocumentStatus.Submitted), StringComparison.Ordinal)))
        {
            return sheets;
        }

        // ✎ F13 p218 #788: по скоупу (аркуш × копія, RS). Ключ стану копії — «КОД#sheetCopyId» (SheetCopyNaming.StateKey),
        // кореляція журналу — «…:{аркуш}#{копія}:{період}» (RecalculationSkips.AuditCorrelation); оригінал — як і доти.
        // ✎ B79 (Q13): саме правило — спільне з чергою «До погодження» (RecalculatedAfterSubmissionMark), одне на обидва.
        var codes = await RecalculatedAfterSubmissionMark.SheetStateKeysAsync(db, documentId, periodKey, ct)
            .ConfigureAwait(false);

        if (codes.Count == 0)
        {
            return sheets;
        }

        var marked = codes.ToHashSet(StringComparer.Ordinal);
        return [.. sheets.Select(s => marked.Contains(s.Code) ? s with { RecalculatedAfterSubmission = true } : s)];
    }

    /// <summary>
    /// Коди аркушів складу документів ОДНИМ запитом — для обробника, що відсікає аркуші поза
    /// межами читача (<c>DocumentSheetVisibility</c>). З періодом склад уже є в
    /// <c>Sheets</c> (той самий запит, <c>SheetStatesAsync</c>) — другого запиту нема (Q-167);
    /// без періоду стану аркушів немає, а кількість видимих аркушів усе одно потрібна.
    /// </summary>
    private async Task<Dictionary<long, IReadOnlyList<string>>> IncludedCodesBatchAsync(
        long[] documentIds, PeriodKeyFilter period, CancellationToken ct)
    {
        if (period.Value is not null)
        {
            return [];
        }

        var rows = await db.DocumentSheets
            .AsNoTracking()
            .Where(s => documentIds.Contains(s.DocumentId) && s.IsIncluded)
            .Join(db.SheetDefs, s => s.SheetDefId, d => d.Id, (s, d) => new { s.DocumentId, d.Code, d.Ordinal })
            .OrderBy(r => r.DocumentId).ThenBy(r => r.Ordinal).ThenBy(r => r.Code)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.DocumentId)
            .ToDictionary(g => g.Key, IReadOnlyList<string> (g) => [.. g.Select(r => r.Code).Distinct()]);   // RS: копії діляться кодом з оригіналом
    }

    /// <inheritdoc />
    public async Task<PagedResult<DocumentSummary>> ListAsync(
        int? projectId,
        PeriodKeyFilter period,
        DocumentListFilter filter,
        CursorRequest page,
        IReadOnlyCollection<int>? visibleProjectIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(page);

        // Масив, а не `IReadOnlyCollection`: `Contains` над масивом EF
        // перекладає в `IN (...)`, над інтерфейсом — не гарантовано.
        var allowedProjects = visibleProjectIds?.ToArray();

        // ✎ Версія шаблону (фільтр і сортування): версія — властивість ПРОЄКТУ за період, тож групи проєктів за версією
        // рахуються один раз (3 легкі запити, лише коли параметр задано), а сам перелік лишається запитом по Id в межах
        // групи: видимість (`VisibleDocuments`) і решта фільтрів діють ПЕРШИМИ, групи лише звужують проєкти.
        var versionPlan = filter.TemplateVersions is not null || filter.VersionSort is not null
            ? await PlanVersionsAsync(period, filter, ct).ConfigureAwait(false)
            : null;

        // LP-45: карта «*» береться ОДИН раз на запит (також для позначки в рядках нижче).
        var starFetched = false;
        IReadOnlyDictionary<long, DateTime?>? starMap = null;
        IReadOnlyDictionary<long, DateTime?>? staleMap = null;

        // ✎ g4 (координатор 08.11): за РІК без періоду застарілість — об'єднання місячних карт року (`StaleResultsYear`);
        // періоди року з актуальним прогоном беруться ОДИН раз на запит (і для фільтра, і для позначки рядків).
        var staleYear = period.Value is null ? filter.Year : null;
        var staleYearKeys = staleYear is { } yearOfStale
            ? await StaleResultsYear.PeriodKeysAsync(db, yearOfStale, projectId, ct).ConfigureAwait(false)
            : null;
        if (filter.ResultsStale is not null && period.Value is { } staleByPeriod)
        {
            // LP-45 (етап 2): ідентифікатори беруться з карти періоду (кеш), а не підзапитом по журналу правок.
            staleMap = (await StaleMap.GetAsync(staleByPeriod, [filter.StaleByUserId], ct).ConfigureAwait(false))[0];
            if (filter.StaleByUserId is null)
            {
                starFetched = true;
                starMap = staleMap;
            }
        }
        else if (filter.ResultsStale is not null && staleYearKeys is not null)
        {
            staleMap = (await StaleResultsYear.GetAsync(StaleMap, staleYearKeys, [filter.StaleByUserId], ct)
                .ConfigureAwait(false))[0];
            if (filter.StaleByUserId is null)
            {
                starFetched = true;
                starMap = staleMap;
            }
        }

        // ✎ B147 (B75): документи «без погодження» за період (або за періоди року) — ОДИН раз на запит; ті самі ключі
        // беруть фільтр стану, стан рядка й клітинки року (і смуга лічильників — тим самим `WorkflowNoneScope`).
        var noneScope = period.Value is { } nonePeriod
            ? await WorkflowNoneScope.ForPeriodAsync(db, nonePeriod, ct).ConfigureAwait(false)
            : filter.Year is { } noneYear
                ? await WorkflowNoneScope.ForYearAsync(db, noneYear, ct).ConfigureAwait(false)
                : WorkflowNoneScope.Empty;
        var noneKeys = noneScope.Keys(db);

        // BE-09b: ідентифікатори для фільтра `hasLateEdits` — ОДИН раз на запит, лише серед документів, видимих читачеві.
        var lateIds = filter.HasLateEdits is null
            ? []
            : (await LateEditDocumentsAsync(VisibleDocuments(projectId, 0, filter, allowedProjects), period, filter, few: null, ct)
                .ConfigureAwait(false)).ToArray();

        // b25: видимі рядки складу для фільтра стану — теж один раз на запит (без меж читача — без звернення).
        var stateSheets = filter.State is not null || filter.PartlySubmitted || filter.NoApproval
            ? await VisibleSheetsAsync(VisibleDocuments(projectId, 0, filter, allowedProjects), filter, ct).ConfigureAwait(false)
            : null;

        IQueryable<Document> Build(long after, long[]? onlySlices)        {
            var documents = VisibleDocuments(projectId, after, filter, allowedProjects);

            // ✎ B74 P3 (D-576): група версії — зрізи «проєкт × шаблон документа» (SliceKey), а не цілі проєкти: у проєкті
            // з кількома шаблонами документи різних шаблонів мають різні версії.
            if (onlySlices is not null)
            {
                documents = documents.Where(d => onlySlices.Contains((long)d.ProjectId * SliceFactor + (d.TemplateId ?? 0)));
            }

            // ✎ g2 (макет 08.11, людина: «Year 2024 — No documents for 2024»): перелік за РІК — лише документи
            // проєктів, що мають період у цьому році. Раніше рік звужував лише смугу й фільтр стану, тож рік без
            // проєктів показував документи 2026 із порожньою смугою, а лічильники рахували їх як Draft.
            if (period.Value is null && filter.Year is { } listYear)
            {
                documents = WhereProjectYear(documents, listYear);
            }

            // BE-09b: фільтри — у ЗАПИТІ, до `Take`; межа грантів вище лишається.
            if (filter.MineUserId is { } me)
            {
                documents = documents.Where(d => d.CreatedByUserId == me
                                                 || db.ApprovalStates.Any(a => a.DocumentId == d.Id && a.SubmittedByUserId == me));
            }

            // ✎ D-450: власник — теж ЗАПИТОМ до `Take`, і лише серед документів, де ім'я власника читачеві віддається
            // (`WhereOwnerDisclosed`): інакше фільтр підтверджував би власника документа, у рядку якого стоїть «—».
            if (filter.OwnerUserId is { } owner)
            {
                documents = WhereOwnerDisclosed(documents, filter).Where(d => d.CreatedByUserId == owner);
            }

            // ✎ B147: `state: null` — «частково подано» (`PartlySubmitted`); «без погодження» — окрема ознака.
            var byState = filter.State is not null || filter.PartlySubmitted || filter.NoApproval;
            if (byState && period.Value is { } periodKey)
            {
                documents = WhereState(
                    documents, filter.State, filter.NoApproval, noneKeys, periodKey, stateSheets!);

            }
            else if (byState && period.Value is null && filter.Year is { } year)
            {
                // ✎ 2026-11-07 Period clarity: стан за РІК — те саме правило над клітинками «аркуш × розпочатий період».
                documents = WhereYearState(
                    documents, filter.State, filter.NoApproval, noneKeys, year, stateSheets!);

            }

            // BE-09b: та сама умова, що дає позначку в рядку (`LateEditColumns`),
            // застосована ЗАПИТОМ до стелі сторінки — не друге визначення «пізньої
            // правки». Без періоду діє за БУДЬ-ЯКИЙ, як і сама позначка.
            if (filter.HasLateEdits is { } wantLate)
            {
                documents = wantLate
                    ? documents.Where(d => lateIds.Contains(d.Id))
                    : documents.Where(d => !lateIds.Contains(d.Id));
            }

            // ✎ 10.11 «Reopened months»: той самий предикат, що дає `ReopenedPeriods` рядка (`ActiveReopens`), — підзапитом
            // `IN` ДО `Take`, поруч із межею видимості вище; не друге визначення «діючого винятку».
            if (filter.HasReopenedMonths is { } wantReopened)
            {
                var reopenedIds = ActiveReopens(filter);
                if (period.Value is { } reopenedPeriod)
                {
                    reopenedIds = reopenedIds.Where(x => x.PeriodKeyValue == reopenedPeriod);
                }
                else if (filter.Year is { } reopenedYear)
                {
                    var fromKey = reopenedYear * 100;
                    var toKey = (reopenedYear + 1) * 100;
                    reopenedIds = reopenedIds.Where(x => x.PeriodKeyValue > fromKey && x.PeriodKeyValue < toKey);
                }

                var reopenedDocuments = reopenedIds.Select(x => x.DocumentId);
                documents = wantReopened
                    ? documents.Where(d => reopenedDocuments.Contains(d.Id))
                    : documents.Where(d => !reopenedDocuments.Contains(d.Id));
            }

            // resultsStale: той самий предикат, що дає позначку в рядку (`StaleResultsQuery`), - підзапитом ДО `Take`.
            // ⛔ Зрізи «проєкт × шаблон» зі звуженням виключаються в обох напрямках (`false` теж): інакше «не застарілі» = решта,
            // тобто те саме знання навиворіт. Без періоду фільтр діє лише за роком (✎ g4: застарілий хоч в одному
            // періоді року); без обох — не діє (обробник відмовляє 422).
            // ✎ D-446: документ-надання, видимий учасникові ЦІЛКОМ, — у фільтрі як звичайний; частково схований — поза ним.
            // LP-45 / D-432: карта «*» береться ОДИН раз на запит переліку - фільтр і позначка рядків бачать одну й ту саму
            // карту (без другого читання відбитка й без гонки з фоновим оновленням між двома зверненнями).
            if (filter.ResultsStale is { } wantStale && (period.Value is not null || staleYearKeys is not null))
            {
                var narrowed = filter.NarrowedSlices?.Select(s => SliceKey(s.ProjectId, s.TemplateId)).ToArray() ?? [];

                // ✎ D-446: так само документи-надання, де учасник не бачить хоч щось: застарілість — по ВСЬОМУ документу,
                // тож для нього вона не визначена (рядок — `null`), і «не застарілі» без них не стають знанням навиворіт.
                var narrowedDocuments = filter.Participation?.NarrowedDocumentIds?.ToArray() ?? [];
                if (narrowed.Length > 0)
                {
                    documents = documents.Where(d => !narrowed.Contains((long)d.ProjectId * SliceFactor + (d.TemplateId ?? 0)));
                }

                if (narrowedDocuments.Length > 0)
                {
                    documents = documents.Where(d => !narrowedDocuments.Contains(d.Id));
                }

                if (staleMap is null)
                {
                    // Карта переповнена: підзапитом по журналу, як у 1885c2c77 (без кешу).
                    var staleSubquery = period.Value is { } staleBy
                        ? StaleResultsQuery.Documents(db, staleBy, filter.StaleByUserId).Select(r => r.DocumentId)
                        : StaleResultsYear.Documents(db, staleYearKeys!, filter.StaleByUserId);
                    documents = wantStale
                        ? documents.Where(d => staleSubquery.Contains(d.Id))
                        : documents.Where(d => !staleSubquery.Contains(d.Id));
                }
                else
                {
                    var staleIds = staleMap.Keys.ToArray();
                    documents = wantStale
                        ? documents.Where(d => staleIds.Contains(d.Id))
                        : documents.Where(d => !staleIds.Contains(d.Id));
                }
            }

            // ✎ B109: код шаблону — версія, ЧИННА в періоді / році / зараз, має шаблон з цим кодом. Підзапит у тому самому
            // запиті сторінки (звернень не додається), ПІСЛЯ межі видимості вище: невидимих документів фільтр не відкриває.
            if (filter.TemplateCode is { Length: > 0 } templateCode)
            {
                documents = WhereTemplateCode(documents, templateCode, TemplateCodeVersionKey(period, filter));
            }

            // UI-18: пошук — теж у ЗАПИТІ до `Take`, ПОРУЧ із межею проєктів вище (а не
            // постфільтр: той дав би хибні `NextCursor`/`TotalCount`). Лише поля самого
            // документа — аркуші й таблиці не чіпаються, тож приховане не підтверджується.
            if (filter.Query is { Length: > 0 } term)
            {
                var matched = DocumentIdsMatching(term);
                documents = documents.Where(d => matched.Contains(d.Id));
            }

            return documents;
        }

        // ✎ B2 L1 (знахідка 3): ключ версії для розкладки рядка — період; без нього рік (кінець року); інакше 0 (типова версія).
        var layoutKey = period.Value ?? (filter.Year is { } layoutYear ? (layoutYear * 100) + 99 : 0);

        List<DocumentRow> rows;
        if (versionPlan is { Sorted: true } plan)
        {
            // Сортування за версією: групи проєктів у порядку версій, усередині групи - за Id (детермінований другий ключ).
            // Курсор несе групу (її версію) і Id останнього рядка; сторінка добирається з наступних груп.
            var (groupIndex, after) = plan.Resume(page.Cursor);
            rows = [];
            for (var g = groupIndex; g < plan.Groups.Count && rows.Count < page.Limit + 1; g++)
            {
                var fromId = g == groupIndex ? after : 0;
                rows.AddRange(await ProjectRows(Build(fromId, plan.Groups[g].Slices).OrderBy(d => d.Id).Take(page.Limit + 1 - rows.Count))
                    .ToListAsync(ct).ConfigureAwait(false));
            }
        }
        else
        {
            var documents = Build(Cursor.Decode(page.Cursor), versionPlan?.WantedSlices);
            rows = await ProjectRows(documents.OrderBy(d => d.Id).Take(page.Limit + 1)).ToListAsync(ct).ConfigureAwait(false);        }

        IQueryable<DocumentRow> ProjectRows(IQueryable<Document> documents)
            => documents
            .Select(d => new DocumentRow(
                d.Id,
                d.ProjectId,
                d.BusinessKey,
                d.CreatedAt,
                db.DocumentSheets.Count(s => s.DocumentId == d.Id && s.IsIncluded),
                d.NameL10n,
                d.ModifiedAt,
                db.Users.Where(u => u.Id == d.ModifiedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                db.Users.Where(u => u.Id == d.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                // perf-doc-list-load: the approver is found first and the name is read by its id. As one condition
                // `u.Id == (event ?? state)` it was evaluated for every user of the system in every row (25 of 28 thousand
                // reads of this query). An event decides even when its user no longer exists, hence an object, not a name.
                db.ApprovalEvents
                    .Where(e => e.DocumentId == d.Id && e.ByUserId != null
                                && (e.Action == Domain.Entities.Workflow.ApprovalAction.Approve
                                    || e.Action == Domain.Entities.Workflow.ApprovalAction.ApproveStep)
                                && (!db.ApprovalEvents.Any(r => r.DocumentId == d.Id && r.At >= e.At
                                    && (r.Action == Domain.Entities.Workflow.ApprovalAction.Reject
                                        || r.Action == Domain.Entities.Workflow.ApprovalAction.Reopen
                                        || r.Action == Domain.Entities.Workflow.ApprovalAction.Recall))))
                    .OrderByDescending(e => e.At)
                    .Select(e => new ApproverRow(
                        e.ByUserId, db.Users.Where(u => u.Id == e.ByUserId).Select(u => u.DisplayName).FirstOrDefault()))
                    .FirstOrDefault(),
                db.ApprovalStates
                    .Where(a => a.DocumentId == d.Id && a.Status == DocumentStatus.Approved && a.ApprovedByUserId != null)
                    .OrderByDescending(a => a.ApprovedAt)
                    .Select(a => db.Users.Where(u => u.Id == a.ApprovedByUserId).Select(u => u.DisplayName).FirstOrDefault())
                    .FirstOrDefault(),
                // AN-63: періодичність проєкту - скалярний підзапит у тому самому запиті сторінки (запитів не додається).
                db.Projects.Where(p => p.Id == d.ProjectId).Select(p => (PeriodKind?)p.PeriodKind).FirstOrDefault(),
                // ✎ D-450: ідентифікатор власника поруч з іменем, тим самим розкриттям (звуженому читачеві `For` знімає обидва).
                d.CreatedByUserId,
                // ✎ RPT-STABLE: типова версія шаблону — скалярний підзапит у тому самому запиті сторінки (запитів не додається).
                // ✎ B74 P3 (D-576): чинна версія шаблону ДОКУМЕНТА (пара); без пари — версія проєкту, як доти.
                db.TemplateVersions
                    // No version of the document's own template in the project: empty, as in the sorting and the filter by
                    // version, not the version of the project's main template.
                    .Where(v => (d.TemplateId == null || v.TemplateId == d.TemplateId)
                                && v.Id == (db.ProjectTemplates
                                             .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                             .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                         ?? db.ProjectTemplateVersions
                                             .Where(t => t.ProjectId == d.ProjectId && t.TemplateId == d.TemplateId)
                                             .OrderByDescending(t => t.FromPeriodKey)
                                             .Select(t => (int?)t.TemplateVersionId).FirstOrDefault()
                                         ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault()))
                    .Select(v => v.Version)
                    .FirstOrDefault(),
                // D-474: розкладка тієї самої версії — скалярний підзапит у тому самому запиті сторінки.
                // ✎ B2 L1 (знахідка 3): з періодом (чи роком — кінець року, як `WhereTemplateCode`) — розкладка версії ПЕРІОДУ:
                // після переносу «з місяця» зі зміною розкладки минулі роки лишаються у своїй. Без періоду й року — типової версії.
                db.TemplateVersions
                    .Where(v => layoutKey != 0 && v.Id == (d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, layoutKey)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, layoutKey)))
                    .Select(v => (TemplateLayout?)v.Layout)
                    .FirstOrDefault()
                ?? db.TemplateVersions
                    .Where(v => v.Id == (db.ProjectTemplates
                                             .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                             .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                         ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault()))
                    .Select(v => (TemplateLayout?)v.Layout)
                    .FirstOrDefault(),
                // ✎ RPT-STABLE Part B: ознака «у проєкті кілька версій за періодами» - у тому самому запиті сторінки.
                // ✎ B74 P3: лише рядки шкали шаблону документа.
                db.ProjectTemplateVersions.Any(t => t.ProjectId == d.ProjectId
                    && (d.TemplateId == null || t.TemplateId == d.TemplateId)
                    && t.TemplateVersionId != (db.ProjectTemplates
                                                   .Where(pt => pt.ProjectId == d.ProjectId && pt.TemplateId == d.TemplateId)
                                                   .Select(pt => (int?)pt.CurrentTemplateVersionId).FirstOrDefault()
                                               ?? db.Projects.Where(p => p.Id == d.ProjectId).Select(p => p.TemplateVersionId).FirstOrDefault())),
                // ✎ B147 (B75): документ «без погодження» за період — той самий ключ, що у фільтра стану; у тому самому запиті.
                // (За рік ключі — періодів року; ознака рядка тоді не використовується: стан несе кожна клітинка.)
                noneKeys.Any(n => n.ProjectId == d.ProjectId && n.TemplateId == d.TemplateId),
                // ✎ B74 P3 (D-576): шаблон документа — колонка «Template» переліку.
                d.TemplateId,
                db.Templates.Where(t => t.Id == d.TemplateId).Select(t => t.Code).FirstOrDefault()));

        var hasMore = rows.Count > page.Limit;
        var page1 = rows.Take(page.Limit).ToList();

        // ⛔ Q-167 (аудит фази 2, продуктивність): ОДИН пакетний запит станів
        // на ВСЮ сторінку замість запиту на кожен документ — «перелік
        // документів» найчастіше відвідуваний екран системи, і зайвий похід
        // у базу на кожен рядок сторінки платить кожен, хто його відкриває.
        var statesByDocument = await StatesBatchAsync(
            [.. page1.Select(d => d.Id)], period, ct).ConfigureAwait(false);

        // fx-doc-list-year-issue-counts: issues of the month, or of the whole year when no month is asked for — ONE command for the
        // page, the same source as the counter «With issues» (`DocumentIssueCounts`). Neither month nor year: not known.
        IssueMonths? issueMonths = period.Value is { } issueMonth
            ? IssueMonths.Month(issueMonth)
            : filter.Year is { } issueYear ? IssueMonths.Year(issueYear) : null;
        var issuesByDocument = issueMonths is { } months
            ? await DocumentIssueCounts.OfDocumentsAsync(db, exclusion, graph is null ? null : new DocumentSourceNotes(db, graph, mentions), [.. page1.Select(d => d.Id)], months, ct).ConfigureAwait(false)
            : new Dictionary<long, DocumentIssueCount>();

        // BE-09b: і позначка пізніх правок — теж ОДИН запит на сторінку.
        var late = await LateEditsBatchAsync([.. page1.Select(d => d.Id)], period, ct, filter).ConfigureAwait(false);

        var includedByDocument = await IncludedCodesBatchAsync([.. page1.Select(d => d.Id)], period, ct).ConfigureAwait(false);

        // І застарілість результатів - теж ОДИН запит на сторінку.
        var staleByDocument = await StaleResultsBatchAsync(
            [.. page1.Select(d => d.Id)], period, staleYearKeys, starFetched, starMap, ct).ConfigureAwait(false);

        // ✎ 2026-11-07 Period clarity: смуга станів року — теж ОДИН запит на сторінку.
        var periodStates = filter.Year is { } stripYear
            ? await PeriodStatesBatchAsync([.. page1.Select(d => d.Id)], stripYear, filter, noneKeys, ct).ConfigureAwait(false)
            : null;

        // ✎ 10.11: діючі винятки «місяць відкрито для документа» — теж ОДИН запит на сторінку (індекс
        // `UQ_DocumentPeriodReopen_Active` (DocumentId, PeriodKey) INCLUDE OpenUntil, фільтр ClosedAt IS NULL).
        // Як і смуга року, — лише з роком (`year`): поза смугою позначка нікому не потрібна, і запит не додається.
        var reopenedByDocument = filter.Year is not null
            ? await ReopenedPeriodsBatchAsync([.. page1.Select(d => d.Id)], filter, ct).ConfigureAwait(false)
            : null;

        var multiProjects = page1.Where(d => d.MultiVersion).Select(d => (d.ProjectId, d.TemplateId)).ToList();
        var versionByPeriod = multiProjects.Count == 0
            ? []
            : await VersionByPeriodAsync(multiProjects, ct).ConfigureAwait(false);

        var items = new List<DocumentSummary>(page1.Count);
        foreach (var d in page1)
        {
            IReadOnlyList<DocumentSheetState> sheets = statesByDocument.TryGetValue(d.Id, out var found)
                ? found
                : [];

            // ✎ B147 (B75): документ «без погодження» за період — аркуші без станів погодження (старі не діють).
            if (d.WorkflowNone)
            {
                sheets = WithoutApprovalStates(sheets);
            }

            // ⛔ Not in the answer: `null`, not zero — nothing was checked in these months.
            DocumentIssueCount? issues = issuesByDocument.TryGetValue(d.Id, out var counted) ? counted : null;

            items.Add(new DocumentSummary(
                d.Id, d.ProjectId, d.BusinessKey, d.CreatedAt, d.SheetCount, ToStateMap(sheets), d.NameL10n,
                d.ModifiedAt, d.ModifiedByDisplayName, issues?.Errors, issues?.Warnings,
                late.Contains(d.Id), sheets, includedByDocument.GetValueOrDefault(d.Id), d.OwnerDisplayName,
                d.EventApprover is { } approver ? approver.DisplayName : d.StateApproverDisplayName,
                staleByDocument is null ? null : staleByDocument.ContainsKey(d.Id),
                staleByDocument?.GetValueOrDefault(d.Id),
                PeriodKind: d.ProjectPeriodKind?.ToString(),
                OwnerUserId: d.OwnerUserId,
                TemplateVersion: d.TemplateVersion,
                TemplateLayout: d.Layout?.ToString(),
                TemplateVersionByPeriod: versionByPeriod.GetValueOrDefault((d.ProjectId, d.TemplateId)),
                TemplateCode: d.TemplateCode,
                PeriodStates: periodStates is null ? null : periodStates.GetValueOrDefault(d.Id) ?? [],
                ReopenedPeriods: reopenedByDocument is null ? null : reopenedByDocument.GetValueOrDefault(d.Id) ?? [],
                // ✎ B147: режим погодження версії документа за період рядка; без періоду — `null` (рік — у `PeriodStates`).
                WorkflowMode: period.Value is null
                    ? null
                    : (d.WorkflowNone ? WorkflowMode.None : WorkflowMode.SubmitApprove).ToString())
            {
                TemplateId = d.TemplateId,
                IssuesAtLeast = issues?.AtLeast,
            });
        }

        var next = !hasMore
            ? null
            : versionPlan is { Sorted: true } sortedPlan
                ? sortedPlan.Encode(SliceKey(page1[^1].ProjectId, page1[^1].TemplateId), items[^1].Id)
                : Cursor.Encode(items[^1].Id);
        return new PagedResult<DocumentSummary>(items, next, TotalCount: null);
    }

    /// <summary>
    /// Групи проєктів за версією шаблону ДЛЯ ПЕРІОДУ (та сама логіка, що в колонці «Version»: версія періоду або типова
    /// версія проєкту) — основа фільтра <see cref="DocumentListFilter.TemplateVersions"/> і сортування
    /// <see cref="DocumentListFilter.VersionSort"/>. Лише метадані шаблону (не секрет); перелік документів з них не береться.
    /// </summary>
    private async Task<VersionPlan> PlanVersionsAsync(PeriodKeyFilter period, DocumentListFilter filter, CancellationToken ct)
    {
        var projects = await ProjectVersionLabelsAsync(period, onlyProjects: null, ct).ConfigureAwait(false);

        var byVersion = new Dictionary<string, List<long>>(StringComparer.Ordinal);
        var unversioned = new List<long>();
        foreach (var project in projects)
        {
            if (project.Value is { } version)
            {
                if (!byVersion.TryGetValue(version, out var ids))
                {
                    byVersion[version] = ids = [];
                }

                ids.Add(project.Key);
            }
            else
            {
                unversioned.Add(project.Key);
            }
        }

        var wanted = filter.TemplateVersions is null ? null : filter.TemplateVersions.ToHashSet(StringComparer.Ordinal);
        var kept = byVersion.Where(e => wanted is null || wanted.Contains(e.Key)).ToList();

        var descending = filter.VersionSort == DocumentVersionSort.Descending;
        var ordered = kept
            .OrderBy(e => e.Key, Comparer<string>.Create((a, b) =>
            {
                // "2.9.0" and "2.9.00" are equal in number but are two groups: the text decides, otherwise their order is the
                // order of the database and the cursor could repeat or skip a group on the next page.
                var byVersion = VersionOrder.Compare(a, b);
                var order = byVersion != 0 ? byVersion : string.CompareOrdinal(a, b);
                return descending ? -order : order;
            }))
            .Select(e => new VersionGroup(e.Key, [.. e.Value]))
            .ToList();

        // Без версії - в кінці в обох напрямках (як у колонці); фільтр за версією їх виключає.
        if (wanted is null && unversioned.Count > 0)
        {
            ordered.Add(new VersionGroup(null, [.. unversioned]));
        }

        return new VersionPlan(
            filter.VersionSort is not null, descending, ordered,
            [.. ordered.SelectMany(g => g.Slices)]);
    }

    /// <summary>
    /// ✎ B74 P3 (D-576): ключ зрізу «проєкт × шаблон документа» (<c>NULL</c>-шаблон — 0: документ основного шаблону до
    /// ремонту 99-epilogue) — одне число, щоб фільтр групи лягав у SQL як <c>IN (...)</c>.
    /// </summary>
    internal static long SliceKey(int projectId, int? templateId) => (long)projectId * SliceFactor + (templateId ?? 0);

    /// <summary>Множник ключа зрізу: більший за будь-який <c>cfg.Template.Id</c> (int).</summary>
    internal const long SliceFactor = 4_294_967_296L;

    /// <summary>
    /// Версія шаблону кожного проєкту ДЛЯ ПЕРІОДУ (<c>null</c> — без версії). Єдине місце, що дає версію переліку:
    /// фільтр, сортування і варіанти фільтра (<see cref="ListTemplateVersionsAsync"/>) не розходяться.
    /// </summary>
    /// <param name="period">Період; без нього — чинна версія проєкту.</param>
    /// <param name="onlyProjects">Лише ці проєкти; <c>null</c> — усі проєкти, що мають документи.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ✎ B74 P3 (D-576): ключ результату — зріз «проєкт × шаблон документа» (<see cref="SliceKey"/>), версія — шкали ЦЬОГО
    /// шаблону (<c>doc.fn_TemplateVersionOf</c>); документ без шаблону — основний шаблон (<c>doc.fn_VersionOf</c>), як доти.
    /// </remarks>
    private async Task<Dictionary<long, string?>> ProjectVersionLabelsAsync(
        PeriodKeyFilter period, int[]? onlyProjects, CancellationToken ct)
    {
        // ⛔ Версію за період дає ЛИШЕ `doc.fn_VersionOf` (`ProjectTemplateVersionReadGuardTests`): без періоду - за
        // найпізніший можливий період (YYYY12 далекого року), тобто чинна версія проєкту. Проєкти без документів у групи
        // не потрапляють (їм нічого сортувати).
        var key = period.Value ?? MaxPeriodKey;
        var candidates = db.Documents.AsNoTracking().Select(d => new { d.ProjectId, d.TemplateId }).Distinct();
        if (onlyProjects is not null)
        {
            candidates = candidates.Where(p => onlyProjects.Contains(p.ProjectId));
        }

        var slices = await candidates
            .Select(s => new
            {
                s.ProjectId,
                s.TemplateId,

                // NULL: the template of the document has no version in this project. One such document anywhere in the
                // database used to fail the whole list for every reader.
                VersionId = (int?)(s.TemplateId == null
                    ? EcrDbContext.VersionOf(s.ProjectId, key)
                    : EcrDbContext.TemplateVersionOf(s.ProjectId, s.TemplateId.Value, key)),
            })
            .ToListAsync(ct).ConfigureAwait(false);
        var projects = slices.Select(s => new { Id = SliceKey(s.ProjectId, s.TemplateId), s.VersionId }).ToList();
        var versionIds = projects.Where(p => p.VersionId != null).Select(p => p.VersionId!.Value).Distinct().ToArray();
        var labels = await db.TemplateVersions.AsNoTracking()
            .Where(v => versionIds.Contains(v.Id))
            .Select(v => new { v.Id, v.Version })
            .ToDictionaryAsync(v => v.Id, v => v.Version, ct).ConfigureAwait(false);

        return projects.ToDictionary(
            p => p.Id,
            p => p.VersionId is { } id && labels.TryGetValue(id, out var version) && !string.IsNullOrWhiteSpace(version)
                ? version
                : null);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> ListYearsAsync(
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        IReadOnlyCollection<int> fullProjectIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(visibleProjectIds);
        ArgumentNullException.ThrowIfNull(fullProjectIds);

        // ✎ b27 documents-years: той самий базовий запит, що й перелік (власні документи, надання, звужена роль), — не
        // лише проєкти з грантом: власник одного документа без гранту проєкту інакше бачив порожній вибір року.
        // ✎ fx-e2e-documents-years: плюс проєкти з повним грантом — рік із проєктом називається і без документів у ньому
        // (проєкт наступного року після переходу — чернетка без документів).
        var projects = VisibleDocuments(null, 0, filter, [.. visibleProjectIds]).Select(d => d.ProjectId);
        var full = fullProjectIds.ToArray();
        return await db.Periods.AsNoTracking()
            .Where(p => projects.Contains(p.ProjectId) || full.Contains(p.ProjectId))
            .Select(p => p.PeriodKeyValue / 100)
            .Distinct()
            .OrderByDescending(year => year)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<DocumentTemplateVersionOptions> ListTemplateVersionsAsync(
        int? projectId,
        PeriodKeyFilter period,
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(visibleProjectIds);

        // Видимість — тим самим базовим запитом, що й перелік: версії, які є лише в невидимих документах, не називаються.
        // ✎ B74 P3 (D-576): лічильник — на зріз «проєкт × шаблон документа», версія — шаблону документа.
        var perProject = await VisibleDocuments(projectId, 0, filter, visibleProjectIds.ToArray())
            .GroupBy(d => new { d.ProjectId, d.TemplateId })
            .Select(g => new { g.Key.ProjectId, g.Key.TemplateId, Count = g.Count() })
            .OrderBy(g => g.ProjectId)
            .ToListAsync(ct).ConfigureAwait(false);
        if (perProject.Count == 0)
        {
            return new DocumentTemplateVersionOptions([], 0);
        }

        var labels = await ProjectVersionLabelsAsync(period, [.. perProject.Select(p => p.ProjectId)], ct).ConfigureAwait(false);

        var byVersion = new Dictionary<string, int>(StringComparer.Ordinal);
        var without = 0;
        foreach (var project in perProject)
        {
            if (labels.TryGetValue(SliceKey(project.ProjectId, project.TemplateId), out var version) && version is not null)
            {
                byVersion[version] = byVersion.GetValueOrDefault(version) + project.Count;
            }
            else
            {
                without += project.Count;
            }
        }

        var items = byVersion
            .OrderBy(e => e.Key, Comparer<string>.Create(VersionOrder.Compare))
            .ThenBy(e => e.Key, StringComparer.Ordinal)
            .Select(e => new DocumentTemplateVersionOption(e.Key, e.Value))
            .ToList();
        return new DocumentTemplateVersionOptions(items, without);
    }

    /// <summary>Найпізніший можливий ключ періоду (YYYYMM): версія за нього = чинна версія проєкту.</summary>
    private const int MaxPeriodKey = 999912;

    /// <summary>Група проєктів з однією версією (<c>null</c> — без версії).</summary>
    private sealed record VersionGroup(string? Label, long[] Slices);

    /// <summary>План переліку за версією: групи у порядку сортування і курсор «група + Id».</summary>
    private sealed record VersionPlan(bool Sorted, bool Descending, List<VersionGroup> Groups, long[] WantedSlices)
    {
        /// <summary>Курсор: <c>V{id}|{версія}</c> або <c>N{id}</c> (група без версії); непрозорий для клієнта.</summary>
        public string Encode(long slice, long id)
        {
            var group = Groups.FirstOrDefault(g => g.Slices.Contains(slice));
            var number = id.ToString(CultureInfo.InvariantCulture);
            var text = group?.Label is { } version ? string.Concat("V", number, "|", version) : string.Concat("N", number);
            return Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text));
        }

        /// <summary>Група і Id, з яких продовжувати; зіпсований курсор - початок. Версія, якої вже немає, - наступна за нею група.</summary>
        public (int GroupIndex, long AfterId) Resume(string? cursor)
        {
            if (string.IsNullOrWhiteSpace(cursor))
            {
                return (0, 0);
            }

            Span<byte> buffer = stackalloc byte[256];
            if (!Convert.TryFromBase64String(cursor, buffer, out var written) || written < 2)
            {
                return (0, 0);
            }

            var text = System.Text.Encoding.UTF8.GetString(buffer[..written]);
            var bar = text.IndexOf('|', StringComparison.Ordinal);
            var digits = text[0] switch
            {
                'V' when bar > 1 => text[1..bar],
                'N' => text[1..],
                _ => null,
            };
            if (digits is null || !long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            {
                return (0, 0);
            }

            if (text[0] == 'N')
            {
                var tail = Groups.FindIndex(g => g.Label is null);
                return tail < 0 ? (Groups.Count, 0) : (tail, id);
            }

            var label = text[(bar + 1)..];
            var exact = Groups.FindIndex(g => string.Equals(g.Label, label, StringComparison.Ordinal));
            if (exact >= 0)
            {
                return (exact, id);
            }

            // Версії вже немає серед груп (змінились дані між сторінками): перша група, що йде ПІСЛЯ неї в порядку сортування.
            var next = Groups.FindIndex(g => g.Label is null
                || (Descending ? VersionOrder.Compare(g.Label, label) < 0 : VersionOrder.Compare(g.Label, label) > 0));
            return (next < 0 ? Groups.Count : next, 0);
        }
    }

    /// <summary>
    /// Базовий запит видимості переліку: курсор, проєкт, проєкти з грантом і (D-443) документи-надання учасника з
    /// порахованими межами. ✎ D-450: винесено з <see cref="ListAsync"/>, щоб вибір власників
    /// (<see cref="ListOwnersAsync"/>) бачив РІВНО ті самі документи, а не власну, ширшу межу.
    /// </summary>
    private IQueryable<Document> VisibleDocuments(int? projectId, long after, DocumentListFilter filter, int[]? allowedProjects)
    {
        // ✎ P-1129-ACCESS (3a): власні документи читача в проєктах режиму власника — тим самим запитом, одним предикатом;
        // без них (Legacy) — рівно попередні запити.
        var owned = OwnedOf(filter);
        var ownedProjects = owned?.Projects ?? [];
        var reader = owned?.Reader ?? 0;

        IQueryable<Document> documents;
        IQueryable<long>? participatedQuery = null;
        if (filter.Participation is { } participation && allowedProjects is not null)
        {
            // ✎ D-443: документи, відкриті наданням учасника, — ПІДЗАПИТОМ у тому самому запиті (0 нових звернень),
            // поза проєктами з забороною ролі. Без учасника — рівно попередній запит (гілка нижче).
            var participated = EditAssignmentFactsReader.ParticipatedDocuments(db, participation.UserId, participation.AsOfUtc);
            if (participation.StandInDocumentIds is { Count: > 0 } standIns)
            {
                var inPlace = standIns.ToArray();
                participated = participated.Union(db.Documents.Where(d => inPlace.Contains(d.Id)).Select(d => d.Id));
            }

            participatedQuery = participated;
            var denied = participation.DeniedProjectIds.ToArray();
            documents = owned is null
                ? db.Documents
                    .AsNoTracking()
                    .Where(d => d.Id > after
                                && (projectId == null || d.ProjectId == projectId)
                                && (allowedProjects.Contains(d.ProjectId)
                                    || (!denied.Contains(d.ProjectId) && participated.Contains(d.Id))))
                : db.Documents
                    .AsNoTracking()
                    .Where(d => d.Id > after
                                && (projectId == null || d.ProjectId == projectId)
                                && (allowedProjects.Contains(d.ProjectId)
                                    || (ownedProjects.Contains(d.ProjectId) && d.CreatedByUserId == reader)
                                    || (!denied.Contains(d.ProjectId) && participated.Contains(d.Id))));

            // ✎ D-446: поза проєктами з грантом — лише документи, для яких межі учасника пораховані (закрито за
            // замовчуванням: надання, що з'явилось посеред запиту, видно з наступним запитом, а не без меж).
            if (participation.DocumentIds is { } boundedIds)
            {
                var bounded = boundedIds.ToArray();
                documents = owned is null
                    ? documents.Where(d => allowedProjects.Contains(d.ProjectId) || bounded.Contains(d.Id))
                    : documents.Where(d => allowedProjects.Contains(d.ProjectId) || bounded.Contains(d.Id)
                                           || (ownedProjects.Contains(d.ProjectId) && d.CreatedByUserId == reader));
            }
        }
        else if (owned is not null && allowedProjects is not null)
        {
            // ✎ P-1129-ACCESS (3a): «повні» проєкти ∪ власні документи читача в проєктах режиму власника.
            documents = db.Documents
                .AsNoTracking()
                .Where(d => d.Id > after
                            && (projectId == null || d.ProjectId == projectId)
                            && (allowedProjects.Contains(d.ProjectId)
                                || (ownedProjects.Contains(d.ProjectId) && d.CreatedByUserId == reader)));
        }
        else
        {
            documents = db.Documents
                .AsNoTracking()
                .Where(d => d.Id > after
                            && (projectId == null || d.ProjectId == projectId)
                            && (allowedProjects == null || allowedProjects.Contains(d.ProjectId)));
        }

        // ✎ P-1201-LIMITS (R3): чужий документ проєкту звуженої ролі — лише з аркушем області в складі.
        return DocumentRoleScopeQuery.Apply(db, documents, filter.RoleScope, participatedQuery: participatedQuery);
    }

    /// <summary>
    /// ✎ P-1129-ACCESS (3a): проєкти «лише власні документи» і читач з фільтра; <c>null</c> — Legacy (запит без змін) або
    /// читача немає (закрито).
    /// </summary>
    private static (int[] Projects, int Reader)? OwnedOf(DocumentListFilter filter)
        => filter.OwnedProjectIds is { Count: > 0 } projects && filter.ReaderUserId is { } reader
            ? ([.. projects.Order()], reader)
            : null;

    /// <summary>
    /// ✎ D-450: лише документи, де ім'я власника читачеві ВІДДАЄТЬСЯ — дзеркало умови <c>narrowed</c> у
    /// <c>DocumentSheetVisibility.For</c>, що знімає <see cref="DocumentSummary.OwnerDisplayName"/>: схована таблиця чи
    /// колонка проєкту (у документі-наданні — самого документа) звужує КОЖЕН документ, схований аркуш — лише той, у
    /// складі якого він є. Межі — ті самі пари, що вже несе фільтр (роль — «проєкт, Id», надання — «документ, Id»).
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього фільтр і вибір власників були б оракулом «чий документ», якого рядок переліку навмисно не каже.
    /// ⚠ Документ проєкту з роллю, де читач має ще й надання, звужується обома наборами пар — свідомо, як фільтр стану
    /// D-444: лише недолік (документ випадає з фільтра), не витік.
    /// ✎ 10.11 (P2, live): власний документ читача (<see cref="DocumentListFilter.ReaderUserId"/>) проходить завжди —
    /// <c>For</c> віддає власникові його ім'я і за звуженого доступу.
    /// </remarks>
    private IQueryable<Document> WhereOwnerDisclosed(IQueryable<Document> documents, DocumentListFilter filter)
    {
        // 0 — жодного користувача (Id ≥ 1): без читача виняток не діє.
        var reader = filter.ReaderUserId ?? 0;

        // ✎ P-1201-VERIFY-LIVE: схована таблиця чи колонка звужує документи СВОГО шаблону, не всього проєкту.
        if (filter.WideHiddenSlices is { } wideSlices)
        {
            var wide = wideSlices.Select(s => SliceKey(s.ProjectId, s.TemplateId)).Order().ToArray();
            if (wide.Length > 0)
            {
                documents = documents.Where(d => d.CreatedByUserId == reader
                                                 || !wide.Contains((long)d.ProjectId * SliceFactor + (d.TemplateId ?? 0)));
            }
        }
        else if (HiddenPairKeys.Of<int>(filter.HiddenTableDefIds)
                     .Concat(HiddenPairKeys.Of<int>(filter.HiddenColumnDefIds))
                     .Distinct()
                     .Order()
                     .ToArray() is { Length: > 0 } projectWide)
        {
            documents = documents.Where(d => d.CreatedByUserId == reader || !projectWide.Contains(d.ProjectId));
        }

        if (filter.HiddenSheetDefIds is { Count: > 0 } hiddenSheets)
        {
            var hiddenRows = HiddenSheetRows(hiddenSheets);
            documents = documents.Where(d => d.CreatedByUserId == reader
                                             || !db.DocumentSheets.Any(s => s.DocumentId == d.Id && s.IsIncluded && hiddenRows.Contains(s.Id)));
        }

        if (filter.Participation is { } participation)
        {
            var documentWide = HiddenPairKeys.Of<long>(participation.HiddenTables)
                .Concat(HiddenPairKeys.Of<long>(participation.HiddenColumns))
                .Distinct()
                .Order()
                .ToArray();
            if (documentWide.Length > 0)
            {
                documents = documents.Where(d => d.CreatedByUserId == reader || !documentWide.Contains(d.Id));
            }

            if (participation.HiddenSheets is { Count: > 0 } participantSheets)
            {
                var participantRows = HiddenParticipantSheetRows(participantSheets);
                documents = documents.Where(d => d.CreatedByUserId == reader
                                                 || !db.DocumentSheets.Any(s => s.DocumentId == d.Id && s.IsIncluded && participantRows.Contains(s.Id)));
            }
        }

        return documents;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<DocumentOwnerOption>> ListOwnersAsync(
        int? projectId,
        DocumentListFilter filter,
        IReadOnlyCollection<int> visibleProjectIds,
        string? nameQuery,
        int limit,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(visibleProjectIds);

        var allowedProjects = visibleProjectIds.ToArray();
        var documents = WhereOwnerDisclosed(VisibleDocuments(projectId, 0, filter, allowedProjects), filter);

        var owners = documents
            .GroupBy(d => d.CreatedByUserId)
            .Select(g => new { UserId = g.Key, Count = g.Count() })
            // ⚠ Анонімний тип, а не позиційний record: EF не перекладає доступ до властивості, заданої лише
            // конструктором (`OrderByDescending(o => o.Count)` над `new Row(a, b, c)`) — так вибір власників давав 500.
            .Join(db.Users, g => g.UserId, u => u.Id, (g, u) => new { g.UserId, u.DisplayName, g.Count });

        if (nameQuery is { Length: > 0 } term)
        {
            // Параметр, не склеєний рядок; регістр — за зіставленням бази (CI), метасимволи екрануються — як у пошуку документів.
            var pattern = "%" + term
                .Replace(@"\", @"\\", StringComparison.Ordinal)
                .Replace("%", @"\%", StringComparison.Ordinal)
                .Replace("_", @"\_", StringComparison.Ordinal)
                .Replace("[", @"\[", StringComparison.Ordinal) + "%";
            owners = owners.Where(o => EF.Functions.Like(o.DisplayName, pattern, @"\"));
        }

        var rows = await owners
            .OrderByDescending(o => o.Count)
            .ThenBy(o => o.DisplayName)
            .ThenBy(o => o.UserId)
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rows.Select(o => new DocumentOwnerOption(o.UserId, o.DisplayName, o.Count))];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<CompositionViolation>> ValidateCompositionAsync(
        int templateVersionId, IReadOnlyList<int> sheetDefIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheetDefIds);

        var rules = await db.SheetGroupRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rules.Count == 0)
        {
            return [];
        }

        var groups = await db.SheetDefs
            .AsNoTracking()
            .Where(s => s.TemplateVersionId == templateVersionId && s.SheetGroup != null)
            .OrderBy(s => s.Id)
            .Select(s => new { s.Id, s.SheetGroup })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var chosen = sheetDefIds.ToHashSet();
        var violations = new List<CompositionViolation>();

        foreach (var rule in rules)
        {
            var inGroup = groups.Where(g => g.SheetGroup == rule.SheetGroup).Select(g => g.Id).ToList();
            if (inGroup.Count == 0)
            {
                continue;
            }

            var picked = inGroup.Count(chosen.Contains);

            // RequiresAll: група або входить цілком, або не входить зовсім.
            // Половина групи — це звіт, у якому частина форм просто відсутня,
            // і виявиться це вже в регуляторі.
            if (rule.RuleKind == RequiresAll && picked > 0 && picked < inGroup.Count)
            {
                violations.Add(new CompositionViolation(
                    rule.SheetGroup, rule.RuleKind,
                    $"обрано {picked} з {inGroup.Count}: група вимагає всі аркуші"));
            }

            if (rule.RuleKind == RequiresOne && picked == 0)
            {
                violations.Add(new CompositionViolation(
                    rule.SheetGroup, rule.RuleKind, "група вимагає хоча б один аркуш"));
            }
        }

        return violations;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SheetGroupRuleSummary>> GetGroupRulesAsync(
        int templateVersionId, CancellationToken ct)
    {
        var rules = await db.SheetGroupRules
            .AsNoTracking()
            .Where(r => r.TemplateVersionId == templateVersionId)
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. rules.Select(r => new SheetGroupRuleSummary(r.SheetGroup, r.RuleKind, r.TargetGroup))];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ `DAT-09`. <c>COUNT</c> + перевірка «чи вільний» — це TOCTOU: два
    /// одночасні <c>POST</c> у той самий проєкт бачать той самий стан бази і
    /// повертаються з ОДНАКОВИМ ключем. Унікальність тримає індекс, тож один
    /// із них програє на <c>UQ_Document</c>; переможеному
    /// <c>CreateDocumentHandler</c> дає ще кілька спроб.
    ///
    /// ⛔ Але самого повтору мало: сховище живе один HTTP-запит, тож ДРУГИЙ
    /// виклик цього методу в межах одного запиту — це за визначенням повтор
    /// після програшу. Усі програвші читають той самий (уже новий) <c>COUNT</c>
    /// і без розкиду зійшлися б на тому самому номері ще раз — і так щоразу,
    /// доки не скінчаться спроби. Тому з другого виклику початок пошуку
    /// зсувається випадково, і розкид росте з кожною спробою: десять
    /// одночасних створень розходяться за один-два повтори, а не
    /// вишиковуються в чергу довжиною в десять.
    ///
    /// ⚠ Перший виклик лишається строго послідовним (<c>COUNT + 1</c>):
    /// звичайне, неконкурентне створення документа отримує той самий
    /// впізнаваний номер, що й до цієї правки. Дірки в нумерації з'являються
    /// лише там, де без них був би <c>500</c> або відмова.
    ///
    /// ⛔ `R-17`. Номер рахувався як <c>COUNT + 1</c> — і ключ ВИДАЛЕНОГО
    /// документа видавався знову: видалили <c>P5-V3-0005</c>, наступний
    /// створений — знову <c>P5-V3-0005</c>. Той самий ключ в аудиті, у назвах
    /// експортів і в листуванні означав тепер два різні документи. Тепер
    /// номер лише зростає: від НАЙБІЛЬШОГО виданого (<see cref="HighestIssuedNumberAsync"/>),
    /// а не від кількості живих.
    /// </remarks>
    public async Task<string> NextBusinessKeyAsync(
        int projectId, int templateVersionId, CancellationToken ct)
    {
        // ⚠ Ключ будується з проєкту і порядкового номера, а не з GUID:
        // BusinessKey потрапляє в аудит і в назви експортів, і людина мусить
        // упізнавати його з першого погляду.
        var count = await db.Documents
            .AsNoTracking()
            .CountAsync(d => d.ProjectId == projectId, ct)
            .ConfigureAwait(false);

        // ⚠ `Max`, а не саме лише найбільший номер: ключі, задані людиною
        // (`ChangeDocumentKeyHandler`), шаблону не мають і в номер не
        // рахуються, але й не мають зсунути нумерацію НАЗАД — кількість
        // документів лишається нижньою межею, як і було.
        var used = Math.Max(
            count,
            await HighestIssuedNumberAsync(projectId, ct).ConfigureAwait(false));

        // ⚠ Розкид на повторі — від ОДИНИЦІ, не від нуля: нульовий зсув
        // повернув би рівно той номер, на якому запит щойно програв, тобто
        // повтор без зсуву. Верхня межа росте з кожним повтором, щоб
        // розійшлися й ті, хто програв двічі.
        var retry = _keyRequests++;
        var spread = retry == 0
            ? 0
            : System.Random.Shared.Next(1, Math.Min(MaxKeySpread, KeySpreadStep << (retry - 1)) + 1);

        for (var attempt = used + 1 + spread; attempt < used + spread + MaxKeyAttempts; attempt++)
        {
            var candidate = string.Create(
                CultureInfo.InvariantCulture, $"P{projectId}-V{templateVersionId}-{attempt:D4}");

            if (!await db.Documents
                    .AnyAsync(d => d.ProjectId == projectId && d.BusinessKey == candidate, ct)
                    .ConfigureAwait(false))
            {
                return candidate;
            }
        }

        // Унікальність тримає індекс; сюди можна дійти лише якщо хтось створює
        // документи швидше, ніж ми перебираємо номери.
        throw new Application.Errors.BusinessRuleException(
            "ECR-DOC-0409", "Could not find a free document business key.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0409.businessKeyExhausted" });
    }

    /// <summary>
    /// Найбільший порядковий номер, який проєкт УЖЕ видавав документу, —
    /// живому, видаленому чи перейменованому (`R-17`).
    /// </summary>
    /// <remarks>
    /// ⚠ Без міграції схеми, і це свідомо: окремий лічильник означав би нову
    /// таблицю чи колонку, а слід кожного виданого номера вже є. Живі
    /// документи несуть його в <c>BusinessKey</c>; видалені й перейменовані —
    /// у журналі безпеки (<c>aud.SecurityEvent</c>, події
    /// <c>DocumentDeleted</c> з <c>businessKey</c> і <c>DocumentKeyChanged</c>
    /// з <c>oldKey</c> — `DeleteDocumentHandler`, `ChangeDocumentKeyHandler`).
    ///
    /// ⚠ Межа, названа вголос: журнал пишеться ПІСЛЯ коміту видалення, і
    /// архівація (`ArchiveJob`) з часом переносить старі події з
    /// <c>aud.SecurityEvent</c>. Номер, чий слід уже заархівовано або не
    /// записався через збій журналу, знову стає вільним. Повністю закрити це
    /// може лише власний лічильник — тобто міграція, якої ця правка не додає.
    ///
    /// ⚠ Without a bound on <c>ChangedAt</c>: a window would give away again a number deleted before it. The rare events are found by
    /// <c>IX_SecurityEvent_Document</c>, not among all sign-ins (I02).
    /// </remarks>
    private async Task<int> HighestIssuedNumberAsync(int projectId, CancellationToken ct)
    {
        var prefix = string.Create(CultureInfo.InvariantCulture, $"P{projectId}-V");

        var live = await db.Documents
            .AsNoTracking()
            .Where(d => d.ProjectId == projectId && d.BusinessKey.StartsWith(prefix))
            .Select(d => d.BusinessKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var released = await ReleasedKeysAsync(projectId, ct).ConfigureAwait(false);

        var highest = 0;

        foreach (var key in live.Concat(released))
        {
            if (NumberOf(key, prefix) is { } number && number > highest)
            {
                highest = number;
            }
        }

        return highest;
    }

    /// <summary>Ключі, які проєкт видавав і звільнив (видалення, зміна ключа) — з журналу безпеки (`R-17`).</summary>
    private async Task<List<string>> ReleasedKeysAsync(int projectId, CancellationToken ct)
    {
        var project = projectId.ToString(CultureInfo.InvariantCulture);

        return await db.Database
            .SqlQueryRaw<string>(
                // The kinds are literals: a parameter would not match the filter of IX_SecurityEvent_Document, and every sign-in would be read.
                $$"""
                SELECT JSON_VALUE(e.DetailsJson, '$.businessKey') AS [Value]
                  FROM aud.SecurityEvent AS e
                 WHERE e.EventType = N'{{DeletedEventType}}'
                   AND JSON_VALUE(e.DetailsJson, '$.projectId') = {0}
                UNION ALL
                SELECT JSON_VALUE(e.DetailsJson, '$.oldKey') AS [Value]
                  FROM aud.SecurityEvent AS e
                 WHERE e.EventType = N'{{KeyChangedEventType}}'
                   AND JSON_VALUE(e.DetailsJson, '$.projectId') = {0}
                """,
                project)
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ B74 P3 (D-576): ті самі гарантії, що й <see cref="NextBusinessKeyAsync"/>, на пару проєкт × шаблон — номер від
    /// найбільшого виданого з цим префіксом (живі ключі + звільнені з журналу, `R-17`), розкид на повторі (`DAT-09`).
    /// Префікс несе і код шаблону, і проєкт, тож ключі різних шаблонів одного проєкту не перетинаються під
    /// <c>UQ_Document (ProjectId, BusinessKey)</c>.
    /// </remarks>
    public async Task<string> NextTemplateBusinessKeyAsync(int projectId, string templateCode, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateCode);

        var prefix = TemplateKeyPrefix(templateCode, projectId);

        var live = await db.Documents
            .AsNoTracking()
            .Where(d => d.ProjectId == projectId && d.BusinessKey.StartsWith(prefix))
            .Select(d => d.BusinessKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var released = await ReleasedKeysAsync(projectId, ct).ConfigureAwait(false);

        var used = 0;
        foreach (var key in live.Concat(released))
        {
            if (NumberAfter(key, prefix) is { } number && number > used)
            {
                used = number;
            }
        }

        var retry = _keyRequests++;
        var spread = retry == 0
            ? 0
            : System.Random.Shared.Next(1, Math.Min(MaxKeySpread, KeySpreadStep << (retry - 1)) + 1);

        for (var attempt = used + 1 + spread; attempt < used + spread + MaxKeyAttempts; attempt++)
        {
            var candidate = string.Create(CultureInfo.InvariantCulture, $"{prefix}{attempt:D4}");

            if (!await db.Documents
                    .AnyAsync(d => d.ProjectId == projectId && d.BusinessKey == candidate, ct)
                    .ConfigureAwait(false))
            {
                return candidate;
            }
        }

        throw new Application.Errors.BusinessRuleException(
            "ECR-DOC-0409", "Could not find a free document business key.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-0409.businessKeyExhausted" });
    }

    /// <summary>✎ B74 P3: префікс ключа документа шаблону — <c>{код шаблону}-P{проєкт}-</c>.</summary>
    public static string TemplateKeyPrefix(string templateCode, int projectId)
        => string.Create(CultureInfo.InvariantCulture, $"{templateCode}-P{projectId}-");

    /// <summary>
    /// ✎ B74 P3: номер із ключа <c>{префікс}{номер}</c> — після префікса лише цифри; інакше <c>null</c> (ключ, заданий
    /// людиною, чи ключ іншого шаблону/проєкту).
    /// </summary>
    public static int? NumberAfter(string? businessKey, string prefix)
    {
        if (businessKey is null || businessKey.Length == prefix.Length
            || !businessKey.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        for (var i = prefix.Length; i < businessKey.Length; i++)
        {
            if (!char.IsAsciiDigit(businessKey[i]))
            {
                return null;
            }
        }

        return int.TryParse(
            businessKey.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    /// <summary>
    /// Порядковий номер із ключа <c>P{проєкт}-V{версія}-{номер}</c>; <c>null</c> —
    /// ключ іншого вигляду (заданий людиною) або чужого проєкту.
    /// </summary>
    public static int? NumberOf(string? businessKey, string prefix)
    {
        if (businessKey is null || !businessKey.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var dash = businessKey.IndexOf('-', prefix.Length);
        if (dash <= prefix.Length || dash == businessKey.Length - 1)
        {
            return null;
        }

        // ⚠ Між `V` і дефісом — лише цифри версії: `P5-V3x-0007` — не наш ключ.
        for (var i = prefix.Length; i < dash; i++)
        {
            if (!char.IsAsciiDigit(businessKey[i]))
            {
                return null;
            }
        }

        return int.TryParse(
            businessKey.AsSpan(dash + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
            ? number
            : null;
    }

    /// <summary>Подія журналу про видалення документа — `DeleteDocumentHandler.DeletedEventType`.</summary>
    private const string DeletedEventType = Application.Documents.DeleteDocumentHandler.DeletedEventType;

    /// <summary>Подія журналу про зміну ключа — `ChangeDocumentKeyHandler.EventType`.</summary>
    private const string KeyChangedEventType = Application.Documents.ChangeDocumentKeyHandler.EventType;

    /// <inheritdoc />
    /// <remarks>
    /// ✎ RPT-STABLE B2: склад документа тримає аркуші ЧИННОЇ версії, а період до X після переносу «з місяця» - аркуші
    /// старої версії. Тому аркуш «у складі», якщо в складі є аркуш з ТИМ САМИМ кодом (той самий один запит). Чи належить
    /// аркуш версії саме цього періоду, перевіряє вже подання під блокуванням (знімок версії періоду).
    /// </remarks>
    public async Task<bool> HasSheetAsync(long documentId, int sheetDefId, CancellationToken ct)
        => await db.DocumentSheets
            .AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.IsIncluded)
            .Join(db.SheetDefs, s => s.SheetDefId, d => d.Id, (s, d) => new { s.SheetDefId, d.Code })
            .AnyAsync(
                x => x.SheetDefId == sheetDefId
                     || x.Code == db.SheetDefs.Where(r => r.Id == sheetDefId).Select(r => r.Code).FirstOrDefault(),
                ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>Той самий збіг за кодом, що й <see cref="HasSheetAsync"/> (перенос версії міняє <c>SheetDefId</c>).</remarks>
    public async Task<bool> HasSheetCopyAsync(long documentId, int sheetDefId, long sheetCopyId, CancellationToken ct)
        => await db.DocumentSheets
            .AsNoTracking()
            .Where(s => s.Id == sheetCopyId && s.DocumentId == documentId && s.CopyOfId != null && s.IsIncluded)
            .Join(db.SheetDefs, s => s.SheetDefId, d => d.Id, (s, d) => new { s.SheetDefId, d.Code })
            .AnyAsync(
                x => x.SheetDefId == sheetDefId
                     || x.Code == db.SheetDefs.Where(r => r.Id == sheetDefId).Select(r => r.Code).FirstOrDefault(),
                ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<LocalizedText?> FindSheetDisplayNameAsync(
        long documentId, int sheetDefId, long? sheetCopyId, CancellationToken ct)
    {
        var rows = await (
                from sheet in db.SheetDefs.AsNoTracking()
                where sheet.Id == sheetDefId
                from part in db.DocumentSheets.Where(p => p.DocumentId == documentId && p.SheetDefId == sheet.Id).DefaultIfEmpty()
                select new
                {
                    sheet.NameL10n,
                    Id = (long?)part!.Id,
                    part.CopyOfId,
                    Ordinal = (short?)part.CopyOrdinal,
                    part.NameOverrideL10n,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (rows.Count == 0)
        {
            return null;
        }

        var name = SheetCopyNaming.Display(
            SheetCopyNaming.Effective(rows[0].NameL10n, rows.FirstOrDefault(r => r.Id is not null && r.CopyOfId is null)?.NameOverrideL10n),
            rows.FirstOrDefault(r => r.Id == sheetCopyId && sheetCopyId is not null)?.Ordinal ?? DocumentSheet.OriginalOrdinal,
            sheetCopyId is not null || rows.Exists(r => r.CopyOfId is not null));

        return name.Values.Values.All(string.IsNullOrWhiteSpace) ? null : name;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<int>> GetIncludedSheetIdsAsync(long documentId, CancellationToken ct)
        => await db.DocumentSheets
            .AsNoTracking()
            .Where(s => s.DocumentId == documentId && s.IsIncluded)
            .Select(s => s.SheetDefId)
            .Distinct()   // RS: копії діляться SheetDefId з оригіналом
            .OrderBy(id => id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>✎ integ-calc-trigger-batch: той самий відбір, що <see cref="GetIncludedSheetIdsAsync"/>, — одним запитом.</remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<int>>> GetIncludedSheetIdsOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        var rows = ids.Count == 0
            ? []
            : await db.DocumentSheets
                .AsNoTracking()
                .Where(s => ids.Contains(s.DocumentId) && s.IsIncluded)
                .Select(s => new { s.DocumentId, s.SheetDefId })
                .Distinct()   // RS: копії діляться SheetDefId з оригіналом
                .ToListAsync(ct)
                .ConfigureAwait(false);
        var byDocument = rows.ToLookup(r => r.DocumentId, r => r.SheetDefId);
        return ids.ToDictionary(id => id, id => (IReadOnlyList<int>)[.. byDocument[id].Order()]);
    }

    /// <inheritdoc />
    public async Task<int?> FindProjectIdAsync(long documentId, CancellationToken ct)
        => await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int?> FindTemplateIdAsync(long documentId, CancellationToken ct)
        => await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => d.TemplateId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int?> FindProjectTemplateVersionIdAsync(int projectId, CancellationToken ct)
        => await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => (int?)p.TemplateVersionId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<int?> FindTemplateIdOfVersionAsync(int templateVersionId, CancellationToken ct)
        => await db.TemplateVersions
            .AsNoTracking()
            .Where(v => v.Id == templateVersionId)
            .Select(v => (int?)v.TemplateId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Той самий блок, що й <c>DocumentVersionMigrationStore.LockProjectVersionAsync</c>:
    /// <c>UPDLOCK, HOLDLOCK, ROWLOCK</c> на рядку <c>doc.Project</c>. Версія читається цим самим
    /// оператором — під RCSI хінт блокування змушує читати зафіксоване, а не знімок.
    /// </remarks>
    public async Task<int?> LockProjectTemplateVersionAsync(int projectId, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "LockProjectTemplateVersionAsync called outside a transaction: the project row lock would be released immediately.");

        var versions = await db.Database
            .SqlQuery<int>($"""
                SELECT TemplateVersionId AS Value
                FROM   doc.Project WITH (UPDLOCK, HOLDLOCK, ROWLOCK)
                WHERE  Id = {projectId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return versions.Count == 0 ? null : versions[0];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ B151. Прапорець шаблону читається з <c>HOLDLOCK</c> (серіалізовне читання — під RCSI теж блокувальне, не
    /// з версії рядка; разом із <c>READCOMMITTEDLOCK</c> SQL Server його не приймає): спільний замок рядка
    /// <c>cfg.Template</c> тримається до кінця транзакції створення, тож увімкнення прапорця
    /// (<c>UPDATE</c> → X-замок) чекає, доки створення закомітиться, і бачить новий документ у своїй перевірці
    /// дублікатів; і навпаки — створення після увімкнення бачить <c>1</c>. Наявний документ шукається вже під
    /// блоком рядка проєкту (<see cref="LockProjectTemplateVersionAsync"/>): два створення в одному проєкті
    /// йдуть по черзі, і друге бачить перше. Шаблон документа — його власний <c>TemplateId</c>: створення ставить
    /// його завжди, а рядки без нього доповнює ремонт 99-epilogue на кожному розгортанні (версію проєкту тут не
    /// читаємо — сторож B74).
    /// </remarks>
    public async Task<long?> FindDocumentBlockingSingleTemplateAsync(int projectId, int templateId, CancellationToken ct)
        => (await FindTemplateLimitBlockAsync(projectId, templateId, ct).ConfigureAwait(false))?.ExistingDocumentIds[0];

    /// <inheritdoc />
    /// <remarks>
    /// ✎ P-1129-ACCESS (3b, AC-7): ліміт — <c>MaxDocumentsPerProject</c>, а без нього — булеве B151 (<c>= 1</c>; рядки, яких
    /// міграція чи сід ще не доповнили, поводяться рівно як доти). Той самий <c>HOLDLOCK</c> рядка шаблону, що й у B151
    /// (гонитва «створення ↔ зміна політики» закрита як і була), і той самий блок рядка проєкту викликача (гонитва двох
    /// створень). Документи — до <c>ліміт</c> штук (<c>TOP</c>), не повний підрахунок.
    /// </remarks>
    public async Task<TemplateLimitBlock?> FindTemplateLimitBlockAsync(int projectId, int templateId, CancellationToken ct)
    {
        _ = db.Database.CurrentTransaction
            ?? throw new InvalidOperationException(
                "FindDocumentBlockingSingleTemplateAsync called outside a transaction: the template flag lock would be released immediately.");

        var limits = await db.Database
            .SqlQuery<int?>($"""
                SELECT COALESCE(MaxDocumentsPerProject, CASE WHEN SingleDocumentPerProject = 1 THEN 1 END) AS Value
                FROM   cfg.Template WITH (HOLDLOCK, ROWLOCK)
                WHERE  Id = {templateId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (limits.Count == 0 || limits[0] is not { } limit)
        {
            return null;
        }

        var existing = await db.Database
            .SqlQuery<long>($"""
                SELECT TOP ({limit}) d.Id AS Value
                FROM   doc.Document d WITH (READCOMMITTEDLOCK)
                WHERE  d.ProjectId = {projectId}
                  AND  d.TemplateId = {templateId}
                ORDER BY d.Id
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return existing.Count >= limit ? new TemplateLimitBlock(limit, existing) : null;
    }

    /// <inheritdoc />
    public async Task<Domain.Enums.ProjectStatus?> FindProjectStatusAsync(int projectId, CancellationToken ct)
        => await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == projectId)
            .Select(p => (Domain.Enums.ProjectStatus?)p.Status)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<bool> IsProjectArchivedUnderLockAsync(long documentId, CancellationToken ct)
        => db.Database.CurrentTransaction is null
            ? throw new InvalidOperationException(
                "IsProjectArchivedUnderLockAsync called outside a transaction: the project row lock would be released immediately.")
            : ArchivedProjectLock.IsArchivedAsync(db, documentId, ct);

    /// <inheritdoc />
    public async Task<int> GetTemplateVersionIdAsync(long documentId, CancellationToken ct)
    {
        // Один запит через увесь ланцюг: документ → проєкт. Версія живе на
        // проєкті — той самий ланцюг, що в `RowStore.ResolveTableInstanceAsync`.
        // ✎ B74 P3 (D-576): документ шаблону проєкту — чинна версія ЙОГО пари (doc.ProjectTemplate); документ без
        // шаблону чи без пари (фікстури до ремонту 99-epilogue) — версія проєкту, як доти.
        var found = await (
            from document in db.Documents.AsNoTracking()
            where document.Id == documentId
            join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
            select db.ProjectTemplates
                       .Where(pt => pt.ProjectId == document.ProjectId && pt.TemplateId == document.TemplateId)
                       .Select(pt => (int?)pt.CurrentTemplateVersionId)
                       .FirstOrDefault()
                   ?? (int?)project.TemplateVersionId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return found ?? throw new Ecr.Application.Errors.NotFoundException(
            "ECR-DOC-0404",
            $"Документ {documentId} не знайдено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <inheritdoc />
    public async Task<int> GetTemplateVersionIdForPeriodAsync(long documentId, int periodKey, CancellationToken ct)
    {
        // ✎ RPT-STABLE B2: той самий один запит, але версія - ПЕРІОДУ (doc.fn_VersionOf), а не чинна версія проєкту.
        var found = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            // ✎ B74 P2: шкала шаблону документа напряму; NULL TemplateId — основний шаблон (як досі).
            .Select(d => (int?)(d.TemplateId == null
                ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey)))
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return found ?? throw new Ecr.Application.Errors.NotFoundException(
            "ECR-DOC-0404",
            $"Документ {documentId} не знайдено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <inheritdoc />
    public async Task<WorkflowMode> GetWorkflowModeForPeriodAsync(long documentId, int periodKey, CancellationToken ct)
    {
        // ✎ B75: та сама шкала версії за період, що й `GetTemplateVersionIdForPeriodAsync`, — одним запитом.
        var found = await db.Documents
            .AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => db.TemplateVersions
                .Where(v => v.Id == (d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey)))
                .Select(v => (WorkflowMode?)v.WorkflowMode)
                .FirstOrDefault())
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return found ?? WorkflowMode.SubmitApprove;
    }

    /// <inheritdoc />
    /// <remarks>✎ D-6: та сама шкала версії за період, що й <see cref="GetWorkflowModeForPeriodAsync"/>, — один запит на всі періоди.</remarks>
    public async Task<IReadOnlySet<int>> GetWorkflowNonePeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (periodKeys.Count == 0)
        {
            return new HashSet<int>();
        }

        var keys = periodKeys.Distinct().ToList();
        var document = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new { d.ProjectId, d.TemplateId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (document is null)
        {
            return new HashSet<int>();
        }

        var projectId = document.ProjectId;
        var periods = db.Periods.AsNoTracking().Where(p => p.ProjectId == projectId && keys.Contains(p.PeriodKeyValue));
        var versions = db.VersionsWithoutApproval();
        var none = await (document.TemplateId is { } own
                ? periods.Where(p => versions.Any(v => v.Id == EcrDbContext.TemplateVersionOf(projectId, own, p.PeriodKeyValue)))
                : periods.Where(p => versions.Any(v => v.Id == EcrDbContext.VersionOf(projectId, p.PeriodKeyValue))))
            .Select(p => p.PeriodKeyValue)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return none.ToHashSet();
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ `DAT-01`. Раніше документ брався ВІДСТЕЖУВАНИМ, і «дотик» їхав у
    /// базу звичайним <c>SaveChanges</c> — тобто
    /// <c>UPDATE doc.Document … WHERE RowVersion = @rv</c>, бо
    /// <c>RowVersion</c> оголошено <c>IsRowVersion()</c>
    /// (<c>DocumentConfiguration.cs:165</c>). Наслідок: два оператори, що
    /// пишуть у РІЗНІ таблиці одного документа, конфліктували на порожньому
    /// місці. Другий <c>PATCH</c> чекав X-замка на рядку документа, після
    /// коміту першого отримував 0 оновлених рядків →
    /// <c>DbUpdateConcurrencyException</c> → <c>ECR-CELL-0409</c>, і його
    /// транзакція відкочувалася ЦІЛКОМ. Рядок документа був точкою
    /// серіалізації всіх операторів документа.
    ///
    /// ⛔ Тому тут <c>ExecuteUpdateAsync</c> БЕЗ читання і БЕЗ предиката
    /// версії: «дотик» — це не правка документа, за яку хтось змагається, а
    /// відмітка часу. <c>RowVersion</c> документа лишається чинним для
    /// СПРАВЖНІХ правок документа (склад аркушів, ім'я) — його не прибрано.
    ///
    /// ⚠ Вікно <see cref="TouchWindowSeconds"/>: якщо документ уже позначено
    /// щойно, оператор не бере X-замок на його рядок узагалі — 0 оновлених
    /// рядків тут НЕ помилка, а саме те, чого ми хочемо. Дата зміни при цьому
    /// не бреше більш ніж на це вікно.
    ///
    /// ⚠ Документа немає — тихо нічого (0 рядків). Зміна комірок неіснуючого
    /// документа відхиляється раніше, зовнішнім ключем; кидати ще й тут
    /// означало б повідомляти про ту саму помилку двічі й різними словами.
    ///
    /// ⚠ <c>ExecuteUpdateAsync</c> приєднується до вже відкритої
    /// ambient-транзакції того самого <c>DbContext</c> (`Q-243`), тобто на
    /// гарячому шляху (<c>PatchCellsHandler</c>) «дотик» і далі комітиться
    /// разом із даними. Поза транзакцією (<c>CreateRowHandler</c>) він
    /// автокомітний — рівно як сусідній <c>RowStore.TouchRowsAsync</c>, який
    /// у тому самому обробнику вже виконався до цього рядка.
    /// </remarks>
    public Task TouchAsync(long documentId, int userId, DateTime utcNow, CancellationToken ct)
    {
        // Поріг рахується ДО виразу: `utcNow.AddSeconds(-5)` усередині дерева
        // виразів EF довелося б перекладати в SQL, а тут це просто константа.
        var threshold = utcNow.AddSeconds(-TouchWindowSeconds);

        return db.Documents
            .Where(d => d.Id == documentId && d.ModifiedAt < threshold)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(d => d.ModifiedAt, utcNow)
                    .SetProperty(d => d.ModifiedByUserId, userId),
                ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Те саме правило, що й <see cref="TouchAsync"/> (без читання, без предиката версії, вікно
    /// <see cref="TouchWindowSeconds"/>), лише одним оператором на всі документи пакета (D-603).
    /// </remarks>
    public Task TouchManyAsync(IReadOnlyCollection<long> documentIds, int userId, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);

        var ids = documentIds.Distinct().ToList();
        if (ids.Count == 0)
        {
            return Task.CompletedTask;
        }

        var threshold = utcNow.AddSeconds(-TouchWindowSeconds);

        return db.Documents
            .Where(d => ids.Contains(d.Id) && d.ModifiedAt < threshold)
            .ExecuteUpdateAsync(
                s => s
                    .SetProperty(d => d.ModifiedAt, utcNow)
                    .SetProperty(d => d.ModifiedByUserId, userId),
                ct);
    }

    /// <summary>
    /// Стан КОЖНОГО аркуша складу за період: рядок <c>wf.ApprovalState</c>, а
    /// де його немає — <c>Draft</c>. ЄДИНЕ місце, звідки стан аркуша беруть і
    /// картка документа (<see cref="StatesAsync"/>), і сторінка переліку
    /// (<see cref="StatesBatchAsync"/>).
    /// </summary>
    /// <remarks>
    /// ⛔ U-03. Перелік показував «—» на документі, який смуга над ним рахувала
    /// як «1 Draft», а фільтр <c>State = Draft</c> — повертав: три відповіді про
    /// стан одного документа на одному екрані. Причина — джерелом рядків тут був
    /// <c>wf.ApprovalState</c>, тобто аркуш БЕЗ рядка стану просто не потрапляв у
    /// словник, тоді як <see cref="WhereState"/> і
    /// <c>DocumentListSummaryStore</c> обидва рахують такий аркуш чернеткою
    /// (рядок стану з'являється лише з першим поданням, <c>S-17</c>).
    ///
    /// ⛔ Тому джерело рядків — СКЛАД документа (<c>doc.DocumentSheet</c>,
    /// <c>IsIncluded</c>), рівно як у тих двох; рядок стану лише ДОповнює його.
    /// Це не четверте правило, а те саме, записане на шляху читання: щоб два
    /// місця не розійшлися знову, обидва методи читають цей один запит.
    ///
    /// ⚠ Наслідок, який називаю прямо: рядок <c>ApprovalState</c> для аркуша
    /// ПОЗА складом (аркуш вилучили після подання) у словник більше не
    /// потрапляє. Так і має бути — і смуга, і фільтр його теж не бачать, а
    /// показувати стан аркуша, якого в документі немає, означало б четверту
    /// відповідь замість третьої.
    ///
    /// ⚠ Корельований підзапит, а не <c>LEFT JOIN</c> у LINQ: він перекладається
    /// в один <c>OUTER APPLY</c>, тобто запит лишається ОДИН на всю сторінку
    /// (<c>Q-167</c>) — жодного циклу по документах.
    ///
    /// ⚠ <c>PeriodKey</c> стоїть у предикаті партиційованої <c>wf.ApprovalState</c>
    /// (урок <c>WR-05</c>).
    ///
    /// ⚠ Назва й порядок аркуша (<c>SheetDef.NameL10n</c>, <c>Ordinal</c>) —
    /// з ТОГО Ж з'єднання з <c>cfg.SheetDef</c>, що вже дає код: перелік
    /// отримує назви без жодного додаткового запиту (<c>Q-167</c>). Сортування
    /// — у SQL, до <c>Take</c>: стеля обрізає хвіст, а не випадкові аркуші.
    /// </remarks>
    /// <param name="documentIds">Documents of the page (or the one document of a card).</param>
    /// <param name="periodKey">Period.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<List<SheetStateRow>> SheetStatesAsync(IReadOnlyCollection<long> documentIds, int periodKey, CancellationToken ct)
    {
        // perf-doc-list-load: the version of the period is computed once per (project, template) pair of these documents
        // (@pssVer), not by function calls for every sheet row, and sheets are matched by code once per template sheet
        // (@pssMap). The rule itself lives in PeriodSheetScope, its set form; the scope is ApprovalSheetScope.InScope:
        // included, not deleted in the template, present in the version of the period.
        var idsJson = JsonSerializer.Serialize(documentIds);

        // A batch with table variables cannot be composed: ToListAsync only.
        var rows = await db.Database
            .SqlQuery<SheetStateSqlRow>(WithSheetRule($"""
                SET NOCOUNT ON;
                DECLARE @pssPeriod int = {periodKey};
                DECLARE @pssDocs TABLE (id bigint NOT NULL PRIMARY KEY);
                INSERT INTO @pssDocs (id) SELECT DISTINCT CAST(j.value AS bigint) FROM OPENJSON({idsJson}) j;
                @@PSS_VER@@
                @@PSS_MAP@@
                SELECT s.DocumentId, sd.Code, sd.NameL10n AS Name, st.Status, s.Id AS RowId, s.SheetDefId, s.CopyOfId,
                       s.CopyOrdinal, s.NameOverrideL10n AS NameOverride
                FROM @@PSS_ROWS@@ s
                JOIN cfg.SheetDef sd ON sd.Id = s.SheetDefId AND sd.IsDeleted = 0
                OUTER APPLY (
                    SELECT TOP (1) a.Status
                    FROM wf.ApprovalState a
                    WHERE a.DocumentId = s.DocumentId AND a.SheetDefId = s.StateSheetDefId AND a.PeriodKey = @pssPeriod
                      AND (a.SheetCopyId = s.Id OR (a.SheetCopyId IS NULL AND s.CopyOfId IS NULL))
                ) st
                WHERE s.IsIncluded = 1 AND s.StateSheetDefId IS NOT NULL
                ORDER BY s.DocumentId, sd.Ordinal, sd.Code, s.CopyOrdinal, s.Id
                """))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. rows.Select(r => new SheetStateRow(
                r.DocumentId, r.Code, LocalizedText.FromJson(r.Name), (DocumentStatus?)r.Status, r.RowId, r.SheetDefId,
                r.CopyOfId, r.CopyOrdinal, r.NameOverride is null ? null : LocalizedText.FromJson(r.NameOverride))),
        ];
    }

    /// <summary>Puts the text of the period sheet rule in place of the marks (it has no braces, so the parameters stay whole).</summary>
    private static FormattableString WithSheetRule(FormattableString query)
        => System.Runtime.CompilerServices.FormattableStringFactory.Create(
            query.Format
                .Replace("@@PSS_VER@@", PeriodSheetScope.SqlMonthVersionTable("@pssPeriod", "@pssDocs"), StringComparison.Ordinal)
                .Replace("@@PSS_MAP@@", PeriodSheetScope.SqlSheetMapTable("@pssDocs"), StringComparison.Ordinal)
                .Replace("@@PSS_ROWS@@", PeriodSheetScope.SqlStateSheetRows("@pssDocs"), StringComparison.Ordinal),
            query.GetArguments());

    /// <summary>Row of the raw sheet state query.</summary>
    private sealed class SheetStateSqlRow
    {
        public long DocumentId { get; init; }

        public string Code { get; init; } = "";

        public string Name { get; init; } = "";

        public byte? Status { get; init; }

        public long RowId { get; init; }

        public int SheetDefId { get; init; }

        public long? CopyOfId { get; init; }

        public short CopyOrdinal { get; init; }

        public string? NameOverride { get; init; }
    }

    /// <summary>Аркуш складу, його назва і стан; <c>null</c> — рядка стану ще немає. Копія — окремий рядок (RS).</summary>
    private sealed record SheetStateRow(
        long DocumentId, string Code, LocalizedText NameL10n, DocumentStatus? Status,
        long RowId, int SheetDefId, long? CopyOfId, short CopyOrdinal, LocalizedText? NameOverride);

    /// <summary>Рядки запиту → аркуші контракту; аркуш без рядка стану — <c>Draft</c> (<c>U-03</c>).</summary>
    /// <remarks>
    /// ⛔ RS: оригінал має ключ <c>КОД</c>, копія — <c>КОД#sheetCopyId</c> (<c>SheetCopyNaming.StateKey</c>), назва —
    /// «&lt;Назва&gt; N» (оригінал групи з копіями — «&lt;Назва&gt; 1»; назва групи — з оригінала, інакше з шаблону).
    /// </remarks>
    private static List<DocumentSheetState> ToSheets(IReadOnlyList<SheetStateRow> rows)
    {
        var overrides = rows.Where(r => r.CopyOfId is null)
            .GroupBy(r => (r.DocumentId, r.SheetDefId))
            .ToDictionary(g => g.Key, g => g.First().NameOverride);
        var withCopies = rows.Where(r => r.CopyOfId is not null).Select(r => (r.DocumentId, r.SheetDefId)).ToHashSet();

        return
        [
            .. rows.Select(r => new DocumentSheetState(
                SheetCopyNaming.StateKey(r.Code, r.CopyOfId is null ? null : r.RowId),
                SheetCopyNaming.Display(
                    SheetCopyNaming.Effective(r.NameL10n, overrides.GetValueOrDefault((r.DocumentId, r.SheetDefId))),
                    r.CopyOrdinal, withCopies.Contains((r.DocumentId, r.SheetDefId))),
                (r.Status ?? DocumentStatus.Draft).ToString())),
        ];
    }

    /// <summary>
    /// Словник «код → стан» із тих самих аркушів — щоб <c>SheetStates</c> і
    /// <c>Sheets</c> не могли розійтися: друге поле не має власного джерела.
    /// </summary>
    private static Dictionary<string, string> ToStateMap(IReadOnlyList<DocumentSheetState> sheets)
        => sheets.ToDictionary(s => s.Code, s => s.State, StringComparer.Ordinal);

    /// <summary>Стан аркушів за період; порожньо, якщо період не вказано.</summary>
    /// <remarks>
    /// ⛔ Q-271. Ключ словника — <c>SheetDef.Code</c>, а НЕ числовий
    /// <c>SheetDefId</c>: саме так задокументовано контракт у
    /// <c>GetDocumentTablesHandler.DocumentTableDto.SheetCode</c>
    /// ("він же ключ у DocumentSummary.SheetStates"), і саме за кодом аркуша
    /// читає словник фронтенд (`DocumentPage.tsx`: `sheetStates[s.code]`).
    /// Ключ за `SheetDefId.ToString()` (число-рядок) НІКОЛИ не збігається з
    /// кодом аркуша — пошук у фронтенді завжди промахувався, і бейдж
    /// статусу подання/затвердження не оновлювався НІКОЛИ, попри те що сам
    /// запит `/submit`/`/approve` спрацьовував і стан у базі мінявся.
    /// </remarks>
    private async Task<IReadOnlyList<DocumentSheetState>> StatesAsync(
        long documentId, PeriodKeyFilter period, CancellationToken ct)
    {
        if (period.Value is not { } periodKey)
        {
            return [];
        }

        return ToSheets(await SheetStatesAsync([documentId], periodKey, ct).ConfigureAwait(false));
    }

    /// <summary>Стан аркушів кількох документів ОДНИМ запитом; порожньо, якщо період не вказано.</summary>
    /// <remarks>
    /// ⛔ Q-167 (аудит фази 2, продуктивність). Той самий стан, що й
    /// <see cref="StatesAsync"/> — буквально той самий запит
    /// (<see cref="SheetStatesAsync"/>), лише для сторінки документів разом:
    /// `WHERE DocumentId IN (...)`, згруповано на клієнті, а не запит на
    /// кожен документ сторінки.
    ///
    /// ⚠ Документ БЕЗ жодного аркуша складу у словнику відсутній — як і
    /// раніше. Рядка для нього тут узяти нізвідки: словник — «аркуш → стан»,
    /// а аркушів немає.
    /// </remarks>
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<DocumentSheetState>>> StatesBatchAsync(
        IReadOnlyList<long> documentIds, PeriodKeyFilter period, CancellationToken ct)
    {
        if (period.Value is not { } periodKey || documentIds.Count == 0)
        {
            return new Dictionary<long, IReadOnlyList<DocumentSheetState>>();
        }

        var states = await SheetStatesAsync(documentIds, periodKey, ct).ConfigureAwait(false);

        // ⚠ `GroupBy` на клієнті зберігає порядок рядків усередині групи —
        // тобто порядок аркушів із SQL (`Ordinal`).
        return states
            .GroupBy(s => s.DocumentId)
            .ToDictionary(
                g => g.Key,
                IReadOnlyList<DocumentSheetState> (g) => ToSheets([.. g]));
    }

    /// <summary>Фільтр зведеного стану документа за період (<c>BE-09b</c>).</summary>
    /// <remarks>
    /// ⛔ Правило — ТЕ САМЕ, що в смузі (<see cref="DocumentListSummaryStore"/>):
    /// аркуш складу без рядка стану — чернетка; хоч один відхилений — Rejected;
    /// Approved — усі аркуші. Інше правило дало б фільтр, що розходиться з цифрою
    /// над таблицею.
    /// <para>
    /// ✎ UAT-recalc-ux: <c>state = null</c> — «частково подано»: є поданий/затверджений і є неподаний видимий аркуш,
    /// жодного відхиленого. <c>Draft</c> — жоден видимий аркуш не поданий і не затверджений.
    /// </para>
    /// </remarks>
    private IQueryable<Document> WhereState(
        IQueryable<Document> documents, DocumentStatus? state, bool noApproval, IQueryable<WorkflowNoneKey> noneKeys,
        int periodKey, IQueryable<Domain.Entities.Documents.DocumentSheet> sheets)
    {

        // ✎ B147 (B75): документ, чия версія шаблону за період — без подання й затвердження, має власний стан «без
        // погодження» і в жоден із п'яти станів не входить (те саме правило — смуга `DocumentListSummaryStore`).
        // Ключі — лише цього періоду (`WorkflowNoneScope.ForPeriodAsync`), тож збіг — за проєктом і шаблоном документа.
        Expression<Func<Document, bool>> withoutApproval = d => noneKeys.Any(n =>
            n.ProjectId == d.ProjectId && n.TemplateId == d.TemplateId);
        if (noApproval)
        {
            return documents.Where(withoutApproval);
        }

        documents = documents.Where(Not(withoutApproval));

        // ⛔ Схований від читача аркуш не бере участі в зведеному стані (ту саму межу накладає смуга):
        // інакше `state=Rejected` знаходив би документ, відхилений лише схованим аркушем.
        // ⛔ N1-01: схований — ПАРА «проєкт, аркуш»: версія шаблону спільна для кількох проєктів, а `Deny Sheet`
        // може стояти лише в A. Плаский `SheetDefId IN (...)` ховав би цей аркуш і в документах B.
        // ✎ D-444 (AN-131): документ-надання учасника має ВЛАСНІ межі — пари «документ, аркуш» (VisibleSheetsAsync).
        var states = db.ApprovalStates.Where(a => a.PeriodKey == periodKey);

        // ✎ B2 L1 (знахідка 14): склад — У ПЕРІОДІ (рядок, аркуша якого немає у версії періоду, не рахується), а стан рядка
        // шукається під аркушем ВЕРСІЇ ПЕРІОДУ (`PeriodSheetRule.StateOf`), не під `s.SheetDefId`: після переносу «з місяця»
        // стани старих періодів лежать на аркушах старої версії. Без переносу правило дає `s.SheetDefId`.
        sheets = sheets.Where(s => PeriodSheetRule.StateOf(s, periodKey) != null).Expand(db);

        Expression<Func<Document, bool>> rejected = d => sheets.Any(s => s.DocumentId == d.Id
            && states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, periodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null)) && a.Status == DocumentStatus.Rejected));
        Expression<Func<Document, bool>> draftSheet = d => sheets.Any(s => s.DocumentId == d.Id
            && !states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, periodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null)) && a.Status != DocumentStatus.Draft));

        Expression<Func<Document, bool>> sentSheet = d => sheets.Any(s => s.DocumentId == d.Id
            && states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, periodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null))
                && (a.Status == DocumentStatus.Submitted || a.Status == DocumentStatus.Approved)));

        var filtered = state switch
        {
            DocumentStatus.Rejected => documents.Where(rejected),

            // ✎ UAT-recalc-ux: Draft — ЖОДЕН видимий аркуш не поданий і не затверджений (частково подані — окремо).
            DocumentStatus.Draft => documents.Where(Not(rejected)).Where(Not(sentSheet)),
            null => documents.Where(Not(rejected)).Where(draftSheet).Where(sentSheet),
            DocumentStatus.Submitted => documents.Where(Not(rejected)).Where(Not(draftSheet))
                .Where(d => sheets.Any(s => s.DocumentId == d.Id
                    && states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, periodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null)) && a.Status == DocumentStatus.Submitted))),
            DocumentStatus.Approved => documents
                .Where(d => sheets.Any(s => s.DocumentId == d.Id))
                .Where(d => !sheets.Any(s => s.DocumentId == d.Id
                    && !states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, periodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null)) && a.Status == DocumentStatus.Approved))),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown document state."),
        };

        return filtered.Expand(db);
    }

    /// <summary>
    /// Рядки складу ДОКУМЕНТІВ <paramref name="documents"/>, видимі читачеві: та сама межа, що в смузі (S18, N1-01, D-444).
    /// Діє лише для цих документів. Без меж — без звернення до бази.
    /// </summary>
    /// <remarks>
    /// ⚠ b25: схованість рахується раз над рядками складу в пам'яті, і в запит іде КОРОТШИЙ перелік id (видимі чи сховані).
    /// Доти пари (у виконавця — всі аркуші всіх версій на кожен документ) розбирались <c>OPENJSON</c> у корельованих
    /// підзапитах: перелік за рік із 50 документами-наданнями — 50 с.
    /// </remarks>
    private async Task<IQueryable<Domain.Entities.Documents.DocumentSheet>> VisibleSheetsAsync(
        IQueryable<Document> documents, DocumentListFilter filter, CancellationToken ct)
    {
        var sheets = ApprovalSheetScope.InScope(db);
        var bounds = ReaderBounds.Of(new DocumentListFilter(
            null, null, HiddenSheetDefIds: filter.HiddenSheetDefIds,
            Participation: filter.Participation is { } own ? own with { HiddenTables = null, HiddenColumns = null } : null));
        if (bounds is null)
        {
            return sheets;
        }

        var rows = await (
                from s in sheets
                join d in documents on s.DocumentId equals d.Id
                select new { s.Id, s.DocumentId, d.ProjectId, s.SheetDefId })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var visible = new List<long>();
        var hidden = new List<long>();
        foreach (var row in rows)
        {
            (bounds.HidesSheet(row.DocumentId, row.ProjectId, row.SheetDefId) ? hidden : visible).Add(row.Id);
        }

        if (hidden.Count <= visible.Count)
        {
            var hiddenIds = hidden.ToArray();
            return sheets.Where(s => !hiddenIds.Contains(s.Id));
        }

        var visibleIds = visible.ToArray();
        return sheets.Where(s => visibleIds.Contains(s.Id));
    }
    /// <summary>
    /// ✎ g2 (макет 08.11): документи проєктів, що мають хоч один період у році <paramref name="year"/> — межа переліку
    /// за рік (той самий предикат, що в <c>DocumentListSummaryStore.SummarizeYearAsync</c>).
    /// </summary>
    private IQueryable<Document> WhereProjectYear(IQueryable<Document> documents, int year)
    {
        var from = year * 100;
        var to = (year + 1) * 100;

        return documents.Where(d => db.Periods.Any(p => p.ProjectId == d.ProjectId
                                                        && p.PeriodKeyValue > from && p.PeriodKeyValue < to));
    }

    /// <summary>
    /// ✎ B109: період, за який фільтр <see cref="DocumentListFilter.TemplateCode"/> бере чинну версію: заданий період;
    /// без нього — кінець року (<c>YYYY99</c>: остання версія шкали з <c>fromPeriodKey</c> ≤ кінця року, D-511); без обох —
    /// поточна версія (<see cref="MaxPeriodKey"/>, як у колонці «Version» без періоду).
    /// </summary>
    private static int TemplateCodeVersionKey(PeriodKeyFilter period, DocumentListFilter filter)
        => period.Value ?? (filter.Year is { } year ? (year * 100) + 99 : MaxPeriodKey);

    /// <summary>
    /// ✎ B109: документи, версія шаблону яких за період <paramref name="versionKey"/> належить шаблону з кодом
    /// <paramref name="templateCode"/>. Версія — шкали ШАБЛОНУ ДОКУМЕНТА (<c>fn_TemplateVersionOf</c>), документ без шаблону
    /// (NULL, старий білд) — основного шаблону проєкту (<c>fn_VersionOf</c>), як <see cref="GetTemplateVersionIdForPeriodAsync"/>
    /// (D-502). Невідомий код — порожньо (підзапит версій нічого не дає), не помилка.
    /// </summary>
    private IQueryable<Document> WhereTemplateCode(IQueryable<Document> documents, string templateCode, int versionKey)
    {
        var versionsOfCode = db.TemplateVersions
            .Where(v => db.Templates.Any(t => t.Id == v.TemplateId && t.Code == templateCode))
            .Select(v => v.Id);

        return documents.Where(d => versionsOfCode.Contains(d.TemplateId == null
            ? EcrDbContext.VersionOf(d.ProjectId, versionKey)
            : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, versionKey)));
    }

    /// <summary>
    /// ✎ 2026-11-07 Period clarity (п. e2): фільтр стану документа за РІК без періоду.
    /// </summary>
    /// <remarks>
    /// ⛔ Правило року — ТЕ САМЕ п'ятистанове правило, що й за місяць (<see cref="WhereState"/>), лише над
    /// клітинками «видимий аркуш складу × РОЗПОЧАТИЙ період проєкту в році» (стан періоду не <c>Scheduled</c>):
    /// <c>Rejected</c> — хоч одна клітинка повернута; <c>Draft</c> — жодна не подана/затверджена; <c>PartlySubmitted</c> —
    /// є подана/затверджена і є неподана; <c>Submitted</c> — неподаних немає, хоч одна лише подана; <c>Approved</c> — усі
    /// затверджені. Майбутні (<c>Scheduled</c>) місяці не тягнуть рік у «частково» — у них ще нема чого подавати.
    /// </remarks>
    private IQueryable<Document> WhereYearState(
        IQueryable<Document> documents, DocumentStatus? state, bool noApproval, IQueryable<WorkflowNoneKey> noneKeys, int year,
        IQueryable<Domain.Entities.Documents.DocumentSheet> sheets)
    {

        var from = year * 100;
        var to = (year + 1) * 100;
        var started = db.Periods.Where(p => p.PeriodKeyValue > from && p.PeriodKeyValue < to && p.State != PeriodState.Scheduled);
        var states = db.ApprovalStates.Where(a => a.PeriodKey > from && a.PeriodKey < to);

        // ✎ B147 (B75): розпочаті періоди ДОКУМЕНТА (документ × період його проєкту) і з них — періоди З ПОГОДЖЕННЯМ:
        // період, де версія документа без подання й затвердження, клітинок стану не дає (те саме правило — смуга
        // `DocumentListSummaryStore.SummarizeYearAsync`). Єдине місце відсікання для всіх предикатів нижче.
        var startedOfDocument = db.Documents.Join(
            started, d => d.ProjectId, p => p.ProjectId,
            (d, p) => new { DocumentId = d.Id, d.ProjectId, d.TemplateId, PeriodKey = p.PeriodKeyValue });
        var periods = startedOfDocument.Where(c => !noneKeys.Any(n =>
            n.ProjectId == c.ProjectId && n.TemplateId == c.TemplateId && n.PeriodKey == c.PeriodKey));

        // «Без погодження» за рік: розпочаті періоди є, і жодного з погодженням.
        Expression<Func<Document, bool>> withoutApproval = d =>
            startedOfDocument.Any(c => c.DocumentId == d.Id) && !periods.Any(c => c.DocumentId == d.Id);
        if (noApproval)
        {
            return documents.Where(withoutApproval);
        }

        documents = documents.Where(Not(withoutApproval));

        // Клітинка стану — рядок `wf.ApprovalState` аркуша складу в розпочатому періоді проєкту документа.
        // ✎ B2 L1 (знахідка 14): клітинка — пара «рядок складу, період», у якій аркуш є у версії ПЕРІОДУ
        // (`PeriodSheetRule.StateOf != null`); стан клітинки шукається під аркушем версії того періоду (`a.PeriodKey`).
        Expression<Func<Document, bool>> anyCell = d => sheets.Any(s => s.DocumentId == d.Id
            && periods.Any(p => p.DocumentId == d.Id && PeriodSheetRule.StateOf(s, p.PeriodKey) != null));
        Expression<Func<Document, bool>> rejected = d => sheets.Any(s => s.DocumentId == d.Id
            && states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, a.PeriodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null))
                && a.Status == DocumentStatus.Rejected && periods.Any(p => p.DocumentId == d.Id && p.PeriodKey == a.PeriodKey)));
        Expression<Func<Document, bool>> sentCell = d => sheets.Any(s => s.DocumentId == d.Id
            && states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, a.PeriodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null))
                && (a.Status == DocumentStatus.Submitted || a.Status == DocumentStatus.Approved)
                && periods.Any(p => p.DocumentId == d.Id && p.PeriodKey == a.PeriodKey)));
        Expression<Func<Document, bool>> submittedCell = d => sheets.Any(s => s.DocumentId == d.Id
            && states.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, a.PeriodKey) && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null))
                && a.Status == DocumentStatus.Submitted && periods.Any(p => p.DocumentId == d.Id && p.PeriodKey == a.PeriodKey)));
        Expression<Func<Document, bool>> draftCell = d => sheets.Any(s => s.DocumentId == d.Id
            && periods.Any(p => p.DocumentId == d.Id && PeriodSheetRule.StateOf(s, p.PeriodKey) != null
                && !states.Any(a => a.DocumentId == d.Id && a.PeriodKey == p.PeriodKey && a.SheetDefId == PeriodSheetRule.StateOf(s, p.PeriodKey)
                    && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null)) && a.Status != DocumentStatus.Draft)));
        Expression<Func<Document, bool>> notApprovedCell = d => sheets.Any(s => s.DocumentId == d.Id
            && periods.Any(p => p.DocumentId == d.Id && PeriodSheetRule.StateOf(s, p.PeriodKey) != null
                && !states.Any(a => a.DocumentId == d.Id && a.PeriodKey == p.PeriodKey && a.SheetDefId == PeriodSheetRule.StateOf(s, p.PeriodKey)
                    && (a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null)) && a.Status == DocumentStatus.Approved)));

        var filtered = state switch
        {
            DocumentStatus.Rejected => documents.Where(rejected),
            DocumentStatus.Draft => documents.Where(Not(rejected)).Where(Not(sentCell)),
            null => documents.Where(Not(rejected)).Where(draftCell).Where(sentCell),
            DocumentStatus.Submitted => documents.Where(Not(rejected)).Where(Not(draftCell)).Where(submittedCell),
            DocumentStatus.Approved => documents.Where(anyCell).Where(Not(notApprovedCell)),
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown document state."),
        };

        return filtered.Expand(db);
    }

    /// <summary>
    /// ✎ 2026-11-07 Period clarity (п. e2): стан погодження кожного документа сторінки за КОЖЕН період проєкту в році —
    /// ОДНИМ запитом (без N+1).
    /// </summary>
    /// <remarks>
    /// Визначення стану клітинки «документ × період» — те саме, що у фільтра <c>state</c> і смуги (лише видимі аркуші
    /// складу, S18): повернутий → <c>Rejected</c>; жодного поданого/затвердженого → <c>Draft</c>; є і поданий, і неподаний →
    /// <c>PartlySubmitted</c>; усі затверджені → <c>Approved</c>; інакше <c>Submitted</c>. Смуга показує всі періоди року
    /// (і <c>Scheduled</c> — як <c>Draft</c>), фільтр року бере лише розпочаті.
    /// </remarks>
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<DocumentPeriodState>>> PeriodStatesBatchAsync(
        long[] documentIds, int year, DocumentListFilter filter, IQueryable<WorkflowNoneKey> noneKeys, CancellationToken ct)
    {
        if (documentIds.Length == 0)
        {
            return new Dictionary<long, IReadOnlyList<DocumentPeriodState>>();
        }

        var sheets = await VisibleSheetsAsync(db.Documents.Where(d => documentIds.Contains(d.Id)), filter, ct).ConfigureAwait(false);
        var from = year * 100;
        var to = (year + 1) * 100;

        // ✎ perf-doc-cold-open: раніше ОДИН запит рахував чотири лічильники (Total/Rejected/Submitted/Approved), і кожен
        // повторював правило `PeriodSheetRule.StateOf` (підзапити + `fn_TemplateVersionOf`/`fn_VersionOf`, що SQL Server
        // перераховує на КОЖЕН рядок `cfg.SheetDef`, а не раз на пару «документ × період») — ~0,9 с на 50 документах із 20
        // аркушами. Тепер версія документа за період береться РАЗ на клітинку, склад аркушів і довідник аркушів версій — окремими
        // короткими запитами, правило `PeriodSheetScope.StateSheetDefIdExpression` застосовується в пам'яті
        // (`ResolvePeriodSheet`), а лічильники — за рядками `wf.ApprovalState` року. Визначення стану клітинки те саме
        // (`CellState`); порядок — за документом і періодом.
        var cells = await db.Documents
            .AsNoTracking()
            .Where(d => documentIds.Contains(d.Id))
            .Join(
                db.Periods.Where(p => p.PeriodKeyValue > from && p.PeriodKeyValue < to),
                d => d.ProjectId,
                p => p.ProjectId,
                (d, p) => new { DocumentId = d.Id, d.ProjectId, d.TemplateId, PeriodKey = p.PeriodKeyValue })
            .Select(c => new
            {
                c.DocumentId,
                c.PeriodKey,
                // ✎ B147 (B75): версія документа за цей період без подання й затвердження — клітинка «без погодження».
                WorkflowNone = noneKeys.Any(n =>
                    n.ProjectId == c.ProjectId && n.TemplateId == c.TemplateId && n.PeriodKey == c.PeriodKey),
                // Версія шаблону документа за період — та сама підстановка, що в правилі (`NULL` — версії немає).
                Version = (int?)(c.TemplateId == null
                    ? EcrDbContext.VersionOf(c.ProjectId, c.PeriodKey)
                    : EcrDbContext.TemplateVersionOf(c.ProjectId, c.TemplateId.Value, c.PeriodKey)),
            })
            .OrderBy(r => r.DocumentId)
            .ThenBy(r => r.PeriodKey)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var sheetRows = await sheets
            .Where(x => documentIds.Contains(x.DocumentId))
            .Select(x => new { x.Id, x.DocumentId, x.SheetDefId, x.CopyOfId })
            .AsNoTracking()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var versionIds = cells.Where(c => c.Version != null).Select(c => c.Version!.Value).Distinct().ToArray();
        var ownDefIds = sheetRows.Select(x => x.SheetDefId).Distinct().ToArray();
        var defs = await db.SheetDefs
            .AsNoTracking()
            .Where(sd => versionIds.Contains(sd.TemplateVersionId) || ownDefIds.Contains(sd.Id))
            .Select(sd => new { sd.Id, sd.Code, sd.TemplateVersionId, sd.IsDeleted })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var codeOfDef = defs.ToDictionary(sd => sd.Id, sd => sd.Code);
        var defByVersionCode = defs
            .Where(sd => !sd.IsDeleted)
            .GroupBy(sd => (sd.TemplateVersionId, sd.Code))
            .ToDictionary(g => g.Key, g => g.Min(sd => sd.Id));
        var sheetsOfDocument = sheetRows.ToLookup(x => x.DocumentId);

        var statusRows = await db.ApprovalStates
            .AsNoTracking()
            .Where(a => a.PeriodKey > from && a.PeriodKey < to && documentIds.Contains(a.DocumentId)
                && (a.Status == DocumentStatus.Rejected || a.Status == DocumentStatus.Submitted || a.Status == DocumentStatus.Approved))
            .Select(a => new { a.DocumentId, a.PeriodKey, a.SheetDefId, a.SheetCopyId, a.Status })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var statesByKey = statusRows
            .GroupBy(a => (a.DocumentId, a.PeriodKey, a.SheetDefId))
            .ToDictionary(g => g.Key, g => g.Select(a => (a.SheetCopyId, a.Status)).ToArray());

        return cells
            .GroupBy(r => r.DocumentId)
            .ToDictionary(
                g => g.Key,
                IReadOnlyList<DocumentPeriodState> (g) => [.. g.Select(r =>
                {
                    if (r.WorkflowNone)
                    {
                        return new DocumentPeriodState(r.PeriodKey, Application.Documents.ListDocumentsHandler.StateNoApproval);
                    }

                    // ✎ B2 (виправлення L1): правило `PeriodSheetScope` — аркуш за кодом у версії періоду; документ, жоден аркуш
                    // якого у версії не знаходиться, лишається на своїх аркушах, інакше аркуш, якого у версії немає, не рахується.
                    var own = sheetsOfDocument[r.DocumentId].ToList();
                    int? ResolveByCode(int sheetDefId) =>
                        r.Version is { } version && codeOfDef.TryGetValue(sheetDefId, out var code)
                        && defByVersionCode.TryGetValue((version, code), out var inVersion)
                            ? inVersion
                            : null;
                    var documentLivesOnVersion = own.Any(x => ResolveByCode(x.SheetDefId) != null);

                    int total = 0, rejected = 0, submitted = 0, approved = 0;
                    foreach (var x in own)
                    {
                        var def = ResolveByCode(x.SheetDefId) ?? (documentLivesOnVersion ? null : x.SheetDefId);
                        if (def is null)
                        {
                            continue;
                        }

                        total++;
                        if (!statesByKey.TryGetValue((r.DocumentId, r.PeriodKey, def.Value), out var states))
                        {
                            continue;
                        }

                        // Те саме з'єднання, що й раніше: `a.SheetCopyId == s.Id || (a.SheetCopyId == null && s.CopyOfId == null)`.
                        bool Has(DocumentStatus status) =>
                            states.Any(a => a.Status == status && (a.SheetCopyId == x.Id || (a.SheetCopyId == null && x.CopyOfId == null)));
                        rejected += Has(DocumentStatus.Rejected) ? 1 : 0;
                        submitted += Has(DocumentStatus.Submitted) ? 1 : 0;
                        approved += Has(DocumentStatus.Approved) ? 1 : 0;
                    }

                    return new DocumentPeriodState(r.PeriodKey, CellState(total, rejected, submitted, approved));
                })]);
    }

    /// <summary>
    /// ✎ 10.11: діючі винятки «закритий місяць відкрито для документа» (<c>doc.DocumentPeriodReopen</c>) — не закриті й зі
    /// строком після моменту запиту. ЄДИНЕ місце предиката для фільтра <c>HasReopenedMonths</c> і позначки
    /// <see cref="DocumentSummary.ReopenedPeriods"/> (той самий, що <c>DocumentPeriodReopen.IsActiveAt</c>).
    /// </summary>
    private IQueryable<DocumentPeriodReopen> ActiveReopens(DocumentListFilter filter)
    {
        // Час — лише через `IClock` (`ForbiddenApiTests`); без підмінного годинника — системний.
        var now = filter.AsOfUtc ?? (staleClock ?? new SystemClock()).UtcNow;
        return db.DocumentPeriodReopens.AsNoTracking().Where(x => x.ClosedAt == null && x.OpenUntil > now);
    }

    /// <summary>✎ 10.11: діючі винятки документів сторінки ОДНИМ запитом (без N+1), за зростанням місяця.</summary>
    private async Task<IReadOnlyDictionary<long, IReadOnlyList<DocumentReopenedPeriod>>> ReopenedPeriodsBatchAsync(
        long[] documentIds, DocumentListFilter filter, CancellationToken ct)
    {
        if (documentIds.Length == 0)
        {
            return new Dictionary<long, IReadOnlyList<DocumentReopenedPeriod>>();
        }

        var rows = await ActiveReopens(filter)
            .Where(x => documentIds.Contains(x.DocumentId))
            .OrderBy(x => x.DocumentId)
            .ThenBy(x => x.PeriodKeyValue)
            .Select(x => new { x.DocumentId, x.PeriodKeyValue, x.OpenUntil })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .GroupBy(r => r.DocumentId)
            .ToDictionary(
                g => g.Key,
                IReadOnlyList<DocumentReopenedPeriod> (g) => [.. g.Select(r => new DocumentReopenedPeriod(
                    r.PeriodKeyValue, DateTime.SpecifyKind(r.OpenUntil, DateTimeKind.Utc)))]);
    }

    /// <summary>П'ять станів документа за лічильниками аркушів (те саме правило, що й <see cref="WhereState"/>).</summary>
    internal static string CellState(int total, int rejected, int submitted, int approved)
    {
        if (rejected > 0)
        {
            return nameof(DocumentStatus.Rejected);
        }

        if (submitted + approved == 0)
        {
            return nameof(DocumentStatus.Draft);
        }

        if (total - submitted - approved > 0)
        {
            return Application.Documents.ListDocumentsHandler.StatePartlySubmitted;
        }

        return approved == total ? nameof(DocumentStatus.Approved) : nameof(DocumentStatus.Submitted);
    }

    /// <summary>
    /// Рядки складу (<c>doc.DocumentSheet.Id</c>), де аркуш схований від читача В ПРОЄКТІ документа (N1-01).
    /// </summary>
    /// <remarks>
    /// ⚠ Сирий SQL із парами JSON-ом (<c>OPENJSON … WITH (p, i)</c>): пару «проєкт, аркуш» LINQ у `IN`
    /// не перекладає, а предикат — той самий <c>h.p = d.ProjectId</c>, що в смузі
    /// (<c>DocumentListSummaryStore</c>). Лишається <c>IQueryable</c> — компонується підзапитом.
    /// </remarks>
    private IQueryable<long> HiddenSheetRows(IReadOnlyCollection<(int ProjectId, int Id)> hidden)
    {
        var pairs = PairsJson(hidden);

        return db.Database
            .SqlQuery<long>($"""
                SELECT ds.Id AS Value
                  FROM doc.DocumentSheet AS ds
                  JOIN doc.Document AS d ON d.Id = ds.DocumentId
                  JOIN OPENJSON({pairs}) WITH (p int '$.p', i int '$.i') AS h
                    ON h.p = d.ProjectId AND h.i = ds.SheetDefId
                """);
    }

    /// <summary>D-444: рядки складу (<c>doc.DocumentSheet.Id</c>) за парами «документ, аркуш», схованими від учасника.</summary>
    private IQueryable<long> HiddenParticipantSheetRows(IReadOnlyCollection<(long DocumentId, int SheetDefId)> hidden)
    {
        var pairs = JsonSerializer.Serialize(hidden.Select(x => new { d = x.DocumentId, i = x.SheetDefId }));

        return db.Database
            .SqlQuery<long>($"""
                SELECT ds.Id AS Value
                  FROM doc.DocumentSheet AS ds
                  JOIN OPENJSON({pairs}) WITH (d bigint '$.d', i int '$.i') AS h
                    ON h.d = ds.DocumentId AND h.i = ds.SheetDefId
                """);
    }

    /// <summary>Пари «проєкт, Id» як JSON-масив <c>[{"p":1,"i":2}]</c> для <c>OPENJSON</c>; <c>null</c> — порожній.</summary>
    private static string PairsJson(IReadOnlyCollection<(int ProjectId, int Id)>? pairs)
        => JsonSerializer.Serialize((pairs ?? []).Select(x => new { p = x.ProjectId, i = x.Id }));

    private static Expression<Func<T, bool>> Not<T>(Expression<Func<T, bool>> predicate)
        => Expression.Lambda<Func<T, bool>>(Expression.Not(predicate.Body), predicate.Parameters);

    /// <summary>
    /// Документи, код чи назва яких містить <paramref name="term"/> (без регістру).
    /// </summary>
    /// <remarks>
    /// ⚠ Сирий SQL з параметром, не склеєний рядок. Назви — JSON у <c>nvarchar(max)</c>, а
    /// <c>ToJson</c> екранує кирилицю в <c>\uXXXX</c>, тож <c>LIKE</c> по сирому
    /// стовпцю її не знайде: <c>OPENJSON</c> розкодовує (той самий прийом, що в
    /// <c>SearchStore</c>). Регістр — за зіставленням бази (CI), метасимволи
    /// екрануються. Індексу під <c>LIKE '%q%'</c> немає й не потрібен: це відбір
    /// серед документів видимих проєктів.
    /// </remarks>
    private IQueryable<long> DocumentIdsMatching(string term)
    {
        var pattern = "%" + term
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal)
            .Replace("[", @"\[", StringComparison.Ordinal) + "%";

        return db.Database
            .SqlQuery<long>($"""
                SELECT d.Id AS Value
                  FROM doc.Document AS d
                 WHERE d.BusinessKey LIKE {pattern} ESCAPE N'\'
                    OR EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(d.NameL10n) = 1 THEN d.NameL10n END) AS n
                                WHERE n.value COLLATE DATABASE_DEFAULT LIKE {pattern} ESCAPE N'\')
                """);
    }

    /// <summary>РІЗНІ пари «документ, колонка» з хоч однією пізньою правкою (<c>D-70</c>) — не обмежено сторінкою.</summary>
    /// <remarks>
    /// ⚠ Сирий SQL: <c>aud.CellChange</c> навмисно поза моделлю EF (незмінний журнал).
    /// Без періоду — пізня правка за будь-який період.
    ///
    /// ⛔ ЄДИНЕ місце, де живе предикат «пізня правка» (<c>BE-09b</c>): і
    /// позначка в рядку (<see cref="LateEditsBatchAsync"/>), і фільтр
    /// <c>hasLateEdits</c> у <see cref="ListAsync"/> компонують САМЕ цей
    /// запит — другого визначення немає.
    /// ⛔ b25 (репетиція, doc 96: 61 608 пізніх правок у 1 226 колонках): DISTINCT — ПЕРШИМ, а межі читача — лише над
    /// різними парами. Доти схованість (три пошуки й шість розборів <c>OPENJSON</c>) рахувалась на КОЖЕН рядок журналу:
    /// ~1 с навіть без меж, 60 с і 503 — для виконавця передачі, де схована майже вся структура.
    /// </remarks>
    /// <param name="period">The month; without it, any.</param>
    /// <param name="distinct">Each pair once, for a reader with bounds.</param>
    /// <param name="few">The documents of a card or a page: always a seek in the index of the late edits; <c>null</c> - all that the reader sees.</param>
    private IQueryable<LateEditColumn> LateEditColumns(PeriodKeyFilter period, bool distinct, long[]? few)
    {
        // ⛔ perf-doc-card: without the hint a plan made for a document whose edits are a large part of the journal expects to meet one at
        // once and walks the whole journal by time. The plan is kept, and a document without late edits walks it to the end.
        var hint = few is not null ? "WITH (INDEX(IX_CellChange_LateEdit), FORCESEEK)" : string.Empty;

        // ⚠ P1-05 (AN-109): два тексти запиту замість «catch-all» `(@any = 1 OR c.PeriodKey = @p)`. Один кешований
        // план мусив годитися для обох значень `@any`, тож `PeriodKey` у ньому був лише залишковим фільтром, а
        // позначка за період ділила план із позначкою «за будь-який період». Тепер запит за період несе
        // `c.PeriodKey = @p` як звичайний sargable-предикат (придатний для індексу з хвоста нижче).
        // ⛔ Межі `ChangedAt` тут НЕМАЄ свідомо: з даних її не вивести без втрат. Правка періоду можлива задовго
        // до його початку (`OpenOffsetDays` може бути від'ємним, правка «поза вікном» за Warn-політикою, D-239),
        // а пізньою вона стає і в стані Open — після Reopen аркуша (D-70 б). Будь-яка вигадана межа мовчки
        // знімала б позначку.
        object[] args = [];
        var periodPredicate = string.Empty;
        if (period.Value is { } periodKey)
        {
            periodPredicate = "AND c.PeriodKey = {0}";
            args = [periodKey];
        }

        // The documents stand inside DISTINCT: asked from outside, a plan made for a page with many late edits read all of them for
        // every other page too (395 pages instead of 45), and with the hint alone some plans could not be made at all (Msg 8622).
        var documents = string.Empty;
        if (distinct && few is not null)
        {
            var list = args.Length == 0 ? "{0}" : "{1}";
            documents = $"JOIN OPENJSON({list}) WITH (Id bigint '$') AS i ON i.Id = c.DocumentId";
            args = [.. args, JsonSerializer.Serialize(few)];
        }

        var sql = System.Runtime.CompilerServices.FormattableStringFactory.Create(
            $$"""
            SELECT {{(distinct ? "DISTINCT " : string.Empty)}}c.DocumentId, c.ColumnDefId
              FROM aud.CellChange AS c {{hint}} {{documents}}
             WHERE c.IsLateEdit = 1
               {{periodPredicate}}
            """,
            args);

        return db.Database.SqlQuery<LateEditColumn>(sql);
    }

    /// <summary>Документи з хоч однією пізньою правкою, ВИДИМОЮ читачеві, серед <paramref name="documents"/>.</summary>
    /// <param name="documents">Документи, про які питають.</param>
    /// <param name="period">Період; без нього — будь-який.</param>
    /// <param name="hidden">Що схована від читача; пари «проєкт, Id» / «документ, Id».</param>
    /// <param name="few">The ids of <paramref name="documents"/> for a card or a page; <c>null</c> - all that the reader sees.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ R-7: пізня правка колонки, схованої від читача (аркуш/таблиця/колонка), не дає позначки — інакше вона розкриває,
    /// що у схованому аркуші щось правили після прогону.
    /// ⛔ N1-01: це ПАРИ «проєкт, Id»: версія шаблону спільна для кількох проєктів, а схований аркуш/таблиця/колонка — лише
    /// в тому проєкті, де стоїть заборона чи звуження.
    /// ✎ D-446: документ-надання учасника має ВЛАСНІ межі — пари «документ, Id», ті самі, що фільтр стану (D-444) і картка (R-7).
    /// Колонка чи документ, яких уже немає в схемі, — не сховані (як доти).
    /// ⚠ b25: пари не їдуть у SQL (схованого учаснику — десятки тисяч колонок на документ): база віддає лише РІЗНІ колонки
    /// з пізніми правками, а рішення — пошуком у множині. Кількість запитів стала.
    /// </remarks>
    private async Task<HashSet<long>> LateEditDocumentsAsync(
        IQueryable<Document> documents, PeriodKeyFilter period, DocumentListFilter hidden, long[]? few, CancellationToken ct)
    {
        var bounds = ReaderBounds.Of(hidden);
        var late = LateEditColumns(period, distinct: bounds is not null, few);
        if (bounds is null)
        {
            // ⛔ perf-doc-card: no DISTINCT here. One late edit is enough for a yes, and DISTINCT reads all of them first (68 631 of one
            // document on every opening of its card).
            return [.. await documents
                .Where(d => late.Any(l => l.DocumentId == d.Id))
                .Select(d => d.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false)];
        }

        var rows = await (
                from l in late
                join d in documents on l.DocumentId equals d.Id
                join c in db.ColumnDefs.AsNoTracking().IgnoreQueryFilters() on l.ColumnDefId equals c.Id into columns
                from c in columns.DefaultIfEmpty()
                join t in db.TableDefs.AsNoTracking().IgnoreQueryFilters() on c.TableDefId equals t.Id into tables
                from t in tables.DefaultIfEmpty()
                select new
                {
                    l.DocumentId,
                    d.ProjectId,
                    ColumnDefId = (int?)c.Id,
                    TableDefId = (int?)t.Id,
                    SheetDefId = (int?)t.SheetDefId,
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var result = new HashSet<long>();
        foreach (var row in rows)
        {
            if (!result.Contains(row.DocumentId)
                && (row.ColumnDefId is not { } column || row.TableDefId is not { } table || row.SheetDefId is not { } sheet
                    || !bounds.Hides(row.DocumentId, row.ProjectId, sheet, table, column)))
            {
                result.Add(row.DocumentId);
            }
        }

        return result;
    }

    private sealed record LateEditColumn(long DocumentId, int ColumnDefId);

    /// <summary>Межі читача (сховані пари) — множинами: рішення за аркуш чи колонку — сталі пошуки.</summary>
    private sealed class ReaderBounds
    {
        private readonly Dictionary<int, HashSet<int>[]> _byProject = [];
        private readonly Dictionary<long, HashSet<int>[]> _byDocument = [];

        /// <summary>Межі фільтра; <c>null</c> — нічого не схованo.</summary>
        public static ReaderBounds? Of(DocumentListFilter hidden)
        {
            var bounds = new ReaderBounds();
            Add(bounds._byProject, 0, hidden.HiddenSheetDefIds);
            Add(bounds._byProject, 1, hidden.HiddenTableDefIds);
            Add(bounds._byProject, 2, hidden.HiddenColumnDefIds);
            Add(bounds._byDocument, 0, hidden.Participation?.HiddenSheets);
            Add(bounds._byDocument, 1, hidden.Participation?.HiddenTables);
            Add(bounds._byDocument, 2, hidden.Participation?.HiddenColumns);
            return bounds._byProject.Count == 0 && bounds._byDocument.Count == 0 ? null : bounds;
        }

        public bool Hides(long documentId, int projectId, int sheet, int table, int column)
            => Hides(_byProject.GetValueOrDefault(projectId), sheet, table, column)
               || Hides(_byDocument.GetValueOrDefault(documentId), sheet, table, column);

        public bool HidesSheet(long documentId, int projectId, int sheet)
            => _byProject.GetValueOrDefault(projectId)?[0].Contains(sheet) == true
               || _byDocument.GetValueOrDefault(documentId)?[0].Contains(sheet) == true;

        private static bool Hides(HashSet<int>[]? sets, int sheet, int table, int column)
            => sets is not null && (sets[0].Contains(sheet) || sets[1].Contains(table) || sets[2].Contains(column));

        private static void Add<TKey>(Dictionary<TKey, HashSet<int>[]> sets, int kind, IReadOnlyCollection<(TKey Key, int Id)>? pairs)
            where TKey : notnull
        {
            // ⚠ Однаковий перелік Id кількох документів (учасник з тим самим зрізом) — ОДНА множина, а не копія на документ.
            if (pairs is HiddenPairCollection<TKey> grouped)
            {
                var shared = new Dictionary<IReadOnlyList<int>, HashSet<int>>(ReferenceEqualityComparer.Instance);
                foreach (var (key, ids) in grouped.Groups)
                {
                    if (!shared.TryGetValue(ids, out var set))
                    {
                        shared[ids] = set = [.. ids];
                    }

                    For(sets, key)[kind] = set;
                }

                return;
            }

            foreach (var (key, id) in pairs ?? [])
            {
                For(sets, key)[kind].Add(id);
            }
        }

        private static HashSet<int>[] For<TKey>(Dictionary<TKey, HashSet<int>[]> sets, TKey key)
            where TKey : notnull
        {
            if (!sets.TryGetValue(key, out var found))
            {
                sets[key] = found = [[], [], []];
            }

            return found;
        }
    }
    /// <inheritdoc />
    public async Task<bool> HasVisibleLateEditsAsync(
        long documentId, PeriodKeyFilter period, DocumentListFilter hidden, CancellationToken ct)
    {
        var late = await LateEditsBatchAsync([documentId], period, ct, hidden).ConfigureAwait(false);
        return late.Contains(documentId);
    }

    /// <summary>Документи сторінки з хоч однією пізньою правкою — одним запитом.</summary>
    private Task<HashSet<long>> LateEditsBatchAsync(
        IReadOnlyList<long> documentIds, PeriodKeyFilter period, CancellationToken ct,
        DocumentListFilter hidden = default)
    {
        if (documentIds.Count == 0)
        {
            return Task.FromResult<HashSet<long>>([]);
        }

        // Масив, а не `IReadOnlyList`: та сама причина, що й `allowedProjects`
        // вище — `Contains` над масивом EF перекладає в параметризований `IN`.
        var ids = documentIds.ToArray();

        return LateEditDocumentsAsync(
            db.Documents.AsNoTracking().Where(d => ids.Contains(d.Id)), period, hidden, ids, ct);
    }
    /// <summary>
    /// Документи сторінки із застарілими результатами (значення - відколи) - одним запитом;
    /// <c>null</c> - ні періоду, ні року немає, застарілість не визначена. ✎ g4: за роком (<paramref name="yearKeys"/>) —
    /// застарілий хоч в одному періоді року, «відколи» — найраніший момент.
    /// </summary>
    private async Task<Dictionary<long, DateTime?>?> StaleResultsBatchAsync(
        IReadOnlyList<long> documentIds, PeriodKeyFilter period, int[]? yearKeys,
        bool mapFetched, IReadOnlyDictionary<long, DateTime?>? fetchedMap, CancellationToken ct)
    {
        if (period.Value is not { } periodKey)
        {
            return yearKeys is null
                ? null
                : await StaleResultsYearBatchAsync(documentIds, yearKeys, mapFetched, fetchedMap, ct).ConfigureAwait(false);
        }

        if (documentIds.Count == 0)
        {
            return [];
        }

        // LP-45 (етап 2): карта ВСЬОГО періоду (кеш, один запит) - сторінка лише відбирає з неї свої документи в
        // пам'яті. Видимість уже застосована: `documentIds` прийшли з запиту документів із межею грантів.
        var map = mapFetched ? fetchedMap : (await StaleMap.GetAsync(periodKey, [null], ct).ConfigureAwait(false))[0];
        if (map is null)
        {
            // Карта переповнена (понад стелю): прямий запит по ids сторінки, як у 1885c2c77.
            return await StaleResultsDirectAsync(documentIds, period, ct).ConfigureAwait(false);
        }

        var found = new Dictionary<long, DateTime?>();
        foreach (var id in documentIds)
        {
            if (map.TryGetValue(id, out var since))
            {
                found[id] = since;
            }
        }

        return found;
    }

    /// <summary>
    /// ✎ g4: позначка сторінки за РІК — з об'єднаної карти року (<see cref="StaleResultsYear"/>); карта переповнена —
    /// вузький прямий запит по ids сторінки за кожен період року, об'єднаний так само.
    /// </summary>
    private async Task<Dictionary<long, DateTime?>> StaleResultsYearBatchAsync(
        IReadOnlyList<long> documentIds, int[] yearKeys,
        bool mapFetched, IReadOnlyDictionary<long, DateTime?>? fetchedMap, CancellationToken ct)
    {
        if (documentIds.Count == 0 || yearKeys.Length == 0)
        {
            return [];
        }

        var map = mapFetched
            ? fetchedMap
            : (await StaleResultsYear.GetAsync(StaleMap, yearKeys, [null], ct).ConfigureAwait(false))[0];

        var found = new Dictionary<long, DateTime?>();
        if (map is null)
        {
            foreach (var periodKey in yearKeys)
            {
                var month = await StaleResultsDirectAsync(documentIds, new PeriodKeyFilter(periodKey), ct).ConfigureAwait(false);
                StaleResultsYear.Merge(found, month!);
            }

            return found;
        }

        foreach (var id in documentIds)
        {
            if (map.TryGetValue(id, out var since))
            {
                found[id] = since;
            }
        }

        return found;
    }

    /// <summary>
    /// Те саме, що <see cref="StaleResultsBatchAsync"/>, але вузьким запитом по ids БЕЗ карти й кешу
    /// (той самий предикат у формі для набору документів, <see cref="StaleResultsByIdsQuery"/>): картка документа і
    /// деградація при переповненні карти.
    /// </summary>
    private async Task<Dictionary<long, DateTime?>?> StaleResultsDirectAsync(
        IReadOnlyList<long> documentIds, PeriodKeyFilter period, CancellationToken ct)
    {
        if (period.Value is not { } periodKey)
        {
            return null;
        }

        if (documentIds.Count == 0)
        {
            return [];
        }

        // ⛔ Форма для НАБОРУ документів (StaleResultsByIdsQuery), а не плоска форма періоду, звужена `IN (…)`: та читала
        // всю історію результатів документа й довідникову частину всього періоду (Land 21.11: 6-49 с, 503 під перерахунком).
        var found = new Dictionary<long, DateTime?>();
        foreach (var ids in StaleResultsByIdsQuery.Chunks(documentIds))
        {
            var rows = await StaleResultsByIdsQuery.Documents(db, periodKey, ids)
                .TagWith(StaleResultsMapCache.DirectTag)
                .OrderBy(r => r.DocumentId)
                .Take(ids.Length)
                .ToListAsync(ct)
                .ConfigureAwait(false);

            // Kind::Unspecified з datetime2 - у JSON без `Z` читався б як локальний час; журнал пише UTC (L3-01).
            foreach (var r in rows)
            {
                found[r.DocumentId] = r.Since is { } since ? DateTime.SpecifyKind(since, DateTimeKind.Utc) : null;
            }
        }

        return found;
    }

    /// <summary>
    /// ✎ LAND-YEAR B24: застарілість картки документа річної розкладки — хоч в одному місяці року (АБО), «відколи» —
    /// найраніший момент. Предикат той самий (<see cref="StaleResultsQuery.Documents"/>), лише по місяцях року з
    /// актуальним прогоном проєкту (<see cref="StaleResultsYear.PeriodKeysAsync"/>): 2 запити на картку незалежно від
    /// кількості місяців (ключі + одне об'єднання). Інші розкладки сюди не потрапляють.
    /// </summary>
    private async Task<Dictionary<long, DateTime?>> StaleResultsYearCardAsync(
        long documentId, int projectId, int year, CancellationToken ct)
    {
        var keys = await StaleResultsYear.PeriodKeysAsync(db, year, projectId, ct).ConfigureAwait(false);
        var found = new Dictionary<long, DateTime?>();
        if (keys.Length == 0)
        {
            return found;
        }

        var rows = await keys
            .Select(k => StaleResultsByIdsQuery.Documents(db, k, [documentId]))
            .Aggregate(Queryable.Concat)
            .OrderBy(r => r.Since)
            .Take(keys.Length)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Рядок на місяць; «відколи» — найраніший (Merge). Kind::Unspecified з datetime2 — журнал пише UTC (L3-01).
        foreach (var row in rows)
        {
            StaleResultsYear.Merge(found, new Dictionary<long, DateTime?>
            {
                [row.DocumentId] = row.Since is { } since ? DateTime.SpecifyKind(since, DateTimeKind.Utc) : null,
            });
        }

        return found;
    }

    /// <summary>
    /// Рядок переліку документів.
    /// </summary>
    /// <remarks>
    /// Названий тип, а не анонімний, і це не стиль. Анонімний тип містить
    /// фігурну дужку, яка розриває вираз на два «речення» — і архітектурне
    /// правило «немає <c>ToListAsync</c> без <c>Take</c>» бачить другу
    /// половину без межі. Правило право: читати його код має бути так само
    /// легко, як людині.
    /// </remarks>
    private sealed record DocumentRow(
        long Id, int ProjectId, string BusinessKey, DateTime CreatedAt, int SheetCount,
        Domain.ValueObjects.LocalizedText? NameL10n, DateTime ModifiedAt, string? ModifiedByDisplayName,
        string? OwnerDisplayName, ApproverRow? EventApprover, string? StateApproverDisplayName,
        PeriodKind? ProjectPeriodKind, int OwnerUserId,
        string? TemplateVersion, TemplateLayout? Layout, bool MultiVersion = false, bool WorkflowNone = false,
        int? TemplateId = null, string? TemplateCode = null);

    /// <summary>Who made the latest approval event that nothing took back, and the display name, if the user exists.</summary>
    private sealed record ApproverRow(int? UserId, string? DisplayName);

    /// <summary>Скільки номерів перебирати, шукаючи вільний ключ.</summary>
    private const int MaxKeyAttempts = 1000;

    /// <summary>Базовий розкид номера на першому повторі (`DAT-09`).</summary>
    private const int KeySpreadStep = 32;

    /// <summary>Стеля розкиду: далі номер уже нічого не каже людині.</summary>
    private const int MaxKeySpread = 256;

    /// <summary>
    /// Скільки разів у цьому запиті вже просили ключ (`DAT-09`).
    /// </summary>
    /// <remarks>
    /// ⚠ Поле екземпляра, а не статичне: сховище <c>Scoped</c>, тобто один
    /// екземпляр на HTTP-запит. Статичний лічильник розкидував би номери й
    /// там, де жодної гонитви немає.
    /// </remarks>
    private int _keyRequests;

    /// <summary>
    /// Вікно «дотику» документа в секундах (`DAT-01`).
    /// </summary>
    /// <remarks>
    /// ⚠ Компроміс названий прямо: дата зміни документа може відставати від
    /// правди щонайбільше на ці секунди. Платня за це — відсутність X-замка
    /// на рядку документа в переважній більшості <c>PATCH</c>, тобто
    /// відсутність точки, де всі оператори документа стають у чергу один за
    /// одним.
    /// </remarks>
    private const int TouchWindowSeconds = 5;
}
