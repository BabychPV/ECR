using System.Data;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Projects;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="IWorkflowStore"/> над <see cref="EcrDbContext"/>.</summary>
/// <param name="db">Контекст.</param>
/// <param name="windowDefaults">✎ project-window: системне типове зміщення вікна; <c>null</c> (тести) — 45.</param>
/// <param name="windowResolver">✎ project-window: резолвер вікна; <c>null</c> — вбудований.</param>
public sealed class WorkflowStore(
    EcrDbContext db,
    IProjectWindowDefaults? windowDefaults = null,
    IProjectWindowResolver? windowResolver = null) : IWorkflowStore
{
    /// <summary>Правило ефективного стану періоду — те саме, що в рішенні про запис (F-08).</summary>
    private static readonly Domain.Services.PeriodStateCalculator PeriodStates = new();

    /// <inheritdoc />
    public async Task<Domain.Enums.PeriodState> EffectivePeriodStateAsync(
        Period period, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(period);

        var project = await db.Projects
            .AsNoTracking()
            .Where(p => p.Id == period.ProjectId)
            .Select(p => new { p.Status, p.PeriodStart, p.PeriodEnd, p.WindowOffsetDays, p.TimeZoneId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        // ⚠ Лише для АКТИВНОГО проєкту — як у `AccessDecisionService` і в самій
        // задачі станів (`A7-25`): періоди чернетки за датами не просуваються.
        if (project is null || project.Status != Domain.Enums.ProjectStatus.Active)
        {
            return period.State;
        }

        var window = await windowResolver.ResolveAsync(
                windowDefaults,
                new ProjectWindowFacts(project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId),
                ct)
            .ConfigureAwait(false);

        return PeriodStates.Effective(period, utcNow, window.PeriodGrace);
    }

    /// <inheritdoc />
    public async Task<Domain.Enums.PeriodState?> TemplateRulePeriodStateAsync(
        long documentId, Period period, Domain.Enums.PeriodState projectState, DateTime utcNow, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(period);

        var periodKey = period.PeriodKeyValue;
        var project = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new
                {
                    p.Status,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.WindowOffsetDays,
                    p.TimeZoneId,
                    // ✎ project-window (етап 2, §5.2 п. 3): правило шаблону документа в проєкті — тим самим запитом.
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == d.ProjectId
                                  && ((d.TemplateId != null && pt.TemplateId == d.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (d.TemplateId == null
                                              ? EcrDbContext.VersionOf(d.ProjectId, periodKey)
                                              : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, periodKey))))
                            from pp in db.PeriodPolicies.Where(pol => (int?)pol.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new Security.TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        if (project?.Rule is null || !Domain.Services.TemplatePeriodRule.AffectsPeriodData(project.Rule.Kind))
        {
            return null;
        }

        return await Security.TemplateRuleFacts.PeriodStateAsync(
                projectState, project.Rule, period, project.Status == Domain.Enums.ProjectStatus.Active,
                new ProjectWindowFacts(project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId),
                windowResolver, windowDefaults, utcNow, ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<bool> HasDocumentPeriodReopenAsync(
        long documentId, PeriodKey periodKey, DateTime utcNow, CancellationToken ct)
    {
        var key = periodKey.Value;
        return db.DocumentPeriodReopens
            .AsNoTracking()
            .AnyAsync(x => x.DocumentId == documentId && x.PeriodKeyValue == key && x.ClosedAt == null && x.OpenUntil > utcNow, ct);
    }

    /// <inheritdoc />
    public Task<bool> IsDocumentProjectArchivedOrArchivingAsync(long documentId, CancellationToken ct)
        => (from document in db.Documents.AsNoTracking()
            where document.Id == documentId
            join project in db.Projects.AsNoTracking() on document.ProjectId equals project.Id
            select project)
            .AnyAsync(p => p.Status == Domain.Enums.ProjectStatus.Archived || p.IsArchiving, ct);

    /// <summary>Порожній набір версій методологій для зрізу без розрахунків.</summary>
    /// <remarks>
    /// Колонка <c>NOT NULL</c> навмисно: «версій не було» і «версії не
    /// записали» — різні речі, і порожній об'єкт відрізняє першу від другої.
    /// </remarks>
    private const string NoMethodologies = "{}";

    /// <inheritdoc />
    public async Task<ApprovalRoute?> FindRouteAsync(
        int projectId, int templateVersionId, CancellationToken ct)
    {
        // ⚠ ОДИН запит на всі рівні, а не чотири по черзі: подання і
        // затвердження — часті операції, і чотири походи в базу заради
        // таблиці на кілька рядків були б платою ні за що.
        // ✎ B155: маршрут шаблону — того шаблону, якому належить версія (підзапит у тому самому зверненні).
        var templateOfVersion = db.TemplateVersions
            .Where(v => v.Id == templateVersionId)
            .Select(v => (int?)v.TemplateId);
        var candidates = await db.ApprovalRoutes
            .AsNoTracking()
            .Include(r => r.Steps)
            .Where(r => r.IsActive
                        && (r.ProjectId == null || r.ProjectId == projectId)
                        && (r.TemplateVersionId == null || r.TemplateVersionId == templateVersionId)
                        && (r.TemplateId == null || r.TemplateId == templateOfVersion.FirstOrDefault()))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Найконкретніший виграє; при рівній конкретності — стабільний
        // порядок за кодом, щоб вибір не залежав від порядку рядків у базі.
        // ⛔ Правило — одне на затвердження й на чергу «До погодження» (ФВ-12.5): `ApprovalRoute.Resolve`.
        // Кандидат-маршрут шаблону вже відфільтрований за шаблоном версії — його `TemplateId` і є шаблон версії.
        var templateId = candidates.Find(r => r.TemplateId is not null)?.TemplateId;
        return ApprovalRoute.Resolve(candidates, projectId, templateId, templateVersionId);
    }

    /// <inheritdoc />
    public async Task<ApprovalRoute?> FindScopedRouteAsync(int? projectId, int? templateId, CancellationToken ct)
        => await db.ApprovalRoutes
            .Include(r => r.Steps)
            .Where(r => r.ProjectId == projectId && r.TemplateId == templateId && r.TemplateVersionId == null)
            .OrderBy(r => r.Code)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovalRoute>> ListActiveRoutesAsync(CancellationToken ct)
        => await db.ApprovalRoutes
            .AsNoTracking()
            .Include(r => r.Steps)
            .Where(r => r.IsActive)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<int?> GeneralApproverRoleIdAsync(CancellationToken ct) => GeneralApprover.RoleIdAsync(db, ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<InFlightSheet>> ListInFlightSheetsAsync(
        int? projectId, int? templateId, CancellationToken ct)
    {
        // Версія — як у `RouteScopeAsync` (версія ПЕРІОДУ шаблону документа: власного, B74, або основного); шаблон —
        // власний шаблон документа або шаблон цієї версії (без нових читань `Project.TemplateVersionId`, B74).
        // ⚠ Шкали без рядка для пари (проєкт, шаблон) дають NULL-версію — не падіння.
        var versioned =
            from s in db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db)
            join d in db.Documents.AsNoTracking() on s.DocumentId equals d.Id
            where s.Status == Domain.Enums.DocumentStatus.Submitted
            select new
            {
                s.Id,
                s.DocumentId,
                s.SheetDefId,
                s.PeriodKey,
                s.SheetCopyId,
                d.ProjectId,
                OwnTemplateId = d.TemplateId,
                s.CurrentStepId,
                TemplateVersionId = (int?)(d.TemplateId == null
                    ? EcrDbContext.VersionOf(d.ProjectId, s.PeriodKey)
                    : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, s.PeriodKey)),
            };

        var rows = versioned.Select(r => new
        {
            r.Id,
            r.DocumentId,
            r.SheetDefId,
            r.PeriodKey,
            r.SheetCopyId,
            r.ProjectId,
            r.CurrentStepId,
            r.TemplateVersionId,
            TemplateId = r.OwnTemplateId ?? db.TemplateVersions
                .Where(v => v.Id == r.TemplateVersionId)
                .Select(v => (int?)v.TemplateId)
                .FirstOrDefault(),
        });

        if (projectId is { } project)
        {
            rows = rows.Where(r => r.ProjectId == project);
        }

        if (templateId is { } template)
        {
            rows = rows.Where(r => r.TemplateId == template);
        }

        var list = await rows
            .OrderBy(r => r.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. list.Select(r => new InFlightSheet(
                r.Id, r.DocumentId, r.SheetDefId, r.PeriodKey, r.SheetCopyId, r.ProjectId, r.TemplateId,
                r.TemplateVersionId ?? 0, r.CurrentStepId)),
        ];
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<long, InFlightSheetNames>> ListInFlightSheetNamesAsync(
        IReadOnlyCollection<InFlightSheet> sheets, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        if (sheets.Count == 0)
        {
            return new Dictionary<long, InFlightSheetNames>();
        }

        // ⛔ Три запити на весь перелік (≤ 200), незалежно від його довжини: документ із проєктом, аркуші шаблону,
        // склад документів (назва групи, номер копії, «чи є копії»). Не запит на аркуш (B155-names).
        var documentIds = sheets.Select(s => s.DocumentId).Distinct().ToList();
        var sheetDefIds = sheets.Select(s => s.SheetDefId).Distinct().ToList();

        var documents = await (
                from d in db.Documents.AsNoTracking()
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                where documentIds.Contains(d.Id)
                select new { d.Id, d.BusinessKey, d.NameL10n, ProjectCode = p.Code, ProjectName = p.NameL10n })
            .ToDictionaryAsync(d => d.Id, ct)
            .ConfigureAwait(false);

        var sheetDefs = await db.SheetDefs.AsNoTracking()
            .Where(s => sheetDefIds.Contains(s.Id))
            .Select(s => new { s.Id, s.Code, s.NameL10n })
            .ToDictionaryAsync(s => s.Id, ct)
            .ConfigureAwait(false);

        var composition = await db.DocumentSheets.AsNoTracking()
            .Where(s => documentIds.Contains(s.DocumentId) && sheetDefIds.Contains(s.SheetDefId))
            .Select(s => new { s.Id, s.DocumentId, s.SheetDefId, s.CopyOfId, s.CopyOrdinal, s.NameOverrideL10n })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var groups = composition
            .GroupBy(s => (s.DocumentId, s.SheetDefId))
            .ToDictionary(
                g => g.Key,
                g => (Override: g.FirstOrDefault(s => s.CopyOfId == null)?.NameOverrideL10n, HasCopies: g.Any(s => s.CopyOfId != null)));
        var copyOrdinals = composition.Where(s => s.CopyOfId != null).ToDictionary(s => s.Id, s => s.CopyOrdinal);

        var names = new Dictionary<long, InFlightSheetNames>(sheets.Count);
        foreach (var sheet in sheets)
        {
            if (!documents.TryGetValue(sheet.DocumentId, out var document)
                || !sheetDefs.TryGetValue(sheet.SheetDefId, out var sheetDef))
            {
                continue;
            }

            var group = groups.TryGetValue((sheet.DocumentId, sheet.SheetDefId), out var found) ? found : (Override: null, HasCopies: false);
            var ordinal = sheet.SheetCopyId is { } copyId && copyOrdinals.TryGetValue(copyId, out var copyOrdinal)
                ? copyOrdinal
                : DocumentSheet.OriginalOrdinal;
            var display = Domain.ValueObjects.SheetCopyNaming.Display(
                Domain.ValueObjects.SheetCopyNaming.Effective(sheetDef.NameL10n, group.Override),
                ordinal,
                group.HasCopies || sheet.SheetCopyId is not null);

            names[sheet.StateId] = new InFlightSheetNames(
                document.ProjectCode, document.ProjectName, document.BusinessKey, document.NameL10n,
                sheetDef.Code, sheetDef.NameL10n, ordinal, display);
        }

        return names;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovalState>> GetStatesAsync(IReadOnlyCollection<long> stateIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stateIds);
        if (stateIds.Count == 0)
        {
            return [];
        }

        var ids = stateIds.ToArray();
        return await db.ApprovalStates.Where(s => ids.Contains(s.Id)).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<ApprovalTemplateRef?> FindTemplateAsync(int templateId, CancellationToken ct)
    {
        var row = await db.Templates
            .AsNoTracking()
            .Where(t => t.Id == templateId)
            .Select(t => new
            {
                t.Id,
                t.Code,
                t.NameL10n,
                Mode = db.TemplateVersions
                    .Where(v => v.TemplateId == t.Id)
                    .OrderByDescending(v => v.Id)
                    .Select(v => (Domain.Enums.WorkflowMode?)v.WorkflowMode)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is null
            ? null
            : new ApprovalTemplateRef(row.Id, row.Code, row.NameL10n, row.Mode == Domain.Enums.WorkflowMode.None);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Лише <c>doc.ProjectTemplate</c> (B74: шаблони проєкту, основний — теж там), без нових читань
    /// <c>Project.TemplateVersionId</c> (сторож B74).
    /// </remarks>
    public async Task<IReadOnlyList<ApprovalTemplateRef>> ListProjectTemplatesAsync(int projectId, CancellationToken ct)
    {
        var templates = await db.Templates
            .AsNoTracking()
            .Where(t => db.ProjectTemplates.Any(x => x.ProjectId == projectId && x.TemplateId == t.Id))
            .Select(t => new
            {
                t.Id,
                t.Code,
                t.NameL10n,
                Mode = db.TemplateVersions
                    .Where(v => v.TemplateId == t.Id)
                    .OrderByDescending(v => v.Id)
                    .Select(v => (Domain.Enums.WorkflowMode?)v.WorkflowMode)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return
        [
            .. templates
                .OrderBy(t => t.Code, StringComparer.Ordinal)
                .Select(t => new ApprovalTemplateRef(t.Id, t.Code, t.NameL10n, t.Mode == Domain.Enums.WorkflowMode.None)),
        ];
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ D1 (B155, 16.11): лише маршрут ПРОЄКТУ — без версії шаблону. Доти тут стояв перший-ліпший маршрут
    /// з <c>ProjectId = @id</c>, і за наявності маршруту «проєкт × версія» редактор маршруту проєкту читав,
    /// переписував або видаляв саме його.
    /// </remarks>
    public async Task<ApprovalRoute?> FindProjectRouteAsync(int projectId, CancellationToken ct)
        => await db.ApprovalRoutes
            .Include(r => r.Steps)
            .Where(r => r.ProjectId == projectId && r.TemplateVersionId == null)
            .OrderBy(r => r.Code)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public async Task AddRouteAsync(ApprovalRoute route, CancellationToken ct)
    {
        await db.ApprovalRoutes.AddAsync(route, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Кроки прибираються ЯВНО. `FK_AS_Route` оголошений `Restrict` ще від
    /// Етапу 3, і покластися на каскад означало б, що прибирання маршруту
    /// падає на зовнішньому ключі — а виявилося б це вже тоді, коли хтось
    /// спробував повернути одноетапне затвердження.
    /// </remarks>
    public async Task RemoveRouteAsync(ApprovalRoute route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);

        var steps = await StepsToRemoveAsync(route, ct).ConfigureAwait(false);

        db.ApprovalSteps.RemoveRange(steps);
        db.ApprovalRoutes.Remove(route);
    }

    /// <inheritdoc />
    public async Task RemoveStepsAsync(ApprovalRoute route, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(route);

        var steps = await StepsToRemoveAsync(route, ct).ConfigureAwait(false);

        // ⚠ Спершу ПОЗНАЧИТИ видаленими, потім прибрати з колекції. У
        // зворотному порядку EF бачить відвʼязану дитину з обовʼязковим
        // ключем і відмовляється зберігати зміни взагалі.
        db.ApprovalSteps.RemoveRange(steps);
        route.ClearSteps();
    }

    /// <summary>Кроки маршруту, які треба позначити видаленими: відстежувані (прочитані разом із маршрутом) І поточні в базі.</summary>
    /// <remarks>
    /// ⛔ Гонка двох одночасних замін маршруту (CI, server-part api-7: 500 + 200). Маршрут обробник читає з кроками
    /// (<c>Include</c>), а повторний запит кроків тут під RCSI бачить останній ЗАКОМІЧЕНИЙ стан: якщо між двома
    /// читаннями інший запит замінив кроки, запит повертає вже ЙОГО кроки, а прочитані раніше лишаються у трекері
    /// незміненими. Видаляти лише перечитані означало б, що <c>ClearSteps</c> (або видалення маршруту) відвʼязує
    /// незмінені кроки від обовʼязкового <c>Restrict</c>-звʼязку — EF валить збереження
    /// <c>InvalidOperationException</c> («association … has been severed»), голий 500.
    /// Видалення ВСІХ відстежуваних кроків прибирає розірваний звʼязок: <c>DELETE</c> уже видаленого іншим запитом
    /// кроку зачіпає 0 рядків → <c>DbUpdateConcurrencyException</c> → <c>409 ECR-CELL-0409 concurrentChange</c>
    /// (<c>UnitOfWork</c>), як і задумано для гонки за наявним маршрутом (B150). Перечитування лишається для
    /// маршруту, завантаженого без кроків.
    /// </remarks>
    private async Task<List<ApprovalStep>> StepsToRemoveAsync(ApprovalRoute route, CancellationToken ct)
    {
        // ⚠ Знімок ДО запиту: виправлення навігацій допише перечитані кроки в ту саму колекцію маршруту.
        var steps = route.Steps.ToList();

        var current = await db.ApprovalSteps
            .Where(s => s.ApprovalRouteId == route.Id)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var step in current)
        {
            if (!steps.Contains(step))
            {
                steps.Add(step);
            }
        }

        return steps;
    }

    /// <inheritdoc />
    public async Task<int?> FirstMissingRoleAsync(IReadOnlyCollection<int> roleIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(roleIds);

        var distinct = roleIds.Distinct().ToList();
        var existing = (await db.Roles.AsNoTracking()
                .Where(r => distinct.Contains(r.Id))
                .Select(r => r.Id)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();

        foreach (var id in roleIds)
        {
            if (!existing.Contains(id))
            {
                return id;
            }
        }

        return null;
    }

    /// <inheritdoc />
    public Task<ApprovalState> GetOrCreateAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => GetOrCreateCoreAsync(documentId, sheetDefId, periodKey, null, ct);

    /// <inheritdoc />
    public Task<ApprovalState> GetOrCreateCopyAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => GetOrCreateCoreAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <summary>Стан оригіналу (<paramref name="sheetCopyId"/> = <c>null</c>) або копії аркуша за період.</summary>
    /// <remarks>
    /// ⛔ RS: фільтр за копією обов'язковий і для оригіналу — без нього <c>FirstOrDefault</c> міг би повернути стан
    /// КОПІЇ, і подання оригіналу змінило б не той рядок.
    /// </remarks>
    private async Task<ApprovalState> GetOrCreateCoreAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        var existing = await db.ApprovalStates
            .FirstOrDefaultAsync(
                s => s.DocumentId == documentId
                     && s.SheetDefId == sheetDefId
                     && s.PeriodKey == periodKey.Value
                     && s.SheetCopyId == sheetCopyId,
                ct)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            return existing;
        }

        // Відсутній рядок означає Draft, а не помилку: стан з'являється в
        // момент першої дії, а не разом із документом.
        var created = new ApprovalState(documentId, sheetDefId, periodKey.Value, sheetCopyId);
        db.ApprovalStates.Add(created);
        return created;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The row of the year is read under a lock: a deletion that runs at the same time does not find the hidden row, so it either
    /// ends before this reads, or finds the row shown again.
    /// </remarks>
    public Task ShowHiddenRowsAsync(ApprovalState state, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(state);

        return db.Database.ExecuteSqlAsync(
            $"""
            DECLARE @state bigint = {state.Id}, @period int = {state.PeriodKey};
            DELETE FROM wf.ApprovedLateColumn WHERE ApprovalStateId = @state;
            IF EXISTS (SELECT 1 FROM wf.ApprovedHiddenRow WHERE ApprovalStateId = @state)
            BEGIN
                DECLARE @first int = (SELECT MIN(p.PeriodKey) FROM doc.Period p JOIN doc.Document d ON d.ProjectId = p.ProjectId
                                      WHERE d.Id = {state.DocumentId} AND p.PeriodKey / 100 = @period / 100);
                UPDATE r
                SET    r.IsDeleted = 0
                FROM   wf.ApprovedHiddenRow h
                JOIN   doc.TableRow r       ON r.PeriodKey = @period AND r.Id = h.TableRowId
                JOIN   doc.TableInstance ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
                JOIN   doc.TableInstance fi ON fi.PeriodKey = @first AND fi.DocumentId = ti.DocumentId AND fi.TableDefId = ti.TableDefId
                                           AND fi.SheetCopyId IS NULL
                JOIN   doc.TableRow y WITH (UPDLOCK) ON y.PeriodKey = @first AND y.TableInstanceId = fi.Id AND y.RowKey = r.RowKey
                                           AND y.IsDeleted = 0
                WHERE  h.ApprovalStateId = @state AND r.IsDeleted = 1;
                DELETE FROM wf.ApprovedHiddenRow WHERE ApprovalStateId = @state;
            END;
            """,
            ct);
    }

    /// <inheritdoc />
    public async Task AddEventAsync(ApprovalEvent approvalEvent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(approvalEvent);

        await db.ApprovalEvents.AddAsync(approvalEvent, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovalEventRecord>> GetHistoryAsync(
        long documentId, PeriodKey periodKey, int limit, CancellationToken ct, long? sheetCopyId = null)
    {
        // ⚠ Користувач приєднується ЛІВИМ з'єднанням: `ByUserId = null` — це
        // системний перехід, і внутрішнє з'єднання мовчки викинуло б його з журналу.
        // `Id` — другий ключ порядку: кілька дій можуть мати той самий `At`.
        var query =
            from e in db.ApprovalEvents.AsNoTracking()
            join sheet in db.SheetDefs.AsNoTracking() on e.SheetDefId equals sheet.Id
            join u in db.Users.AsNoTracking() on e.ByUserId equals (int?)u.Id into users
            from user in users.DefaultIfEmpty()
            where e.DocumentId == documentId && e.PeriodKey == periodKey.Value
                  && e.SheetCopyId == sheetCopyId
            orderby e.At descending, e.Id descending
            select new ApprovalEventRecord(
                sheet.Code, e.FromStatus, e.ToStatus, e.Action, e.ByUserId,
                user == null ? null : user.DisplayName, e.At, e.Reason, e.StepOrdinal,
                // RS: подання тієї самої КОПІЇ (null — оригінал), що й погодження.
                // ⛔ D-440: «погоджено автором подання» — з ЖУРНАЛУ, а не з `ApprovalState.SubmittedByUserId`:
                // рядок стану тримає лише останнє подання, і після повторного подання іншою людиною стара
                // подія погодження змінила б позначку заднім числом. Подання — найближче ПЕРЕД цією подією
                // (`Id` — порядок вставки) того самого аркуша й періоду; той самий запит, без N+1.
                (e.Action == ApprovalAction.Approve || e.Action == ApprovalAction.ApproveStep)
                && e.ByUserId != null
                && db.ApprovalEvents
                    .Where(s => s.DocumentId == e.DocumentId && s.SheetDefId == e.SheetDefId
                                && s.SheetCopyId == e.SheetCopyId
                                && s.PeriodKey == e.PeriodKey && s.Action == ApprovalAction.Submit && s.Id < e.Id)
                    .OrderByDescending(s => s.Id)
                    .Select(s => s.ByUserId)
                    .FirstOrDefault() == e.ByUserId,
                e.Id,
                e.SheetCopyId,
                e.StoodInForUserId,
                db.Users.Where(o => o.Id == e.StoodInForUserId).Select(o => o.DisplayName).FirstOrDefault());

        return await query.Take(limit).ToListAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ApprovalState>> GetSheetsAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct)
        => await db.ApprovalStates
            .ExceptWorkflowNone(db) // ✎ B138: версія без погодження - станів немає (старі після переносу не діють)
            .Where(s => s.DocumentId == documentId && s.PeriodKey == periodKey.Value)
            .OrderBy(s => s.SheetDefId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>✎ PERF-06b (<c>D-572</c>): той самий відбір (B138), що <c>GetSheetsAsync</c>, — одним запитом на всі ключі.</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<ApprovalState>>> GetSheetsForPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var keys = periodKeys.Distinct().ToList();
        var rows = keys.Count == 0
            ? []
            : await db.ApprovalStates
                .ExceptWorkflowNone(db)
                .Where(s => s.DocumentId == documentId && keys.Contains(s.PeriodKey))
                .OrderBy(s => s.SheetDefId)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        return keys.ToDictionary(k => k, k => (IReadOnlyList<ApprovalState>)[.. rows.Where(s => s.PeriodKey == k)]);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<(int SheetDefId, int PeriodKey), SubmissionMoments>> GetSubmissionMomentsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct, long? readerCopyId = null)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        var keys = periodKeys.Distinct().ToList();
        var copyOf = readerCopyId is { } id
            ? await db.DocumentSheets.Where(d => d.Id == id && d.DocumentId == documentId).Select(d => (int?)d.SheetDefId).SingleOrDefaultAsync(ct).ConfigureAwait(false)
            : null;
        var rows = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(s => s.DocumentId == documentId && keys.Contains(s.PeriodKey)
                        && (s.SheetDefId == copyOf ? s.SheetCopyId == readerCopyId : s.SheetCopyId == null))
            .Select(s => new
            {
                s.SheetDefId,
                s.PeriodKey,
                s.SubmittedAt,
                Approved = s.Status == Domain.Enums.DocumentStatus.Approved,
                Facts = db.SubmissionSnapshots
                    .Where(p => p.DocumentId == s.DocumentId && p.SheetDefId == s.SheetDefId && p.PeriodKey == s.PeriodKey
                                && p.SheetCopyId == s.SheetCopyId && p.SubmittedAt == s.SubmittedAt)
                    .OrderByDescending(p => p.Id)
                    .Select(p => p.MethodologyVersionsJson)
                    .FirstOrDefault(),
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Where(s => s.SubmittedAt is not null)
            .ToDictionary(
                s => (s.SheetDefId, s.PeriodKey),
                s => new SubmissionMoments(SubmissionReadAt.Parse(s.Facts) ?? Utc(s.SubmittedAt!.Value), Utc(s.SubmittedAt!.Value), s.Approved));

        static DateTime Utc(DateTime at) => DateTime.SpecifyKind(at, DateTimeKind.Utc);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ integ-calc-trigger-batch: той самий відбір (B138), що <c>GetSheetsAsync</c>, — одним запитом на документи пакета; без
    /// відстеження (рішення лише читає стани, а пакет на тисячі документів не має роздувати трекер контексту).
    /// </remarks>
    public async Task<IReadOnlyDictionary<long, IReadOnlyList<ApprovalState>>> GetSheetsOfDocumentsAsync(
        IReadOnlyCollection<long> documentIds, PeriodKey periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documentIds);
        var ids = documentIds.Distinct().ToList();
        var rows = ids.Count == 0
            ? []
            : await db.ApprovalStates
                .AsNoTracking()
                .ExceptWorkflowNone(db)
                .Where(s => ids.Contains(s.DocumentId) && s.PeriodKey == periodKey.Value)
                .OrderBy(s => s.SheetDefId)
                .ToListAsync(ct)
                .ConfigureAwait(false);
        var byDocument = rows.ToLookup(s => s.DocumentId);
        return ids.ToDictionary(id => id, id => (IReadOnlyList<ApprovalState>)[.. byDocument[id]]);
    }

    /// <inheritdoc />
    public async Task<SubmissionCalendar?> GetSubmissionCalendarAsync(
        long documentId, int sheetDefId, DateTime utcNow, CancellationToken ct, long? sheetCopyId = null)
    {
        var project = await (
                from d in db.Documents.AsNoTracking()
                where d.Id == documentId
                join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                select new
                {
                    p.Id,
                    d.TemplateId,
                    p.Status,
                    p.IsArchiving,
                    p.PeriodKind,
                    p.PeriodStart,
                    p.PeriodEnd,
                    p.WindowOffsetDays,
                    p.TimeZoneId,
                    // ✎ project-window (етап 2, §5.2 п. 3): правило шаблону документа в проєкті — тим самим запитом.
                    Rule = (from pt in db.ProjectTemplates
                            where pt.ProjectId == d.ProjectId
                                  && ((d.TemplateId != null && pt.TemplateId == d.TemplateId)
                                      || db.TemplateVersions.Any(v => v.TemplateId == pt.TemplateId
                                          && v.Id == (d.TemplateId == null
                                              ? EcrDbContext.VersionOf(d.ProjectId, (p.PeriodStart.Year * 100) + 1)
                                              : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, (p.PeriodStart.Year * 100) + 1))))
                            from pp in db.PeriodPolicies.Where(pol => (int?)pol.Id == pt.PeriodPolicyId).DefaultIfEmpty()
                            select new Security.TemplateRuleRow
                            {
                                Kind = pt.RuleKind,
                                WindowOffsetDays = pt.WindowOffsetDays,
                                YearEndAutoReopen = pt.YearEndAutoReopen,
                                OpenOffsetDays = (int?)pp!.OpenOffsetDays,
                                GraceOffsetDays = (int?)pp!.GraceOffsetDays,
                                HardCloseOffsetDays = (int?)pp!.HardCloseOffsetDays,
                            })
                        .FirstOrDefault(),
                })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (project is null)
        {
            return null;
        }

        var periods = await db.Periods
            .AsNoTracking()
            .Where(p => p.ProjectId == project.Id)
            .OrderBy(p => p.PeriodKeyValue)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // RS: календар подання — оригіналу аркуша або заданої копії (`sheetCopyId`).
        // ✎ D-6: разом зі станом — автор подання й поточний крок (права по місяцях річного аркуша без читання на місяць).
        // ⛔ B2 (жива перевірка 03.12): календар охоплює ВСІ періоди проєкту, а стан періоду живе під id аркуша ВЕРСІЇ
        // ЦЬОГО ПЕРІОДУ. Фільтр лише за `sheetDefId` сторінки показував періоди по інший бік межі версій чернетками
        // (відхилений/затверджений місяць старого року — «Draft», і ціль подання рахувалась від нього). Тому рядок стану
        // береться за кодом аркуша у версії його періоду; власний id лишається запасним (склад без збігу за кодом).
        var sheetCode = db.SheetDefs.Where(own => own.Id == sheetDefId).Select(own => own.Code);
        var stateRows = await (
                from s in db.ApprovalStates.AsNoTracking()
                where s.DocumentId == documentId && s.SheetCopyId == sheetCopyId
                from d in db.Documents
                where d.Id == s.DocumentId
                let ofPeriodVersion = db.SheetDefs.Any(sd => sd.Id == s.SheetDefId
                    && sheetCode.Contains(sd.Code)
                    && sd.TemplateVersionId == (d.TemplateId == null
                        ? EcrDbContext.VersionOf(d.ProjectId, s.PeriodKey)
                        : EcrDbContext.TemplateVersionOf(d.ProjectId, d.TemplateId.Value, s.PeriodKey)))
                where ofPeriodVersion || s.SheetDefId == sheetDefId
                select new { s.PeriodKey, s.Status, s.SubmittedByUserId, s.CurrentStepId, OfPeriodVersion = ofPeriodVersion })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var statuses = stateRows
            .GroupBy(s => s.PeriodKey)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.OfPeriodVersion).First());

        // ⛔ C-6: місяць, відкритий лише для ЦЬОГО документа (08.11 (i)), — Grace і в календарі подання, як у рішенні
        // про подання (`AccessDecisionService`, `DocumentPeriodReopenRule`); інакше D-441 його не пропонує.
        var (reopened, neverCalculated) = await SubmissionMonthMarks.ReadAsync(db, documentId, sheetDefId, utcNow, ct).ConfigureAwait(false);

        // ⚠ Те саме правило, що й `EffectivePeriodStateAsync` вище та `AccessDecisionService.BuildContextAsync`:
        // за датами — лише для АКТИВНОГО проєкту (`A7-25`), інакше збережений стан.
        ProjectWindow? window = project.Status == Domain.Enums.ProjectStatus.Active
            ? await windowResolver.ResolveAsync(
                    windowDefaults,
                    new ProjectWindowFacts(project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId),
                    ct)
                .ConfigureAwait(false)
            : null;

        // ✎ project-window (етап 2): правило шаблону документа — поверх стану проєкту, як у рішенні про подання.
        var facts = new ProjectWindowFacts(project.PeriodStart, project.PeriodEnd, project.WindowOffsetDays, project.TimeZoneId);
        var ruled = new Dictionary<int, Domain.Enums.PeriodState>(periods.Count);
        foreach (var p in periods)
        {
            ruled[p.PeriodKeyValue] = await Security.TemplateRuleFacts.PeriodStateAsync(
                    window is not { } resolved ? p.State : PeriodStates.Effective(p, utcNow, resolved.PeriodGrace),
                    project.Rule, p, window is not null, facts, windowResolver, windowDefaults, utcNow, ct)
                .ConfigureAwait(false);
        }

        return new SubmissionCalendar(
            project.Status,
            project.IsArchiving,
            project.PeriodKind,
            [
                .. periods.Select(p => new SubmissionCalendarPeriod(
                    p.PeriodKeyValue,
                    Domain.Services.DocumentPeriodReopenRule.Apply(
                        ruled[p.PeriodKeyValue],
                        reopened.Contains(p.PeriodKeyValue)),
                    statuses.TryGetValue(p.PeriodKeyValue, out var status)
                        ? status.Status
                        : Domain.Enums.DocumentStatus.Draft,
                    status?.SubmittedByUserId,
                    status?.CurrentStepId,
                    neverCalculated.Contains(p.PeriodKeyValue))),
            ])
        {
            ProjectId = project.Id,
            TemplateId = project.TemplateId,
        };
    }

    /// <inheritdoc />
    public async Task<Period> LockPeriodAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
    {
        // ⚠ UPDLOCK береться ДО будь-яких змін і тримається до кінця
        // транзакції. Без нього Reopen і PeriodStateJob перегоняють одне
        // одного, і повернення в роботу застосувалося б до вже закритого
        // періоду (ФВ-1.10a). ROWLOCK — щоб блокування не розповзалося на
        // сторінку і не зупиняло сусідні проєкти.
        var period = await db.Periods
            .FromSql($"""
                SELECT p.* FROM doc.Period AS p WITH (UPDLOCK, ROWLOCK)
                JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                WHERE d.Id = {documentId} AND p.PeriodKey = {periodKey.Value}
                """)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return period ?? throw new NotFoundException(
            "ECR-PRD-0422",
            $"Період {periodKey.Value} не належить проєкту документа {documentId}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRD-0422.periodNotInProjectOfDocument",
                ["periodKey"] = periodKey.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["documentId"] = documentId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <inheritdoc />
    public async Task<long> SaveSnapshotAsync(SubmissionSnapshotRecord snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var entity = new SubmissionSnapshot(
            snapshot.DocumentId,
            snapshot.SheetDefId,
            snapshot.PeriodKey,
            snapshot.TemplateVersionId,
            snapshot.MethodologyVersionsJson ?? (snapshot.ReadAt is { } readAt ? SubmissionReadAt.Write(readAt) : NoMethodologies),
            snapshot.NumericMode,
            snapshot.CalendarMode,
            snapshot.PayloadJson,
            Convert.FromHexString(snapshot.ContentHash),
            snapshot.SubmittedAt,
            snapshot.SubmittedByUserId,
            snapshot.SheetCopyId);

        db.SubmissionSnapshots.Add(entity);

        // Ідентифікатор потрібен викликачеві, а IDENTITY заповнюється лише при
        // збереженні. Це той рідкісний випадок, коли SaveChanges виправданий у
        // сховищі: зріз мусить існувати ДО зміни стану аркуша.
        await db.SaveChangesAsync(ct).ConfigureAwait(false);
        return entity.Id;
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<SubmissionSnapshotRecord>> GetSnapshotsAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => GetSnapshotsCoreAsync(documentId, sheetDefId, periodKey, null, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<SubmissionSnapshotRecord>> GetCopySnapshotsAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => GetSnapshotsCoreAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <summary>Зрізи оригіналу або копії аркуша (RS: зрізи копії окремі).</summary>
    private async Task<IReadOnlyList<SubmissionSnapshotRecord>> GetSnapshotsCoreAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
        => await db.SubmissionSnapshots
            .AsNoTracking()
            .Where(s => s.DocumentId == documentId
                        && s.SheetDefId == sheetDefId
                        && s.PeriodKey == periodKey.Value
                        && s.SheetCopyId == sheetCopyId)
            .OrderByDescending(s => s.SubmittedAt)
            .Select(s => new SubmissionSnapshotRecord(
                s.DocumentId,
                s.SheetDefId,
                s.PeriodKey,
                s.TemplateVersionId,
                s.MethodologyVersionsJson,
                s.NumericMode,
                s.CalendarMode,
                s.PayloadJson,
                Convert.ToHexStringLower(s.ContentHash),
                s.SubmittedAt,
                s.SubmittedByUserId,
                s.SheetCopyId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    public Task<(long Id, string ContentHash)?> GetLatestSnapshotKeyAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct)
        => GetLatestSnapshotKeyCoreAsync(documentId, sheetDefId, periodKey, null, ct);

    /// <inheritdoc />
    public Task<(long Id, string ContentHash)?> GetLatestCopySnapshotKeyAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long sheetCopyId, CancellationToken ct)
        => GetLatestSnapshotKeyCoreAsync(documentId, sheetDefId, periodKey, sheetCopyId, ct);

    /// <summary>Ключ найновішого зрізу оригіналу або копії аркуша.</summary>
    private async Task<(long Id, string ContentHash)?> GetLatestSnapshotKeyCoreAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        // Без PayloadJson у проєкції: у вибірку йдуть лише Id і хеш (32 байти).
        var row = await db.SubmissionSnapshots
            .AsNoTracking()
            .Where(s => s.DocumentId == documentId
                        && s.SheetDefId == sheetDefId
                        && s.PeriodKey == periodKey.Value
                        && s.SheetCopyId == sheetCopyId)
            .OrderByDescending(s => s.SubmittedAt)
            .ThenByDescending(s => s.Id)
            .Select(s => new { s.Id, s.ContentHash })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is null ? null : (row.Id, Convert.ToHexStringLower(row.ContentHash));
    }

    /// <inheritdoc />
    /// <remarks>⚠ Без PayloadJson у проєкції: лише Id і версія зрізу; копія — та сама (RS).</remarks>
    public async Task<(long Id, int TemplateVersionId)?> FindLatestSnapshotOfSheetCodeAsync(
        long documentId, string sheetCode, PeriodKey periodKey, long? sheetCopyId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheetCode);

        var row = await (
                from s in db.SubmissionSnapshots.AsNoTracking()
                join sd in db.SheetDefs.AsNoTracking() on s.SheetDefId equals sd.Id
                where s.DocumentId == documentId
                      && s.PeriodKey == periodKey.Value
                      && s.SheetCopyId == sheetCopyId
                      && sd.Code == sheetCode
                orderby s.SubmittedAt descending, s.Id descending
                select new { s.Id, s.TemplateVersionId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return row is null ? null : (row.Id, row.TemplateVersionId);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⛔ PERF (AN-135): НЕ через EF <c>FirstOrDefaultAsync</c>. Асинхронне читання ~10 МБ <c>nvarchar(max)</c>
    /// у звичайному (не послідовному) режимі SqlClient коштувало 11–12 с проти ~0,15 с синхронного: кожен
    /// наступний мережевий пакет перечитує вже накопичене значення. Тут — сирий запит у тій самій
    /// транзакції з <see cref="CommandBehavior.SequentialAccess"/> і потоковим <c>GetTextReader</c>: зовнішній
    /// API лишається асинхронним, а значення читається частинами без квадратичного буфера.
    /// </remarks>
    public async Task<string?> GetSnapshotPayloadAsync(long snapshotId, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct).ConfigureAwait(false);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = "SELECT TOP (1) PayloadJson FROM calc.SubmissionSnapshot WHERE Id = @id;";
            var id = command.CreateParameter();
            id.ParameterName = "@id";
            id.DbType = DbType.Int64;
            id.Value = snapshotId;
            command.Parameters.Add(id);

            await using var reader = await command
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, ct)
                .ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            using var text = reader.GetTextReader(0);
            return await text.ReadToEndAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public Task<bool> HasSubmittedSheetsAsync(int projectId, PeriodKey periodKey, CancellationToken ct)
    {
        // AnyAsync, а не Count: провайдер перекладає його в EXISTS і зупиняється
        // на першому рядку. Різниця помітна саме тут — таблиця станів росте
        // разом із документами.
        var query =
            from state in db.ApprovalStates.AsNoTracking()
            join document in db.Documents.AsNoTracking()
                on state.DocumentId equals document.Id
            where document.ProjectId == projectId
                  && state.PeriodKey == periodKey.Value

                  // ⚠ Дужки обов'язкові: `&&` зв'язує сильніше за `||`, і без
                  // них умова читалася б як «(проєкт і період і Submitted) АБО
                  // Approved» — тобто будь-який затверджений аркуш будь-якого
                  // проєкту робив би відповідь істинною.
                  && (state.Status == Domain.Enums.DocumentStatus.Submitted
                      || state.Status == Domain.Enums.DocumentStatus.Approved)
            select state.DocumentId;

        return query.AnyAsync(ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Application.Calculations.SkippedSheet>> ListApprovedSheetsAsync(
        int? projectId, long? documentId, int? periodKey, int take, CancellationToken ct)
    {
        // RS: перерахунок пропускає аркуш × КОПІЮ окремо (`SkippedScopesAsync`), тож і перелік — кожен затверджений
        // стан, з копією (✎ борг 09.11: раніше `OriginalOnly()` мовчки ховав затверджені копії з переліку).
        var rows = await (
                // ✎ B138: аркуш версії без погодження перерахунок не пропускає - і в переліку «пропущено» його немає.
                from state in db.ApprovalStates.AsNoTracking().ExceptWorkflowNone(db)
                join document in db.Documents.AsNoTracking() on state.DocumentId equals document.Id
                join sheet in db.SheetDefs.AsNoTracking() on state.SheetDefId equals sheet.Id
                from copy in db.DocumentSheets.AsNoTracking().Where(c => c.Id == state.SheetCopyId).DefaultIfEmpty()
                where (projectId == null || document.ProjectId == projectId)
                      && (documentId == null || document.Id == documentId)
                      && (periodKey == null || state.PeriodKey == periodKey)
                      && state.Status == Domain.Enums.DocumentStatus.Approved
                orderby document.Id, state.PeriodKey, sheet.Ordinal, sheet.Id,
                    copy == null ? Domain.Entities.Documents.DocumentSheet.OriginalOrdinal : copy.CopyOrdinal
                select new
                {
                    document.Id,
                    document.BusinessKey,
                    document.NameL10n,
                    SheetDefId = sheet.Id,
                    sheet.Code,
                    SheetName = sheet.NameL10n,
                    state.PeriodKey,
                    state.Status,
                    state.SheetCopyId,
                    CopyOrdinal = copy == null ? Domain.Entities.Documents.DocumentSheet.OriginalOrdinal : copy.CopyOrdinal,
                })
            .Take(take)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (rows.Count == 0)
        {
            return [];
        }

        // Назва групи й «чи є копії» — одним запитом на документи переліку (≤ стелі переліку).
        var documentIds = rows.Select(r => r.Id).Distinct().ToList();
        var groups = (await db.DocumentSheets.AsNoTracking()
                .Where(s => documentIds.Contains(s.DocumentId))
                .Select(s => new { s.DocumentId, s.SheetDefId, s.CopyOfId, s.NameOverrideL10n })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(s => (s.DocumentId, s.SheetDefId))
            .ToDictionary(
                g => g.Key,
                g => (Override: g.FirstOrDefault(s => s.CopyOfId == null)?.NameOverrideL10n, HasCopies: g.Any(s => s.CopyOfId != null)));

        return [.. rows.Select(r =>
        {
            var group = groups.TryGetValue((r.Id, r.SheetDefId), out var found) ? found : (Override: null, HasCopies: false);
            var display = Domain.ValueObjects.SheetCopyNaming.Display(
                Domain.ValueObjects.SheetCopyNaming.Effective(r.SheetName, group.Override),
                r.CopyOrdinal,
                group.HasCopies || r.SheetCopyId is not null);

            return new Application.Calculations.SkippedSheet(
                r.Id, r.BusinessKey, r.NameL10n, r.SheetDefId, r.Code, r.SheetName, r.PeriodKey, r.Status.ToString(),
                r.SheetCopyId, display);
        })];
    }

    /// <inheritdoc />
    public async Task<bool> AllSheetsApprovedAsync(int projectId, int periodKey, CancellationToken ct)
    {
        var documents = db.Documents.AsNoTracking().Where(d => d.ProjectId == projectId);

        if (!await documents.AnyAsync(ct).ConfigureAwait(false))
        {
            return false;
        }

        // Є що рахувати: документ без складу або з рядком складу, що не затверджений. ✎ F13 p218 #788: рядок складу —
        // оригінал АБО копія (RS: стан копії свій, SheetCopyId = Id рядка); копія-чернетка затвердженого оригіналу — є що рахувати.
        // D-558: склад — єдине правило ApprovalSheetScope (логічно видалений аркуш не затверджується й не блокує «усі затверджені»).
        // ✎ B2 L1 (знахідка 14): склад — У ПЕРІОДІ (аркуш, якого немає у версії періоду, не блокує «усі затверджені»), а стан
        // рядка — під аркушем ВЕРСІЇ ПЕРІОДУ: після переносу «з місяця» стани старих періодів лежать на аркушах старої версії.
        var scope = ApprovalSheetScope.InScope(db, periodKey);
        var recalculable = await documents
            .Where(d => !scope.Any(s => s.DocumentId == d.Id && s.CopyOfId == null)
                        || scope.Any(s => s.DocumentId == d.Id
                            && !db.ApprovalStates.Any(a => a.DocumentId == d.Id && a.SheetDefId == PeriodSheetRule.StateOf(s, periodKey)
                                && ((s.CopyOfId == null && a.SheetCopyId == null) || a.SheetCopyId == s.Id)
                                && a.PeriodKey == periodKey
                                && a.Status == Domain.Enums.DocumentStatus.Approved)))
            .Expand(db)
            .AnyAsync(ct)
            .ConfigureAwait(false);

        return !recalculable;
    }
}
