// src/Ecr.Application/Documents/DocumentHeaderHandlers.cs
using System.Globalization;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Expressions.Evaluation;

namespace Ecr.Application.Documents;

/// <summary>Поточні значення шапки документа — усі поля версії шаблону з їхнім станом.</summary>
public sealed class GetDocumentHeaderHandler(
    IDocumentStore documents,
    IMetadataCache metadata,
    IDocumentHeaderStore headers,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser)
{
    /// <summary>Право на перегляд документа (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.View";

    /// <summary>Повертає шапку документа.</summary>
    /// <exception cref="NotFoundException">Документа немає або він не видимий.</exception>
    public async Task<DocumentHeaderDto> HandleAsync(long documentId, CancellationToken ct)
    {
        var profile = await PermissionCheck.RequireInAnyProjectAsync(access, currentUser, Permission, ct).ConfigureAwait(false);

        // ⛔ Той самий шлях, що ValidateDocumentHandler: право перевіряється
        // ТУТ, а не лише в контролері (A7-53) — шапка несе зміст документа.
        // ⛔ B-08: невидимий документ — 404, як і `GET /documents/{id}`, а не 403
        // «NoGrant»: різниця відповідей сама розкривала б, що документ існує.
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        var templateVersionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var values = await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false);
        var projectId = (await documents.FindAsync(documentId, new PeriodKeyFilter(null), ct).ConfigureAwait(false))?.ProjectId;

        return HeaderVersion.ToDto(snapshot, values, registryDefId => Registries.RegistryAccess.IsDeniedIn(profile, registryDefId, projectId));
    }
}

/// <summary>Версія значень шапки і збирання відповіді — спільні для <c>GET</c> і <c>PATCH</c>.</summary>
internal static class HeaderVersion
{
    /// <summary>Відповідь: усі поля версії шаблону, значення і версія.</summary>
    /// <param name="snapshot">Версія шаблону.</param>
    /// <param name="values">Збережені значення.</param>
    /// <param name="registryDenied">
    /// ⛔ S18 (AU-13 P3-7): чи під забороною в глядача довідник поля Lookup. Значення такого поля віддається <c>null</c>, а не
    /// сирим ідентифікатором запису, - запис схованого довідника глядачеві невідомий (запис у поле однаково відмовляє
    /// <c>lookupEntryMissing</c>). Версія (<c>Of</c>) рахується з повних значень: вона не розкриває ідентифікатора.
    /// </param>
    public static DocumentHeaderDto ToDto(
        TemplateVersionSnapshot snapshot,
        IReadOnlyDictionary<int, Domain.ValueObjects.DocumentHeaderValueData> values,
        Func<int, bool> registryDenied)
    {
        ArgumentNullException.ThrowIfNull(registryDenied);
        var fields = snapshot.HeaderFields
            .OrderBy(f => f.Ordinal)
            .Select(f => new DocumentHeaderFieldDto(
                f.Id, f.Code, f.LabelL10n, f.DataType, f.IsRequired,
                f.LookupRegistryDefId is { } lookup && registryDenied(lookup)
                    ? null
                    : values.TryGetValue(f.Id, out var value) ? HeaderValueMapping.ToRuleValue(value) : null,
                f.LookupRegistryDefId))
            .ToList();

        return new DocumentHeaderDto(fields, Of(values), TemplateVersionId: snapshot.TemplateVersionId);
    }

    /// <summary>Версія — хеш збережених значень шапки документа.</summary>
    /// <remarks>
    /// ⚠ Хеш ЗНАЧЕНЬ, а не лічильник: окремої колонки версії в
    /// <c>doc.DocumentHeaderValue</c> немає (міграція поза цією задачею), а
    /// <c>doc.Document.RowVersion</c> змінюється від кожної правки комірки —
    /// шапка тоді «конфліктувала б» із сусідом, який її не торкався. Наслідок
    /// хешу чесний і безпечний: правка, що повернула рівно те саме значення
    /// (A → B → A), конфліктом не вважається — затирати тут нічого.
    ///
    /// ⚠ Рядок кодується з довжиною (<c>7:Nordfield</c>), а число —
    /// нормалізованим: «12.5» і «12.5000000000000000» — одне значення.
    /// </remarks>
    public static string Of(IReadOnlyDictionary<int, Domain.ValueObjects.DocumentHeaderValueData> values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var text = new System.Text.StringBuilder();
        foreach (var (fieldId, value) in values.OrderBy(pair => pair.Key))
        {
            text.Append(fieldId.ToString(CultureInfo.InvariantCulture))
                .Append('|').Append(value.IsEmpty ? '1' : '0')
                .Append('|').Append(value.ValueString is { } s ? $"{s.Length.ToString(CultureInfo.InvariantCulture)}:{s}" : "-")
                .Append('|').Append(value.ValueNumeric is { } n ? Number(n) : "-")
                .Append('|').Append(value.ValueDate is { } d ? d.ToString("O", CultureInfo.InvariantCulture) : "-")
                .Append('|').Append(value.ValueBool is { } b ? (b ? "1" : "0") : "-")
                .Append('|').Append(value.ValueRegistryEntryId?.ToString(CultureInfo.InvariantCulture) ?? "-")
                .Append('|').Append(value.ValueUnitId?.ToString(CultureInfo.InvariantCulture) ?? "-")
                .Append('\n');
        }

        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 16));
    }

    /// <summary>Значення поля текстом для журналу; <c>null</c> — рядка немає або явна порожнеча.</summary>
    public static string? AuditText(Domain.ValueObjects.DocumentHeaderValueData? value)
        => HeaderValueMapping.ToRuleValue(value) switch
        {
            null => null,
            decimal n => Number(n),
            DateTime d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            var other => other.ToString(),
        };

    private static string Number(decimal value)
        => value.ToString("0.############################", CultureInfo.InvariantCulture);
}

/// <summary>
/// Оновлює значення полів шапки документа.
/// </summary>
/// <remarks>
/// ⚠ Судження про право (немає готового прецеденту рівно для цього рівня
/// грануляції): без окремого функціонального права, лише грант <c>Write</c>
/// на проєкт документа — той самий, грантово-орієнтований підхід (без
/// <c>PermissionCheck.RequireAsync</c>), що вже застосовує
/// <c>PatchCellsHandler</c> для звичайного редагування даних документа
/// (`02-contracts.md` §9: <c>PATCH …/cells</c> — «через
/// <c>IAccessDecisionService</c>», без права). Право
/// <c>Document.ChangeKey</c> навмисно НЕ використовується: воно означає
/// контрольовану, окремо аудитовану операцію зміни бізнес-ключа (ФВ-3.9), а
/// шапка — звичайне редагування даних, ближче до комірок, ніж до рекею.
/// В моделі доступу немає <c>ResourceKind.Document</c>, тож найближчий
/// рівень грануляції — проєктний, дослівно як у
/// <see cref="ChangeDocumentKeyHandler"/> для 404-проти-403.
///
/// ⛔ C2 (enterprise-аудит коректності). Доти грант був ЄДИНОЮ перевіркою:
/// шапку поданого чи затвердженого документа правили з <c>200</c>, у
/// журналі не лишалося нічого, формули з <c>HDR.*</c> не перераховувалися, а
/// дві правки з однієї версії мовчки затирали одна одну. Тепер:
/// <list type="number">
/// <item><b>Стан</b> — <see cref="EditRules.CanEdit"/>, те саме правило, що
/// для комірки. Шапка не має ні аркуша, ні періоду й належить документу
/// цілком, тому в рішення йде НАЙСУВОРІШИЙ стан серед усіх аркуш × період
/// документа (той самий принцип, що <c>DocumentKeyChange.EnsureChangeable</c>
/// для ключа, ФВ-3.9: подане вже бачили погоджувачі, а зріз подання несе й
/// шапку). Закритий період окремо шапку не замикає — закриті періоди не
/// перераховуються (ФВ-9.7), тож правка до них не доходить; замикає, лише
/// коли закрито ВСІ періоди проєкту.</item>
/// <item><b>Аудит</b> — <c>aud.SecurityEvent</c> <see cref="EventType"/> зі
/// старим і новим значенням кожного зміненого поля, у ТІЙ САМІЙ транзакції,
/// що й запис (як <c>DocumentKeyChanged</c>, але до коміту).</item>
/// <item><b>Перерахунок</b> — після коміту, повний (<c>IRecalculationJob</c>)
/// на кожен період, куди перерахунок має право писати: <c>HDR.*</c> читають і
/// формули шаблону (<c>RecalculationService</c>), і методології, а насіння
/// «змінена комірка» в шапки немає.</item>
/// <item><b>Конкурентність</b> — обов'язкова <c>baseVersion</c> проти
/// <see cref="HeaderVersion.Of"/>, звірена ПІД <c>UPDLOCK</c> на рядку
/// документа: дві одночасні правки з однієї версії — одна <c>200</c>, друга
/// <c>409</c>.</item>
/// </list>
/// </remarks>
public sealed class PatchDocumentHeaderHandler(
    IDocumentStore documents,
    IMetadataCache metadata,
    IDocumentHeaderStore headers,
    IAccessDecisionService access,
    Common.ICurrentUser currentUser,
    IPeriodStore periods,
    IDocumentKeyStore documentLock,
    IDocumentDeletionStore workflowFacts,
    IUnitOfWork uow,
    IAuditWriter audit,
    IBackgroundJobScheduler jobs,
    Domain.Abstractions.IClock clock,
    ISheetEditGate documentGate,
    IRegistryStore registries,

    // ⛔ PRMG: поле шапки може мати ціллю ГРУПУ типів дозволів; порівняння цілі - лише через `LookupTargetMatcher`.
    // `null` (прямий конструктор у тестах) - груп немає.
    Permits.Groups.ILookupTargetResolver? groups = null,

    // ✎ Rule (h), human 08.11 (Contract tab): a permit picked in a header field must cover every month the document
    // holds data in. `null` (direct constructor in tests) — the rule is off.
    IPermitRegistryIndex? permitTargets = null,
    IPermitDataMonthsReader? dataMonths = null,

    // fx-memory-queue-pending: with the queue in memory the change stores what it makes old (`ChangeRecalculation`). `null` - only
    // handlers built by hand in tests.
    IRecalcOutbox? outbox = null,

    // F46: the calculated months are out of date from the change on, whatever becomes of the queued jobs. `null` - only handlers built by
    // hand in tests.
    IDocumentMonthMarks? marks = null)
{
    /// <summary>Тип події журналу безпеки.</summary>
    public const string EventType = "DocumentHeaderChanged";

    /// <summary>Оновлює шапку і повертає її повний, щойно збережений стан.</summary>
    /// <exception cref="NotFoundException">Документа немає, він не видимий, або код поля невідомий.</exception>
    /// <exception cref="AccessDeniedException">
    /// Анонімний запит; немає гранта на запис у проєкт документа; або стан документа
    /// правку не допускає — <c>ECR-ACCS-0403</c> з <c>reason</c> від <see cref="EditRules"/>.
    /// </exception>
    /// <exception cref="BusinessRuleException">
    /// Значення не відповідає типу чи обов'язковості поля; або немає <c>baseVersion</c>.
    /// </exception>
    /// <exception cref="ConcurrencyConflictException">
    /// <c>baseVersion</c> застаріла — <c>ECR-DOC-0409</c>.
    /// </exception>
    public async Task<DocumentHeaderDto> HandleAsync(
        long documentId, PatchDocumentHeaderRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        var userId = currentUser.UserId
            ?? throw new AccessDeniedException(
                "ECR-AUTH-0401", "Authentication required.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.signInRequired" });

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        var document = await documents.FindAsync(documentId, new PeriodKeyFilter(null), ct).ConfigureAwait(false);
        if (document is null || !profile.SeesDocument(document.ProjectId, document.OwnerUserId, document.Id))
        {
            throw new NotFoundException(
                ErrorCodes.DocumentNotFound, $"Document {documentId} not found.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.document",
                    ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                });
        }

        access.NoteDocumentOwner(profile, documentId, document.ProjectId, document.OwnerUserId);

        // ✎ P-1129-ACCESS (3b, AC-14): рівень ролі — за правилом власника (як видимість вище).
        if (profile.FillLevelForDocument(document.ProjectId, document.OwnerUserId, document.Id) < GrantLevel.Write)
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No write grant on project {document.ProjectId}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectWriteGrant",
                    ["projectId"] = document.ProjectId.ToString(CultureInfo.InvariantCulture),
                });
        }

        if (string.IsNullOrWhiteSpace(request.BaseVersion))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                "Запит на зміну шапки має нести baseVersion — версію, з якої почалася правка.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.headerBaseVersion" });
        }

        var project = await periods.FindProjectAsync(document.ProjectId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.DocumentNotFound, $"Document {documentId} not found.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0404.document",
                    ["documentId"] = documentId.ToString(CultureInfo.InvariantCulture),
                });

        // ⚠ Швидка відмова ДО блокувань: симуляція, архів, закритий рік, грант.
        // Стан аркушів тут ще не відомий — його читає транзакція нижче під
        // блокуванням, і те саме правило питається вдруге вже з ним.
        EnsureEditable(profile, project, DocumentStatus.Draft, document.OwnerUserId, documentId);

        var templateVersionId = await documents.GetTemplateVersionIdAsync(documentId, ct).ConfigureAwait(false);
        DocumentStructure.EnsureShown(request.TemplateVersionId, templateVersionId, documentId);
        var snapshot = await metadata.GetAsync(templateVersionId, ct).ConfigureAwait(false);
        var fieldsByCode = snapshot.HeaderFields.ToDictionary(f => f.Code, StringComparer.Ordinal);

        var toSave = new Dictionary<int, Domain.ValueObjects.DocumentHeaderValueData>();

        // ✎ 2026-09-29: число текстом читається за мовою користувача.
        var culture = Localization.NumberCulture.ForLanguage(currentUser.Language);

        foreach (var change in request.Fields)
        {
            if (!fieldsByCode.TryGetValue(change.Code, out var field))
            {
                throw new NotFoundException(
                    ErrorCodes.HeaderFieldNotFound,
                    $"У версії шаблону {templateVersionId} немає поля шапки з кодом «{change.Code}».",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-HDR-0404.headerField",
                        ["templateVersionId"] = templateVersionId.ToString(CultureInfo.InvariantCulture),
                        ["headerFieldCode"] = change.Code,
                    });
            }

            var data = change.IsEmpty
                ? Domain.ValueObjects.DocumentHeaderValueData.Empty
                : HeaderValueReader.Read(change.Value, field, culture) ?? Domain.ValueObjects.DocumentHeaderValueData.Empty;

            if (field.ValidateValue(data) is { } errorCode)
            {
                throw new BusinessRuleException(
                    errorCode,
                    $"Значення поля шапки «{field.Code}» не відповідає типу чи обов'язковості.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-HDR-0422.validationBlocked",
                        ["headerFieldCode"] = field.Code,
                    });
            }

            toSave[field.Id] = data;
        }

        // ⛔ D-12: неіснуючий запис довідника в полі Lookup — 422 до запису, а не сире
        // порушення FK_DocumentHeaderValue_Entry (500). Один запит на весь батч.
        // ⛔ N1-07: окремий ключ `lookupEntryMissing` (а не `validationBlocked` з текстом про тип значення).
        // ⛔ N1-08: запис шукається в довіднику ПОЛЯ: запис ЧУЖОГО довідника — та сама відповідь, що й «немає
        // такого». Інакше різниця 422 і 4223 `foreignRegistry` казала, чи існує запис у довіднику, якого
        // читач, можливо, не бачить (Deny на довідник).
        var lookupEntries = toSave
            .Where(p => p.Value.ValueRegistryEntryId is not null)
            .Select(p => (FieldId: p.Key, EntryId: p.Value.ValueRegistryEntryId!.Value))
            .ToList();
        if (lookupEntries.Count > 0)
        {
            var standings = (await registries.FindEntryStandingsAsync(
                [.. lookupEntries.Select(e => e.EntryId).Distinct()], ct).ConfigureAwait(false))
                .ToDictionary(standing => standing.Id);
            var fieldsOfEntries = snapshot.HeaderFields.ToDictionary(f => f.Id);

            // PRMG: знімок груп оновлюється лише при незбігу реєстру (Land - недосяжно).
            await Permits.Groups.LookupTargetMatcher.EnsureFreshOnMismatchAsync(
                groups,
                lookupEntries
                    .Where(e => standings.ContainsKey(e.EntryId))
                    .Select(e => (fieldsOfEntries[e.FieldId].LookupRegistryDefId, standings[e.EntryId].RegistryDefId)),
                ct).ConfigureAwait(false);

            var missing = lookupEntries.FirstOrDefault(e =>
                !standings.TryGetValue(e.EntryId, out var standing)
                || fieldsOfEntries[e.FieldId].LookupRegistryDefId is not null
                   && !Permits.Groups.LookupTargetMatcher.Belongs(
                       groups, access.ForChoosingIn(profile, documentId), fieldsOfEntries[e.FieldId].LookupRegistryDefId, standing.RegistryDefId,
                       document.ProjectId));
            if (missing != default)
            {
                var missingCode = fieldsOfEntries[missing.FieldId].Code;
                throw new BusinessRuleException(
                    ErrorCodes.HeaderValueInvalid,
                    $"Значення поля шапки «{missingCode}» посилається на неіснуючий запис довідника.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-HDR-0422.lookupEntryMissing",
                        ["headerFieldCode"] = missingCode,
                    });
            }
        }

        var codeById = snapshot.HeaderFields.ToDictionary(f => f.Id, f => f.Code);
        var fieldsById = snapshot.HeaderFields.ToDictionary(f => f.Id);
        var changed = 0;

        // ⛔ L1-17: витісняти виконуваний перерахунок (Exclusive) може лише власник Calculation.Recalculate —
        // як на RecalculateDocumentHandler; решта (лише Write на проєкт) ставить без витіснення (Coalesced).
        var mayPreempt = PermissionCheck.IsGrantedIn(profile, RecalculateDocumentHandler.PreemptPermission, project.Id);

        // ⛔ R9-F2 / F2-01 (MI-02 (в), як у PatchCellsHandler): черга в базі — постановка ВСЕРЕДИНІ транзакції
        // запису, останнім оператором. Доти задачі ставились після коміту, кожен період окремою командою: kill
        // або збій постановки між комітом і чергою лишав нову шапку без перерахунку, а сторож свіжості правки
        // шапки не бачить (вона пише aud.SecurityEvent, не aud.CellChange) — подання йшло зі старими HDR.*.
        // Тепер або шапка й усі задачі разом, або нічого; воркер бачить задачі лише з комітом (стару шапку не
        // прочитає). Quartz у пам'яті — ПІСЛЯ коміту, як і досі: до коміту його задача прочитала б стару шапку.
        var recalculation = new Calculations.ChangeRecalculation(jobs, outbox);

        // B35 W-2: поставлені задачі йдуть у відповідь — клієнт стежить за ними й перечитує зрізи після перерахунку.
        IReadOnlyList<HeaderRecalculationJobDto> queued = [];

        await uow.WriteDocumentAsync(access, profile, documentId, async innerCt =>
        {
            // ⚠ Повтор тіла транзакції (стратегія виконання) не має лишити задач відкоченої спроби.
            queued = [];

            // ⛔ L6-02 / L6-06: першими діями — структура документа (спільно; перенос
            // версії прибирає й переносить поля шапки) і шапка (винятково: подання
            // бере її спільно, валідує й кладе у зріз). Без цього правка, що
            // комітилась посеред подання, давала зріз із невалідованою шапкою або
            // змінювала шапку вже поданого аркуша. Порядок той самий, що в подання:
            // `doc-structure` → `doc-header`, далі стани аркушів і рядок документа.
            DocumentStructure.EnsureUnchanged(
                await documentGate.EnterStructureAsync(documentId, exclusive: false, innerCt).ConfigureAwait(false),
                templateVersionId,
                documentId);
            await documentGate.EnterHeaderAsync(documentId, exclusive: true, innerCt).ConfigureAwait(false);

            changed = await PersistAsync(
                documentId, project, profile, request.BaseVersion, toSave, codeById, fieldsById, userId, innerCt, snapshot,
                document.OwnerUserId)
                .ConfigureAwait(false);

            IReadOnlyList<CalculationTarget> targets = changed > 0
                ? await RecalculatedMonthsAsync(documentId, project, innerCt).ConfigureAwait(false)
                : [];
            await recalculation
                .BeforeCommitAsync(
                    targets,
                    async token => queued = await EnqueueRecalculationAsync(targets, userId, mayPreempt, token).ConfigureAwait(false),
                    innerCt)
                .ConfigureAwait(false);

            // ⛔ Last: a calculation that began before this moment read the old header and does not take the mark away.
            if (marks is not null && targets.Count > 0)
            {
                await marks.OnHeaderChangedAsync(documentId, project.Id, [.. targets.Select(t => t.PeriodKey.Value)], innerCt)
                    .ConfigureAwait(false);
            }
        }, ct).ConfigureAwait(false);

        // ⚠ Quartz: після коміту й поза транзакцією — задача, поставлена до коміту, під RCSI прочитала б стару шапку.
        await recalculation.AfterCommitAsync(ct).ConfigureAwait(false);

        var values = await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false);
        return HeaderVersion.ToDto(
            snapshot, values, registryDefId => Registries.RegistryAccess.IsDeniedIn(profile, registryDefId, document.ProjectId))
            with { RecalculationJobs = queued };
    }

    /// <summary>
    /// Тіло транзакції: блокування, стан, версія, запис, «дотик» документа й
    /// аудит. Повертає, скільки полів справді змінилося.
    /// </summary>
    /// <remarks>
    /// ⛔ Порядок блокувань — ЄДИНИЙ для всіх, хто бере обидва ресурси
    /// (<see cref="ChangeDocumentKeyHandler"/>, <see cref="DeleteDocumentHandler"/>):
    /// спершу стани аркушів (<c>UPDLOCK, HOLDLOCK</c> по <c>DocumentId</c>), потім
    /// рядок документа (<c>UPDLOCK</c>). Перше не дає паралельному поданню
    /// вставити чи змінити стан аркуша, доки правка не зафіксована, — тобто
    /// подання або бачить уже нову шапку, або правка бачить уже поданий аркуш і
    /// відмовляє. Друге серіалізує дві правки шапки між собою (звірка версії й
    /// запис — атомарні).
    ///
    /// ⛔ Що було: спершу документ, потім стани — і це дедлок (1205,
    /// <c>DocumentLockOrderDeadlockTests</c>). Правка тримала U на документі й
    /// чекала на стан, який тримає подання чи видалення; ті, своєю чергою,
    /// чекали на документ: видалення — прямо (<c>DELETE doc.Document</c> після
    /// станів), подання — через перевірку ключа <c>FK_ApprEvent_Doc</c> (S),
    /// що стає в чергу за винятковим очікувачем на документі (дотик від правки
    /// комірки будь-якого аркуша; під оптимізованим блокуванням <c>UPDATE</c>
    /// чекає одразу в X). Колишній рядок «правкам комірок ні те, ні те не
    /// заважає» був хибним: дотик документа — теж учасник циклу.
    ///
    /// ⚠ Тепер правка, що чекає на стани, не тримає нічого на документі, і
    /// подання, видалення й дотики проходять повз неї.
    ///
    /// ⚠ Дві правки шапки серіалізує вже діапазон <c>HOLDLOCK</c> по
    /// <c>DocumentId</c> (мутація «без <c>UPDLOCK</c> на документі» лишала
    /// одночасний тест зеленим, «без обох» — червоним). <c>UPDLOCK</c> на
    /// документі лишається свідомо: він не залежить від того, чи є в документа
    /// рядки стану й індекс під діапазон.
    /// </remarks>
    private async Task<int> PersistAsync(
        long documentId,
        Domain.Entities.Documents.Project project,
        AccessProfile profile,
        string baseVersion,
        Dictionary<int, Domain.ValueObjects.DocumentHeaderValueData> requested,
        Dictionary<int, string> codeById,
        IReadOnlyDictionary<int, HeaderFieldDef> fieldsById,
        int userId,
        CancellationToken ct,
        TemplateVersionSnapshot? snapshot = null,
        int? ownerUserId = null)
    {
        var facts = await workflowFacts.LockWorkflowFactsAsync(documentId, ct).ConfigureAwait(false);
        _ = await documentLock.FindForUpdateAsync(documentId, ct).ConfigureAwait(false);

        // The same values again change nothing, so there is nothing to refuse.
        var stored = await headers.GetValuesAsync(documentId, ct).ConfigureAwait(false);
        if (string.Equals(HeaderVersion.Of(stored), baseVersion, StringComparison.OrdinalIgnoreCase)
            && requested.All(pair => Same(stored.GetValueOrDefault(pair.Key), pair.Value)))
        {
            return 0;
        }

        // The header belongs to every month of the document.
        var states = await HeaderApprovalRule.InForceAsync(documents, documentId, facts.SheetStates, ct).ConfigureAwait(false);
        await HeaderApprovalRule
            .EnsureNoApprovedMonthAsync(access, documents, metadata, profile, documentId, states, _ => true, periods, ct).ConfigureAwait(false);

        // ⛔ Причина відмови не називає стан (і наявність) схованого від читача аркуша: найсуворіший
        // стан рахується по видимих, а схований поданий/погоджений аркуш дає ту саму загальну
        // «подано» (Submitted), без розрізнення Submitted/Approved.
        var hidden = await DocumentSheetVisibility
            .HiddenStatesAsync(access, profile, documentId, states, ct).ConfigureAwait(false);
        var strictest = Strictest(states.Except(hidden));
        if (strictest == DocumentStatus.Draft && hidden.Any(s => s.Status is DocumentStatus.Submitted or DocumentStatus.Approved))
        {
            strictest = DocumentStatus.Submitted;
        }

        EnsureEditable(profile, project, strictest, ownerUserId, documentId);

        // ⚠ Прочитано ПІСЛЯ блокування (вище): під RCSI знімок береться на початку
        // оператора, тож той оператор бачить правку, яка зафіксувалася, поки
        // ми чекали на UPDLOCK.
        var current = stored;
        var actual = HeaderVersion.Of(current);
        if (!string.Equals(actual, baseVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new ConcurrencyConflictException(
                ErrorCodes.DocumentSubmitted,
                $"Шапку документа {documentId} змінили після того, як її прочитали.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-DOC-0409.headerStale",
                    ["version"] = actual,
                });
        }

        // ⚠ Лише справді змінені поля: запис «того самого» не лишає ні рядка
        // в журналі, ні перерахунку, ні нової дати зміни документа.
        var changes = requested
            .Where(pair => !Same(current.GetValueOrDefault(pair.Key), pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value);

        if (changes.Count == 0)
        {
            return 0;
        }

        await EnsureLookupEntriesUsableAsync(project, access.ForChoosingIn(profile, documentId), changes, fieldsById, ct).ConfigureAwait(false);
        await EnsureHeaderPermitCoversDataAsync(documentId, project, profile, changes, fieldsById, snapshot, ct).ConfigureAwait(false);

        var now = clock.UtcNow;
        await headers.SaveValuesAsync(documentId, changes, ct).ConfigureAwait(false);
        await documents.TouchAsync(documentId, userId, now, ct).ConfigureAwait(false);

        var fields = changes
            .OrderBy(pair => codeById.GetValueOrDefault(pair.Key, string.Empty), StringComparer.Ordinal)
            .Select(pair => new
            {
                code = codeById.GetValueOrDefault(pair.Key, string.Empty),
                oldValue = HeaderVersion.AuditText(current.GetValueOrDefault(pair.Key)),
                newValue = HeaderVersion.AuditText(pair.Value),
            })
            .ToList();

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                now, EventType, TargetUserId: null, TargetRoleId: null,
                System.Text.Json.JsonSerializer.Serialize(new { documentId, projectId = project.Id, fields }),
                userId, currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        await uow.SaveChangesAsync(ct).ConfigureAwait(false);
        return changes.Count;
    }

    /// <summary>
    /// PS-P1D (D-11): поле шапки <c>Lookup</c> (наприклад, <c>Permit</c>) не бере запис, якого пікер не
    /// пропонує: чужий довідник, видалений, вимкнений чи нечинний жодного дня звітного вікна документа.
    /// </summary>
    /// <remarks>
    /// ⛔ Дзеркало <c>PatchCellsHandler.CheckLookupStandings</c> (<c>C7</c>), код <c>ECR-HDR-4223</c>.
    /// Доти шапка перевіряла лише існування запису (D-12), тож дозвіл із закінченим строком лягав у шапку.
    ///
    /// ⚠ Дата чинності — не «сьогодні» і не кінець періоду (у шапки періоду немає), а ВІКНО проєкту
    /// <c>[PeriodStart, PeriodEnd]</c>: запис придатний, якщо чинний бодай один день вікна — той самий
    /// відрізковий принцип, що в ФВ-5.20 (дозвіл, чинний до 15 червня, червень покриває). «Сьогодні»
    /// відхиляло б дозвіл, чинний увесь минулий звітний рік, при внесенні шапки документа за цей рік.
    ///
    /// ⚠ Перевіряються лише ЗМІНЕНІ поля (<paramref name="changes"/> уже без незмінених): запис, що став
    /// нечинним ПІСЛЯ вибору, не блокує правку інших полів — повтор того самого не є новим вибором.
    /// Очищення поля сюди не потрапляє (порожнє значення відхиляє <c>ValidateValue</c> для обов'язкового).
    /// </remarks>
    private async Task EnsureLookupEntriesUsableAsync(
        Domain.Entities.Documents.Project project,
        AccessProfile profile,
        Dictionary<int, Domain.ValueObjects.DocumentHeaderValueData> changes,
        IReadOnlyDictionary<int, HeaderFieldDef> fieldsById,
        CancellationToken ct)
    {
        var lookups = changes
            .Where(pair => pair.Value.ValueRegistryEntryId is not null && fieldsById.ContainsKey(pair.Key))
            .Select(pair => (Field: fieldsById[pair.Key], EntryId: pair.Value.ValueRegistryEntryId!.Value))
            .ToList();

        if (lookups.Count == 0)
        {
            return;
        }

        var standings = (await registries
                .FindEntryStandingsAsync([.. lookups.Select(l => l.EntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(standing => standing.Id);

        var windowEnd = project.PeriodEnd.AddDays(1);

        await Permits.Groups.LookupTargetMatcher.EnsureFreshOnMismatchAsync(
            groups,
            lookups
                .Where(l => standings.ContainsKey(l.EntryId))
                .Select(l => (l.Field.LookupRegistryDefId, standings[l.EntryId].RegistryDefId)),
            ct).ConfigureAwait(false);

        foreach (var (field, entryId) in lookups.OrderBy(l => l.Field.Code, StringComparer.Ordinal))
        {
            // Немає запису чи він з чужого довідника — це вже відхилив D-12/N1-08 (`ECR-HDR-0422`) до транзакції.
            if (!standings.TryGetValue(entryId, out var standing))
            {
                continue;
            }

            // ⚠ N1-08: чужий довідник до сюди не доходить (відхилено вище як `lookupEntryMissing`, щоб не розкривати,
            // чи існує запис у чужому довіднику); гілка `foreignRegistry` лишається другим рубежем.
            var messageKey =
                field.LookupRegistryDefId is not null
                && !Permits.Groups.LookupTargetMatcher.Belongs(groups, profile, field.LookupRegistryDefId, standing.RegistryDefId, project.Id)
                    ? "err.ECR-HDR-4223.foreignRegistry"
                : standing.IsDeleted ? "err.ECR-HDR-4223.deletedEntry"
                : !standing.IsActive ? "err.ECR-HDR-4223.inactiveEntry"
                : !new Domain.ValueObjects.ValidityWindow(standing.ValidFrom, standing.ValidTo)
                    .OverlapsSegment(project.PeriodStart, windowEnd) ? "err.ECR-HDR-4223.entryNotValidInWindow"
                : null;

            if (messageKey is null)
            {
                continue;
            }

            throw new BusinessRuleException(
                ErrorCodes.HeaderEntryNotUsable,
                $"Запис довідника {entryId}, обраний для поля шапки «{field.Code}», не можна використати ({messageKey}).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = messageKey,
                    ["headerFieldCode"] = field.Code,
                    ["windowFrom"] = project.PeriodStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["windowTo"] = project.PeriodEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                });
        }
    }

    /// <summary>
    /// Rule (h1), human 08.11, Contract tab: a permit picked in a header field must cover every month the document holds
    /// data in. Refusal — <c>ECR-HDR-4223</c> (the header entry is not usable) with <c>permitNotCoveringMonths</c>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Permit-type field: its target is a published permit type header or a permit group (the same test as for sheet
    /// columns, <c>PatchCellsHandler.PermitColumnIdsAsync</c>). A permit without a validity window covers everything —
    /// no read of the document's data then.
    /// </para>
    /// <para>
    /// ⚠ Tables with their own permit column are left out: their rows answer to their own permit (rule h2), so a water
    /// permit row does not make the contract's air permit cover January.
    /// </para>
    /// <para>
    /// Only CHANGED fields reach here (<paramref name="changes"/>): a permit that stopped covering after it was chosen
    /// does not block editing other header fields — the Issues check (h4) lists it instead.
    /// </para>
    /// </remarks>
    private async Task EnsureHeaderPermitCoversDataAsync(
        long documentId,
        Domain.Entities.Documents.Project project,
        AccessProfile profile,
        Dictionary<int, Domain.ValueObjects.DocumentHeaderValueData> changes,
        IReadOnlyDictionary<int, HeaderFieldDef> fieldsById,
        TemplateVersionSnapshot? snapshot,
        CancellationToken ct)
    {
        if (permitTargets is null || dataMonths is null || snapshot is null)
        {
            return;
        }

        var picked = changes
            .Where(pair => pair.Value.ValueRegistryEntryId is not null
                           && fieldsById.TryGetValue(pair.Key, out var f) && f.LookupRegistryDefId is not null)
            .Select(pair => (Field: fieldsById[pair.Key], EntryId: pair.Value.ValueRegistryEntryId!.Value))
            .ToList();

        if (picked.Count == 0)
        {
            return;
        }

        var isPermitTarget = await Permits.Validity.PermitTargets.LoadAsync(permitTargets, ct).ConfigureAwait(false);

        var permitPicks = picked.Where(p => isPermitTarget(p.Field.LookupRegistryDefId!.Value)).ToList();
        if (permitPicks.Count == 0)
        {
            return;
        }

        var entries = (await registries
                .FindEntriesByIdsAsync([.. permitPicks.Select(p => p.EntryId).Distinct()], ct)
                .ConfigureAwait(false))
            .ToDictionary(e => e.Id);

        var windowed = permitPicks
            .Where(p => entries.TryGetValue(p.EntryId, out var e) && (e.ValidFrom is not null || e.ValidTo is not null))
            .OrderBy(p => p.Field.Code, StringComparer.Ordinal)
            .ToList();
        if (windowed.Count == 0)
        {
            return;
        }

        var ownPermitTables = snapshot.Sheets
            .SelectMany(s => s.Tables)
            .Where(t => t.Columns.Any(c => !c.IsDeleted && c.DataType == CellDataType.Lookup
                                           && c.LookupRegistryDefId is { } target && isPermitTarget(target)))
            .Select(t => t.Id)
            .ToList();

        // All the data counts, also what is closed to the author: otherwise the permit is saved and the sheet cannot be submitted.
        var months = await dataMonths.DocumentMonthsWithDataAsync(documentId, ownPermitTables, ct).ConfigureAwait(false);
        if (months.Count == 0)
        {
            return;
        }

        foreach (var (field, entryId) in windowed)
        {
            var entry = entries[entryId];
            var uncovered = Permits.Validity.PermitMonthCoverage.Uncovered(entry.ValidFrom, entry.ValidTo, months);
            if (uncovered.Count == 0)
            {
                continue;
            }

            var permit = PatchCellsHandler.PermitName(entry, currentUser.Language);
            var validity = Permits.Validity.PermitMonthCoverage.DescribeValidity(entry.ValidFrom, entry.ValidTo);

            // ⛔ S6: a month is named only when the author sees data in it; the others are «…».
            var seen = await SeenDataMonthsAsync(dataMonths, documentId, project, profile, uncovered, ownPermitTables, ct)
                .ConfigureAwait(false);
            var named = seen.Count == 0
                ? null
                : Permits.Validity.PermitMonthCoverage.DescribeMonths(seen, currentUser.Language);
            var anyHidden = seen.Count < uncovered.Count;
            var monthsText = NamedMonths.WithHidden(named, anyHidden);
            var messageKey = anyHidden
                ? "err.ECR-HDR-4223.permitNotCoveringMonthsHidden"
                : "err.ECR-HDR-4223.permitNotCoveringMonths";

            throw new BusinessRuleException(
                ErrorCodes.HeaderEntryNotUsable,
                $"Дозвіл «{permit}» ({validity}) у полі шапки «{field.Code}» не покриває місяців з даними: {monthsText}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = messageKey,
                    ["headerFieldCode"] = field.Code,
                    ["permit"] = permit,
                    ["validity"] = validity,
                    ["months"] = monthsText,
                });
        }
    }

    /// <summary>Of the months with data, those in which the author sees data: by the limits of the month itself, not of the document.</summary>
    /// <remarks>Reads only on the way to a refusal, and once for the months with the same limits.</remarks>
    private async Task<IReadOnlyList<DateOnly>> SeenDataMonthsAsync(
        IPermitDataMonthsReader reader,
        long documentId,
        Domain.Entities.Documents.Project project,
        AccessProfile profile,
        IReadOnlyList<DateOnly> months,
        IReadOnlyCollection<int> ownPermitTables,
        CancellationToken ct)
    {
        if (!DocumentSheetVisibility.HasRestrictions(profile))
        {
            return months;
        }

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var byLimits = new Dictionary<string, (DocumentReadScope Limits, List<DateOnly> Months)>(StringComparer.Ordinal);
        foreach (var month in months)
        {
            // The period of the project the month lies in; a month without one is not seen.
            var period = project.Periods.FirstOrDefault(
                p => p.PeriodStart <= month.AddMonths(1).AddDays(-1) && p.PeriodEnd >= month);
            if (period is null)
            {
                continue;
            }

            var limits = scope.InPeriod(period.Key);
            var key = $"{string.Join(',', limits.HiddenTableIds())}|{string.Join(',', limits.HiddenColumnIds())}";
            if (!byLimits.TryGetValue(key, out var group))
            {
                byLimits[key] = group = (limits, []);
            }

            group.Months.Add(month);
        }

        var seen = new List<DateOnly>();
        foreach (var (limits, ofLimits) in byLimits.Values)
        {
            var withData = await reader
                .DocumentMonthsWithDataAsync(
                    documentId, [.. ownPermitTables.Concat(limits.HiddenTableIds()).Distinct()], ct, limits.HiddenColumnIds())
                .ConfigureAwait(false);
            seen.AddRange(ofLimits.Where(withData.Contains));
        }

        return [.. seen.Order()];
    }

    /// <summary>
    /// Рішення «чи можна правити шапку» — <see cref="EditRules.CanEdit"/> на
    /// рівні проєкту (без аркуша, таблиці й колонки).
    /// </summary>
    /// <param name="profile">Профіль прав.</param>
    /// <param name="project">Проєкт документа разом із періодами.</param>
    /// <param name="sheetStatus">Найсуворіший стан аркуша × період документа.</param>
    /// <param name="documentOwnerUserId">✎ P-1129-ACCESS: власник документа (режим власника — гранти лише у власному).</param>
    /// <param name="documentId">The document.</param>
    internal static void EnsureEditable(
        AccessProfile profile, Domain.Entities.Documents.Project project, DocumentStatus sheetStatus, int? documentOwnerUserId,
        long documentId)
    {
        // ⚠ Шапка не належить періоду: закритий рік (усі періоди Closed)
        // замикає її, окремий закритий місяць — ні (див. remarks класу).
        var periodState = project.Periods.Count > 0 && project.Periods.All(p => p.State == PeriodState.Closed)
            ? PeriodState.Closed
            : PeriodState.Open;

        var decision = EditRules.CanEdit(profile, new CellAccessContext(
            project.Id, SheetDefId: 0, TableDefId: 0, ColumnDefId: 0,
            project.Status, project.IsArchiving, periodState,
            sheetStatus, ColumnIsComputed: false, ColumnIsReadOnly: false, RowIsReadOnly: false)
        {
            DocumentOwnerUserId = documentOwnerUserId,
            DocumentId = documentId,
        });

        if (decision.IsAllowed)
        {
            return;
        }

        if (decision.Reason is EditDenyReason.NoGrant or EditDenyReason.InsufficientGrantLevel)
        {
            // ⚠ Той самий код і ключ, що й перевірка гранта вище: для
            // користувача «немає гранта» — одна відмова, хоч би хто її спіймав.
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"No write grant on project {project.Id}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.noProjectWriteGrant",
                    ["projectId"] = project.Id.ToString(CultureInfo.InvariantCulture),
                });
        }

        throw Locked(decision.Reason);
    }

    /// <summary>A field without a row and a field stored as empty are the same: no value.</summary>
    private static bool Same(Domain.ValueObjects.DocumentHeaderValueData? stored, Domain.ValueObjects.DocumentHeaderValueData requested)
        => Equals(stored ?? Domain.ValueObjects.DocumentHeaderValueData.Empty, requested);

    /// <summary>The refusal for a state of the document; approved months have one of their own (<see cref="HeaderApprovalRule"/>).</summary>
    internal static AccessDeniedException Locked(EditDenyReason reason)

        // ⚠ Код — той самий, що для комірок поданого аркуша (`ECR-ACCS-0403` із
        // `reason`); відрізняє лише ключ тексту: «комірок у батчі» тут немає.
        => new(
            "ECR-ACCS-0403",
            $"Шапку документа не можна змінити: {reason}.",
            new Dictionary<string, object?>
            {
                ["messageKey"] = "err.ECR-ACCS-0403.headerLocked",
                ["reason"] = reason.ToString(),
            });

    /// <summary>Найсуворіший стан серед аркуш × період: <c>Approved</c> над <c>Submitted</c> над рештою.</summary>
    private static DocumentStatus Strictest(IEnumerable<Domain.Entities.Workflow.ApprovalState> states)
    {
        var result = DocumentStatus.Draft;
        foreach (var state in states)
        {
            if (state.Status == DocumentStatus.Approved)
            {
                return DocumentStatus.Approved;
            }

            if (state.Status == DocumentStatus.Submitted)
            {
                result = DocumentStatus.Submitted;
            }
        }

        return result;
    }

    /// <summary>
    /// Повний перерахунок документа за кожен період, куди перерахунок має право
    /// писати (<see cref="Calculations.RecalculationWritePolicy"/>).
    /// </summary>
    /// <remarks>
    /// ⚠ Поданих аркушів тут немає за побудовою — інакше правку відхилило б
    /// <see cref="EnsureEditable"/>; закриті періоди ПОЗА вікном проєкту відсіює правило (✎ recalc-window, рішення людини
    /// 12.12: у вікні закритий для вводу місяць перераховується; стан вікна — чинний, через <see cref="IPeriodStore"/>), а
    /// <c>Scheduled</c> пропускається, бо даних там ще немає. Сама задача
    /// перевіряє те саме правило вдруге на шляху запису.
    ///
    /// ⚠ Ціль витіснення — та сама пара «документ × період», що в
    /// <see cref="RecalculateDocumentHandler"/>: дві задачі над тим самим
    /// перемикали б актуальність прогону навперегін.
    /// </remarks>
    /// <returns>Поставлені задачі з їхніми періодами (B35 W-2) — у порядку періодів.</returns>
    private async Task<IReadOnlyList<HeaderRecalculationJobDto>> EnqueueRecalculationAsync(
        IReadOnlyList<CalculationTarget> months, int userId, bool mayPreempt, CancellationToken ct)
    {
        var queued = new List<HeaderRecalculationJobDto>();
        foreach (var (documentId, period) in months)
        {
            var target = RecalculateDocumentHandler.TargetOf(documentId, period);
            var payload = new
            {
                DocumentId = documentId,
                PeriodKey = period.Value,
                TriggeredByUserId = (int?)userId,
                SheetDefId = (int?)null,
            };

            var jobId = mayPreempt
                ? await jobs.EnqueueExclusiveAsync<IRecalculationJob>(target, payload, ct, userId).ConfigureAwait(false)
                : await jobs.EnqueueCoalescedAsync<IRecalculationJob>(target, payload, ct, userId).ConfigureAwait(false);

            // ⚠ Порожній id адресував би `GET /jobs/` (перелік під System.ViewHealth) — такого клієнту не віддаємо.
            if (!string.IsNullOrEmpty(jobId))
            {
                queued.Add(new HeaderRecalculationJobDto(jobId, period.Value));
            }
        }

        return queued;
    }

    /// <summary>The months of the document that a recalculation may write, in their order.</summary>
    private async Task<IReadOnlyList<CalculationTarget>> RecalculatedMonthsAsync(
        long documentId, Domain.Entities.Documents.Project project, CancellationToken ct)
    {
        var window = await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
        return
        [
            .. project.Periods
                .Where(p => p.State != PeriodState.Scheduled
                            && Calculations.RecalculationWritePolicy.Check(window, p.State, hasSubmittedSheets: false)
                            == Calculations.RecalculationWriteDenial.None)
                .OrderBy(p => p.PeriodKeyValue)
                .Select(p => new CalculationTarget(documentId, p.Key)),
        ];
    }
}
