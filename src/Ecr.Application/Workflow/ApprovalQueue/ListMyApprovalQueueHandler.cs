// src/Ecr.Application/Workflow/ApprovalQueue/ListMyApprovalQueueHandler.cs
using System.Globalization;
using Ecr.Application.Documents;
using Ecr.Application.Documents.EditAssignments;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow.ApprovalQueue;

/// <summary>
/// Черга «До погодження» поточного користувача (ФВ-12.5, рішення людини 12.10): подані аркуші, які він
/// МОЖЕ затвердити зараз.
/// </summary>
/// <remarks>
/// ⛔ Рішення «чи його черга» — ТЕ САМЕ, що в <see cref="ApproveSheetHandler"/>: <c>EditRules.CanApprove</c>
/// (видимість проєкту, роль поточного кроку чинного маршруту <c>ApprovalRoute.Resolve</c>, рівень гранта на
/// аркуш у періоді ≥ <c>Approve</c>, стан <c>Submitted</c>, проєкт не архівний) плюс видимість аркуша читачеві
/// (як <c>RequireSheetVisibleAsync</c>). Власне подання в черзі ЛИШАЄТЬСЯ: правило чотирьох очей скасоване
/// (<c>D-440</c>), доступ розподіляють лише ролі.
/// Друга реалізація правил розійшлася б із першою — користувач бачив би в черзі те, що сервер відмовляється
/// затвердити.
///
/// ⚠ Нерозкриття: аркуш, схований від читача, у відповідь не потрапляє взагалі — ні назви, ні факту.
///
/// ⚠ Продуктивність: проєкти, маршрути й знімки шаблонів читаються РАЗ на запит; кандидати — порціями за
/// keyset-курсором, не більше <see cref="MaxScanned"/> за запит (довша черга продовжується за
/// <c>nextCursor</c>). Рішення — в пам'яті, без звернень на кандидата.
/// </remarks>
public sealed class ListMyApprovalQueueHandler(
    IApprovalQueueStore store,
    IAccessDecisionService access,
    IMetadataCache metadata,
    Common.ICurrentUser currentUser,

    // ✎ RPT-STABLE B2: версія за періодом подання (шкала версій). `null` (прямий конструктор у тестах) - чинна версія.
    IProjectVersionTimeline? timeline = null)
{
    /// <summary>Розмір сторінки за замовчуванням.</summary>
    public const int DefaultLimit = 50;

    /// <summary>Найбільший розмір сторінки.</summary>
    public const int MaxLimit = 200;

    /// <summary>Розмір порції кандидатів з бази.</summary>
    public const int BatchSize = 200;

    /// <summary>Скільки кандидатів переглядається за один запит.</summary>
    public const int MaxScanned = 1000;

    private static readonly ApprovalQueueDto Empty = new([], null);

    private static readonly IReadOnlyDictionary<long, IReadOnlyList<ParticipationGrant>> NoParticipations =
        new Dictionary<long, IReadOnlyList<ParticipationGrant>>();

    /// <summary>Сторінка черги.</summary>
    /// <param name="limit">Розмір сторінки 1..200; <c>null</c> — 50.</param>
    /// <param name="cursor">Курсор попередньої відповіді; <c>null</c> — з початку.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<ApprovalQueueDto> HandleAsync(int? limit, string? cursor, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var take = Math.Clamp(limit ?? DefaultLimit, 1, MaxLimit);
        var after = ParseCursor(cursor);

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // Симуляція «очима користувача» й технічний профіль інтеграції затверджувати не можуть
        // (`EditRules.CanApprove`), тож і черги в них немає.
        if (profile.IsSimulation || profile.IsIntegrationWriter)
        {
            return Empty;
        }

        // ✎ D-444 (AN-131, п.3): учасник документа з наданням — кандидат і поза проєктами з роллю. Надання — з тих
        // самих фактів, що й рішення затвердження (`AccessDecisionService.WithParticipationAsync`); без ознаки
        // профілю — порожньо без бази (бюджет решти користувачів не змінюється).
        var participations = profile.HasDocumentParticipations
            ? await access.ActiveParticipationsAsync(profile, ct).ConfigureAwait(false)
            : NoParticipations;

        // In place of an owner only with the right to approve; without it the sheet is the owner's to decide.
        long[] inPlace = profile.StandIns.Any(s => s.MayApprove)
            ? [.. (await access.StandInDocumentsAsync(profile, ct).ConfigureAwait(false)).Where(d => d.Value.MayApprove).Select(d => d.Key)]
            : [];

        var allProjects = (await store.ListProjectsAsync(ct).ConfigureAwait(false)).ToDictionary(p => p.ProjectId);
        var projects = allProjects.Values
            // ✎ P-1201-LIMITS: і проєкти звуженої ролі погодження — рядок поза областю відсіює `EditRules.CanApprove`.
            .Where(p => profile.SeesDocumentsOf(p.ProjectId) || profile.HasDocumentRoleScopeIn(p.ProjectId))
            .ToDictionary(p => p.ProjectId);

        // ✎ P-1129-ACCESS (3a, AC-12): проєкти режиму власника без ViewAll — лише ВЛАСНІ документи (подане власникові на
        // погодження); їх дає той самий запит предикатом власника. Legacy — порожньо (запит без змін).
        var owned = allProjects.Values
            .Where(p => profile.SeesOnlyOwnDocumentsIn(p.ProjectId))
            .Select(p => p.ProjectId)
            .Order()
            .ToList();
        if (projects.Count == 0 && participations.Count == 0 && owned.Count == 0 && inPlace.Length == 0)
        {
            return Empty;
        }

        // Read with the first sheet that is waiting: most people have none, and the routes cost up to four commands, depending on whose routes there are.
        ApprovalQueueRoutes? routes = null;

        // ✎ b25: кандидат за ролями — лише там, де рольові гранти діють (Legacy, ViewAll, власний документ), тож режим
        // власника сам по собі черги не звужує (інакше один такий проєкт вимагав складу документа в усіх інших).
        var restricted = DocumentSheetVisibility.HasRestrictionsWhereGrantsApply(profile);
        var projectIds = projects.Keys.ToList();
        var participatedIds = participations.Keys.Union(inPlace).ToList();

        var snapshots = new Dictionary<int, TemplateVersionSnapshot>();
        var pairVersions = new Dictionary<(int ProjectId, int TemplateId, int PeriodKey), int?>();   // B74 P3
        var scopes = new Dictionary<(int ProjectId, int VersionId, long DocumentKey), DocumentReadScope>();
        var resolved = new Dictionary<(int ProjectId, int VersionId), ApprovalRoute?>();

        var found = new List<(ApprovalQueueItemDto Item, ApprovalQueueCursor Position)>();
        var scanned = 0;
        ApprovalQueueCursor? lastScanned = null;
        var exhausted = false;
        var position = after;

        while (found.Count <= take && scanned < MaxScanned)
        {
            var batch = await (owned.Count == 0
                    ? store.ListSubmittedAsync(projectIds, restricted, position, BatchSize, participatedIds, ct)
                    : store.ListSubmittedAsync(
                        projectIds, restricted, position, BatchSize, participatedIds,
                        new OwnedDocumentsScope(profile.UserId, owned), ct))
                .ConfigureAwait(false);

            // ✎ P-1129-ACCESS (3c, AC-17): власна робота — зі СИРИХ передач (рішення затвердження рахує так само, прострочена теж),
            // один запит на порцію і лише суперкористувачеві режиму власника; Legacy — без запиту.
            var foreign = batch
                .Where(r => (profile.ApprovesSomewhereIn(r.ProjectId) || ApprovesInPlace(profile, r)) && r.DocumentOwnerUserId != profile.UserId)
                .Select(r => r.DocumentId)
                .Distinct()
                .ToList();
            var ownWork = foreign.Count == 0
                ? NoParticipations
                : await store.ListOwnWorkAsync(profile.UserId, foreign, ct).ConfigureAwait(false);

            if (batch.Count > 0)
            {
                routes ??= await store.ListActiveRoutesAsync(ct).ConfigureAwait(false);
            }

            foreach (var row in batch)
            {
                scanned++;
                position = lastScanned = new ApprovalQueueCursor(row.SubmittedAt.Ticks, row.StateId);

                // ⛔ Надання — лише без заборони проєкту (як `CanReadDocumentAsync`/`WithParticipationAsync`); документ
                // проєкту без ролі й без надання (або архівного проєкту) — не кандидат.
                var grants = !profile.DeniesProject(row.ProjectId)
                             && participations.TryGetValue(row.DocumentId, out var mine)
                    ? mine
                    : null;
                // ✎ P-1129-ACCESS (3a): за ролями — «повний» проєкт або (режим власника) власний документ; інакше лише надання.
                if (!allProjects.TryGetValue(row.ProjectId, out var project)
                    || (grants is null
                        && !ApprovesInPlace(profile, row)
                        && !(projects.ContainsKey(row.ProjectId)
                             || (owned.Contains(row.ProjectId) && row.DocumentOwnerUserId == profile.UserId))))
                {
                    continue;
                }

                // ✎ RPT-STABLE B2: аркуш подання належить версії ПЕРІОДУ (після переносу «з місяця» старі періоди - на старих
                // Id), тож знімок і маршрут - цієї версії, а не чинної версії проєкту.
                var versionId = timeline is null || !project.MultiVersion
                    ? project.TemplateVersionId
                    : await timeline.VersionOfAsync(project.ProjectId, row.DocumentTemplateId, row.PeriodKey, ct).ConfigureAwait(false);

                // ✎ B74 P3 (D-576): документ ІНШОГО (не основного) шаблону проєкту — версія його пари за період; маршрут
                // і знімок — саме цієї версії (B155: маршрут області проєкт × шаблон). Пари немає — як доти.
                if (row.DocumentTemplateId is { } documentTemplate
                    && project.PrimaryTemplateId is { } primaryTemplate
                    && documentTemplate != primaryTemplate
                    && await ApprovalQueuePairVersions.ResolveAsync(
                            store, pairVersions, project.ProjectId, documentTemplate, row.PeriodKey, ct)
                        .ConfigureAwait(false) is { } pairVersion)
                {
                    versionId = pairVersion;
                }
                if (!snapshots.TryGetValue(versionId, out var snapshot))
                {
                    snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
                    snapshots[versionId] = snapshot;
                }

                var item = Evaluate(row, project, versionId, snapshot, profile, restricted, routes!, scopes, resolved, grants,
                    ownWork.TryGetValue(row.DocumentId, out var work) ? work : []);
                if (item is null)
                {
                    continue;
                }

                found.Add((item, lastScanned));
                if (found.Count > take)
                {
                    break;
                }
            }

            if (found.Count > take)
            {
                break;
            }

            if (batch.Count < BatchSize)
            {
                exhausted = true;
                break;
            }
        }

        if (found.Count > take)
        {
            var page = found.Take(take).ToList();
            return new ApprovalQueueDto(await MarkedAsync(page, ct).ConfigureAwait(false), FormatCursor(page[^1].Position));
        }

        return new ApprovalQueueDto(
            await MarkedAsync(found, ct).ConfigureAwait(false),
            !exhausted && lastScanned is not null ? FormatCursor(lastScanned) : null);
    }

    /// <summary>
    /// ✎ B79 (Q13): позначка «перераховано після подання» для рядків СТОРІНКИ — один запит на сторінку (не на рядок і
    /// не на переглянутих кандидатів), лише коли сторінка непорожня. Ключ рядка — стан аркуша (<c>StateId</c> курсора).
    /// </summary>
    private async Task<IReadOnlyList<ApprovalQueueItemDto>> MarkedAsync(
        List<(ApprovalQueueItemDto Item, ApprovalQueueCursor Position)> page, CancellationToken ct)
    {
        if (page.Count == 0)
        {
            return [];
        }

        var marked = await store
            .ListRecalculatedAfterSubmissionAsync([.. page.Select(p => p.Position.StateId)], ct)
            .ConfigureAwait(false);

        return [.. page.Select(p => marked.Contains(p.Position.StateId)
            ? p.Item with { RecalculatedAfterSubmission = true }
            : p.Item)];
    }

    private static bool ApprovesInPlace(AccessProfile profile, ApprovalQueueCandidate row)
        => profile.StandInFor(row.ProjectId, row.DocumentOwnerUserId, row.DocumentId) is { MayApprove: true };

    private static ApprovalQueueItemDto? Evaluate(
        ApprovalQueueCandidate row,
        ApprovalQueueProject project,
        int versionId,
        TemplateVersionSnapshot snapshot,
        AccessProfile profile,
        bool restricted,
        ApprovalQueueRoutes routes,
        Dictionary<(int ProjectId, int VersionId, long DocumentKey), DocumentReadScope> scopes,
        Dictionary<(int ProjectId, int VersionId), ApprovalRoute?> resolved,
        IReadOnlyList<ParticipationGrant>? grants,
        IReadOnlyList<ParticipationGrant> ownWork)
    {
        var sheet = snapshot.Sheets.FirstOrDefault(s => s.Id == row.SheetDefId);
        if (sheet is null)
        {
            return null;
        }

        var key = new PeriodKey(row.PeriodKey);
        PeriodKey? period = key.IsValid ? key : null;

        // Аркуш, схований від читача (Deny/звуження) — для нього не існує: ні в черзі, ні в підрахунку.
        // ✎ D-444: межі документа з наданням — ВЛАСНІ (ті самі, що `ReadScopeAsync` дає затвердженню через
        // `RequireSheetVisibleAsync`), а не межі проєкту за ролями: ділити їх між документами проєкту не можна.
        if (restricted)
        {
            DocumentReadScope? scope;
            // ✎ P-1129-ACCESS (3a, B2): межі ролі — спільні на проєкт лише там, де рольові гранти діють (Legacy, ViewAll,
            // власний документ); інакше — ключ документа (межі одного документа не дістаються іншому).
            var shared = profile.RoleGrantsApplyIn(project.ProjectId, row.DocumentOwnerUserId)
                         && profile.StandInFor(project.ProjectId, row.DocumentOwnerUserId, row.DocumentId) is null;
            var cacheKey = (project.ProjectId, versionId, shared ? 0L : row.DocumentId);
            if (grants is not null)
            {
                scope = DocumentReadScope.ForParticipant(profile, project.ProjectId, snapshot, grants, row.DocumentOwnerUserId, row.DocumentId);
            }
            else if (!scopes.TryGetValue(cacheKey, out scope))
            {
                // Shared by the documents of one key above, so no single document is named then.
                scope = DocumentReadScope.For(
                    profile, project.ProjectId, snapshot, row.DocumentOwnerUserId, shared ? null : row.DocumentId);
                scopes[cacheKey] = scope;
            }

            var inPeriod = period is { } p ? scope.InPeriod(p) : scope;
            if (!inPeriod.CanReadSheet(row.SheetDefId))
            {
                return null;
            }
        }

        // Маршрут проєкту (єдиний вибір із затвердженням) і крок, на якому стоїть аркуш.
        if (!resolved.TryGetValue((project.ProjectId, versionId), out var route))
        {
            route = ApprovalRoute.Resolve(
                routes.Routes,
                project.ProjectId,
                routes.VersionTemplates.TryGetValue(versionId, out var templateId) ? templateId : null,
                versionId);
            resolved[(project.ProjectId, versionId)] = route;
        }

        var step = route is { Steps.Count: > 0 } ? route.StepAt(row.CurrentStepId) : null;

        // ✎ B155: крок маршруту шаблону задовольняє й загальний Approver (те саме правило, що й `CanApproveAsync`).
        var alternativeRoleId = step is not null && route!.AllowsGeneralApprover ? routes.GeneralApproverRoleId : null;

        var context = new CellAccessContext(
            project.ProjectId,
            row.SheetDefId,
            TableDefId: 0,
            ColumnDefId: 0,
            project.Status,
            project.IsArchiving,
            PeriodState.Open,
            DocumentStatus.Submitted,
            ColumnIsComputed: false,
            ColumnIsReadOnly: false,
            RowIsReadOnly: false)
        {
            SheetCode = sheet.Code,
            Period = period,
            DocumentOwnerUserId = row.DocumentOwnerUserId,
            DocumentId = row.DocumentId,

            // ✎ D-444 (AN-131): рівень надання на аркуш — ТА САМА формула, що в `WithParticipationAsync` служби
            // (`DocumentParticipation.LevelAt`, таблиця = null: надання на таблицю аркуша не погоджує). Роль кроку
            // маршруту `CanApprove` перевіряє ДО рівня — надання маршрут не обходить (D-444 п.2).
            ParticipatesInDocument = grants is not null,
            ParticipationLevel = grants is null
                ? GrantLevel.None
                : DocumentParticipation.LevelAt(grants, sheet.Code, null, period),

            // ✎ P-1129-ACCESS (3c, AC-17): та сама ознака виконавця, що в службі (`WithOwnWorkAsync`, сирі передачі).
            WorksOnSheetAsParticipant = DocumentParticipation.WorksOnSheet(ownWork, sheet.Code, period),
        };

        if (!EditRules.CanApprove(profile, context, step?.RoleId, alternativeRoleId).IsAllowed)
        {
            return null;
        }

        return new ApprovalQueueItemDto(
            row.DocumentId,
            row.DocumentKey,
            project.ProjectCode,
            project.TemplateCode,
            row.SheetDefId,
            sheet.Code,
            row.PeriodKey,
            row.SubmittedAt,
            row.SubmittedByDisplayName,
            step?.Ordinal,
            route is { Steps.Count: > 0 } ? route.Steps.Count : null,
            step is null ? null : routes.RoleCodes.GetValueOrDefault(step.RoleId),
            DocumentNameL10n: row.DocumentNameL10n,
            SheetNameL10n: sheet.NameL10n);
    }

    private static string FormatCursor(ApprovalQueueCursor cursor)
        => string.Create(CultureInfo.InvariantCulture, $"{cursor.SubmittedAtTicks}.{cursor.StateId}");

    private static ApprovalQueueCursor? ParseCursor(string? cursor)
    {
        if (string.IsNullOrEmpty(cursor))
        {
            return null;
        }

        var parts = cursor.Split('.');
        if (parts.Length == 2
            && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            && ticks <= DateTime.MaxValue.Ticks)
        {
            return new ApprovalQueueCursor(ticks, id);
        }

        throw EditAssignmentAccess.Invalid(
            "err.ECR-REQ-0422.approvalQueueCursorInvalid", "Курсор черги погодження недійсний.");
    }
}
