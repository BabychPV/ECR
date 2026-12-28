// src/Ecr.Application/Documents/EditAssignments/EditAssignmentHandlers.cs
using System.Globalization;
using System.Net;
using System.Text.Json;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;

namespace Ecr.Application.Documents.EditAssignments;

/// <summary>
/// Передача місяця третій стороні (EA-C): перелік передач документа для власника.
/// </summary>
/// <remarks>
/// Передачі з аркушами, схованими від викликача, не повертаються (R9). Виконавець користується
/// <see cref="ListMyEditAssignmentsHandler"/>, а не цим переліком.
/// </remarks>
public sealed class ListEditAssignmentsHandler(
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IDocumentStore documents,
    IMetadataCache metadata,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock,

    // ✎ B2 L4 (знахідка 9): шкала версій документа — щоб передача на аркуш, якого немає в чинній версії (його ще показує
    // період до переносу «з місяця»), не ховалась. Необов'язковий лише заради тестів, що конструюють обробник вручну.
    IProjectVersionTimeline? timeline = null)
{
    /// <summary>Стеля профілів виконавців, які перелік будує для позначки видимості (решта — <c>Unknown</c>).</summary>
    private const int MaxVisibilityProfiles = 200;

    /// <summary>Повертає передачі документа.</summary>
    /// <exception cref="NotFoundException">Документ невидимий.</exception>
    /// <exception cref="AccessDeniedException">Викликач не автор і не менеджер проєкту.</exception>
    public async Task<EditAssignmentListDto> HandleAsync(long documentId, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        EditAssignmentAccess.RequireIssuerOrReviewer(profile, document);

        var templateVersionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var scope = DocumentReadScope.For(profile, document.ProjectId, snapshot, document.CreatedByUserId);

        // ✎ B2 L4 (знахідка 9): перелік — без періоду, тож «аркуша немає у знімку» не означає «схований»: аркуш міг зникнути з
        // чинної версії, лишаючись у періодах до переносу «з місяця». Код, якого чинна версія НЕ має, читач бачить, коли
        // його бачить за знімком ІНШОЇ версії шкали (ті самі ролі, той самий документ); код, що в чинній версії є, вирішує
        // лише чинний знімок (заборона не обходиться старою версією).
        var all = await assignments.ListByDocumentAsync(documentId, ct).ConfigureAwait(false);
        var currentCodes = snapshot.Sheets.Where(x => !x.IsDeleted).Select(x => x.Code).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<DocumentReadScope> otherScopes = all.Any(a => a.SheetCode is not null && !currentCodes.Contains(a.SheetCode))
            ? await OtherVersionScopesAsync(profile, document, templateVersionId, ct).ConfigureAwait(false)
            : [];

        // A task of a month follows the limits of that month, with a sheet or without: limits without a period don't know a role that is
        // limited to months.
        bool CanSee(string? code, int? month)
            => code is null
                ? month is not { } period || DocumentSheetVisibility.SeesMonth(scope, period, sheetCodes: null)
                : EditAssignmentAccess.CanReadSheetIn(scope, code, month)
                  || (!currentCodes.Contains(code) && otherScopes.Any(o => EditAssignmentAccess.CanReadSheetIn(o, code, month)));

        // A task of a month without a year: the month is asked in the years the limits speak of (the first and the last span lie outside them).
        var limitYears = scope.MonthSpans().Skip(1).SkipLast(1).Select(s => s.From / 100).Distinct().ToList();
        bool CanSeeTask(EditAssignment task)
            => task.PeriodKeyValue is null && task.MonthNumber is { } number && limitYears.Count > 0
                ? limitYears.Exists(year => CanSee(task.SheetCode, (year * 100) + number))
                : CanSee(task.SheetCode, task.PeriodKeyValue);

        var visible = all
            .Where(CanSeeTask)
            .OrderBy(a => a.PeriodKeyValue ?? 0).ThenBy(a => a.MonthNumber ?? 0).ThenBy(a => a.SliceKey, StringComparer.Ordinal)
            .ToList();

        var ids = new HashSet<int> { document.CreatedByUserId };
        foreach (var a in visible)
        {
            ids.Add(a.DelegatedByUserId);
            if (a.ValidatedByUserId is { } v)
            {
                ids.Add(v);
            }

            ids.UnionWith(a.Recipients.Select(r => r.UserId));
        }

        var users = await store.GetUsersAsync(ids, ct).ConfigureAwait(false);

        // RC20 D-2: чи бачить кожен виконавець документ за своїми прямими призначеннями. Профіль виконавця
        // будується так само, як при передачі (`PrepareAsync`); стеля — щоб перелік не став N запитів.
        //
        // ⛔ Вимкнений/відсутній виконавець профілю не має (служба доступу кидає ECR-AUTH-0401, а клієнт
        // виходив би з сесії МЕНЕДЖЕРА): для нього visibility = Unknown, перелік — 200 (аудит P1).
        // ⚠ Порядок — за `userId` і стеля фіксована: при перевищенні однакові виконавці лишаються без позначки в
        // кожному запиті, а не різні від виклику до виклику. Обрано 200 (профіль кешується; типова передача — до
        // десятка виконавців), а не 50: нижча стеля ховала б позначку саме в документах із наборами.
        var recipientScopes = new Dictionary<int, DocumentReadScope?>();
        foreach (var recipientId in visible
                     .SelectMany(a => a.Recipients.Select(r => r.UserId))
                     .Distinct()
                     .OrderBy(id => id))
        {
            if (recipientScopes.Count >= MaxVisibilityProfiles)
            {
                break;
            }

            if (!users.TryGetValue(recipientId, out var recipientRef) || !recipientRef.IsActive)
            {
                continue;
            }

            var recipientProfile = await EditAssignmentAccess
                .TryBuildProfileAsync(access, recipientId, ct).ConfigureAwait(false);
            if (recipientProfile is null)
            {
                continue;
            }

            // ✎ D-443: надання саме ДАЄ видимість — межі виконавця з його діючими наданнями в цьому документі
            // (строк, активний делегатор); заборона проєкту перемагає — тоді «не бачить».
            var grants = visible
                .Where(a => a.FindRecipient(recipientId) is not null
                            && (a.ExpiresAt is not { } until || until > clock.UtcNow)
                            && users.TryGetValue(a.DelegatedByUserId, out var delegator) && delegator.IsActive)
                .Select(a => new ParticipationGrant(
                    a.Level, a.SheetCode, a.TableCode,
                    a.PeriodKeyValue is { } p ? new Domain.ValueObjects.PeriodKey(p) : null, a.MonthNumber))
                .ToList();
            var byRoles = recipientProfile.SeesDocument(document.ProjectId, document.CreatedByUserId)
                          && PermissionCheck.IsGrantedIn(recipientProfile, "Document.View", document.ProjectId);
            recipientScopes[recipientId] = recipientProfile.DeniesProject(document.ProjectId) || (!byRoles && grants.Count == 0)
                ? null
                : DocumentReadScope.ForParticipant(recipientProfile, document.ProjectId, snapshot, grants, document.CreatedByUserId);
        }

        var items = visible.Select(a => EditAssignmentMapper.ToDto(a, users, recipientScopes)).ToList();

        return new EditAssignmentListDto(
            users.TryGetValue(document.CreatedByUserId, out var owner) ? owner.DisplayName : string.Empty,
            // ✎ P-1129-ACCESS: перелік бачить і погоджувач (власник/суперкористувач); видає передачі — лише CanIssue.
            CanManage: EditAssignmentAccess.CanManage(profile, document),
            items,
            CanReview: EditAssignmentAccess.CanReview(
                profile, document.ProjectId, document.CreatedByUserId,
                document.ProjectStatus == ProjectStatus.Archived || document.IsArchiving),
            CanTransferOwner: TransferDocumentOwnerHandler.CanTransfer(profile, document));
    }

    /// <summary>
    /// Межі читання викликача за знімками ІНШИХ версій шкали документа (без чинної): ролі ті самі, знімок — старої версії.
    /// </summary>
    private async Task<IReadOnlyList<DocumentReadScope>> OtherVersionScopesAsync(
        AccessProfile profile, EditAssignmentDocumentRef document, int currentVersionId, CancellationToken ct)
    {
        if (timeline is null)
        {
            return [];
        }

        var templateId = await documents.FindTemplateIdAsync(document.Id, ct).ConfigureAwait(false);
        var line = await timeline.GetAsync(document.ProjectId, templateId, ct).ConfigureAwait(false);
        var result = new List<DocumentReadScope>();
        foreach (var versionId in line.Select(e => e.TemplateVersionId).Where(v => v != currentVersionId).Distinct())
        {
            var other = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
            result.Add(DocumentReadScope.For(profile, document.ProjectId, other, document.CreatedByUserId));
        }

        return result;
    }
}

/// <summary>Мапінг сутностей у DTO.</summary>
internal static class EditAssignmentMapper
{
    /// <summary>Видимість виконавця: див. <see cref="EditAssignmentRecipientDto.Visibility"/>.</summary>
    /// <param name="a">Передача.</param>
    /// <param name="userId">Виконавець.</param>
    /// <param name="user">Довідка про користувача (може бракувати).</param>
    /// <param name="scopes">
    /// Межі читання виконавця: ключ є і значення <c>null</c> — документ йому не видно; ключа немає чи словника
    /// немає — не обчислювалось.
    /// </param>
    public static RecipientVisibility VisibilityOf(
        EditAssignment a, int userId, EditAssignmentUserRef? user,
        IReadOnlyDictionary<int, DocumentReadScope?>? scopes)
    {
        ArgumentNullException.ThrowIfNull(a);

        if (scopes is null || !scopes.TryGetValue(userId, out var scope))
        {
            return RecipientVisibility.Unknown;
        }

        if (scope is not null && (a.SheetCode is null || EditAssignmentAccess.CanReadSheetIn(scope, a.SheetCode, a.PeriodKeyValue)))
        {
            return RecipientVisibility.Visible;
        }

        // Доменний обліковий запис міг би бачити документ через групу AD, яку профіль без токена сесії не знає.
        return user is { IsWindowsAccount: true } ? RecipientVisibility.Unknown : RecipientVisibility.NotVisible;
    }

    public static EditAssignmentDto ToDto(
        EditAssignment a, IReadOnlyDictionary<int, EditAssignmentUserRef> users,
        IReadOnlyDictionary<int, DocumentReadScope?>? recipientScopes = null)
    {
        var recipients = a.Recipients
            .OrderBy(r => users.TryGetValue(r.UserId, out var u) ? u.DisplayName : string.Empty, StringComparer.CurrentCultureIgnoreCase)
            .Select(r => new EditAssignmentRecipientDto(
                r.UserId,
                users.TryGetValue(r.UserId, out var u) ? u.DisplayName : string.Empty,
                r.Status.ToString(),
                r.FilledAt,
                r.ReturnedAt,
                r.ReturnReason,
                r.ReturnCount,
                users.TryGetValue(r.UserId, out var user) && user.IsActive,
                VisibilityOf(a, r.UserId, users.GetValueOrDefault(r.UserId), recipientScopes)))
            .ToList();

        return new EditAssignmentDto(
            a.Id,
            EditAssignmentAccess.ToDto(a.Slice),
            a.IsExclusive,
            EditAssignmentVersion.StatusOf(a),
            a.ValidatedAt,
            a.ValidatedByUserId is { } v && users.TryGetValue(v, out var by) ? by.DisplayName : null,
            a.DelegatedByUserId,
            users.TryGetValue(a.DelegatedByUserId, out var d) ? d.DisplayName : string.Empty,
            a.Note,
            a.AppliedSetId,
            a.AppliedSetName,
            recipients,
            a.ModifiedAt,
            EditAssignmentVersion.Of(a),
            a.ExpiresAt,
            (EditAssignmentLevel)(byte)a.Level,
            a.Scope,
            !users.TryGetValue(a.DelegatedByUserId, out var issuer) || issuer.IsActive);
    }

    /// <summary>Текст листа: подробиці зрізу людською мовою (англійська — базова мова каталогу).</summary>
    public static string DescribeSlice(EditAssignment a, Domain.Enums.PeriodKind periodKind)
    {
        var parts = new List<string>();
        if (a.MonthNumber is { } m)
        {
            parts.Add($"month {m.ToString(CultureInfo.InvariantCulture)}");
        }

        if (a.PeriodKeyValue is { } p)
        {
            parts.Add($"period {HeaderSheetLayout.PeriodLabel(p, periodKind.ToString())}");
        }

        if (a.SheetCode is not null)
        {
            parts.Add("a selected sheet"); // ⛔ код аркуша не йде в лист: одержувач міг мати Deny на нього (T1-01)
        }

        if (a.TableCode is not null)
        {
            parts.Add("a selected table");
        }

        return parts.Count == 0 ? "whole document" : string.Join(", ", parts);
    }
}

/// <summary>
/// Створення/зміна передачі (upsert за зрізом) і набір виконавців.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><b>Права:</b> автор документа або менеджер проєкту; «у межах власних прав» перевіряється
/// ПРИ ПЕРЕДАЧІ (§3.3 DESIGN) у сесії того, хто передає.</item>
/// <item><b>Одержувач МАЄ Read</b> (Q1): без видимості документа — 422 <c>recipientInvalid</c> тим самим
/// текстом, що й для неіснуючого чи вимкненого користувача (без розкриття існування).</item>
/// <item><b>Ідемпотентність:</b> повтор із тим самим складом і ознаками — 200 без змін; зміна наявної
/// передачі вимагає <c>baseVersion</c>.</item>
/// </list>
/// </remarks>
public sealed class UpsertEditAssignmentHandler(
    IEditAssignmentStore assignments,
    IEditorSetStore sets,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IDocumentStore documents,
    IMetadataCache metadata,
    IUnitOfWork uow,
    IAuditWriter audit,
    INotificationOutbox outbox,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Тип події журналу безпеки: надано/додано виконавця.</summary>
    public const string GrantedEvent = "EditAssignmentGranted";

    /// <summary>Тип події журналу безпеки: виконавця знято.</summary>
    public const string RevokedEvent = "EditAssignmentRevoked";

    /// <summary>Тип події журналу безпеки: змінено ознаки передачі.</summary>
    public const string ChangedEvent = "EditAssignmentChanged";

    /// <summary>Код події сповіщення: виконавцю передано зріз.</summary>
    public const string AssignedNotification = "edit.assigned";

    /// <summary>Виконує upsert; повертає передачу в її стані після збереження.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="request">Тіло.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<EditAssignmentDto> HandleAsync(
        long documentId, UpsertEditAssignmentRequest request, CancellationToken ct)
    {
        var prepared = await PrepareAsync(documentId, request, overwrite: false, appliedSetOverride: null, ct)
            .ConfigureAwait(false);
        return await CommitAsync(prepared, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Усі перевірки БЕЗ запису: права, зріз, «у межах власних прав», одержувачі, набір. Пакетні дії
    /// (apply-set, copy) готують ВСІ зрізи до першого запису — відмова на k-му не лишає 1..k-1.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="request">Тіло.</param>
    /// <param name="overwrite">
    /// Явне перезаписування складу (apply-set/copy): <c>baseVersion</c> наявної передачі не потрібна, а
    /// відповідь повертає кожну застосовану передачу з її новою версією.
    /// </param>
    /// <param name="appliedSetOverride">
    /// Знімок набору без пошуку (copy: набір міг бути іншого менеджера — його не шукаємо за власником).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="keepExpiresAt">
    /// Пакетні дії (apply-set/copy) не мають поля терміну: термін НАЯВНОЇ передачі лишається як є, нова — без
    /// терміну (EA6-D2).
    /// </param>
    /// <param name="keepNote">
    /// Копіювання не переносить примітку джерела (вона писана про місяць джерела, RC20 D-4): примітка НАЯВНОЇ
    /// цільової передачі лишається, нова — без примітки.
    /// </param>
    internal async Task<PreparedUpsert> PrepareAsync(
        long documentId,
        UpsertEditAssignmentRequest request,
        bool overwrite,
        AppliedSetSnapshot? appliedSetOverride,
        CancellationToken ct,
        bool keepExpiresAt = false,
        bool keepNote = false)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        EditAssignmentAccess.RequireManager(profile, document);

        var slice = EditAssignmentAccess.ToSlice(request.Slice);

        // ✎ D-443: рівень учасника. Відсутній — Write (передача місяця, як до D-443). Місяць і період — лише для
        // Write (422); ексклюзивність для інших рівнів не має сенсу й ігнорується (за замовчуванням у запиті true).
        var level = request.Level is { } requestedLevel ? (GrantLevel)(byte)requestedLevel : GrantLevel.Write;
        if (!EditAssignment.IsAssignableLevel(level))
        {
            throw EditAssignmentAccess.Invalid(
                "err.ECR-REQ-0422.editAssignmentLevelSliceInvalid", "The participant level is Read, Write, Submit or Approve.");
        }

        if (level != GrantLevel.Write && (slice.MonthNumber is not null || slice.PeriodKey is not null))
        {
            throw EditAssignmentAccess.Invalid(
                "err.ECR-REQ-0422.editAssignmentLevelSliceInvalid",
                "Місяць і період задаються лише для рівня Write (передача місяця).");
        }

        var isExclusive = level == GrantLevel.Write && request.IsExclusive;

        var note = request.Note?.Trim();
        if (note is { Length: > EditAssignment.MaxNoteLength })
        {
            throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentNoteTooLong", "The instruction is longer than 500 characters.");
        }

        var recipientIds = (request.RecipientUserIds ?? []).Distinct().ToList();
        if (recipientIds.Count == 0 || recipientIds.Contains(userId) || recipientIds.Contains(document.CreatedByUserId))
        {
            throw RecipientInvalid();
        }

        if (recipientIds.Count > EditAssignment.MaxRecipients)
        {
            throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentTooManyRecipients", "Too many executors in the handover.");
        }

        // EA6-D2: термін дії — UTC, у майбутньому, не далі за стелю домену; повторно перевіряється під
        // транзакцією (годинник між підготовкою й записом ішов далі).
        DateTime? expiresAt = null;
        if (request.ExpiresAtSpecified && request.ExpiresAt is { } requestedExpiry)
        {
            expiresAt = EditAssignmentAccess.RequireValidExpiry(requestedExpiry, clock.UtcNow);
        }

        // «Лише в межах власних прав»: з даних шаблону, у сесії того, хто передає.
        // ✎ B2 L4 (знахідка 9): передача на конкретний період — межі власних прав за версією ЦЬОГО періоду: аркуш, якого немає
        // в чинній версії (його ще показує період до переносу «з місяця»), інакше був би «невідомим» і недоступним.
        var templateVersionId = slice.PeriodKey is { } slicePeriod
            ? await DocumentPeriodVersion.GetAsync(documents, documentId, slicePeriod, ct).ConfigureAwait(false)
            : await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        RequireWithinOwnRights(profile, document, snapshot, slice, level);

        // ✎ D-443: одержувачеві більше НЕ потрібна роль на проєкт — надання саме дає видимість (скасовано Q1 «одержувач
        // має Read»). Лишається: існує й активний; ознака «є/нема» не розкривається — однакова відповідь.
        // Заборона ролі одержувача перемагає надання під час рішення (`EditRules.Effective`), тож тут не перевіряється.
        var users = await store.GetUsersAsync(recipientIds, ct).ConfigureAwait(false);
        foreach (var id in recipientIds)
        {
            if (!users.TryGetValue(id, out var user) || !user.IsActive)
            {
                throw RecipientInvalid();
            }

            if (await EditAssignmentAccess.TryBuildProfileAsync(access, id, ct).ConfigureAwait(false) is null)
            {
                throw RecipientInvalid();
            }
        }

        // Набір — лише власний (чужий ≡ відсутній); назва фіксується знімком.
        AppliedSetSnapshot? appliedSet = appliedSetOverride;
        if (appliedSet is null && request.AppliedSetId is { } setId)
        {
            var set = await sets.FindAsync(userId, setId, ct).ConfigureAwait(false)
                ?? throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editorSetNotFound", "Executor set not found.");
            appliedSet = new AppliedSetSnapshot(set.Id, set.Name);
        }

        return new PreparedUpsert(
            document, userId, slice, recipientIds, isExclusive, note, appliedSet, users,
            request.BaseVersion, overwrite)
        {
            Level = level,
            Snapshot = snapshot,
            ExpiresAt = expiresAt,
            // Поле відсутнє в запиті (або пакетна дія) — термін наявної передачі не змінюється.
            KeepExpiresAt = keepExpiresAt || !request.ExpiresAtSpecified,
            KeepNote = keepNote,
        };
    }

    /// <summary>
    /// «Лише в межах власних прав»: Write — кожен аркуш області має бути доступний передавачеві на запис; інші рівні —
    /// не вищі за власний рівень передавача на області.
    /// </summary>
    private static void RequireWithinOwnRights(
        AccessProfile profile, EditAssignmentDocumentRef document,
        Domain.Entities.Configuration.TemplateVersionSnapshot snapshot, EditAssignmentSlice slice, GrantLevel level)
    {
        if (level == GrantLevel.Write)
        {
            var own = EditAssignmentAccess.SheetsBeyondOwnRights(profile, document.ProjectId, snapshot, slice, document.CreatedByUserId);
            if (own.Exceeds)
            {
                throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentDelegationExceedsOwnRights",
                    "You can hand over only cells that you can edit yourself.",
                    new Dictionary<string, object?> { ["sheetCodes"] = own.VisibleSheetCodes });
            }
        }
        else
        {
            // ⛔ D-443: видати рівень, вищий за власний на області, не можна — `Approve` видає лише той, хто сам має
            // `Approve` на кожному аркуші й таблиці області (за ролями; заборона будь-де в області — відмова).
            var ownLevel = EditAssignmentAccess.OwnLevelOver(profile, document.ProjectId, snapshot, slice, document.CreatedByUserId);
            if (ownLevel < level)
            {
                throw EditAssignmentAccess.LevelAboveOwn(level, ownLevel);
            }
        }
    }

    /// <summary>
    /// ⛔ PM-EDITASSIGN-P3 (b): права передавача звіряються ще раз у транзакції запису — між підготовкою й записом
    /// його могли понизити, і тоді передача, видана вже без прав, не записується (і одержувачі не отримують
    /// сповіщення). Профіль будується заново: ключ кешу містить відбиток призначень ролей.
    /// </summary>
    private async Task RecheckDelegatorAsync(PreparedUpsert p, CancellationToken ct)
    {
        var profile = await access.BuildProfileAsync(p.UserId, ct).ConfigureAwait(false);
        EditAssignmentAccess.RequireManager(profile, p.Document);
        RequireWithinOwnRights(profile, p.Document, p.Snapshot, p.Slice, p.Level);
    }

    /// <summary>Записує підготовлену передачу в одній транзакції.</summary>
    internal async Task<EditAssignmentDto> CommitAsync(PreparedUpsert p, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(p);

        var document = p.Document;
        var documentId = document.Id;
        var userId = p.UserId;
        var slice = p.Slice;
        var sliceKey = EditAssignment.KeyOf(slice, p.Level);
        var recipientIds = p.RecipientIds;
        var requestedNote = p.Note;
        var users = p.Users;
        var now = clock.UtcNow;
        EditAssignment? result = null;

        try
        {
            await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
            {
                // Очікування блокувань обмежене (409 ECR-DOC-4091 замість висіння до CommandTimeout).
                await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);
                await RecheckDelegatorAsync(p, innerCt).ConfigureAwait(false);

                // ⛔ Аудит P2-1: порядок блокувань — документ → передача, як у видалення документа (воно бере
                // doc.Document першим). Тому існування зрізу читаємо БЕЗ блокування, і лише для нового зрізу
                // спершу беремо документ, а вже потім HOLDLOCK-діапазон передачі. Зміна наявної документ не
                // блокує (аудит P1-C1): U на передачі не дає видалити документ, а блокування doc.Document
                // дало б інверсію із записом комірки (S передача → U документ).
                var documentLocked = false;
                if (!await store.SliceExistsAsync(documentId, sliceKey, innerCt).ConfigureAwait(false))
                {
                    if (!await store.LockDocumentAsync(documentId, innerCt).ConfigureAwait(false))
                    {
                        throw EditAssignmentAccess.NotFound(documentId);
                    }

                    documentLocked = true;
                }

                var existing = await store
                    .FindBySliceKeyForUpdateAsync(documentId, sliceKey, innerCt).ConfigureAwait(false);

                // RC20 D-4: копія примітку не переносить — вона писана про місяць джерела.
                var note = p.KeepNote ? existing?.Note : requestedNote;

                var events = new List<SecurityEventRecord>();
                var newlyAssigned = new List<int>();

                if (existing is null)
                {
                    // Зріз видалили між читанням і блокуванням: документ не заблоковано — повторити запит
                    // (блокування документа ПІСЛЯ діапазону передачі дало б інверсію із видаленням).
                    if (!documentLocked)
                    {
                        throw EditAssignmentAccess.Stale(string.Empty);
                    }

                    if (await assignments.CountByDocumentAsync(documentId, innerCt).ConfigureAwait(false) >= EditAssignment.MaxPerDocument)
                    {
                        throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentTooManyAssignments", "Too many handovers in the document.");
                    }

                    var assignment = new EditAssignment(
                        documentId, slice, p.IsExclusive, delegatedByUserId: userId, Guid.NewGuid(), userId, now,
                        expiresAt: p.KeepExpiresAt ? null : EditAssignmentAccess.RequireValidExpiryOrNull(p.ExpiresAt, now),
                        note: note,
                        level: p.Level);
                    foreach (var id in recipientIds)
                    {
                        assignment.AddRecipient(id, userId, now);
                        newlyAssigned.Add(id);
                    }

                    assignments.Add(assignment);
                    result = assignment;
                }
                else
                {
                    await store.LockRecipientsAsync(existing.Id, innerCt).ConfigureAwait(false);

                    var sameMembers = existing.Recipients.Select(r => r.UserId).OrderBy(i => i)
                        .SequenceEqual(recipientIds.OrderBy(i => i));
                    // Термін: пакетні дії його не чіпають; upsert ЗАМІНЮЄ (пропуск знімає). Незмінний термін не
                    // перевіряється заново — прострочений, але не змінений термін не блокує інших правок.
                    var expiryChanged = !p.KeepExpiresAt && existing.ExpiresAt != p.ExpiresAt;
                    var sameFlags = existing.IsExclusive == p.IsExclusive
                        && string.Equals(existing.Note ?? string.Empty, note ?? string.Empty, StringComparison.Ordinal)
                        && !expiryChanged;
                    // Відсутній набір у запиті мітку НЕ знімає (повтор без набору ідемпотентний, знімок лишається).
                    var sameSet = p.AppliedSet is null || existing.AppliedSetId == p.AppliedSet.Id;

                    if (sameMembers && sameFlags && sameSet)
                    {
                        // Ідемпотентний повтор: нічого не змінюємо й не журналюємо.
                        result = existing;
                        return;
                    }

                    if (!p.Overwrite)
                    {
                        EditAssignmentAccess.RequireVersion(p.BaseVersion, existing);
                    }

                    var previousExpiresAt = existing.ExpiresAt;
                    var removed = existing.Recipients.Where(r => !recipientIds.Contains(r.UserId)).Select(r => r.UserId).ToList();
                    foreach (var id in removed)
                    {
                        existing.RemoveRecipient(id, userId, now);
                    }

                    foreach (var id in recipientIds)
                    {
                        if (existing.AddRecipient(id, userId, now))
                        {
                            newlyAssigned.Add(id);
                        }
                    }

                    // Додавання/зняття виконавця саме скидає валідацію (домен); знімання «Заповнено»-виконавця її не ламає.
                    existing.Reconfigure(p.IsExclusive, note, userId, now);
                    if (expiryChanged)
                    {
                        existing.SetExpiry(EditAssignmentAccess.RequireValidExpiryOrNull(p.ExpiresAt, now), userId, now);
                    }

                    existing.Redelegate(userId, now);

                    foreach (var id in removed)
                    {
                        events.Add(Event(RevokedEvent, now, id, userId, documentId, existing, "recipientRemoved"));
                    }

                    if (!sameFlags)
                    {
                        // EA6-D2: зняття строку = безстрокова передача — аудит бачить і новий, і попередній строк.
                        events.Add(Event(
                            ChangedEvent, now, null, userId, documentId, existing, "flags",
                            expiryChanged, previousExpiresAt));
                    }

                    result = existing;
                }

                // Знімок набору оновлюється і тоді, коли склад і ознаки ті самі (аудит P2).
                if (p.AppliedSet is not null)
                {
                    result!.MarkAppliedSet(p.AppliedSet.Id, p.AppliedSet.Name);
                }

                foreach (var id in newlyAssigned)
                {
                    events.Add(Event(
                        GrantedEvent, now, id, userId, documentId, result, "grant",
                        includeExpiry: result.ExpiresAt is not null));
                }

                // Лист — лише тим, у кого є адреса; recipients: null (розсилка всім) заборонено.
                var readers = newlyAssigned.Count == 0
                    ? new HashSet<int>()
                    : await EditAssignmentAccess
                        .WhoWillSeeAsync(access, newlyAssigned, document, p.Snapshot, result, innerCt).ConfigureAwait(false);
                foreach (var id in newlyAssigned.Where(readers.Contains))
                {
                    if (users.TryGetValue(id, out var u) && !string.IsNullOrWhiteSpace(u.Email))
                    {
                        await outbox.EnqueueAsync(
                            AssignedNotification,
                            $"ECR: {document.BusinessKey} — please fill in {EditAssignmentMapper.DescribeSlice(result, document.PeriodKind)}",
                            BuildAssignedBody(document, result, note),
                            u.Email, innerCt).ConfigureAwait(false);
                    }
                }

                if (events.Count > 0)
                {
                    await audit.WriteSecurityEventsAsync(events, innerCt).ConfigureAwait(false);
                }

                await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsUniqueViolation(ex))
        {
            // Двоє створили той самий зріз одночасно (або дубль іншого регістру): друга сторона бачить конфлікт.
            throw EditAssignmentAccess.Stale(string.Empty);
        }

        // ✎ D-443: кешований профіль НОВОГО виконавця не знає, що він учасник (`HasDocumentParticipations`).
        // ✎ D-443 debt: між вузлами це закриває ключ кешу — ознака читається разом зі штампом на кожен запит і входить
        // у ключ (`AccessDecisionService.BuildProfileAsync`), тож інші вузли беруть новий запис самі. Скидання тут —
        // лише прибирання старого запису з пам'яті ЦЬОГО процесу. Зняття не скидає: застаріла ознака «учасник»
        // нічого не відкриває (надання читаються з бази на кожне рішення), а зняття останнього надання так само
        // змінює ключ.
        foreach (var id in p.RecipientIds)
        {
            await access.InvalidateProfileAsync(id, ct).ConfigureAwait(false);
        }

        var ids = new HashSet<int> { result!.DelegatedByUserId };
        ids.UnionWith(result.Recipients.Select(r => r.UserId));
        var names = await store.GetUsersAsync(ids, ct).ConfigureAwait(false);
        return EditAssignmentMapper.ToDto(result, names);
    }

    private SecurityEventRecord Event(
        string type, DateTime now, int? targetUserId, int byUserId, long documentId, EditAssignment a, string via,
        bool includeExpiry = false, DateTime? previousExpiresAt = null)
    {
        // ⚠ Порядок й імена наявних полів не змінюються (журнал шукають за `"documentId":N`); строк дії —
        // додаткові поля лише коли він передавався/змінився.
        var payload = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["documentId"] = documentId,
            ["assignmentId"] = a.Id,
            ["slice"] = a.SliceKey,
            ["isExclusive"] = a.IsExclusive,
            ["via"] = via,

            // ✎ D-443: рівень і область учасника — у журналі безпеки кожної видачі/зміни/зняття.
            ["level"] = a.Level.ToString(),
            ["scope"] = a.Scope.ToString(),
        };

        if (includeExpiry)
        {
            payload["expiresAt"] = a.ExpiresAt;
            payload["previousExpiresAt"] = previousExpiresAt;
        }

        return new(
            now, type, targetUserId, TargetRoleId: null, JsonSerializer.Serialize(payload), byUserId,
            currentUser.CorrelationId);
    }

    // 2601 — дубль унікального індексу, 2627 — порушення обмеження UNIQUE: за номером, не за текстом (мова SQL Server).
    private static bool IsUniqueViolation(Exception ex) => EditAssignmentAccess.IsUniqueViolation(ex);

    private static BusinessRuleException RecipientInvalid()
        => EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentRecipientInvalid", "One of the executors cannot be assigned to this document.");

    private static string BuildAssignedBody(EditAssignmentDocumentRef document, EditAssignment a, string? note)
    {
        var text = $"Document {WebUtility.HtmlEncode(document.BusinessKey)}: you are assigned to fill in "
            + $"{WebUtility.HtmlEncode(EditAssignmentMapper.DescribeSlice(a, document.PeriodKind))}.";
        return string.IsNullOrWhiteSpace(note) ? text : text + " Note: " + WebUtility.HtmlEncode(note);
    }
}

/// <summary>Знімок набору, застосованого до передачі (id і назва на момент застосування).</summary>
/// <param name="Id">Набір.</param>
/// <param name="Name">Назва.</param>
internal sealed record AppliedSetSnapshot(int Id, string Name);

/// <summary>Перевірена, але ще не записана передача (див. <c>UpsertEditAssignmentHandler.PrepareAsync</c>).</summary>
internal sealed record PreparedUpsert(
    EditAssignmentDocumentRef Document,
    int UserId,
    EditAssignmentSlice Slice,
    List<int> RecipientIds,
    bool IsExclusive,
    string? Note,
    AppliedSetSnapshot? AppliedSet,
    IReadOnlyDictionary<int, EditAssignmentUserRef> Users,
    string? BaseVersion,
    bool Overwrite)
{
    /// <summary>Не переносити примітку з запиту: наявна лишається, нова — без примітки (copy).</summary>
    public bool KeepNote { get; init; }

    /// <summary>Термін дії (UTC, уже нормалізований); <c>null</c> — безстроково.</summary>
    public DateTime? ExpiresAt { get; init; }

    /// <summary>Рівень учасника (D-443); за замовчуванням — передача місяця.</summary>
    public GrantLevel Level { get; init; } = GrantLevel.Write;

    /// <summary>Знімок шаблону документа — для повторної перевірки «у межах власних прав» у транзакції запису.</summary>
    public required Domain.Entities.Configuration.TemplateVersionSnapshot Snapshot { get; init; }

    /// <summary>Не чіпати термін наявної передачі (apply-set/copy).</summary>
    public bool KeepExpiresAt { get; init; }
}

/// <summary>Зняття передачі (разом із виконавцями).</summary>
public sealed class DeleteEditAssignmentHandler(
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Знімає передачу; невідому чи чужого документа — «не знайдено».</summary>
    public async Task HandleAsync(long documentId, long assignmentId, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        EditAssignmentAccess.RequireManager(profile, document);
        var scope = await EditAssignmentAccess
            .ReadScopeAsync(access, profile, documentId, ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);

            var assignment = await assignments.FindForUpdateAsync(documentId, assignmentId, innerCt).ConfigureAwait(false)
                ?? throw EditAssignmentAccess.AssignmentNotFound(documentId);
            await store.LockRecipientsAsync(assignment.Id, innerCt).ConfigureAwait(false);
            EditAssignmentAccess.RequireSheetVisible(scope, assignment, documentId);

            var events = assignment.Recipients
                .Select(r => new SecurityEventRecord(
                    now, UpsertEditAssignmentHandler.RevokedEvent, r.UserId, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        documentId,
                        assignmentId,
                        slice = assignment.SliceKey,
                        via = "assignmentDeleted",
                    }),
                    userId, currentUser.CorrelationId))
                .ToList();

            if (events.Count == 0)
            {
                events.Add(new SecurityEventRecord(
                    now, UpsertEditAssignmentHandler.RevokedEvent, null, null,
                    JsonSerializer.Serialize(new { documentId, assignmentId, slice = assignment.SliceKey, via = "assignmentDeleted" }),
                    userId, currentUser.CorrelationId));
            }

            assignments.Remove(assignment);
            await audit.WriteSecurityEventsAsync(events, innerCt).ConfigureAwait(false);
            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }
}

/// <summary>
/// «Заповнено» — лише сам виконавець; після цього він не пише, доки власник не поверне.
/// </summary>
/// <remarks>
/// ⛔ Чужа чи неіснуюча передача, не-виконавець, невидимий документ — одна відповідь «не знайдено»
/// (T6/T7). Повтор — 200 без змін і без події (ідемпотентно). Рядок передачі береться під
/// <c>UPDLOCK</c>: запис комірки (EA-2) звіряє стан виконавця під тим самим блокуванням.
/// </remarks>
public sealed class FillEditAssignmentHandler(
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    INotificationOutbox outbox,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Тип події журналу безпеки.</summary>
    public const string FilledEvent = "EditAssignmentFilled";

    /// <summary>Код події сповіщення: власникові — зріз заповнено.</summary>
    public const string FilledNotification = "edit.filled";

    /// <summary>Позначає «Заповнено» для викликача.</summary>
    public async Task<EditAssignmentDto> HandleAsync(long documentId, long assignmentId, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        var scope = await EditAssignmentAccess
            .ReadScopeAsync(access, profile, documentId, ct).ConfigureAwait(false);

        if (profile.IsSimulation || document.ProjectStatus == ProjectStatus.Archived || document.IsArchiving)
        {
            throw new AccessDeniedException(
                Domain.Errors.ErrorCodes.AccessDenied, "The document is read-only.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-ACCS-0403.editAssignmentReadOnly" });
        }

        var now = clock.UtcNow;
        EditAssignment? result = null;

        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);

            var assignment = await assignments.FindForUpdateAsync(documentId, assignmentId, innerCt).ConfigureAwait(false);
            if (assignment is null || assignment.FindRecipient(userId) is null)
            {
                throw EditAssignmentAccess.AssignmentNotFound(documentId);
            }

            await store.LockRecipientsAsync(assignment.Id, innerCt).ConfigureAwait(false);
            EditAssignmentAccess.RequireSheetVisible(scope, assignment, documentId);

            // ✎ D-443: «Заповнено» — лише для передачі місяця (Write); учасник інших рівнів зрізу не заповнює.
            if (assignment.Level != GrantLevel.Write)
            {
                throw EditAssignmentAccess.WrongState("NotHandoff");
            }

            result = assignment;
            if (!assignment.FillRecipient(userId, now))
            {
                return;
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, FilledEvent, userId, TargetRoleId: null,
                    JsonSerializer.Serialize(new { documentId, assignmentId, slice = assignment.SliceKey }),
                    userId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            // Власнику — лише з адресою; recipients не null.
            var owners = await store
                .GetUsersAsync([assignment.DelegatedByUserId], innerCt).ConfigureAwait(false);
            if (assignment.DelegatedByUserId != userId
                && owners.TryGetValue(assignment.DelegatedByUserId, out var owner)
                && !string.IsNullOrWhiteSpace(owner.Email)
                && (await EditAssignmentAccess.WhoSeesAsync(access, [owner.Id], assignment, innerCt).ConfigureAwait(false)).Contains(owner.Id))
            {
                await outbox.EnqueueAsync(
                    FilledNotification,
                    $"ECR: {document.BusinessKey} — {EditAssignmentMapper.DescribeSlice(assignment, document.PeriodKind)} filled",
                    $"Document {WebUtility.HtmlEncode(document.BusinessKey)}: "
                        + $"{WebUtility.HtmlEncode(EditAssignmentMapper.DescribeSlice(assignment, document.PeriodKind))} is filled and awaits your validation.",
                    owner.Email, innerCt).ConfigureAwait(false);
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var ids = new HashSet<int> { result!.DelegatedByUserId };
        ids.UnionWith(result.Recipients.Select(r => r.UserId));
        var names = await store.GetUsersAsync(ids, ct).ConfigureAwait(false);
        return EditAssignmentMapper.ToDto(result, names);
    }
}

/// <summary>
/// ✎ P-1129-ACCESS (AC-9, 10-v2.3): виконавець відкликає надіслане власникові — лише ВЛАСНИЙ рядок, лише поки зріз не
/// погоджено; після цього знову пише.
/// </summary>
/// <remarks>
/// ⛔ Ті самі межі, що у <see cref="FillEditAssignmentHandler"/>: невидимий документ, чужа чи неіснуюча передача,
/// не-виконавець — одна відповідь «не знайдено»; рядок передачі під блокуванням (власник, що погоджує одночасно, або
/// встигає — тоді <c>409 editAssignmentState</c> тут, або бачить відкликане). Повтор — 200 без змін і без події.
/// </remarks>
public sealed class RecallEditAssignmentHandler(
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Тип події журналу безпеки.</summary>
    public const string RecalledEvent = "EditAssignmentRecalled";

    /// <summary>Відкликає «надіслано власнику» викликача.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="assignmentId">Передача.</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<EditAssignmentDto> HandleAsync(long documentId, long assignmentId, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        var scope = await EditAssignmentAccess
            .ReadScopeAsync(access, profile, documentId, ct).ConfigureAwait(false);

        if (profile.IsSimulation || document.ProjectStatus == ProjectStatus.Archived || document.IsArchiving)
        {
            throw new AccessDeniedException(
                Domain.Errors.ErrorCodes.AccessDenied, "The document is read-only.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-ACCS-0403.editAssignmentReadOnly" });
        }

        var now = clock.UtcNow;
        EditAssignment? result = null;

        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);

            var assignment = await assignments.FindForUpdateAsync(documentId, assignmentId, innerCt).ConfigureAwait(false);
            if (assignment is null || assignment.FindRecipient(userId) is null)
            {
                throw EditAssignmentAccess.AssignmentNotFound(documentId);
            }

            await store.LockRecipientsAsync(assignment.Id, innerCt).ConfigureAwait(false);
            EditAssignmentAccess.RequireSheetVisible(scope, assignment, documentId);

            if (assignment.Level != GrantLevel.Write)
            {
                throw EditAssignmentAccess.WrongState("NotHandoff");
            }

            if (assignment.ValidationStatus == EditAssignmentValidationStatus.Validated)
            {
                throw EditAssignmentAccess.WrongState("Validated");
            }

            result = assignment;
            if (!assignment.RecallRecipient(userId, now))
            {
                return;
            }

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, RecalledEvent, userId, TargetRoleId: null,
                    JsonSerializer.Serialize(new { documentId, assignmentId, slice = assignment.SliceKey }),
                    userId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var ids = new HashSet<int> { result!.DelegatedByUserId };
        ids.UnionWith(result.Recipients.Select(r => r.UserId));
        var names = await store.GetUsersAsync(ids, ct).ConfigureAwait(false);
        return EditAssignmentMapper.ToDto(result, names);
    }
}

/// <summary>Валідація власником: усі виконавці «Заповнено» → зріз «Валідовано».</summary>
public sealed class ValidateEditAssignmentHandler(
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    INotificationOutbox outbox,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Тип події журналу безпеки.</summary>
    public const string ValidatedEvent = "EditAssignmentValidated";

    /// <summary>Код події сповіщення: виконавцям — валідовано.</summary>
    public const string ValidatedNotification = "edit.validated";

    /// <summary>Валідує передачу (повтор на валідованій — 200 без змін).</summary>
    public async Task<EditAssignmentDto> HandleAsync(
        long documentId, long assignmentId, ValidateEditAssignmentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        EditAssignmentAccess.RequireReviewer(profile, document, assignment: null);
        var scope = await EditAssignmentAccess
            .ReadScopeAsync(access, profile, documentId, ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        EditAssignment? result = null;

        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);

            var assignment = await assignments.FindForUpdateAsync(documentId, assignmentId, innerCt).ConfigureAwait(false)
                ?? throw EditAssignmentAccess.AssignmentNotFound(documentId);
            await store.LockRecipientsAsync(assignment.Id, innerCt).ConfigureAwait(false);
            EditAssignmentAccess.RequireSheetVisible(scope, assignment, documentId);
            // ✎ P-1129-ACCESS: виконавець цієї передачі власну роботу не погоджує (режим власника).
            EditAssignmentAccess.RequireReviewer(profile, document, assignment);
            result = assignment;

            if (assignment.ValidationStatus == EditAssignmentValidationStatus.Validated)
            {
                return;
            }

            EditAssignmentAccess.RequireVersion(request.BaseVersion, assignment);

            if (!assignment.AllFilled)
            {
                throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentNotAllFilled", "Validation is possible only after all executors have filled the slice.");
            }

            assignment.Validate(userId, now);

            await audit.WriteSecurityEventAsync(
                new SecurityEventRecord(
                    now, ValidatedEvent, TargetUserId: null, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        documentId,
                        assignmentId,
                        slice = assignment.SliceKey,
                        recipients = assignment.Recipients.Select(r => r.UserId).OrderBy(i => i).ToList(),
                    }),
                    userId, currentUser.CorrelationId),
                innerCt).ConfigureAwait(false);

            var users = await store.GetUsersAsync(assignment.Recipients.Select(r => r.UserId).ToList(), innerCt)
                .ConfigureAwait(false);
            var readers = await EditAssignmentAccess.WhoSeesAsync(access, [.. users.Keys], assignment, innerCt).ConfigureAwait(false);
            foreach (var r in assignment.Recipients.Where(r => readers.Contains(r.UserId)))
            {
                if (users.TryGetValue(r.UserId, out var u) && !string.IsNullOrWhiteSpace(u.Email))
                {
                    await outbox.EnqueueAsync(
                        ValidatedNotification,
                        $"ECR: {document.BusinessKey} — {EditAssignmentMapper.DescribeSlice(assignment, document.PeriodKind)} validated",
                        $"Document {WebUtility.HtmlEncode(document.BusinessKey)}: "
                            + $"{WebUtility.HtmlEncode(EditAssignmentMapper.DescribeSlice(assignment, document.PeriodKind))} is validated.",
                        u.Email, innerCt).ConfigureAwait(false);
                }
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var ids = new HashSet<int> { result!.DelegatedByUserId, userId };
        ids.UnionWith(result.Recipients.Select(r => r.UserId));
        var names = await store.GetUsersAsync(ids, ct).ConfigureAwait(false);
        return EditAssignmentMapper.ToDto(result, names);
    }
}

/// <summary>
/// Повернення на доопрацювання з причиною. Допустимо з «Заповнено» і з «Валідовано» (Q2): виконавець
/// знову пише, валідація скидається.
/// </summary>
public sealed class ReturnEditAssignmentHandler(
    IEditAssignmentStore assignments,
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    INotificationOutbox outbox,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Тип події журналу безпеки.</summary>
    public const string ReturnedEvent = "EditAssignmentReturned";

    /// <summary>Код події сповіщення: виконавцю — повернуто.</summary>
    public const string ReturnedNotification = "edit.returned";

    /// <summary>Повертає виконавців (за замовчуванням усіх «Заповнено»).</summary>
    public async Task<EditAssignmentDto> HandleAsync(
        long documentId, long assignmentId, ReturnEditAssignmentRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);
        EditAssignmentAccess.RequireReviewer(profile, document, assignment: null);
        var scope = await EditAssignmentAccess
            .ReadScopeAsync(access, profile, documentId, ct).ConfigureAwait(false);

        // Причина йде в журнал безпеки й лист: керувальні символи (переноси, NUL) прибираються (аудит P3).
        var reason = request.Reason is null
            ? null
            : string.Concat(request.Reason.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        if (string.IsNullOrEmpty(reason))
        {
            throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentReasonRequired", "Specify the return reason.");
        }

        if (reason.Length > EditAssignment.MaxNoteLength)
        {
            throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentReasonTooLong", "The reason is longer than 500 characters.");
        }

        var now = clock.UtcNow;
        EditAssignment? result = null;

        await EditAssignmentAccess.InTransactionAsync(uow, async innerCt =>
        {
            await store.LimitLockWaitAsync(innerCt).ConfigureAwait(false);

            var assignment = await assignments.FindForUpdateAsync(documentId, assignmentId, innerCt).ConfigureAwait(false)
                ?? throw EditAssignmentAccess.AssignmentNotFound(documentId);
            await store.LockRecipientsAsync(assignment.Id, innerCt).ConfigureAwait(false);
            EditAssignmentAccess.RequireSheetVisible(scope, assignment, documentId);
            // ✎ P-1129-ACCESS: виконавець цієї передачі власну роботу не повертає (режим власника).
            EditAssignmentAccess.RequireReviewer(profile, document, assignment);
            result = assignment;

            EditAssignmentAccess.RequireVersion(request.BaseVersion, assignment);

            var members = assignment.Recipients.ToDictionary(r => r.UserId);
            List<EditAssignmentRecipient> targets;
            if (request.UserIds is { Count: > 0 })
            {
                var requested = request.UserIds.Distinct().ToList();
                if (requested.Any(id => !members.ContainsKey(id)))
                {
                    throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentRecipientInvalid", "One of the executors cannot be assigned to this document.");
                }

                targets = [.. requested.Select(id => members[id])];
            }
            else
            {
                targets = [.. assignment.Recipients.Where(r => r.Status == EditAssignmentRecipientStatus.Filled)];
            }

            var returned = new List<EditAssignmentRecipient>();
            foreach (var target in targets)
            {
                if (target.Status == EditAssignmentRecipientStatus.Filled)
                {
                    assignment.ReturnRecipient(target.UserId, userId, reason, now);
                    returned.Add(target);
                }
            }

            if (returned.Count == 0)
            {
                // Усі вказані вже повернуті — ідемпотентний повтор; інакше (ще не заповнено) — конфлікт стану.
                if (targets.Count > 0 && targets.All(t => t.Status == EditAssignmentRecipientStatus.Returned))
                {
                    return;
                }

                throw EditAssignmentAccess.WrongState("NotFilled");
            }

            var events = returned
                .Select(r => new SecurityEventRecord(
                    now, ReturnedEvent, r.UserId, TargetRoleId: null,
                    JsonSerializer.Serialize(new
                    {
                        documentId,
                        assignmentId,
                        slice = assignment.SliceKey,
                        reason,
                    }),
                    userId, currentUser.CorrelationId))
                .ToList();
            await audit.WriteSecurityEventsAsync(events, innerCt).ConfigureAwait(false);

            var users = await store.GetUsersAsync(returned.Select(r => r.UserId).ToList(), innerCt)
                .ConfigureAwait(false);
            var readers = await EditAssignmentAccess.WhoSeesAsync(access, [.. users.Keys], assignment, innerCt).ConfigureAwait(false);
            foreach (var r in returned.Where(r => readers.Contains(r.UserId)))
            {
                if (users.TryGetValue(r.UserId, out var u) && !string.IsNullOrWhiteSpace(u.Email))
                {
                    await outbox.EnqueueAsync(
                        ReturnedNotification,
                        $"ECR: {document.BusinessKey} — {EditAssignmentMapper.DescribeSlice(assignment, document.PeriodKind)} returned",
                        $"Document {WebUtility.HtmlEncode(document.BusinessKey)}: "
                            + $"{WebUtility.HtmlEncode(EditAssignmentMapper.DescribeSlice(assignment, document.PeriodKind))} is returned for rework: "
                            + WebUtility.HtmlEncode(reason),
                        u.Email, innerCt).ConfigureAwait(false);
                }
            }

            await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        var ids = new HashSet<int> { result!.DelegatedByUserId };
        ids.UnionWith(result.Recipients.Select(r => r.UserId));
        var names = await store.GetUsersAsync(ids, ct).ConfigureAwait(false);
        return EditAssignmentMapper.ToDto(result, names);
    }
}

/// <summary>
/// Пошук кандидатів у виконавці: активні користувачі за частиною імені; не менше двох символів;
/// без email, SID і ролей (T8).
/// </summary>
public sealed class ListEditAssignmentCandidatesHandler(
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser)
{
    /// <summary>Межа відповіді.</summary>
    public const int MaxResults = 20;

    /// <summary>Мінімальна довжина запиту.</summary>
    public const int MinQueryLength = 2;

    private const int PageSize = 60;

    private const int MaxPages = 10;

    /// <summary>Повертає кандидатів.</summary>
    public async Task<EditAssignmentCandidatesDto> HandleAsync(
        long documentId, string? query, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var document = await EditAssignmentAccess
            .RequireVisibleDocumentAsync(store, access, profile, documentId, ct).ConfigureAwait(false);

        // ✎ P-1129-ACCESS: вибір людини потрібен і для передачі власності (адміністратор режиму власника передач не видає,
        // але передає власність) — та сама умова, що в самій дії.
        if (!TransferDocumentOwnerHandler.CanTransfer(profile, document))
        {
            EditAssignmentAccess.RequireManager(profile, document);
        }

        var q = query?.Trim();
        if (string.IsNullOrEmpty(q) || q.Length < MinQueryLength)
        {
            throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentQueryTooShort", "The query must contain at least two characters.");
        }

        // ✎ D-443: учасником може стати користувач БЕЗ ролі на проєкт (надання саме дає видимість), тож кандидати —
        // усі активні облікові записи за частиною імені. Межі аудиту S3 лишаються: ≥ 2 символи, ≤ 20 відповідей, без
        // email і SID, ліміт частоти на користувача; невидимість облікового запису (профіль не будується) — пропуск.
        var result = new List<EditAssignmentCandidateDto>();

        // Сторінки по MaxResults*3 доти, доки не набрано MaxResults або кандидати не скінчились (межа сторінок —
        // захист від скану всіх облікових записів): хто має Read, не витісняється тими, хто його не має.
        // One more than is given tells that the answer is a part; so does the last page when others follow it.
        var pagesOver = true;
        for (var page = 0; page < MaxPages; page++)
        {
            var batch = await store
                .SearchCandidatesAsync(q, page * PageSize, PageSize, ct).ConfigureAwait(false);
            foreach (var u in batch.Where(u => u.Id != userId && u.Id != document.CreatedByUserId))
            {
                if (u.IsActive)
                {
                    if (result.Count == MaxResults)
                    {
                        return new EditAssignmentCandidatesDto(result, Common.ListPart.Open(MaxResults, more: true));
                    }

                    result.Add(new EditAssignmentCandidateDto(u.Id, u.DisplayName));
                }
            }

            if (batch.Count < PageSize)
            {
                pagesOver = false;
                break;
            }
        }

        return new EditAssignmentCandidatesDto(result, Common.ListPart.Open(result.Count, pagesOver));
    }
}

/// <summary>
/// «Мої задачі» за передачами: «Assigned to me» і «Awaiting my validation». Лише рядки самого
/// викликача; імен інших виконавців немає.
/// </summary>
public sealed class ListMyEditAssignmentsHandler(
    IEditAssignmentManagementStore store,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    Domain.Abstractions.IClock clock)
{
    /// <summary>Повертає мої передачі; <paramref name="role"/> — <c>assignee</c> | <c>owner</c> | порожньо (обидва).</summary>
    public async Task<MyEditAssignmentsDto> HandleAsync(string? role, long? documentId, CancellationToken ct)
    {
        var userId = EditAssignmentAccess.RequireUser(currentUser);

        var wantAssignee = string.IsNullOrEmpty(role) || string.Equals(role, "assignee", StringComparison.OrdinalIgnoreCase);
        var wantOwner = string.IsNullOrEmpty(role) || string.Equals(role, "owner", StringComparison.OrdinalIgnoreCase);
        if (!wantAssignee && !wantOwner)
        {
            throw EditAssignmentAccess.Invalid("err.ECR-REQ-0422.editAssignmentRoleInvalid", "Unknown filter role.");
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var now = clock.UtcNow;

        // ✎ P-1129-ACCESS (AC-12, порція 4): суперкористувач погодження бачить у черзі подане в БУДЬ-ЯКОМУ документі своїх
        // проєктів режиму власника; у решти (і в Legacy) — рівно попередній запит.
        var reviewed = wantOwner
            ? profile.OwnerScopedProjectIds.Where(p => profile.ApprovesAnyIn(p) && !profile.DeniesProject(p)).Order().ToList()
            : [];
        var rows = reviewed.Count == 0
            ? await store.ListMineAsync(userId, documentId, ct).ConfigureAwait(false)
            : await store.ListMineAsync(userId, documentId, reviewed, ct).ConfigureAwait(false);

        // ✎ D-443: власні рядки виконавця видно й без ролі на проєкт (надання дає видимість), крім заборони проєкту.
        var projectVisible = rows
            .Where(r => profile.SeesDocument(r.ProjectId, r.DocumentOwnerUserId)
                        || (r.MyStatus is not null && profile.HasDocumentParticipations && !profile.DeniesProject(r.ProjectId))
                        || (Overdue(profile, r, now) && !profile.DeniesProject(r.ProjectId)))
            .ToList();

        // ⛔ Аудит S4: код аркуша/таблиці не віддається, якщо користувач не читає аркуш зрізу (Deny/звуження):
        // така передача в його «Моїх задачах» не з'являється. Межі читання — один раз на документ.
        var scopes = new Dictionary<long, DocumentReadScope>();
        var visible = new List<MyEditAssignmentRow>();
        foreach (var row in projectVisible)
        {
            if (row.SheetCode is not null)
            {
                if (!scopes.TryGetValue(row.DocumentId, out var scope))
                {
                    scope = await EditAssignmentAccess
                        .ReadScopeAsync(access, profile, row.DocumentId, ct)
                        .ConfigureAwait(false);
                    scopes[row.DocumentId] = scope;
                }

                if (!EditAssignmentAccess.CanReadSheetIn(scope, row.SheetCode, row.PeriodKey))
                {
                    // ✎ AC-12: прострочене надання аркуша вже не відкриває — виконавець бачить, що строк минув, без кодів.
                    if (Overdue(profile, row, now))
                    {
                        visible.Add(row with { SheetCode = null, TableCode = null });
                    }

                    continue;
                }
            }

            visible.Add(row);
        }

        // ✎ D-443: «Мені на заповнення» — лише передачі місяця (рівень Write); учасник-читач чи погоджувач — не задача
        // на заповнення.
        var assigned = wantAssignee
            ? visible
                .Where(r => r.Level == GrantLevel.Write
                            && r.MyStatus is EditAssignmentRecipientStatus.Assigned or EditAssignmentRecipientStatus.Returned)
                .Select(r => ToDto(r, r.MyStatus!.Value.ToString(), Overdue(profile, r, now)))
                .ToList()
            : [];

        var awaiting = wantOwner
            ? visible
                .Where(r => (r.IsOwnerOf || profile.ApprovesAnyIn(r.ProjectId))
                    // ✎ P-1129-ACCESS (порція 4): власну роботу виконавець не валідує (RequireReviewer), тож і в черзі її немає.
                    && !(r.MyStatus is not null && profile.IsOwnerScoped(r.ProjectId) && !profile.AdministersAll)
                    // ✎ P-1129-ACCESS (3a, AC-12): у режимі власника валідує лише власник документа або суперкористувач
                    // (CanReview); делегатор-не-власник (B3) — ні. Legacy — як було.
                    && (!profile.IsOwnerScoped(r.ProjectId)
                        || r.DocumentOwnerUserId == profile.UserId
                        || profile.ApprovesAnyIn(r.ProjectId))
                    && r.Level == GrantLevel.Write
                    && r.ValidationStatus == EditAssignmentValidationStatus.NotValidated
                    && r.RecipientCount > 0 && r.FilledCount == r.RecipientCount)
                .Select(r => ToDto(r, "Filled"))
                .ToList()
            : [];

        // ✎ P-1129-ACCESS (AC-9): надіслане й не погоджене — виконавець бачить стан і може відкликати.
        var sent = wantAssignee
            ? visible
                .Where(r => r.Level == GrantLevel.Write
                            && r.MyStatus == EditAssignmentRecipientStatus.Filled
                            && r.ValidationStatus == EditAssignmentValidationStatus.NotValidated)
                .Select(r => ToDto(r, "Filled"))
                .ToList()
            : [];

        return new MyEditAssignmentsDto(assigned, awaiting, sent);
    }

    /// <summary>
    /// ✎ P-1129-ACCESS (AC-12): моя незавершена передача, строк якої минув, — лише в режимі власника (Legacy — як було). Доступу
    /// не дає: документ відкриває служба доступу, тут лише рядок «строк минув».
    /// </summary>
    private static bool Overdue(AccessProfile profile, MyEditAssignmentRow r, DateTime utcNow)
        => profile.IsOwnerScoped(r.ProjectId)
           && r.MyStatus is EditAssignmentRecipientStatus.Assigned or EditAssignmentRecipientStatus.Returned
           && r.ExpiresAt is { } until && until <= utcNow;

    private static MyEditAssignmentDto ToDto(MyEditAssignmentRow r, string status, bool overdue = false)
        => new(
            r.AssignmentId, r.DocumentId, r.DocumentKey,
            new EditAssignmentSliceDto(r.SheetCode, r.TableCode, r.MonthNumber, r.PeriodKey),
            status,
            r.MyReturnReason,
            r.Note,
            r.DelegatedByDisplayName,
            r.RecipientCount,
            r.FilledCount,
            r.MyStatusChangedAt,
            EditAssignmentVersion.OfBytes(r.Version),
            r.ExpiresAt,
            overdue);
}
