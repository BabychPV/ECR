// src/Ecr.Application/Documents/DocumentVisibility.cs
using System.Globalization;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Errors;

namespace Ecr.Application.Documents;

/// <summary>
/// Документ, якого користувач не бачить, для нього НЕ ІСНУЄ: відповідь та
/// сама, що й на неіснуючий, — <c>404 ECR-DOC-0404</c> (B-08, UX-прохід,
/// четвертий раунд).
/// </summary>
/// <remarks>
/// ⛔ Що відтворили аналітики: оператор без гранта отримував на
/// <c>GET /documents/9</c> — <c>404</c> (<c>GetDocumentHandler</c>), а на
/// <c>…/9/tables</c>, <c>…/header</c>, <c>…/validation</c> — <c>403</c>
/// «no access to document 9: NoGrant», тоді як неіснуючий документ давав
/// <c>404</c>. Різниця між двома відповідями сама є відомістю: за нею
/// перебором ідентифікаторів видно, які документи існують у чужих проєктах.
///
/// ⚠ Відповідь бере ТОЙ САМИЙ ключ, що й відсутній документ
/// (<c>AccessDecisionService.ProjectIdAsync</c>, <c>CreateRowHandler</c>,
/// <c>PatchCellsHandler</c>), — тобто тіло теж не відрізняється.
///
/// ⚠ Лише ВИДИМІСТЬ. Документ, який користувач бачить, але не може змінити
/// (грант <c>Read</c> без <c>Write</c>), і далі отримує <c>403</c> із причиною:
/// там приховувати нічого, а причина потрібна людині.
/// </remarks>
public static class DocumentVisibility
{
    /// <summary>Вимагає, щоб документ був видимий користувачеві.</summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — документа немає або він невидимий.</exception>
    public static async Task RequireVisibleAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);

        var read = await access.CanReadDocumentAsync(profile, documentId, ct).ConfigureAwait(false);
        if (!read.IsAllowed)
        {
            throw NotFound(documentId);
        }
    }

    /// <summary>
    /// ✎ b30 (role-scope-lows AC-2): вимагає, щоб документ був видимий у ПЕРІОДІ даних запиту, і проєктне право. Роль
    /// заступника чи супервізора, звужена місяцями, поза своїми місяцями документа не бачить — 404, як картка
    /// (<c>GET /documents/{id}?periodKey=</c>), а не 200 з даними чужого місяця.
    /// </summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період даних запиту.</param>
    /// <param name="permission">Проєктне право дії.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — документа немає або він невидимий у періоді.</exception>
    /// <remarks>
    /// ⚠ Профіль без звуженої ролі заступника чи супервізора (повні ролі, власник, надання) — рівно те саме, що без періоду:
    /// ні нового звернення, ні іншої відповіді.
    /// </remarks>
    public static Task RequireVisibleInPeriodAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int periodKey, string permission,
        CancellationToken ct)
        => VisibleInPeriodAsync(access, profile, documentId, periodKey, permission, ct);

    /// <summary>✎ b30: те саме без проєктного права — лише видимість документа в періоді.</summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період даних запиту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — документа немає або він невидимий у періоді.</exception>
    public static Task RequireVisibleInPeriodAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int periodKey, CancellationToken ct)
        => VisibleInPeriodAsync(access, profile, documentId, periodKey, permission: null, ct);

    /// <summary>
    /// Whether the person opens the card of the document in this period (<c>GET /documents/{id}?periodKey=</c>), without reading the card:
    /// for what is asked beside it. The card costs a dozen commands; this costs one, and one more when the right comes from a role that is valid
    /// only in some projects.
    /// </summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="currentUser">Who asks.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the data asked for.</param>
    /// <param name="permission">The right to view the document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The profile of the person, whose right in the project of the document is checked.</returns>
    /// <exception cref="AccessDeniedException">Not signed in, or the right is in no project at all.</exception>
    /// <exception cref="NotFoundException">
    /// <c>ECR-DOC-0404</c> — no such document, an invisible one, or one in a project without the right: the same answer as that of the card
    /// (<see cref="GetDocumentHandler"/>), so that nobody learns from the difference which documents exist.
    /// </exception>
    public static async Task<AccessProfile> RequireCardAsync(
        IAccessDecisionService access, ICurrentUser currentUser, long documentId, int periodKey, string permission, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, permission, ct).ConfigureAwait(false);
        await VisibleInPeriodAsync(access, profile, documentId, periodKey, permission: null, ct).ConfigureAwait(false);
        try
        {
            await RequirePermissionAsync(access, profile, documentId, permission, ct).ConfigureAwait(false);
        }
        catch (AccessDeniedException)
        {
            throw NotFound(documentId);
        }

        return profile;
    }

    /// <summary>
    /// ✎ b30 (огляд R3 HIGH-1/MED): з періодів ВЖЕ ВИДИМОГО документа — ті, у яких читач його бачить (те саме правило, що й
    /// <see cref="RequireVisibleInPeriodAsync(IAccessDecisionService, AccessProfile, long, int, CancellationToken)"/>): відповідь,
    /// що зводить кілька місяців (рік, задачі, провали), не несе місяців поза областю звуженої ролі.
    /// </summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documents">Where the sheets of the document are read; <c>null</c> - factories of tests.</param>
    /// <param name="documentId">Документ, видимість якого вже перевірено.</param>
    /// <param name="periodKeys">Періоди.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="read">Limits of the reader in the document and its sheets when the caller has read them already.</param>
    /// <returns>Видимі періоди в порядку вхідних.</returns>
    /// <remarks>⚠ Профіль без звуженої ролі заступника чи супервізора — вхідні періоди без жодного звернення.</remarks>
    public static async Task<IReadOnlyList<int>> VisiblePeriodsAsync(
        IAccessDecisionService access, AccessProfile profile, IDocumentStore? documents, long documentId, IReadOnlyList<int> periodKeys,
        CancellationToken ct, (DocumentReadScope? Scope, IReadOnlyCollection<int>? Sheets) read = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(periodKeys);

        if (periodKeys.Count == 0 || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return periodKeys;
        }

        // The rule of every answer that names months: the month is told when its grid shows the reader something.
        var scope = read.Scope ?? await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var sheets = read.Sheets is { Count: > 0 } ? read.Sheets : await NamedMonths.SheetsAsync(documents, documentId, ct).ConfigureAwait(false);
        periodKeys = [.. periodKeys.Where(p => NamedMonths.MonthOfSheets(scope, p, sheets))];
        if (!profile.ProjectsSeenWithinScope().Any())
        {
            return periodKeys;
        }

        var visible = new List<int>(periodKeys.Count);
        foreach (var periodKey in periodKeys)
        {
            if ((await access.CanReadDocumentAsync(profile, documentId, periodKey, ct).ConfigureAwait(false)).IsAllowed)
            {
                visible.Add(periodKey);
            }
        }

        return visible;
    }

    private static async Task VisibleInPeriodAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int periodKey, string? permission,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (!profile.ProjectsSeenWithinScope().Any())
        {
            await RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);
        }
        else if (!(await access.CanReadDocumentAsync(profile, documentId, periodKey, ct).ConfigureAwait(false)).IsAllowed)
        {
            throw NotFound(documentId);
        }

        if (permission is not null)
        {
            await RequirePermissionAsync(access, profile, documentId, permission, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Вимагає видимості документа І проєктного права в його проєкті
    /// (ФВ-6.14).
    /// </summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="permission">Проєктне право дії.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — документа немає або він невидимий.</exception>
    /// <exception cref="AccessDeniedException"><c>ECR-AUTH-0403</c> — права в проєкті документа немає.</exception>
    /// <remarks>
    /// ⚠ Видимий документ без права — <c>403</c>, як і було для права з
    /// ролі без області: приховувати тут нічого, документ людина бачить.
    /// Проєкт питається лише тоді, коли права немає глобально, — власник
    /// ролі без області не платить зайвим запитом.
    /// </remarks>
    public static async Task RequireVisibleAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, string permission, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        await RequireVisibleAsync(access, profile, documentId, ct).ConfigureAwait(false);
        await RequirePermissionAsync(access, profile, documentId, permission, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Проєктне право в проєкті ВЖЕ ВИДИМОГО документа (друга половина
    /// <see cref="RequireVisibleAsync(IAccessDecisionService, AccessProfile, long, string, CancellationToken)"/>) — для
    /// обробників, що видимість перевірили самі (PT-8: створення й видалення рядка).
    /// </summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ, видимість якого вже перевірено.</param>
    /// <param name="permission">Проєктне право дії.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="AccessDeniedException"><c>ECR-AUTH-0403</c> — права в проєкті документа немає.</exception>
    public static async Task RequirePermissionAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, string permission, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (PermissionCheck.IsGranted(profile, permission))
        {
            return;
        }

        var projectId = await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false)
                        ?? throw NotFound(documentId);

        await RequireInDocumentAsync(access, profile, documentId, projectId, permission, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Вимагає проєктне право в проєкті документа АБО (D-443) надання учасника саме в цьому документі для прав,
    /// які надання дає (<see cref="DocumentParticipation.ImpliedPermissions"/>, <c>Document.View</c>).
    /// </summary>
    /// <param name="access">Служба рішень доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="projectId">Його проєкт.</param>
    /// <param name="permission">Проєктне право дії.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="AccessDeniedException"><c>ECR-AUTH-0403</c> — ні права, ні надання.</exception>
    /// <remarks>
    /// ⛔ Надання НЕ дає інших прав (експорт, імпорт, видалення, ключ, повернення в роботу): для них — лише роль.
    /// Заборона проєкту перемагає (<see cref="AccessProfile.DeniesProject"/>). Запит до бази — лише тоді, коли
    /// права за ролями немає і профіль узагалі є учасником.
    /// </remarks>
    public static async Task RequireInDocumentAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, int projectId, string permission,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (PermissionCheck.IsGrantedIn(profile, permission, projectId))
        {
            return;
        }

        // In place of an owner: the same permissions, in the documents of the entry.
        if (profile.StandIns.Any(s => s.ProjectId == projectId)
            && DocumentParticipation.ImpliedPermissions.Contains(permission)
            && await access.StandsInAsync(profile, documentId, ct).ConfigureAwait(false))
        {
            return;
        }

        if (profile.HasDocumentParticipations
            && DocumentParticipation.ImpliedPermissions.Contains(permission)
            && !profile.DeniesProject(projectId)
            && await access.ParticipatesAsync(profile, documentId, ct).ConfigureAwait(false))
        {
            return;
        }

        PermissionCheck.RequireIn(profile, permission, projectId);
    }

    /// <summary>
    /// Аркуш, якого читач не бачить, для нього НЕ ІСНУЄ: ТА САМА відповідь, що й на аркуш поза складом
    /// документа (<c>404 sheetNotInDocument</c>), — до будь-якої перевірки стану чи гранта. Інакше
    /// відмова «аркуш у стані Submitted» чи «рівень Read» розповідала б про аркуш, якого немає
    /// в читача (оракул стану).
    /// </summary>
    /// <param name="documents">Склад документа.</param>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш, над яким діють.</param>
    /// <param name="period">Період дії (межі ролі, звуженої періодами).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — аркуша немає в складі або він схований від читача.</exception>
    /// <remarks>
    /// ⚠ Читач без обмежень нижче проєкту не платить нічого: поведінка й кількість запитів — як були
    /// (<see cref="DocumentSheetVisibility.HasRestrictions"/>).
    /// </remarks>
    public static async Task RequireSheetVisibleAsync(
        IDocumentStore documents, IAccessDecisionService access, AccessProfile profile, long documentId,
        int sheetDefId, Ecr.Domain.ValueObjects.PeriodKey period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        var canReadSheet = await SheetReadFilterAsync(access, profile, documentId, period, ct).ConfigureAwait(false);
        if (canReadSheet is null)
        {
            return;
        }

        if (!await documents.HasSheetAsync(documentId, sheetDefId, ct).ConfigureAwait(false) || !canReadSheet(sheetDefId))
        {
            throw SheetNotInDocument(documentId, sheetDefId);
        }
    }

    /// <summary>
    /// ✎ perf-doc93: правило «аркуш видно» з <see cref="RequireSheetVisibleAsync"/> без конкретного аркуша — для пакета
    /// аркушів одного документа й періоду (межі читання рахуються раз, а не на аркуш: Land, 20 аркушів — ~0,8 с).
    /// </summary>
    /// <returns><c>null</c> — читач бачить усі аркуші документа; інакше — чи видно аркуш (склад документа перевіряє викликач).</returns>
    public static async Task<Func<int, bool>?> SheetReadFilterAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, Ecr.Domain.ValueObjects.PeriodKey period,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (!DocumentSheetVisibility.HasRestrictions(profile))
        {
            return null;
        }

        // ✎ b25: режим власника деінде не звужує документ, який читач бачить цілком: поведінка — як без обмежень.
        if (!DocumentSheetVisibility.HasRestrictionsWhereGrantsApply(profile)
            && !await DocumentSheetVisibility
                .IsRestrictedInAsync(access, profile, documentId, period.Value, ct).ConfigureAwait(false))
        {
            return null;
        }

        return (await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false)).InPeriod(period).CanReadSheet;
    }

    /// <summary>
    /// Which of the people, who all see the document, see its sheet: the rule of <see cref="RequireSheetVisibleAsync"/> with one question for
    /// all of them. Nobody is asked about who has no restrictions.
    /// </summary>
    /// <param name="documents">Store of documents.</param>
    /// <param name="access">Access decisions.</param>
    /// <param name="profiles">People who see the document.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="period">Period of the sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The ones of <paramref name="profiles"/> who see the sheet, in the same order.</returns>
    public static async Task<IReadOnlyList<AccessProfile>> WhoSeesSheetAsync(
        IDocumentStore documents, IAccessDecisionService access, IReadOnlyList<AccessProfile> profiles, long documentId,
        int sheetDefId, Ecr.Domain.ValueObjects.PeriodKey period, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(documents);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profiles);

        var asked = profiles.Where(DocumentSheetVisibility.HasRestrictions).ToList();
        if (asked.Count == 0)
        {
            return profiles;
        }

        var hidden = new HashSet<AccessProfile>(ReferenceEqualityComparer.Instance);
        var inDocument = await documents.HasSheetAsync(documentId, sheetDefId, ct).ConfigureAwait(false);
        var scopes = await access.ReadScopeOfManyAsync(asked, documentId, ct).ConfigureAwait(false);
        for (var i = 0; i < asked.Count; i++)
        {
            var scope = scopes[i].InPeriod(period);
            if ((DocumentSheetVisibility.HasRestrictionsWhereGrantsApply(asked[i]) || DocumentSheetVisibility.Restricts(asked[i], scope))
                && (!inDocument || !scope.CanReadSheet(sheetDefId)))
            {
                hidden.Add(asked[i]);
            }
        }

        return [.. profiles.Where(p => !hidden.Contains(p))];
    }

    /// <summary>
    /// ЄДИНА відповідь «документа немає» для мутацій рядків (D3-A, S-4): ВІДСУТНІЙ екземпляр, екземпляр ЧУЖОГО
    /// документа, недоступний документ і схована таблиця — один і той самий текст і деталі, байт у байт.
    /// </summary>
    /// <remarks>
    /// ⛔ Різні тіла (`tableInstance` / `tableInstanceNotInDocument` / `document`) давали оракул існування чужих
    /// `TableInstanceId`. ⚠ Лише для обробників мутацій рядків; читання зрізу лишає свої ключі.
    /// </remarks>
    public static NotFoundException DocumentNotFound(long documentId)
        => new(
            "ECR-DOC-0404",
            $"Document {documentId} not found.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>
    /// Розв'язує екземпляр таблиці з тіла запиту запису, нічого не розкриваючи про документ з маршруту (EA6-D1):
    /// відсутній екземпляр, екземпляр ЧУЖОГО документа й невидимий (чи неіснуючий) документ — одна відповідь
    /// <see cref="DocumentNotFound"/>, байт у байт, незалежно від порядку перевірок.
    /// </summary>
    /// <param name="rows">Сховище рядків.</param>
    /// <param name="documentId">Документ з маршруту.</param>
    /// <param name="tableInstanceId">Екземпляр з тіла запиту.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Екземпляр, що належить документові з маршруту (видимість документа перевіряє викликач).</returns>
    /// <exception cref="NotFoundException"><c>err.ECR-DOC-0404.document</c> — екземпляр відсутній чи чужий, або документ невидимий.</exception>
    /// <remarks>
    /// ⛔ Було: чужий екземпляр давав <c>tableInstanceNotInDocument</c> ДО перевірки видимості, а власний екземпляр
    /// схованого документа — <c>document</c>: за різницею видно, які документи існують у чужих проєктах. Видимість
    /// питається лише на відмові — щасливий шлях не платить зайвим запитом.
    /// </remarks>
    public static async Task<TableInstanceRef> ResolveInDocumentAsync(
        IRowStore rows, long documentId, long tableInstanceId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);

        TableInstanceRef? instance = null;
        try
        {
            instance = await rows.ResolveTableInstanceAsync(tableInstanceId, ct).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            // Нижче: відповідь та сама, що й для чужого екземпляра.
        }

        if (instance is not null && instance.DocumentId == documentId)
        {
            return instance;
        }

        throw DocumentNotFound(documentId);
    }

    /// <summary>
    /// Таблиця, якої читач не бачить (Deny на таблицю чи її аркуш), для нього НЕ ІСНУЄ: ТА САМА відповідь,
    /// що й на читання зрізу (<c>404 ECR-DOC-0404 document</c>, P2-B: колишній <c>tableInstance</c> відрізнявся від неіснуючого), — до будь-якої відмови про режим
    /// рядків, версії чи ключі. Інакше 409 «Table "X" has RowMode = Fixed…» називав би схований ресурс (D-6).
    /// </summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль користувача.</param>
    /// <param name="documentId">Документ екземпляра.</param>
    /// <param name="tableInstanceId">Екземпляр таблиці.</param>
    /// <param name="tableDefId">Таблиця в структурі версії.</param>
    /// <param name="periodKey">Період екземпляра.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — таблиця схована від читача.</exception>
    /// <remarks>
    /// ⚠ Читач без обмежень нижче проєкту не платить нічого (<see cref="DocumentSheetVisibility.HasRestrictions"/>).
    /// </remarks>
    public static async Task RequireTableVisibleAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, long tableInstanceId,
        int tableDefId, int periodKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(profile);

        if (!DocumentSheetVisibility.HasRestrictions(profile))
        {
            return;
        }

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var key = new Ecr.Domain.ValueObjects.PeriodKey(periodKey);

        if (!(key.IsValid ? scope.InPeriod(key) : scope).CanReadTable(tableDefId))
        {
            // P2-B: ТА САМА відповідь, що й для відсутнього/чужого екземпляра (`DocumentNotFound`), - без оракула схованих таблиць.
            throw DocumentNotFound(documentId);
        }
    }

    /// <summary>
    /// ✎ b25: те саме для ВЖЕ РОЗВ'ЯЗАНОГО екземпляра: його проєкт і власник документа відомі з того ж читання, тож
    /// профіль, чиї рольові гранти в документі діють і нижче проєкту не звужені, не платить запитом меж (PATCH).
    /// </summary>
    /// <param name="access">Служба доступу.</param>
    /// <param name="profile">Профіль користувача (видимість документа викликач уже перевірив).</param>
    /// <param name="instance">Екземпляр таблиці.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — таблиця схована від читача.</exception>
    public static Task RequireTableVisibleAsync(
        IAccessDecisionService access, AccessProfile profile, TableInstanceRef instance, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(instance);

        return instance.ProjectId is { } projectId
               && !DocumentSheetVisibility.HasRestrictionsIn(profile, projectId, instance.DocumentOwnerUserId)
            ? Task.CompletedTask
            : RequireTableVisibleAsync(
                access, profile, instance.DocumentId, instance.TableInstanceId, instance.TableDefId, instance.PeriodKey, ct);
    }

    /// <summary>Відповідь «аркуша немає в складі документа» — однакова для відсутнього й схованого.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш.</param>
    public static NotFoundException SheetNotInDocument(long documentId, int sheetDefId)
        => new(
            "ECR-DOC-0404",
            $"Аркуша {sheetDefId} немає в складі документа {documentId}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0404.sheetNotInDocument",
                ["sheetDefId"] = sheetDefId.ToString(CultureInfo.InvariantCulture),
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });

    /// <summary>Відповідь «документа немає» — однакова для відсутнього й невидимого.</summary>
    /// <param name="documentId">Документ.</param>
    public static NotFoundException NotFound(long documentId)
        => new(
            ErrorCodes.DocumentNotFound,
            $"Document {documentId} not found.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });
}
