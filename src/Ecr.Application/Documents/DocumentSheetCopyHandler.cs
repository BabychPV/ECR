using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>Результат додавання копії аркуша.</summary>
/// <param name="SheetCopyId">Id копії (<c>doc.DocumentSheet.Id</c>) — він же <c>sheetCopyId</c> у даних копії.</param>
/// <param name="Ordinal">Номер у групі (2…): назва копії — «&lt;Назва&gt; N».</param>
public sealed record SheetCopyCreated(long SheetCopyId, short Ordinal);

/// <summary>
/// Копії аркушів документа (RS, рішення людини 03.11): додати, перейменувати групу, видалити копію.
/// </summary>
/// <remarks>
/// ⛔ Правила (людина 03.11): копіювати можна аркуш, позначений у шаблоні (<c>SheetDef.IsCopyable</c>); джерело копії —
/// завжди оригінал; копія ПОРОЖНЯ, зі структурою й формулами оригіналу, існує в усіх періодах і має власний стан у кожному;
/// перейменування групи міняє «&lt;Назва&gt; N» в усіх; видалити можна будь-яку копію, крім оригіналу, решта
/// перенумеровується. Копія в стані <c>Submitted</c>/<c>Approved</c> хоч в одному періоді не видаляється (409): її зрізи
/// подання не зникають безслідно.
/// <para>
/// ⛔ Право — те, що керує складом документа (<c>Document.Create</c>, склад аркушів задають при створенні), + грант запису
/// в проєкт документа; нового права не заведено. Усі три операції — під ВИНЯТКОВИМ блокуванням структури документа
/// (як перенос версії й видалення): паралельні правки, подання й імпорт чекають, а дві операції над групою не змішуються.
/// Журнал безпеки пишеться в ТІЙ САМІЙ транзакції.
/// </para>
/// </remarks>
public sealed class DocumentSheetCopyHandler(
    IDocumentStore documents,
    IDocumentSheetCopyStore copies,
    IMetadataCache metadata,
    ISheetEditGate structureGate,
    IAccessDecisionService access,
    IUnitOfWork uow,
    IAuditWriter audit,
    ICurrentUser currentUser,
    IClock clock,

    // SHEETNAME(): зміна назви «<Назва> N» (перейменування, нова копія, перенумерація) ставить перерахунок формул аркуша
    // тим самим шляхом, що правка шапки (`IRecalculationJob`). Необов'язкові лише заради тестів, що конструюють обробник
    // вручну; DI підставляє обидва.
    IBackgroundJobScheduler? jobs = null,
    IPeriodStore? periods = null,

    // ✎ B2: шкала версій пари (проєкт, шаблон) — версія КОЖНОГО періоду для перерахунку SHEETNAME (кешоване читання,
    // один запит на документ). `null` (тести, що конструюють обробник вручну) — усі періоди на чинній версії, як до B2.
    IProjectVersionTimeline? timeline = null,

    // fx-memory-queue-pending: with the queue in memory the change stores what it makes old (`ChangeRecalculation`). `null` - only
    // handlers built by hand in tests.
    IRecalcOutbox? outbox = null,

    // The months are marked with the change: a lost job does not leave numbers of the old name that look new. `null` - only
    // handlers built by hand in tests.
    IDocumentMonthMarks? marks = null)
{
    /// <summary>Право на зміну складу документа.</summary>
    public const string Permission = "Document.Create";

    /// <summary>Тип події журналу безпеки: додано копію.</summary>
    public const string AddedEventType = "DocumentSheetCopyAdded";

    /// <summary>Тип події журналу безпеки: перейменовано групу.</summary>
    public const string RenamedEventType = "DocumentSheetGroupRenamed";

    /// <summary>Тип події журналу безпеки: видалено копію.</summary>
    public const string DeletedEventType = "DocumentSheetCopyDeleted";

    /// <summary>Найдовша назва групи (як назва аркуша шаблону).</summary>
    public const int MaxNameLength = 200;

    /// <summary>Додає порожню копію аркуша.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш (оригінал).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — документа чи аркуша немає або не видно.</exception>
    /// <exception cref="BusinessRuleException"><c>ECR-DOC-0422</c> — аркуш не позначений копіюваним.</exception>
    public async Task<SheetCopyCreated> AddAsync(long documentId, int sheetDefId, CancellationToken ct)
    {
        var (profile, userId, projectId) = await AuthorizeAsync(documentId, ct).ConfigureAwait(false);
        var created = new SheetCopyCreated(0, 0);
        var ownSheetId = sheetDefId;   // аркуш складу документа (за кодом; див. нижче) — після транзакції теж він

        var recalculation = jobs is null ? null : new Calculations.ChangeRecalculation(jobs, outbox);
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await EnterStructureAsync(documentId, projectId, innerCt).ConfigureAwait(false);
            await RequireVisibleSheetAsync(profile, documentId, sheetDefId, innerCt).ConfigureAwait(false);

            var group = await copies.FindGroupAsync(documentId, sheetDefId, innerCt).ConfigureAwait(false)
                        ?? throw SheetNotFound(documentId, sheetDefId);

            // ✎ B2 L4 (знахідка 8): клієнт у періоді ДО переносу «з місяця» шле Id аркуша СТАРОЇ версії; далі працюємо з
            // аркушем складу документа (той самий код, версія чинна) — копія створюється для всіх періодів.
            ownSheetId = group.SheetDefId;

            if (!await IsCopyableAsync(documentId, ownSheetId, innerCt).ConfigureAwait(false))
            {
                throw NotCopyable(ownSheetId);
            }

            var (copyId, ordinal) = await copies.AddCopyAsync(documentId, ownSheetId, innerCt).ConfigureAwait(false);
            created = new SheetCopyCreated(copyId, ordinal);

            await WriteAuditAsync(
                AddedEventType, userId,
                new { documentId, projectId, sheetDefId = ownSheetId, originalId = group.OriginalId, sheetCopyId = copyId, ordinal },
                innerCt).ConfigureAwait(false);

            // ✎ PSS-15 (огляд H1): склад документа змінився без журналу правок комірок — дотик документа є входом нічного
            // перерахунку (D-562) і датою зміни на картці.
            await documents.TouchAsync(documentId, userId, clock.UtcNow, innerCt).ConfigureAwait(false);

            // Перша копія робить оригінал «<Назва> 1».
            await RecalculateSheetNameAsync(recalculation, documentId, projectId, ownSheetId, userId, innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await AfterCommitAsync(recalculation, ct).ConfigureAwait(false);

        return created;
    }

    /// <summary>Перейменовує групу аркуша (назва на оригіналі; копії стають «&lt;Назва&gt; N»).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetDefId">Аркуш (оригінал).</param>
    /// <param name="name">Назва за мовами (як <c>SaveSheetDefRequest.NameL10n</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="BusinessRuleException"><c>ECR-DOC-0422</c> — назва порожня/задовга, або аркуш не копіюваний і копій немає.</exception>
    public async Task RenameGroupAsync(
        long documentId, int sheetDefId, IReadOnlyDictionary<string, string>? name, CancellationToken ct)
    {
        var normalized = NormalizeName(name);
        var (profile, userId, projectId) = await AuthorizeAsync(documentId, ct).ConfigureAwait(false);
        var ownSheetId = sheetDefId;   // ✎ B2 L4 (знахідка 8): аркуш складу документа — за кодом, якщо Id із версії старого періоду

        var recalculation = jobs is null ? null : new Calculations.ChangeRecalculation(jobs, outbox);
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await EnterStructureAsync(documentId, projectId, innerCt).ConfigureAwait(false);
            await RequireVisibleSheetAsync(profile, documentId, sheetDefId, innerCt).ConfigureAwait(false);

            var group = await copies.FindGroupAsync(documentId, sheetDefId, innerCt).ConfigureAwait(false)
                        ?? throw SheetNotFound(documentId, sheetDefId);

            ownSheetId = group.SheetDefId;

            // Шаблон міг зняти позначку, коли копії вже є (Q4): група з копіями перейменовується й далі.
            if (group.CopyCount == 0 && !await IsCopyableAsync(documentId, ownSheetId, innerCt).ConfigureAwait(false))
            {
                throw NotCopyable(ownSheetId);
            }

            await copies.RenameGroupAsync(documentId, ownSheetId, normalized, innerCt).ConfigureAwait(false);

            await WriteAuditAsync(
                RenamedEventType, userId,
                new
                {
                    documentId, projectId, sheetDefId = ownSheetId,
                    oldName = group.NameOverride?.Values, newName = normalized.Values,
                },
                innerCt).ConfigureAwait(false);

            // ✎ PSS-15 (огляд H1): назва групи — вхід SHEETNAME() формул; журналу правок комірок вона не лишає.
            await documents.TouchAsync(documentId, userId, clock.UtcNow, innerCt).ConfigureAwait(false);

            await RecalculateSheetNameAsync(recalculation, documentId, projectId, ownSheetId, userId, innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await AfterCommitAsync(recalculation, ct).ConfigureAwait(false);
    }

    /// <summary>Видаляє копію аркуша з даними всіх періодів; решту копій групи перенумеровує.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="sheetCopyId">Копія (не оригінал).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <exception cref="NotFoundException"><c>ECR-DOC-0404</c> — копії немає в документі.</exception>
    /// <exception cref="DomainException">
    /// <c>ECR-DOC-0409</c>: <c>sheetCopyIsOriginal</c> — це оригінал; <c>sheetCopyHasWorkflow</c> — копія подана чи
    /// затверджена хоч в одному періоді (<c>periodKey</c>, <c>status</c>).
    /// </exception>
    public async Task DeleteCopyAsync(long documentId, long sheetCopyId, CancellationToken ct)
    {
        var (profile, userId, projectId) = await AuthorizeAsync(documentId, ct).ConfigureAwait(false);
        var recalculation = jobs is null ? null : new Calculations.ChangeRecalculation(jobs, outbox);
        await uow.ExecuteInTransactionAsync(async innerCt =>
        {
            await EnterStructureAsync(documentId, projectId, innerCt).ConfigureAwait(false);

            var copy = await copies.FindAsync(documentId, sheetCopyId, innerCt).ConfigureAwait(false)
                       ?? throw CopyNotFound(documentId, sheetCopyId);
            var readable = await RequireVisibleSheetAsync(profile, documentId, copy.SheetDefId, innerCt).ConfigureAwait(false);

            if (!copy.IsCopy)
            {
                throw new DomainException(
                    ErrorCodes.DocumentSubmitted,
                    $"Аркуш {copy.SheetDefId} — оригінал: видаляється лише копія.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-DOC-0409.sheetCopyIsOriginal",
                        ["sheetDefId"] = copy.SheetDefId.ToString(CultureInfo.InvariantCulture),
                    });
            }

            var blocking = await copies.FindBlockingStateAsync(documentId, sheetCopyId, innerCt).ConfigureAwait(false);
            if (blocking is not null && !NamedMonths.Sheet(readable, blocking.PeriodKey, copy.SheetDefId))
            {
                throw new DomainException(
                    ErrorCodes.DocumentSubmitted,
                    $"Copy {copy.Ordinal} of sheet {copy.SheetDefId} is submitted or approved in a period the person does not see.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-DOC-0409.sheetCopyHasWorkflowHidden",
                    });
            }

            if (blocking is not null)
            {
                throw new DomainException(
                    ErrorCodes.DocumentSubmitted,
                    $"Копія аркуша {copy.SheetDefId} №{copy.Ordinal} не видаляється: у періоді {blocking.PeriodKey} "
                    + $"вона в стані {blocking.Status}.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-DOC-0409.sheetCopyHasWorkflow",
                        ["documentId"] = documentId,
                        ["periodKey"] = blocking.PeriodKey.ToString(CultureInfo.InvariantCulture),
                        // ⚠ `status` збігається з полем `status` (HTTP-код) problem+json і в тілі відповіді перекривається ним;
                        // тому стан копії ще й під безпечним ключем `workflowStatus` (його читає клієнт і шаблон тексту).
                        ["status"] = blocking.Status.ToString(),
                        ["workflowStatus"] = blocking.Status.ToString(),
                    });
            }

            // TC02: чат копії йде разом з нею, в ТІЙ САМІЙ транзакції; кількість — у журнал (тексти повідомлень лишаються
            // в журналі безпеки подій чату).
            var chatMessages = await copies.DeleteChatAsync(documentId, sheetCopyId, innerCt).ConfigureAwait(false);
            var cells = await copies.DeleteCopyAsync(documentId, sheetCopyId, innerCt).ConfigureAwait(false);

            await WriteAuditAsync(
                DeletedEventType, userId,
                new
                {
                    documentId, projectId, sheetDefId = copy.SheetDefId, originalId = copy.OriginalId,
                    sheetCopyId, ordinal = copy.Ordinal, cells, chatMessages,
                },
                innerCt).ConfigureAwait(false);

            // ✎ PSS-15 (огляд H1): видалено екземпляри, рядки й комірки копії без журналу правок — дотик документа.
            await documents.TouchAsync(documentId, userId, clock.UtcNow, innerCt).ConfigureAwait(false);

            // Перенумерація (3→2) і остання видалена копія (оригінал знову без номера) міняють назви.
            await RecalculateSheetNameAsync(recalculation, documentId, projectId, copy.SheetDefId, userId, innerCt).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);

        await AfterCommitAsync(recalculation, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// SHEETNAME(): ставить перерахунок формул аркуша за кожен період, куди перерахунок має право писати, — якщо формули
    /// аркуша згадують <c>SHEETNAME</c>. Той самий шлях, що правка шапки (<c>DocumentHeaderHandlers</c>): задача
    /// <see cref="Ports.IRecalculationJob"/> на ціль «документ × період», без витіснення (<c>Coalesced</c>).
    /// </summary>
    /// <remarks>
    /// Останній оператор транзакції запису: черга в базі ставить задачу разом із перейменуванням — або обидва, або нічого. Quartz у
    /// пам'яті — лише після коміту (до коміту задача прочитала б стару назву); до того місяці тримає запис у
    /// <c>itg.RecalcOutbox</c> (<see cref="Calculations.ChangeRecalculation"/>).
    /// <para></para>
    /// ⚠ Затверджені аркуші задача не перезаписує (<c>RecalculationService.EnterSheetsAsync</c>): назва в їхніх зрізах
    /// лишається тією, з якою затверджували. Поданий — перезаписує (B79) і ставить позначку «перераховано після подання».
    /// Нова копія отримує значення, щойно її екземпляри відкрито й перераховано.
    /// </remarks>
    private async Task RecalculateSheetNameAsync(
        Calculations.ChangeRecalculation? recalculation, long documentId, int projectId, int sheetDefId, int userId, CancellationToken ct)
    {
        if (jobs is not { } queue || periods is null || recalculation is null)
        {
            return;
        }

        var months = await SheetNameMonthsAsync(periods, documentId, projectId, sheetDefId, ct).ConfigureAwait(false);
        await recalculation
            .BeforeCommitAsync(
                [.. months.Select(m => new CalculationTarget(documentId, m.Period)).Distinct()],
                async token =>
                {
                    foreach (var (period, sheet) in months)
                    {
                        await SheetNameRecalculation.EnqueueAsync(queue, documentId, period, sheet, userId, token).ConfigureAwait(false);
                    }
                },
                ct)
            .ConfigureAwait(false);

        // ⛔ Last: a calculation that began before this moment read the old name and does not take the mark away.
        if (marks is not null && months.Count > 0)
        {
            await marks.OnSheetNameChangedAsync(documentId, projectId, [.. months.Select(m => (m.Period.Value, m.SheetDefId))], ct)
                .ConfigureAwait(false);
        }
    }

    private static Task AfterCommitAsync(Calculations.ChangeRecalculation? recalculation, CancellationToken ct)
        => recalculation is null ? Task.CompletedTask : recalculation.AfterCommitAsync(ct);

    /// <summary>The months whose formulas show the name of the sheet, each with the sheet of its template version.</summary>
    private async Task<List<(PeriodKey Period, int SheetDefId)>> SheetNameMonthsAsync(
        IPeriodStore periodStore, long documentId, int projectId, int sheetDefId, CancellationToken ct)
    {
        var months = new List<(PeriodKey Period, int SheetDefId)>();

        // `sheetDefId` — аркуш складу документа (чинна версія): за ним знаходиться код аркуша.
        var versionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);
        var own = snapshot.Sheets.FirstOrDefault(s => s.Id == sheetDefId);
        if (own is null)
        {
            return months;
        }

        var project = await periodStore.FindProjectAsync(projectId, ct).ConfigureAwait(false);
        if (project is null)
        {
            return months;
        }

        // ✎ B2 (перенос «з місяця X»): період < X лежить на СТАРІЙ версії — аркуш той самий за кодом, але з іншими Id
        // аркуша й таблиць і зі своїми формулами. SHEETNAME шукається у формулах аркуша версії ПЕРІОДУ, екземпляри — за
        // таблицями цієї версії, а задача звужується до аркуша цієї версії (`CopyScope`/цілі прогону — Id знімка періоду).
        // Версія періоду — з кешованої шкали пари (один запит на документ), не по запиту на місяць.
        int? templateId = timeline is null
            ? null
            : await documents.FindTemplateIdAsync(documentId, ct).ConfigureAwait(false);
        var sheetOfVersion = new Dictionary<int, SheetDef?> { [versionId] = own };
        var periodsOfSheet = new Dictionary<int, (SheetDef Sheet, List<PeriodKey> Periods)>();

        // ✎ recalc-window (рішення людини 12.12): закритий для вводу місяць у вікні проєкту перераховується; стан вікна —
        // чинний, через сховище періодів (той самий, що в кнопки й у задачі).
        var window = await periodStore.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
        foreach (var period in project.Periods.OrderBy(p => p.PeriodKeyValue))
        {
            if (period.State == PeriodState.Scheduled
                || Calculations.RecalculationWritePolicy.Check(window, period.State, hasSubmittedSheets: false)
                != Calculations.RecalculationWriteDenial.None)
            {
                continue;
            }

            var periodVersion = timeline is null
                ? 0
                : await timeline.VersionOfAsync(projectId, templateId, period.PeriodKeyValue, ct).ConfigureAwait(false);
            if (periodVersion == 0)
            {
                periodVersion = versionId;
            }

            if (!sheetOfVersion.TryGetValue(periodVersion, out var sheet))
            {
                var periodSnapshot = await metadata.GetAsync(periodVersion, ct).ConfigureAwait(false);
                sheet = periodSnapshot.Sheets.FirstOrDefault(
                    s => !s.IsDeleted && string.Equals(s.Code, own.Code, StringComparison.OrdinalIgnoreCase));
                sheetOfVersion[periodVersion] = sheet;
            }

            if (sheet is null)
            {
                continue;   // аркуша в версії періоду немає — назву там ніхто не читає
            }

            if (!periodsOfSheet.TryGetValue(sheet.Id, out var entry))
            {
                periodsOfSheet[sheet.Id] = entry = (sheet, []);
            }

            entry.Periods.Add(period.Key);
        }

        foreach (var (sheet, sheetPeriods) in periodsOfSheet.Values)
        {
            if (!Recalculation.SheetDisplayNames.MayUse(sheet.Tables.SelectMany(t => t.Formulas).Select(f => f.Expression)))
            {
                continue;
            }

            // Лише періоди, де аркуш уже має екземпляри (оригінал чи копія): у решті назва порахується при першому
            // відкритті (`GetDocumentTablesHandler` → `SheetNameRecalculation`), а прогін без екземплярів — марна задача.
            var opened = await copies
                .PeriodsWithInstancesAsync(documentId, [.. sheet.Tables.Select(t => t.Id)], ct)
                .ConfigureAwait(false);

            foreach (var period in sheetPeriods)
            {
                if (opened is not null && !opened.Contains(period.Value))
                {
                    continue;
                }

                months.Add((period, sheet.Id));
            }
        }

        return months;
    }

    private async Task<(AccessProfile Profile, int UserId, int ProjectId)> AuthorizeAsync(
        long documentId, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "An anonymous request cannot change the document composition.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        // Чужий документ = неіснуючий: 403 сам по собі видав би, що такий документ є.
        var document = await documents.FindAsync(documentId, new PeriodKeyFilter(null), ct).ConfigureAwait(false);
        // ✎ P-1129-ACCESS (3b, AC-14): рівень ролі — за правилом власника (режим власника: лише власний документ або
        // ViewAll; Legacy — рівень проєкту, як було).
        if (document is null || profile.ProjectLevelForDocument(document.ProjectId, document.OwnerUserId) < GrantLevel.Read)
        {
            throw DocumentNotFound(documentId);
        }

        // ⛔ ФВ-6.14: право — у проєкті ЦЬОГО документа, і грант запису в нього.
        PermissionCheck.RequireIn(profile, Permission, document.ProjectId);
        if (profile.ProjectLevelForDocument(document.ProjectId, document.OwnerUserId) < GrantLevel.Write)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No write grant on project {document.ProjectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectWriteGrant",
                    ["projectId"] = document.ProjectId.ToString(CultureInfo.InvariantCulture),
                });
        }

        return (profile, userId, document.ProjectId);
    }

    /// <summary>Структура — ВИНЯТКОВО й першою дією (як видалення документа і перенос версії); архівований проєкт — 409.</summary>
    private async Task EnterStructureAsync(long documentId, int projectId, CancellationToken ct)
    {
        if (await structureGate.EnterStructureAsync(documentId, exclusive: true, ct).ConfigureAwait(false) is null)
        {
            throw DocumentNotFound(documentId);
        }

        // F328: under the lock of the project, so an archiving can't be committed between this answer and the change.
        if (await documents.IsProjectArchivedUnderLockAsync(documentId, ct).ConfigureAwait(false))
        {
            throw new DomainException(
                ErrorCodes.DocumentSubmitted,
                $"Проєкт {projectId} заархівований: склад документа {documentId} не змінюється.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0409.sheetCopyProjectArchived",
                    ["projectId"] = projectId.ToString(CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>Аркуш, схований від читача, для нього не існує (як і в решті обробників документа).</summary>
    private async Task<DocumentReadScope> RequireVisibleSheetAsync(AccessProfile profile, long documentId, int sheetDefId, CancellationToken ct)
    {
        var readable = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        if (!readable.CanReadSheet(sheetDefId))
        {
            throw SheetNotFound(documentId, sheetDefId);
        }

        return readable;
    }

    private async Task<bool> IsCopyableAsync(long documentId, int sheetDefId, CancellationToken ct)
    {
        var versionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(versionId, ct).ConfigureAwait(false);

        return snapshot.Sheets.Any(s => s.Id == sheetDefId && !s.IsDeleted && s.IsCopyable);
    }

    private static LocalizedText NormalizeName(IReadOnlyDictionary<string, string>? name)
    {
        var values = (name ?? new Dictionary<string, string>())
            .Where(pair => !string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            .ToDictionary(pair => pair.Key.Trim(), pair => pair.Value.Trim(), StringComparer.OrdinalIgnoreCase);

        if (values.Count == 0 || values.Values.Any(v => v.Length > MaxNameLength))
        {
            throw new BusinessRuleException(
                ErrorCodes.DocumentCompositionInvalid,
                $"Назва групи аркуша — від 1 до {MaxNameLength} символів хоча б однією мовою.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0422.sheetNameInvalid",
                    ["maxLength"] = MaxNameLength,
                });
        }

        return new LocalizedText(values);
    }

    private Task WriteAuditAsync(string eventType, int userId, object details, CancellationToken ct)
        => audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow, eventType, TargetUserId: null, TargetRoleId: null,
                JsonSerializer.Serialize(details), userId, currentUser.CorrelationId),
            ct);

    private static NotFoundException DocumentNotFound(long documentId)
        => new(
            "ECR-DOC-0404", $"Document {documentId} not found.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-DOC-0404.document",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
            });

    private static NotFoundException SheetNotFound(long documentId, int sheetDefId)
        => new(
            "ECR-DOC-0404", $"Аркуш {sheetDefId} не входить у склад документа {documentId}.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-DOC-0404.sheetCopy",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                ["sheetDefId"] = sheetDefId.ToString(CultureInfo.InvariantCulture),
            });

    private static NotFoundException CopyNotFound(long documentId, long sheetCopyId)
        => new(
            "ECR-DOC-0404", $"Копії аркуша {sheetCopyId} у документі {documentId} немає.",
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["messageKey"] = "err.ECR-DOC-0404.sheetCopy",
                ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                ["sheetCopyId"] = sheetCopyId.ToString(CultureInfo.InvariantCulture),
            });

    private static BusinessRuleException NotCopyable(int sheetDefId)
        => new(
            ErrorCodes.DocumentCompositionInvalid,
            $"Аркуш {sheetDefId} не позначений у шаблоні копіюваним.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-DOC-0422.sheetNotCopyable",
                ["sheetDefId"] = sheetDefId.ToString(CultureInfo.InvariantCulture),
            });
}
