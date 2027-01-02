// src/Ecr.Application/Documents/EditAssignments/EditAssignmentAccess.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.EditAssignments;

/// <summary>
/// Спільні перевірки прав і форми відмов для керування передачами місяця (EA-C).
/// </summary>
/// <remarks>
/// ⛔ Одна відповідь «не знайдено» для невидимого документа, чужої передачі та передачі іншого
/// документа (IDOR, T7/T8): відмінність 404/403 не має розкривати існування.
/// </remarks>
internal static class EditAssignmentAccess
{
    /// <summary>Ключ каталогу: документа немає або він не видимий.</summary>
    public const string DocumentNotFoundMessageKey = "err.ECR-DOC-0404.document";

    /// <summary>
    /// «Передачі немає» у ВИДИМОМУ документі: відсутня, чужого документа, з аркушем, схованим від
    /// викликача, — одна й та сама відповідь побайтно (T7/T8), нейтральна (без слова «документ»).
    /// </summary>
    public static NotFoundException AssignmentNotFound(long documentId)
        => new(
            ErrorCodes.DocumentNotFound, "Передачу не знайдено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.editAssignment",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>
    /// Профіль ЧУЖОГО користувача або <c>null</c>, якщо його не можна побудувати (вимкнений/відсутній: служба доступу
    /// кидає <c>ECR-AUTH-0401</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>AccessDeniedException</c> з <c>ECR-AUTH-0401</c> клієнт трактує як «сесію скасовано» й виходить із
    /// застосунку. Побудова профілю ВИКОНАВЦЯ/КАНДИДАТА, не викликача, ніколи не повинна віддавати цю відмову
    /// викликачеві: його сесія тут ні до чого (RC20 D-2, аудит P1).
    /// </remarks>
    public static async Task<AccessProfile?> TryBuildProfileAsync(
        IAccessDecisionService access, int userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);

        try
        {
            return await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        }
        catch (AccessDeniedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Межі читання документа для профілю (приховані аркуші, S6/D-214) — з наданнями учасника в цьому документі
    /// (D-443): виконавець без ролі на проєкт бачить аркуш своєї передачі.
    /// </summary>
    public static Task<DocumentReadScope> ReadScopeAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        return access.ReadScopeAsync(profile, documentId, ct);
    }

    /// <summary>Аркуш передачі схований від викликача — «передачі немає» (аудит P1-S1).</summary>
    public static void RequireSheetVisible(DocumentReadScope scope, EditAssignment assignment, long documentId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(assignment);

        if (assignment.SheetCode is not null && !CanReadSheetIn(scope, assignment.SheetCode, assignment.PeriodKeyValue))
        {
            throw AssignmentNotFound(documentId);
        }
    }

    /// <summary>
    /// Чи бачить читач аркуш передачі: для передачі МІСЯЦЯ (<paramref name="periodKey"/>) — у цьому періоді.
    /// </summary>
    /// <remarks>
    /// ⛔ integ-owner-flow: надання виконавця передачі місяця — надання ПЕРІОДУ (<c>ParticipationGrant.Period</c>); межі без
    /// періоду його не знають (<c>DocumentParticipation.PeriodMatches</c>), тож аркуш передачі місяця виглядав схованим від
    /// самого виконавця: «Мені на заповнення» порожнє, <c>fill</c> — 404. Заборона (<c>Deny</c>) і звуження ролі іншим
    /// періодом діють і тут: <see cref="DocumentReadScope.InPeriod"/> не відкриває нічого, чого читач не бачить у цьому періоді.
    /// </remarks>
    public static bool CanReadSheetIn(DocumentReadScope scope, string sheetCode, int? periodKey)
    {
        ArgumentNullException.ThrowIfNull(scope);

        return (periodKey is { } key ? scope.InPeriod(new PeriodKey(key)) : scope).CanReadSheetCode(sheetCode);
    }

    /// <summary>
    /// Who of the people is written to about a handover: those who see its document and its sheet, the rule of the page and of the mails
    /// about a sheet (<c>SheetWorkflowNotifier</c>). A person whose account is switched off is not among them.
    /// </summary>
    /// <param name="access">Access service.</param>
    /// <param name="userIds">People the mail would go to.</param>
    /// <param name="assignment">Handover, already stored: what it gives is a part of the answer.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlySet<int>> WhoSeesAsync(
        IAccessDecisionService access, IReadOnlyCollection<int> userIds, EditAssignment assignment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(assignment);
        var found = await access.BuildProfilesAsync(userIds, ct).ConfigureAwait(false);
        var profiles = userIds.Where(found.ContainsKey).Select(id => found[id]).ToList();
        if (profiles.Count == 0)
        {
            return new HashSet<int>();
        }

        var decisions = await access.CanReadDocumentOfManyAsync(profiles, assignment.DocumentId, ct).ConfigureAwait(false);
        var seeing = profiles.Where((_, i) => decisions[i].IsAllowed).ToList();
        if (seeing.Count > 0 && assignment.SheetCode is { } sheet)
        {
            var scopes = await access.ReadScopeOfManyAsync(seeing, assignment.DocumentId, ct).ConfigureAwait(false);
            seeing = [.. seeing.Where((_, i) => CanReadSheetIn(scopes[i], sheet, assignment.PeriodKeyValue))];
        }

        return seeing.Select(p => p.UserId).ToHashSet();
    }

    /// <summary>
    /// The same for a handover that is just being given: it is not stored yet, and it opens the document by itself unless the project or the
    /// sheet is denied to the person.
    /// </summary>
    /// <param name="access">Access service.</param>
    /// <param name="userIds">New executors.</param>
    /// <param name="document">Document.</param>
    /// <param name="snapshot">Template of the document.</param>
    /// <param name="assignment">The handover.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<IReadOnlySet<int>> WhoWillSeeAsync(
        IAccessDecisionService access, IReadOnlyCollection<int> userIds, EditAssignmentDocumentRef document, TemplateVersionSnapshot snapshot,
        EditAssignment assignment, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(assignment);
        var profiles = await access.BuildProfilesAsync(userIds, ct).ConfigureAwait(false);
        var given = new ParticipationGrant(
            assignment.Level, assignment.SheetCode, assignment.TableCode,
            assignment.PeriodKeyValue is { } p ? new PeriodKey(p) : null, assignment.MonthNumber);

        return profiles.Values
            .Where(profile => !profile.DeniesProject(document.ProjectId)
                              && (assignment.SheetCode is not { } sheet
                                  || CanReadSheetIn(
                                      DocumentReadScope.ForParticipant(profile, document.ProjectId, snapshot, [given], document.CreatedByUserId, assignment.DocumentId),
                                      sheet, assignment.PeriodKeyValue)))
            .Select(profile => profile.UserId)
            .ToHashSet();
    }

    /// <summary>Чи має профіль рівень <c>Write</c> хоча б в одному проєкті (без заборони).</summary>
    public static bool HasWriteInAnyProject(AccessProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        // ✎ AC-45: адміністратор усього — і без гранта.
        return profile.AdministersAll
               || profile.Grants.Any(g =>
                   g.Key.StartsWith(nameof(ResourceKind.Project) + ":", StringComparison.Ordinal)
                   && g.Value >= GrantLevel.Write
                   && !profile.Denies.Contains(g.Key));
    }

    /// <summary>Вимагає <c>Write</c> хоча б в одному проєкті (набори виконавців, S2) або 403.</summary>
    public static void RequireWriteInAnyProject(AccessProfile profile)
    {
        if (HasWriteInAnyProject(profile))
        {
            return;
        }

        throw new AccessDeniedException(
            ErrorCodes.AccessDenied, "Executor sets are available to users with write permission.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-ACCS-0403.editorSetsForbidden" });
    }
    /// <summary>Чи виняток — порушення унікального індексу бази (2601/2627) у ланцюгу внутрішніх.</summary>
    /// <remarks>
    /// ⛔ За НОМЕРОМ помилки (<c>SqlException.Number</c>), а не за текстом «duplicate key»: текст залежить від мови
    /// повідомлень SQL Server (ru/kz-інстанс дає «Не удается вставить повторяющуюся строку…»), і дубль ставав 500.
    /// Шар застосунку не посилається на <c>Microsoft.Data.SqlClient</c>, тож номер читається рефлексією за іменем типу;
    /// ланцюг <c>InnerException</c> проходиться повністю (<c>DbUpdateException</c> → <c>SqlException</c>).
    /// </remarks>
    public static bool IsUniqueViolation(Exception ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (e.GetType().Name == "SqlException"
                && e.GetType().GetProperty("Number")?.GetValue(e) is int number
                && number is DuplicateIndexKey or UniqueConstraintViolation)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>SQL Server 2601: дубль ключа унікального індексу.</summary>
    public const int DuplicateIndexKey = 2601;

    /// <summary>SQL Server 2627: порушення обмеження <c>UNIQUE</c>/<c>PRIMARY KEY</c>.</summary>
    public const int UniqueConstraintViolation = 2627;
    /// <summary>
    /// Транзакція керування передачею. Вичерпане очікування блокування (<c>ECR-DOC-4091</c> від
    /// <c>UnitOfWork</c>) перекладається в нейтральний ключ передачі: спільний текст каталогу говорить про
    /// перенос версії шаблону, що для передач оманливо (аудит P3).
    /// </summary>
    public static async Task InTransactionAsync(
        IUnitOfWork uow, Func<CancellationToken, Task> operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(uow);

        try
        {
            await uow.ExecuteInTransactionAsync(operation, ct).ConfigureAwait(false);
        }
        catch (ConcurrencyConflictException ex) when (ex.ErrorCode == ErrorCodes.SheetBusy)
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.SheetBusy, "The assignment is busy with another action; nothing was saved.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-DOC-4091.editAssignmentBusy" });
        }
    }

    /// <summary>The same for a decision that a person may take in place of the owner (<see cref="StandInWrites"/>).</summary>
    public static Task InTransactionAsync(
        IUnitOfWork uow, IAccessDecisionService access, AccessProfile profile, long documentId, Func<CancellationToken, Task> operation,
        CancellationToken ct)
        => InTransactionAsync(
            uow,
            async inner =>
            {
                await access.HoldStandInsAsync(profile, [documentId], inner).ConfigureAwait(false);
                await operation(inner).ConfigureAwait(false);
            },
            ct);

    /// <summary>Чи має профіль хоча б в одному проєкті Read і вище (без заборони) — для складу набору.</summary>
    public static bool HasReadInAnyProject(AccessProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        return profile.Grants.Any(g =>
                   g.Key.StartsWith(nameof(ResourceKind.Project) + ":", StringComparison.Ordinal)
                   && g.Value >= GrantLevel.Read
                   && !profile.Denies.Contains(g.Key))
               || profile.Scoped.Keys.Any(profile.SeesDocumentsOf)

               // ✎ AC-44/AC-45: адміністратор усього складає набори й без гранта на проєкт.
               || profile.AdministersAll;
    }

    /// <summary>Автентифікований користувач або 401.</summary>
    public static int RequireUser(Common.ICurrentUser currentUser)
    {
        ArgumentNullException.ThrowIfNull(currentUser);

        return currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401", "Authentication required.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });
    }

    /// <summary>
    /// Документ видимий профілю або «не знайдено»: за ролями або (D-443) за діючим наданням учасника саме в цьому
    /// документі без заборони проєкту.
    /// </summary>
    public static async Task<EditAssignmentDocumentRef> RequireVisibleDocumentAsync(
        IEditAssignmentManagementStore store, IAccessDecisionService access, AccessProfile profile, long documentId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        var document = await store.FindDocumentAsync(documentId, ct).ConfigureAwait(false)
                       ?? throw NotFound(documentId);

        // ✎ P-1129-ACCESS (3a): у проєкті режиму власника за ролями — власний документ або носій ViewAll.
        if (profile.SeesDocument(document.ProjectId, document.CreatedByUserId, documentId))
        {
            return document;
        }

        if (profile.HasDocumentParticipations
            && !profile.DeniesProject(document.ProjectId)
            && await access.ParticipatesAsync(profile, documentId, ct).ConfigureAwait(false))
        {
            return document;
        }

        throw NotFound(documentId);
    }

    /// <summary>Помилка «не знайдено» (спільна для документа й передачі).</summary>
    public static NotFoundException NotFound(long documentId)
        => new(
            ErrorCodes.DocumentNotFound, $"Документ {documentId.ToString(CultureInfo.InvariantCulture)} не знайдено.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = DocumentNotFoundMessageKey,
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>
    /// D-443: найнижчий власний рівень передавача на області зрізу — за РОЛЯМИ (надання самого передавача не
    /// враховуються): для кожного аркуша області — рівень на аркуш (подання й погодження — дії аркуша) і на кожну
    /// таблицю області. Видати рівень, вищий за цей, не можна (<c>Approve</c> видає лише той, хто має <c>Approve</c>).
    /// </summary>
    /// <param name="profile">Профіль передавача.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="snapshot">Знімок шаблону документа.</param>
    /// <param name="slice">Зріз (область) надання.</param>
    /// <returns>Найнижчий рівень на області; <see cref="GrantLevel.None"/> — щось в області передавачеві сховане чи заборонене.</returns>
    /// <exception cref="BusinessRuleException">Області в документі немає чи вона вся схована (<c>unknownSlice</c>).</exception>
    /// <remarks>
    /// ⛔ Заборона (<c>IsDeny</c>) передавача на будь-якому ресурсі області дає <see cref="GrantLevel.None"/> — і відмову:
    /// не можна відкрити іншому те, чого сам не маєш.
    /// </remarks>
    /// <param name="documentOwnerUserId">
    /// ✎ P-1129-ACCESS: власник документа — у режимі власника рольові гранти передавача діють лише в його власному
    /// документі (<see cref="AccessProfile.RoleGrantsApplyIn"/>); невідомий — закрито.
    /// </param>
    public static GrantLevel OwnLevelOver(
        AccessProfile profile, int projectId, TemplateVersionSnapshot snapshot, EditAssignmentSlice slice,
        int? documentOwnerUserId)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(slice);

        var roles = profile.WithoutParticipations();
        var scope = DocumentReadScope.For(roles, projectId, snapshot, documentOwnerUserId, documentId: null); // own rights only, like the levels below
        var period = slice.PeriodKey is { } key ? new PeriodKey(key) : (PeriodKey?)null;
        var own = GrantLevel.Manage;
        var matched = false;
        var hasColumnRules = HasColumnRules(roles);

        foreach (var sheet in snapshot.Sheets)
        {
            if (sheet.IsDeleted
                || (slice.SheetCode is not null && !string.Equals(sheet.Code, slice.SheetCode, StringComparison.Ordinal)))
            {
                continue;
            }

            if (!CanReadSheetIn(scope, sheet.Code, slice.PeriodKey))
            {
                // Схований аркуш області не називається, але й не видається (власних прав на нього немає).
                own = GrantLevel.None;
                continue;
            }

            var context = new CellAccessContext(
                projectId, sheet.Id, 0, 0,
                ProjectStatus.Active, IsArchiving: false, PeriodState.Open,
                DocumentStatus.Draft, ColumnIsComputed: false, ColumnIsReadOnly: false, RowIsReadOnly: false)
            {
                SheetCode = sheet.Code,
                Period = period,
                DocumentOwnerUserId = documentOwnerUserId,
                DocumentId = null,
                OwnRightsOnly = true,
            };

            if (slice.TableCode is null)
            {
                own = Min(own, EditRules.Effective(roles, context));
            }

            foreach (var table in sheet.Tables)
            {
                if (table.IsDeleted
                    || (slice.TableCode is not null && !string.Equals(table.Code, slice.TableCode, StringComparison.Ordinal)))
                {
                    continue;
                }

                matched = true;
                own = Min(own, EditRules.Effective(roles, context with { TableDefId = table.Id }));

                // ⛔ P2-1 (аудит 25.10): заборона (Deny) КОЛОНКИ делегатора теж звужує його власний рівень —
                // інакше менеджер без права бачити колонку відкривав її читання/подання/погодження іншому.
                // ⚡ P3 (перф): без жодного колонкового гранта/заборони в профілі колонка успадковує рівень таблиці -
                // O(таблиці x колонки) викликів Effective на кожне рішення виконавця не потрібні.
                if (!hasColumnRules)
                {
                    continue;
                }

                foreach (var column in table.Columns)
                {
                    own = Min(
                        own,
                        EditRules.Effective(roles, context with { TableDefId = table.Id, ColumnDefId = column.Id }));
                }
            }
        }

        if (!matched)
        {
            throw Invalid("err.ECR-REQ-0422.editAssignmentUnknownSlice", "The document has no slice with these parameters.");
        }

        return own;
    }

    private static GrantLevel Min(GrantLevel a, GrantLevel b) => a < b ? a : b;

    private const string ColumnKeyPrefix = "Column:";

    /// <summary>
    /// Чи є в профілі (спільні гранти/заборони, шари проєктів, звужені шари) бодай один грант чи заборона НА КОЛОНКУ.
    /// Без них рівень колонки дорівнює рівню таблиці, і перебір колонок в <see cref="OwnLevelOver"/> зайвий.
    /// </summary>
    private static bool HasColumnRules(AccessProfile roles)
    {
        static bool Has(IEnumerable<string> keys) => keys.Any(k => k.StartsWith(ColumnKeyPrefix, StringComparison.Ordinal));

        if (Has(roles.Grants.Keys) || Has(roles.Denies))
        {
            return true;
        }

        foreach (var scoped in roles.Scoped.Values)
        {
            if (Has(scoped.Grants.Keys) || Has(scoped.Denies)
                || scoped.Narrowed.Any(n => Has(n.Grants.Keys) || Has(n.Denies)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 403 <c>editAssignmentLevelAboveOwn</c>: рівень надання вищий за власний рівень передавача на області (D-443).
    /// </summary>
    /// <param name="requested">Запитаний рівень.</param>
    /// <param name="own">Власний рівень передавача (<see cref="OwnLevelOver"/>).</param>
    public static AccessDeniedException LevelAboveOwn(GrantLevel requested, GrantLevel own)
        => new(
            ErrorCodes.AccessDenied, "Видати рівень, вищий за власний на цій області, не можна.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.editAssignmentLevelAboveOwn",
                ["level"] = requested.ToString(),
                ["ownLevel"] = own.ToString(),
            });

    /// <summary>
    /// «Може керувати передачами»: документ видимий ∧ рівень проєкту ≥ <c>Write</c> ∧ (автор ∨ рівень
    /// проєкту ≥ <c>Manage</c>) ∧ не симуляція ∧ проєкт не в архіві.
    /// </summary>
    /// <remarks>
    /// Роль, звужена аркушами/періодами (D-214), рівня проєкту не піднімає — тому не керує.
    /// </remarks>
    public static bool CanManage(AccessProfile profile, EditAssignmentDocumentRef document)
    {
        ArgumentNullException.ThrowIfNull(document);

        return CanManage(
            profile, document.ProjectId, document.CreatedByUserId,
            document.ProjectStatus == ProjectStatus.Archived || document.IsArchiving);
    }

    /// <summary>
    /// Та сама функція над скалярами — для картки документа (GET /documents/{id}), де посилання
    /// <see cref="EditAssignmentDocumentRef"/> немає. ⛔ Єдине місце правила: картка й обробники не розходяться.
    /// </summary>
    /// <remarks>
    /// ✎ P-1129-ACCESS (10-v2.4, 10-v2.15: R5 = «передачі видає лише власник»): це <b>видача</b> передач
    /// (<see cref="CanIssue"/>). У режимі власника — ЛИШЕ власник документа (з роллю на проєкт і <c>Write</c>), навіть
    /// адміністратор ні: його шлях, коли власник недоступний, — передача власності. Legacy — як доти.
    /// </remarks>
    public static bool CanManage(AccessProfile profile, int projectId, int authorUserId, bool projectReadOnly)
        => CanIssue(profile, projectId, authorUserId, projectReadOnly);

    /// <summary>Видавати, змінювати й знімати передачі документа (і бачити кандидатів).</summary>
    /// <param name="profile">Профіль викликача.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="authorUserId">Власник документа.</param>
    /// <param name="projectReadOnly">Проєкт в архіві чи архівується.</param>
    public static bool CanIssue(AccessProfile profile, int projectId, int authorUserId, bool projectReadOnly)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (profile.IsSimulation || projectReadOnly)
        {
            return false;
        }

        // ✎ P-1130-ADMIN-ALL (AC-44, AC-45): адміністратор усього — в обох режимах (замінює R5 лише для нього); супервізор — ні.
        var level = profile.ProjectLevelForDocument(projectId, authorUserId);
        if (profile.AdministersAll)
        {
            return true;
        }

        if (profile.IsOwnerScoped(projectId))
        {
            return authorUserId == profile.UserId
                   && profile.MayOwnDocumentsIn(projectId)
                   && level >= GrantLevel.Write;
        }

        return profile.SeesDocumentsOf(projectId)
               && level >= GrantLevel.Write
               && (authorUserId == profile.UserId || level >= GrantLevel.Manage);
    }

    /// <summary>
    /// ✎ P-1129-ACCESS-QZ/-SUPER: погоджувати («Валідовано») і повертати виконавцеві подане за передачею. Режим власника —
    /// власник документа або суперкористувач погодження (<see cref="AccessProfile.ApprovesAnyIn"/>); Legacy — як
    /// <see cref="CanIssue"/>. ⛔ Отримувач самої передачі власну роботу не погоджує (<see cref="RequireReviewer"/>).
    /// </summary>
    /// <param name="profile">Профіль викликача.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="authorUserId">Власник документа.</param>
    /// <param name="projectReadOnly">Проєкт в архіві чи архівується.</param>
    /// <param name="documentId">The document; <c>null</c> - not known, then nobody reviews in place of the owner.</param>
    public static bool CanReview(
        AccessProfile profile, int projectId, int authorUserId, bool projectReadOnly, long? documentId = null)
    {
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.IsOwnerScoped(projectId))
        {
            return CanIssue(profile, projectId, authorUserId, projectReadOnly);
        }

        if (profile.IsSimulation || projectReadOnly || profile.DeniesProject(projectId))
        {
            return false;
        }

        return (authorUserId == profile.UserId && profile.MayOwnDocumentsIn(projectId))
               || profile.StandInFor(projectId, authorUserId, documentId) is { MayApprove: true }
               || profile.ApprovesAnyIn(projectId);
    }

    private static bool ReadOnly(EditAssignmentDocumentRef document)
        => document.ProjectStatus == ProjectStatus.Archived || document.IsArchiving;

    /// <summary>Видавати АБО погоджувати — перелік передач документа (погоджувачу потрібен, щоб знайти подане).</summary>
    /// <param name="profile">Профіль викликача.</param>
    /// <param name="document">Документ.</param>
    public static void RequireIssuerOrReviewer(AccessProfile profile, EditAssignmentDocumentRef document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (CanIssue(profile, document.ProjectId, document.CreatedByUserId, ReadOnly(document))
            || CanReview(profile, document.ProjectId, document.CreatedByUserId, ReadOnly(document), document.Id))
        {
            return;
        }

        throw NotManager(document);
    }

    /// <summary>
    /// Вимагає права погоджувати подане за передачею (validate/return) або 403 <c>notEditAssignmentManager</c>.
    /// </summary>
    /// <param name="profile">Профіль викликача.</param>
    /// <param name="document">Документ.</param>
    /// <param name="assignment">
    /// Передача; ⛔ її отримувач — ніколи (виконавець не погоджує власну роботу). <c>null</c> — швидка перевірка до
    /// читання передачі (лише право); з передачею її повторюють під блокуванням.
    /// </param>
    public static void RequireReviewer(AccessProfile profile, EditAssignmentDocumentRef document, EditAssignment? assignment)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(document);

        if (CanReview(profile, document.ProjectId, document.CreatedByUserId, ReadOnly(document), document.Id)
            && !(assignment is not null
                 && profile.IsOwnerScoped(document.ProjectId)
                 && assignment.FindRecipient(profile.UserId) is not null
                 && !profile.Bypasses(AdminBypassKind.OwnWork, document.ProjectId)))
        {
            return;
        }

        throw NotManager(document);
    }

    /// <summary>The owner in whose place the person accepts or returns the work of an executor, for the journal; <c>null</c> - in their own name.</summary>
    /// <param name="profile">Rights of the person, who may review.</param>
    /// <param name="document">Document.</param>
    public static int? OwnerInWhosePlace(AccessProfile profile, EditAssignmentDocumentRef document)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(document);

        return profile.StandInFor(document.ProjectId, document.CreatedByUserId, document.Id) is { } right
               && !CanReview(profile.WithoutStandIns(), document.ProjectId, document.CreatedByUserId, ReadOnly(document), document.Id)
            ? right.OwnerUserId
            : null;
    }

    /// <summary>Вимагає права керування (видачі передач) або 403 <c>notEditAssignmentManager</c>.</summary>
    public static void RequireManager(AccessProfile profile, EditAssignmentDocumentRef document)
    {
        if (CanManage(profile, document))
        {
            return;
        }

        throw NotManager(document);
    }

    private static AccessDeniedException NotManager(EditAssignmentDocumentRef document)
    {
        return new AccessDeniedException(
            ErrorCodes.AccessDenied, "Month handovers can be managed by the document author or the project manager.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.notEditAssignmentManager",
                ["documentId"] = document.Id.ToString(CultureInfo.InvariantCulture),
            });
    }

    /// <summary>422; <paramref name="messageKey"/> — повний ключ каталогу (сторож звіряє його із сідом).</summary>
    public static BusinessRuleException Invalid(string messageKey, string message, IReadOnlyDictionary<string, object?>? extra = null)
    {
        var details = new Dictionary<string, object?> { ["messageKey"] = messageKey };
        if (extra is not null)
        {
            foreach (var pair in extra)
            {
                details[pair.Key] = pair.Value;
            }
        }

        return new BusinessRuleException(ErrorCodes.RequestInvalid, message, details);
    }

    /// <summary>409 «застаріла версія».</summary>
    public static ConcurrencyConflictException Stale(string actualVersion)
        => new(
            ErrorCodes.DocumentSubmitted, "Передачу змінили після того, як її відкрили.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0409.editAssignmentStale",
                ["version"] = actualVersion,
            });

    /// <summary>409 «перехід у цьому стані неможливий».</summary>
    public static ConcurrencyConflictException WrongState(string state)
        => new(
            ErrorCodes.DocumentSubmitted, "У поточному стані передачі ця дія неможлива.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0409.editAssignmentState",
                ["state"] = state,
            });

    /// <summary>
    /// Нормалізований термін дії або 422 <c>editAssignmentExpiresAtInvalid</c> (не в майбутньому / далі за
    /// стелю <see cref="EditAssignment.MaxLifetimeDays"/> діб).
    /// </summary>
    public static DateTime RequireValidExpiry(DateTime raw, DateTime utcNow)
        => EditAssignment.TryNormalizeExpiry(raw, utcNow, out var expiry)
            ? expiry
            : throw Invalid(
                "err.ECR-REQ-0422.editAssignmentExpiresAtInvalid",
                "Термін дії передачі має бути в майбутньому й не пізніше ніж через 366 діб.",
                new Dictionary<string, object?>
                {
                    ["maxDays"] = EditAssignment.MaxLifetimeDays.ToString(CultureInfo.InvariantCulture),
                });

    /// <summary>Те саме для <c>null</c> (безстроково): повертає <c>null</c>.</summary>
    public static DateTime? RequireValidExpiryOrNull(DateTime? raw, DateTime utcNow)
        => raw is { } value ? RequireValidExpiry(value, utcNow) : null;

    /// <summary>Вимагає <c>baseVersion</c> і звіряє її з поточною.</summary>
    public static void RequireVersion(string? baseVersion, EditAssignment assignment)
    {
        if (string.IsNullOrWhiteSpace(baseVersion))
        {
            throw Invalid("err.ECR-REQ-0422.editAssignmentBaseVersion", "The request must carry baseVersion - the handover version the owner saw.");
        }

        var actual = EditAssignmentVersion.Of(assignment);
        if (!string.Equals(actual, baseVersion.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            throw Stale(actual);
        }
    }

    /// <summary>Зріз із DTO або 422 <c>editAssignmentSliceInvalid</c>.</summary>
    public static EditAssignmentSlice ToSlice(EditAssignmentSliceDto? dto)
    {
        if (dto is null)
        {
            throw Invalid("err.ECR-REQ-0422.editAssignmentSliceInvalid", "The handover slice is not specified.");
        }

        try
        {
            return EditAssignmentSlice.Create(dto.SheetCode, dto.TableCode, dto.MonthNumber, dto.PeriodKey);
        }
        catch (Exception ex) when (ex is ArgumentException)
        {
            throw Invalid("err.ECR-REQ-0422.editAssignmentSliceInvalid", "The handover slice is invalid.");
        }
    }

    /// <summary>Зріз як DTO.</summary>
    public static EditAssignmentSliceDto ToDto(EditAssignmentSlice slice)
    {
        ArgumentNullException.ThrowIfNull(slice);
        return new EditAssignmentSliceDto(slice.SheetCode, slice.TableCode, slice.MonthNumber, slice.PeriodKey);
    }

    /// <summary>Чи зріз зачіпає аркуш із цим кодом (для фільтра схованих від викликача аркушів).</summary>
    public static bool Matches(EditAssignment a, string sheetCode)
        => a.SheetCode is null || string.Equals(a.SheetCode, sheetCode, StringComparison.Ordinal);

    /// <summary>
    /// «У межах власних прав» (§3.3 DESIGN): для кожної колонки зрізу, яку можна передавати (не
    /// обчислювана, не readonly, місячна колонка потрібного місяця), рівень викликача без станів
    /// має бути ≥ <c>Write</c>.
    /// </summary>
    /// <param name="profile">Профіль передавача.</param>
    /// <param name="projectId">Проєкт документа.</param>
    /// <param name="snapshot">Знімок шаблону документа.</param>
    /// <param name="slice">Зріз.</param>
    /// <returns>Коди аркушів, які передавач бачить і яких не може писати, і ознака схованих аркушів зрізу.</returns>
    /// <exception cref="BusinessRuleException">Зрізу не існує чи його аркуш схований (<c>unknownSlice</c>).</exception>
    /// <param name="documentOwnerUserId">✎ P-1129-ACCESS: власник документа (як у <see cref="OwnLevelOver"/>).</param>
    public static OwnRightsCheck SheetsBeyondOwnRights(
        AccessProfile profile, int projectId, TemplateVersionSnapshot snapshot, EditAssignmentSlice slice,
        int? documentOwnerUserId)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(slice);

        var scope = DocumentReadScope.For(profile, projectId, snapshot, documentOwnerUserId, documentId: null); // own rights only, like the levels below
        var period = slice.PeriodKey is { } key ? new PeriodKey(key) : (PeriodKey?)null;

        var beyond = new SortedSet<string>(StringComparer.Ordinal);
        var matchedAnyColumn = false;
        var matchedVisibleSheet = false;
        var hiddenBeyond = false;

        foreach (var sheet in snapshot.Sheets)
        {
            if (sheet.IsDeleted
                || (slice.SheetCode is not null && !string.Equals(sheet.Code, slice.SheetCode, StringComparison.Ordinal)))
            {
                continue;
            }

            // ✎ integ-b47-srv: у періоді передачі (надання періоду бачить лише зріз із періодом, як у CanReadSheetIn).
            var sheetVisible = CanReadSheetIn(scope, sheet.Code, slice.PeriodKey);
            if (sheetVisible)
            {
                matchedVisibleSheet = true;
            }

            foreach (var table in sheet.Tables)
            {
                if (table.IsDeleted
                    || (slice.TableCode is not null && !string.Equals(table.Code, slice.TableCode, StringComparison.Ordinal)))
                {
                    continue;
                }

                foreach (var column in table.Columns)
                {
                    if (column.IsComputed || column.IsReadOnly)
                    {
                        continue;
                    }

                    if (slice.MonthNumber is { } month && !(column.IsMonthColumn && column.MonthNumber == month))
                    {
                        continue;
                    }

                    // Прихований аркуш не називається й не рахується збігом для користувача (R9), але
                    // й не передається: власних прав на нього немає.
                    if (!sheetVisible)
                    {
                        hiddenBeyond = true;
                        continue;
                    }

                    matchedAnyColumn = true;

                    var context = new CellAccessContext(
                        projectId, sheet.Id, table.Id, column.Id,
                        ProjectStatus.Active, IsArchiving: false, PeriodState.Open,
                        DocumentStatus.Draft, ColumnIsComputed: false, ColumnIsReadOnly: false, RowIsReadOnly: false)
                    {
                        SheetCode = sheet.Code,
                        Period = period,
                        DocumentOwnerUserId = documentOwnerUserId,
                        DocumentId = null,
                        OwnRightsOnly = true,
                    };

                    if (EditRules.Effective(profile, context) < GrantLevel.Write)
                    {
                        beyond.Add(sheet.Code);
                    }
                }
            }
        }

        if (!matchedVisibleSheet || !matchedAnyColumn)
        {
            throw Invalid("err.ECR-REQ-0422.editAssignmentUnknownSlice", "The document has no slice with these parameters.");
        }

        return new OwnRightsCheck([.. beyond], hiddenBeyond);
    }
}

/// <summary>Результат перевірки «у межах власних прав».</summary>
/// <param name="VisibleSheetCodes">Видимі передавачу аркуші, які він не може писати.</param>
/// <param name="HiddenSheetsInSlice">У зріз потрапляє аркуш, схований від передавача (його коди не називаються).</param>
internal sealed record OwnRightsCheck(IReadOnlyList<string> VisibleSheetCodes, bool HiddenSheetsInSlice)
{
    /// <summary>Передача виходить за власні права передавача.</summary>
    public bool Exceeds => VisibleSheetCodes.Count > 0 || HiddenSheetsInSlice;
}