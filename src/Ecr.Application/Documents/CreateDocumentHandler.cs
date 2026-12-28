// src/Ecr.Application/Documents/CreateDocumentHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Створює документ і його склад аркушів (ФВ-3.1, ФВ-3.2).</summary>
/// <remarks>
/// Документ **наскрізний по періодах**: період живе на рядках і комірках, а не
/// тут. Унікальність — `(ProjectId, BusinessKey)`.
/// </remarks>
public sealed class CreateDocumentHandler(
    IMetadataCache metadata,
    IDocumentStore documents,
    ITemplateVersionStore templates,
    IUnitOfWork uow,
    Security.IAccessDecisionService access,
    ICurrentUser currentUser,
    IClock clock,

    // ✎ B74 P3 (D-576): шаблони проєкту. `null` (прямий конструктор у тестах) — лише основний шаблон, як доти.
    IProjectTemplateStore? projectTemplates = null)
{
    /// <summary>Право на створення документа (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.Create";

    /// <summary>Створює документ із заданим складом аркушів.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateVersionId">
    /// Версія шаблону з запиту; <c>null</c> — не задано (береться версія
    /// проєкту). ⛔ `V-11`: версію документа визначає ПРОЄКТ; задана інша —
    /// відмова <c>ECR-DOC-0422</c> (<c>err.ECR-DOC-0422.versionNotProject</c>).
    /// </param>
    /// <param name="sheetDefIds">Аркуші, які входять у документ.</param>
    /// <param name="name">
    /// Людське ім'я документа мовами каталогу; <c>null</c> — не задано.
    /// Опційне: <see cref="Domain.Entities.Documents.Document.BusinessKey"/>
    /// лишається унікальним технічним ключем незалежно від нього (директива
    /// "людське ім'я документа").
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор документа.</returns>
    public Task<long> HandleAsync(
        int projectId, int? templateVersionId, IReadOnlyList<int> sheetDefIds,
        IReadOnlyDictionary<string, string>? name, CancellationToken ct)
        => HandleAsync(projectId, templateId: null, templateVersionId, sheetDefIds, name, ct);

    /// <summary>Створює документ обраного шаблону проєкту (B74 P3, D-576).</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="templateId">
    /// Шаблон проєкту; <c>null</c> — основний шаблон (як доти). Шаблон поза проєктом —
    /// <c>422 ECR-DOC-0422 templateNotInProject</c>. Версія документа — чинна версія ЦЬОГО шаблону в проєкті.
    /// </param>
    /// <param name="templateVersionId">Якщо задано — мусить збігатися з чинною версією шаблону (<c>versionNotProject</c>).</param>
    /// <param name="sheetDefIds">Аркуші, які входять у документ.</param>
    /// <param name="name">Людське ім'я документа; <c>null</c> — не задано.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор документа.</returns>
    public async Task<long> HandleAsync(
        int projectId, int? templateId, int? templateVersionId, IReadOnlyList<int> sheetDefIds,
        IReadOnlyDictionary<string, string>? name, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sheetDefIds);

        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ І ГРАНТ на проєкт (Q-176, аудит фази 2). `Document.Create` каже
        // «ця людина взагалі заводить документи», а не «у ЦЬОМУ проєкті» —
        // `projectId` приходить із тіла запиту й досі ніде не звірявся з
        // грантами користувача. Без цієї перевірки хтось із правом
        // `Document.Create` (виданим під власний проєкт) міг завести
        // документ-привид у чужому.
        if (profile.LevelFor(ResourceKind.Project, projectId) < GrantLevel.Write)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No write grant on project {projectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectWriteGrant",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⛔ ФВ-6.14: і право — у ЦЬОМУ проєкті, не «хоч десь».
        Security.PermissionCheck.RequireIn(profile, Permission, projectId);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot create documents.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var versionId = await ProjectVersionAsync(projectId, templateId, templateVersionId, ct).ConfigureAwait(false);

        // ⛔ F-11 (UX-прохід, четвертий раунд): в АРХІВОВАНОМУ проєкті документ
        // не заводиться. Доти `POST /documents` відповідав тут `201`: документ
        // з'являвся в проєкті, чиї періоди всі закриті (`D-123`), тобто
        // заповнити його було неможливо, а подати — тим паче. Код — той самий
        // `ECR-PRD-0409`, що й решта відмов архівованого проєкту
        // (`projectArchived`, `openPeriods`).
        await RequireNotArchivedAsync(projectId, ct).ConfigureAwait(false);

        // ⛔ Архівований шаблон НЕ пропонується для нових документів (директива
        // №15, `BE-26`). Правило стоїть саме тут, а не лише у фільтрі переліку:
        // `templateVersionId` приходить із тіла запиту, і «не показувати в
        // списку» означало б, що шаблон повністю придатний для кожного, хто
        // знає число.
        //
        // ⚠ Наявні документи цього шаблону працюють далі — перевірка стоїть на
        // СТВОРЕННІ й ніде більше. Документ назавжди лишається на своїй версії
        // (рішення людини на `Q15-05`), тож заборона правок обірвала б звітний
        // період посеред роботи.
        var template = await templates.FindTemplateOfVersionAsync(versionId, ct).ConfigureAwait(false)
                       ?? throw new NotFoundException(
                           "ECR-TMPL-0404", $"Template version {versionId} does not exist.",
                           new Dictionary<string, object?>
                           {
                               ["messageKey"] = "err.ECR-TMPL-0404.templateVersion",
                               ["versionId"] = versionId.ToString(
                                   System.Globalization.CultureInfo.InvariantCulture),
                           });

        template.EnsureOfferedForNewDocuments();

        var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
        var known = snapshot.Sheets.Select(s => s.Id).ToHashSet();

        var unknown = sheetDefIds.Where(id => !known.Contains(id)).ToList();
        if (unknown.Count > 0)
        {
            throw new BusinessRuleException(
                "ECR-DOC-0422",
                "Склад документа містить аркуші, яких немає у версії шаблону.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0422.unknownSheets",
                    ["sheetDefIds"] = unknown,

                    // The number only: a sheet that is not in this version has no name the person may be told.
                    ["count"] = unknown.Count.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⚠ Склад перевіряється за SheetGroupRule: RequiresAll / RequiresOne /
        // Optional (ФВ-3.2). Порушення — ECR-DOC-0422, і саме тут, а не при
        // поданні: документ із неповним складом виглядав би готовим, а не
        // виявився б непридатним у момент здачі.
        var violations = await documents
            .ValidateCompositionAsync(versionId, sheetDefIds, ct).ConfigureAwait(false);

        if (violations.Count > 0)
        {
            throw new BusinessRuleException(
                "ECR-DOC-0422",
                "Склад документа порушує правила груп аркушів.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0422.sheetGroupRules",
                    ["violations"] = violations,
                });
        }

        var now = clock.UtcNow;

        for (var attempt = 0; ; attempt++)
        {
            Document? document = null;

            try
            {
                // ⛔ L6-02 / N1-04. Склад документа (аркуші, а з ними й таблиці) задає ВЕРСІЯ ШАБЛОНУ
                // ПРОЄКТУ, прочитана вище без блокування. Перенос проєкту на іншу версію, що
                // зафіксувався між тим читанням і комітом, лишав документ зі складом старої версії під
                // проєктом нової: аркуші, яких нова версія не знає, і `ECR-TMPL-0404` на кожному читанні.
                // Тому запис іде в транзакції під блоком рядка проєкту — тим самим, що бере перенос
                // (`UPDLOCK, HOLDLOCK` на `doc.Project`, ДО замків структури документів): перенос, що
                // комітиться першим, показує тут нову версію, і створення відмовляє; створення, що
                // комітиться першим, потрапляє в перелік документів, який перенос читає вже під блоком.
                //
                // ⚠ Один блок — одна спроба. Повтор за ключем (DAT-09, нижче) — окрема транзакція:
                // невдала вставка в користувацькій транзакції могла б лишити частину пакета.
                await uow.ExecuteInTransactionAsync(
                    async innerCt =>
                    {
                        var locked = await documents
                            .LockProjectTemplateVersionAsync(projectId, innerCt).ConfigureAwait(false);

                        // F328: the project may have been archived while the creation waited for this lock.
                        await RequireNotArchivedAsync(projectId, innerCt).ConfigureAwait(false);

                        // ✎ B74 P3 (D-576): обраний шаблон — під тим самим блоком перечитується ЙОГО пара: від'єднання
                        // (той самий блок) або перенос версії цього шаблону, що встигли раніше, дають відмову, а не
                        // документ на версії, якої в проєкті вже немає.
                        if (templateId is { } chosen && locked is not null)
                        {
                            var pair = await projectTemplates!.FindAsync(projectId, chosen, innerCt).ConfigureAwait(false)
                                       ?? throw TemplateNotInProject(projectId, chosen);
                            locked = pair.CurrentTemplateVersionId;
                        }

                        DocumentStructure.EnsureProjectVersionUnchanged(locked, versionId, projectId);

                        // BusinessKey складається зі значень колонок IsBusinessKey. До появи
                        // даних значень ще немає, тому ключ будується з проєкту і версії —
                        // унікальність у межах проєкту тримає індекс, а не домовленість.
                        // ⚠ Під блоком проєкту два створення в одному проєкті йдуть по черзі, тож
                        // підібраний ключ більше не «знімок, який бачать обоє»; повтор нижче лишається
                        // для ключів, які ставить людина.
                        // ✎ B74 P3 (D-576, рішення людини 13.11 №2): у проєкті з кількома шаблонами ключ несе код шаблону
                        // (`LAND-P1-0001`, `HSE401-P1-0001`) — ключі різних шаблонів не перетинаються; одношаблонний
                        // (у т. ч. кожен старий) проєкт лишає звичний `P{проєкт}-V{версія}-{номер}`.
                        var multiTemplate = projectTemplates is not null
                            && await projectTemplates.CountAsync(projectId, innerCt).ConfigureAwait(false) > 1;
                        var businessKey = multiTemplate
                            ? await documents.NextTemplateBusinessKeyAsync(projectId, template.Code, innerCt).ConfigureAwait(false)
                            : await documents.NextBusinessKeyAsync(projectId, versionId, innerCt).ConfigureAwait(false);

                        // ✎ B74 P1: шаблон документа пишеться одразу — з РЯДКА версії (cfg.TemplateVersion.TemplateId,
                        // та сама пара, яку тримають FK шкали), під тим самим блоком проєкту. NULL лише в рядках повз
                        // цей шлях — їх доповнює ремонт 99-epilogue.sql.
                        var documentTemplateId = await documents
                            .FindTemplateIdOfVersionAsync(versionId, innerCt).ConfigureAwait(false);

                        // ⛔ B151 (рішення людини 16.11): шаблон «один документ на проєкт» (HSE400, HSE401) —
                        // другий документ у тому самому проєкті не заводиться. Під блоком рядка проєкту вище два
                        // одночасні створення йдуть по черзі, тож друге бачить перше (409, а не дублікат).
                        // ✎ P-1129-ACCESS (3b, AC-7): ліміт — число шаблону (MaxDocumentsPerProject; HSE401 = 3), «один
                        // проєкт = один рік» (R2). Ліміт 1 — рівно колишня відмова B151 (той самий ключ і деталі).
                        if (documentTemplateId is { } tid
                            && await documents.FindTemplateLimitBlockAsync(projectId, tid, innerCt)
                                .ConfigureAwait(false) is { } block)
                        {
                            throw block.Limit == 1
                                ? await SingleDocumentConflictAsync(profile, projectId, tid, block.ExistingDocumentIds[0], innerCt)
                                    .ConfigureAwait(false)
                                : await LimitConflictAsync(profile, projectId, tid, block, innerCt).ConfigureAwait(false);
                        }

                        document = new Document(projectId, businessKey, userId, now, documentTemplateId);

                        // ⚠ Ім'я — опційне, ПОРУЧ із BusinessKey, не замість нього: механізм
                        // технічного ключа тут не змінюється (директива "людське ім'я
                        // документа"). Порожній перелік мов (об'єкт `{}`) трактується так
                        // само, як відсутність імені — надсилати його як щось відмінне від
                        // null означало б давати другий спосіб сказати те саме.
                        if (name is { Count: > 0 })
                        {
                            document.SetName(new LocalizedText(name.ToDictionary(StringComparer.Ordinal)));
                        }

                        // ⛔ Статус документа НЕ ставиться — його не існує (D-93). Робочий стан
                        // з'явиться у wf.ApprovalState при першому Submit, і буде він на
                        // аркуш × період, а не на документ цілком.
                        foreach (var sheetDefId in sheetDefIds.Distinct())
                        {
                            document.IncludeSheet(sheetDefId);
                        }

                        // ⚠ TableInstance створюються ЛІНИВО, при першому записі в період, а
                        // не одразу на всі дванадцять: більшість документів заповнюють не всі
                        // періоди, і дванадцятикратна порожня структура коштувала б місця й
                        // часу на кожному зрізі.
                        await documents.AddAsync(document, innerCt).ConfigureAwait(false);
                        await uow.SaveChangesAsync(innerCt).ConfigureAwait(false);
                    },
                    ct).ConfigureAwait(false);
            }
            catch (ConcurrencyConflictException e)
                when (string.Equals(e.ErrorCode, DuplicateKeyCode, StringComparison.Ordinal)
                      && attempt < MaxKeyRetries)
            {
                // ⛔ `DAT-09`. Ключ підбирається запитом `COUNT` + «чи
                // вільний» — знімком, який два одночасні `POST` бачать
                // однаковим. Переможений гонитви за `UQ_Document` не має
                // причини відмовляти користувачеві: його документ законний,
                // зайнятий лише НОМЕР. Тому — ще спроба з новим ключем
                // (`DocumentStore.AddAsync` відчіплює програшну сутність, і
                // `NextBusinessKeyAsync` із другого виклику розкидує номери,
                // щоб сусідні програвші не зійшлися на тому самому знову).
                //
                // ⚠ Спроб скінченна кількість, і після них `409` таки їде
                // клієнтові. Нескінченний повтор перетворив би зайнятий
                // діапазон номерів на нескінченний цикл під навантаженням —
                // відмова, яку видно, краща за запит, який не завершується.
                continue;
            }

            return document!.Id;
        }
    }

    /// <summary>
    /// ✎ B151: відмова «документ цього шаблону в проєкті вже є» — <c>409 ECR-DOC-4092</c>, суфікс ключа
    /// <c>documentExistsForTemplate</c> (✎ B165: власний код замість <c>ECR-DOC-0409</c> «подано»).
    /// </summary>
    /// <remarks>
    /// ⛔ <c>existingDocumentId</c> їде у відповідь ЛИШЕ тоді, коли наявний документ видно цьому користувачеві:
    /// інакше відмова розкривала б номер документа, якого людина не має права бачити. Сам факт «документ уже
    /// є» не приховується — без нього не пояснити, чому створення не пройшло.
    /// </remarks>
    private async Task<DomainException> SingleDocumentConflictAsync(
        Security.AccessProfile profile, int projectId, int templateId, long existingId, CancellationToken ct)
    {
        var visible = (await access.CanReadDocumentAsync(profile, existingId, ct).ConfigureAwait(false)).IsAllowed;

        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-DOC-4092.documentExistsForTemplate",
            ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };

        if (visible)
        {
            details["existingDocumentId"] = existingId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new DomainException(
            Ecr.Domain.Errors.ErrorCodes.DocumentExistsForTemplate,
            $"У проєкті {projectId} документ шаблону {templateId} уже є: шаблон дозволяє один документ на проєкт.",
            details);
    }

    /// <summary>
    /// ✎ P-1129-ACCESS (3b, AC-7): ліміт документів шаблону на проєкт (&gt; 1) вичерпано — <c>409 ECR-DOC-4092</c>
    /// <c>documentLimitReached</c> з <c>limit</c>, <c>count</c> і <c>existingDocumentIds</c> — ЛИШЕ видимими читачеві
    /// (у режимі власника — свої й надані; чужих номерів відмова не розкриває).
    /// </summary>
    private async Task<DomainException> LimitConflictAsync(
        Security.AccessProfile profile, int projectId, int templateId, TemplateLimitBlock block, CancellationToken ct)
    {
        var visible = new List<string>();
        foreach (var id in block.ExistingDocumentIds)
        {
            if ((await access.CanReadDocumentAsync(profile, id, ct).ConfigureAwait(false)).IsAllowed)
            {
                visible.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }
        }

        var details = new Dictionary<string, object?>
        {
            ["messageKey"] = "err.ECR-DOC-4092.documentLimitReached",
            ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["limit"] = block.Limit.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["existingDocumentIds"] = visible,
        };

        // P-1201-LIMITS: кількість — лише коли викликач бачить усі наявні документи.
        if (visible.Count == block.ExistingDocumentIds.Count)
        {
            details["count"] = block.ExistingDocumentIds.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return new DomainException(
            Ecr.Domain.Errors.ErrorCodes.DocumentExistsForTemplate,
            $"У проєкті {projectId} вичерпано ліміт документів шаблону {templateId}: {block.Limit} на проєкт.",
            details);
    }

    /// <summary>
    /// Версія шаблону, на якій заводиться документ, — версія ПРОЄКТУ.
    /// </summary>
    /// <remarks>
    /// ⛔ `V-11`. Документ власної версії не зберігає: усе читання документа —
    /// зріз, експорт, права, перерахунок — бере версію з проєкту
    /// (<c>RowStore.GetTableInstancesAsync</c>, <c>DocumentStore.GetTemplateVersionIdAsync</c>,
    /// <c>AccessDecisionService</c>). Доти версія бралася з тіла запиту, і
    /// документ на ЧУЖІЙ версії (P99819007 + FTPL01) створювався, а відкривався
    /// «без аркушів» і з 404 на кожен зріз: аркуші належали одній версії,
    /// структура читалася за іншою. «Документ назавжди на своїй версії»
    /// (рішення 4 `DIRECTIVE-15-DECISIONS.md`) тримається саме тим, що версія
    /// проєкту не змінюється.
    ///
    /// ⚠ Поле запиту лишається (зворотна сумісність) і, якщо задане, мусить
    /// збігатися з версією проєкту — розбіжність не виправляється мовчки, а
    /// називається: клієнт, що її надіслав, помиляється щодо структури.
    /// </remarks>
    private async Task<int> ProjectVersionAsync(int projectId, int? templateId, int? requested, CancellationToken ct)
    {
        // ✎ B74 P3 (D-576): обраний шаблон — чинна версія його пари в проєкті (doc.ProjectTemplate).
        var chosen = templateId is { } tid
            ? (projectTemplates is null
                ? null
                : await projectTemplates.FindAsync(projectId, tid, ct).ConfigureAwait(false))?.CurrentTemplateVersionId
              ?? await MissingTemplateAsync(projectId, tid, ct).ConfigureAwait(false)
            : (int?)null;

        var projectVersion = chosen
            ?? await documents.FindProjectTemplateVersionIdAsync(projectId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.ProjectNotFound, $"Project {projectId} not found.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRJ-0404.project",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });

        if (requested is { } version && version != projectVersion)
        {
            throw new BusinessRuleException(
                "ECR-DOC-0422",
                $"Документ заводиться на версії шаблону проєкту ({projectVersion}), а не на {version}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0422.versionNotProject",
                    ["projectVersionId"] = projectVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["requestedVersionId"] = version.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        return projectVersion;
    }

    /// <summary>Шаблону немає в проєкті: проєкту немає — 404, інакше — <c>422 templateNotInProject</c>.</summary>
    private async Task<int> MissingTemplateAsync(int projectId, int templateId, CancellationToken ct)
    {
        if (await documents.FindProjectStatusAsync(projectId, ct).ConfigureAwait(false) is null)
        {
            throw new NotFoundException(
                ErrorCodes.ProjectNotFound, $"Project {projectId} not found.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRJ-0404.project",
                    ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        throw TemplateNotInProject(projectId, templateId);
    }

    /// <summary>The one refusal of a new document in an archived project: before the work and again under the lock of the project.</summary>
    private async Task RequireNotArchivedAsync(int projectId, CancellationToken ct)
    {
        if (await documents.FindProjectStatusAsync(projectId, ct).ConfigureAwait(false) != ProjectStatus.Archived)
        {
            return;
        }

        throw new BusinessRuleException(
            ErrorCodes.PeriodClosed,
            $"Проєкт {projectId} заархівований: нові документи в ньому не створюються.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-PRD-0409.projectArchivedNoDocuments",
                ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });
    }

    /// <summary>
    /// ✎ B74 P3 (D-576): обраного шаблону немає серед шаблонів проєкту — <c>422 ECR-DOC-0422</c>,
    /// <c>err.ECR-DOC-0422.templateNotInProject</c> (спільно з <c>GET …/document-template?templateId=</c>).
    /// </summary>
    internal static BusinessRuleException TemplateNotInProject(int projectId, int templateId)
        => new(
            "ECR-DOC-0422",
            $"Шаблону {templateId} немає серед шаблонів проєкту {projectId}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0422.templateNotInProject",
                ["projectId"] = projectId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["templateId"] = templateId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            });

    /// <summary>
    /// Конфлікт унікального ключа документа — той самий код, що його кидає
    /// <c>DocumentStore.NextBusinessKeyAsync</c>, коли вільного номера немає.
    /// </summary>
    /// <remarks>
    /// ⚠ Літерал, а не <c>ErrorCodes.DocumentSubmitted</c>: константа
    /// називається за іншою подією того ж коду, і читати тут її ім'я означало б
    /// читати неправду. Розбіжність назви — окремий борг каталогу.
    /// </remarks>
    private const string DuplicateKeyCode = "ECR-DOC-0409";

    /// <summary>Скільки разів пробувати ще раз після програної гонитви за ключем.</summary>
    private const int MaxKeyRetries = 3;
}
