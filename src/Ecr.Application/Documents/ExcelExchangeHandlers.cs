// src/Ecr.Application/Documents/ExcelExchangeHandlers.cs
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;

namespace Ecr.Application.Documents;

/// <summary>
/// Експорт документа у <c>.xlsx</c>. Право <c>Document.Export</c>.
/// </summary>
/// <remarks>
/// ⚠ Обробник **ставить задачу в чергу**, а не будує книгу. Бюджет експорту —
/// 10 с p95 (tz/08 §8.2), і це середнє: книга на 500×60×12 будується довше за
/// будь-який розумний HTTP-таймаут. Синхронний експорт працював би на
/// демонстрації і відвалювався б у останній день періоду, коли його
/// запускають усі одразу.
///
/// ⛔ S20 (аудит безпеки): замовлення експорту — подія <see cref="EventType"/>
/// у журналі безпеки: хто, який документ, формат і межі S6 — лише КІЛЬКІСТЬ
/// прихованих таблиць і колонок, без назв (назви прихованого — те саме, що
/// приховано). Доти вивантаження документа цілком не лишало сліду.
/// </remarks>
public sealed class ExportDocumentHandler(
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAuditWriter audit,
    Ecr.Domain.Abstractions.IClock clock,
    // ✎ Q-17: колонки з іншим власником, період якого поза областю ролі замовника, не вивантажуються (як приховані).
    // Необов'язкові лише заради тестів, що конструюють обробник вручну.
    IMetadataCache? metadata = null,
    IMonthColumnRouter? monthRouter = null,
    // X-1 (аудит 2026-11): назва, File Number і періодичність — для людського імені файлу. `null` — ім'я за id.
    IDocumentStore? documents = null,
    // ⛔ S-2 (аудит 17.12): період має бути в проєкті документа ДО постановки задачі (`DocumentPeriodGuard`). Необов'язковий
    // лише заради тестів, що конструюють обробник вручну; у контейнері розв'язується завжди.
    IPeriodStore? periods = null)
{
    /// <summary>Право на експорт (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.Export";

    /// <summary>Тип події в <c>aud.SecurityEvent</c>.</summary>
    public const string EventType = "DocumentExportRequested";

    /// <summary>Ставить експорт у чергу.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="options">Режим експорту.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Ідентифікатор задачі для опитування стану.</returns>
    /// <param name="format"><c>xlsx</c> (типово), <c>csv</c> або <c>json</c> — ФВ-4.2.</param>
    public async Task<string> HandleAsync(
        long documentId, ExcelExportOptions options, CancellationToken ct, string? format = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        var normalized = DocumentExportFormat.Normalize(format)
            ?? throw new Errors.BusinessRuleException(
                Ecr.Domain.Errors.ErrorCodes.RequestInvalid,
                $"Невідомий формат експорту «{format}»: xlsx, csv або json.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.exportFormatUnknown",
                    ["format"] = format,
                });

        // ⛔ І ГРАНТ на проєкт (`A7-55`). Експорт віддає документ ЦІЛКОМ —
        // усі числа, підписи й одиниці. Функціональне право каже «цей
        // користувач узагалі вивантажує документи»; грант каже, ЯКІ. Без
        // другої перевірки право `Document.Export`, видане роллю `DataEntry`,
        // відкривало б будь-який проєкт.
        // ⛔ B-08: невидимий документ — 404, як неіснуючий (`DocumentVisibility`).
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        // ⛔ S6 (ФВ-6.6): заборона на аркуш, таблицю й колонку діє й на
        // вивантаження. Задача в черзі не знає користувача, тож межі читання
        // рахуються ТУТ, з профілю, і їдуть у завданні. Перезаписуються завжди —
        // що б не прийшло від викликача.
        // ⛔ S-2 (аудит 17.12, CNT-4): ключ — з запиту, а задача заводить екземпляри таблиць, рядки дозволів і перерахунок
        // для будь-якого ключа. Невірний ключ — 422, періоду немає в проєкті документа — 404 «періоду немає», як в імпорті;
        // обидва ДО постановки задачі. Після перевірки видимості: невидимий документ так само 404 документа.
        var exportPeriod = Ecr.Domain.ValueObjects.PeriodKey.Parse(options.PeriodKey);
        await DocumentPeriodGuard.RequireAsync(periods, documentId, options.PeriodKey, ct).ConfigureAwait(false);

        var anyPeriodScope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var readable = anyPeriodScope.InPeriod(exportPeriod);

        // ✎ AN-137 (S18, прохід C): період ПОЗА областю читача (жодна таблиця документа не читається в цьому періоді) -
        // та сама відповідь, що й для невидимого документа/прихованої таблиці у `GetTableSliceHandler`
        // (`DocumentVisibility.DocumentNotFound`), а не 202 і порожня книга: інакше експорт розкривав би, що період існує.
        var tableIds = readable.TableIds();
        if (tableIds.Count > 0 && readable.HiddenTableIds().Count == tableIds.Count)
        {
            throw DocumentVisibility.DocumentNotFound(documentId);
        }

        // ✎ Q-17: значення колонки з чужим власником віддає ВЛАСНИК, тож його період теж має бути в області ролі.
        var ownerBlocked = await OwnerScopeMask
            .BlockedColumnIdsAsync(monthRouter, metadata, anyPeriodScope, documentId, exportPeriod, ct)
            .ConfigureAwait(false);

        options = options with
        {
            HiddenTableDefIds = readable.HiddenTableIds(),
            HiddenColumnDefIds = ownerBlocked.Count == 0
                ? readable.HiddenColumnIds()
                : [.. readable.HiddenColumnIds().Union(ownerBlocked)],
            NamedMonths = Security.NamedMonths.For(anyPeriodScope, exportPeriod),
            TellsOutOfDate = !anyPeriodScope.DependsOnPeriod && ownerBlocked.Count == 0
                             && !DocumentSheetVisibility.Restricts(profile, readable),
        };

        // ⚠ Ідентифікатор файлу створюється ТУТ і йде в завданні. Ключ
        // сховища не може дорівнювати jobId: той повертає черга вже після
        // постановки, а задача має знати, куди класти результат, до запуску.
        var exportId = Guid.NewGuid().ToString("N");

        // X-1: ім'я файлу — ТУТ, бо тут відомі документ, період і мова замовника; задача і завантаження їх не мають.
        string? fileBaseName = null;
        if (documents is not null
            && await documents.FindAsync(documentId, new PeriodKeyFilter(null), ct).ConfigureAwait(false) is { } summary)
        {
            fileBaseName = ExportFileName.ForDocument(
                summary.BusinessKey, summary.NameL10n?.Get(options.Language), options.PeriodKey, summary.PeriodKind);
        }

        // ⚠ `createdByUserId` — щоб автор прочитав стан ВЛАСНОЇ задачі без
        // System.ViewHealth (Q-156). CSV/JSON ідуть ТІЄЮ САМОЮ задачею, що й
        // xlsx: той самий прогрес, `exportId` і завантаження.
        // ⛔ S6: замовник їде й у завданні — задача кладе файл під ним, і
        // завантажити його може лише він (`DownloadExportHandler`): межі
        // читання в файлі — ЙОГО межі, а не того, хто дізнався `exportId`.
        var requestedBy = currentUser.UserId ?? profile.UserId;

        var jobId = await jobs
            .EnqueueAsync<IExcelExportJob>(
                new ExcelExportTask(documentId, options, exportId, normalized, requestedBy, fileBaseName), ct, currentUser.UserId)
            .AskedByAsync(jobs, currentUser.UserId, ct)
            .ConfigureAwait(false);

        // ⚠ ПІСЛЯ постановки: запис «експорт замовлено» без задачі в черзі
        // брехав би про вивантаження, якого не буде.
        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow,
                EventType,
                TargetUserId: null,
                TargetRoleId: null,
                System.Text.Json.JsonSerializer.Serialize(new
                {
                    documentId,
                    format = normalized,
                    periodKey = options.PeriodKey,
                    jobId,
                    hiddenTableCount = options.HiddenTableDefIds?.Count ?? 0,
                    hiddenColumnCount = options.HiddenColumnDefIds?.Count ?? 0,
                }),
                requestedBy,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);

        return jobId;
    }
}

/// <summary>Завдання на експорт.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="Options">Режим експорту разом із періодом.</param>
/// <param name="ExportId">Ключ, під яким задача покладе готову книгу.</param>
/// <param name="Format">Формат; <c>null</c> у завданнях, поставлених до ФВ-4.2, — це xlsx.</param>
/// <param name="RequestedByUserId">
/// Хто замовив експорт — S6: лише він і завантажить готовий файл
/// (<see cref="DownloadExportHandler"/>). <c>null</c> лише в завданні,
/// поставленому до цієї правки; така задача відмовляє, а не кладе файл,
/// який не має власника.
/// </param>
/// <param name="FileBaseName">
/// X-1: основа імені файлу без розширення (<see cref="ExportFileName.ForDocument"/>); <c>null</c> — завдання до X-1.
/// </param>
public sealed record ExcelExportTask(
    long DocumentId, ExcelExportOptions Options, string ExportId, string? Format = DocumentExportFormat.Xlsx,
    int? RequestedByUserId = null, string? FileBaseName = null)
{
    /// <summary>
    /// Книга огляду «Calculation results — усі місяці року» замість книги документа; <c>null</c> — експорт документа.
    /// </summary>
    public CalculationYear.CalculationYearExportSpec? CalcResults { get; init; }
}

/// <summary>
/// Попередній перегляд імпорту. Право <c>Document.Import</c>.
/// </summary>
/// <remarks>
/// ⛔ Перегляд — не «зручність», а частина механізму (ФВ-4.3): імпорт без
/// нього непомітно перезаписує чужу роботу. Тому окремий обробник, окреме
/// право і окремий крок.
/// </remarks>
public sealed class PreviewImportHandler(
    IExcelImporter importer,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на імпорт (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.Import";

    /// <summary>Будує diff без застосування.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="file">Книга.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ Q-178 (аудит фази 2, авторизація). Узгоджено з патерном
    /// <see cref="ExportDocumentHandler"/> (`A7-55`): глобальне право —
    /// це «користувач узагалі імпортує», грант на документ — «У ЦЕЙ».
    /// Фактичний захист комірок уже був глибше (`ExcelImporter.PreviewAsync`
    /// → `CanEditSliceAsync` на кожен блок), але вхідна перевірка тепер є
    /// й тут — заради того самого дизайну, що й в експорту, а не тому, що
    /// без неї була доведена діра.
    /// </remarks>
    public async Task<ImportPreview> HandleAsync(long documentId, Stream file, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ B-08: невидимий документ — 404, як неіснуючий (`DocumentVisibility`).
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        // ⛔ PSS-25 (клас PT-8): перегляд імпорту повертає ПОТОЧНІ значення комірок (`OldValue`), застосування діє над ними;
        // тож, як і запис комірок, вимагають ще й `Document.View` у проєкті документа, а не лише `Document.Import`.
        await DocumentVisibility.RequirePermissionAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);

        // ⚠ Синхронно, попри розмір файлу: користувач стоїть над результатом і
        // без нього не може зробити наступний крок. Перегляд у фоні означав би
        // опитування задачі заради того, щоб побачити перелік змін.
        return await importer.PreviewAsync(documentId, file, ct).ConfigureAwait(false);
    }
}

/// <summary>Застосування раніше переглянутого імпорту. Право <c>Document.Import</c>.</summary>
/// <remarks>
/// ⚠ Директива №11, T10 #45: на відміну від <see cref="ExportDocumentHandler"/>
/// (завжди в чергу), тут поріг — більшість імпортів переглядають і
/// застосовують кілька змінених рядків, і черга додала б лише затримку
/// опитування там, де відповідь готова за долі секунди.
/// </remarks>
public sealed class ApplyImportHandler(
    IExcelImporter importer,
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на імпорт (`02-contracts.md` §9).</summary>
    public const string Permission = "Document.Import";

    /// <summary>
    /// Поріг: скільки змінених комірок іще застосовується синхронно.
    /// </summary>
    /// <remarks>
    /// ⚠ Судження (директива №11, T10 #45), не факт із документа. Орієнтир —
    /// вже задокументовані бюджети запису: <c>ICellStore.ApplyAsync</c> обіцяє
    /// p95 &lt; 150 мс на 100 комірок (`ICellStore.cs`), тобто ~1.5 мс/комірку
    /// на СХОДЖЕННІ SQL, без урахування валідації й перерахунку зверху. Дві
    /// тисячі комірок — це вже кілька секунд разом з накладними витратами
    /// PatchCellsHandler на кожну із задіяних таблиць, комфортно нижче
    /// типового тайм-ауту проксі, але досить високо, щоб рідкісна правка
    /// кількох рядків (типовий випадок) не потрапляла в чергу даремно.
    /// </remarks>
    public const int LargeImportThreshold = 2_000;

    /// <summary>
    /// Скільки рядків можна назвати для перезапису (<c>overwriteRows</c>) в одному застосуванні (R1-05).
    /// </summary>
    /// <remarks>
    /// ⛔ Понад це застосування відмовляє <c>422</c>, а не <c>500</c>: великий імпорт іде в чергу, і перелік рядків
    /// їде в її payload (<c>JobQueueLimits.MaxPayloadLength</c> = 524 288 символів) - кілька тисяч рядків його
    /// вичерпують, і постановка падала <c>ArgumentOutOfRangeException</c> без пояснення. Межа збігається зі стелею
    /// змін однієї таблиці перегляду (<c>ImportDiffBuilder.MaxChanges</c>, L6-01).
    /// </remarks>
    public const int MaxOverwriteRows = 5_000;

    /// <summary>Ключ каталогу відмови «рядків для перезапису забагато».</summary>
    public const string TooManyOverwriteRowsKey = "err.ECR-IMP-0422.importTooManyOverwriteRows";

    /// <summary>Застосовує diff — синхронно або, для великого, у черзі.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="previewToken">Токен раніше побудованого diff.</param>
    /// <param name="overwriteRows">
    /// ✎ AN-114 (D-338): рядки, які людина свідомо перезаписує поверх чужих правок,
    /// зроблених після експорту; <c>null</c> — поведінка AN-103.
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ Q-178, той самий патерн, що й <see cref="PreviewImportHandler"/>
    /// вище і <see cref="ExportDocumentHandler"/>.
    /// <para>
    /// ⛔ D-134 (T10 #45): без порогу великий імпорт застосовувався б
    /// синхронно завжди, і запит блокувався б доти, доки
    /// <c>PatchCellsHandler</c> не пройде кожну зі змінених таблиць —
    /// секунди чи десятки секунд утримання HTTP-з'єднання й потоку на
    /// операцію, для якої вже є готовий шлях у чергу (як і в експорту).
    /// </para>
    /// </remarks>
    public async Task<ImportApplyResult> HandleAsync(
        long documentId, string previewToken, IReadOnlyList<ImportOverwriteRow>? overwriteRows, CancellationToken ct)
    {
        var profile = await Security.PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ B-08: невидимий документ — 404, як неіснуючий (`DocumentVisibility`).
        await DocumentVisibility.RequireVisibleAsync(access, profile, documentId, Permission, ct).ConfigureAwait(false);

        // ⛔ PSS-25 (клас PT-8): перегляд імпорту повертає ПОТОЧНІ значення комірок (`OldValue`), застосування діє над ними;
        // тож, як і запис комірок, вимагають ще й `Document.View` у проєкті документа, а не лише `Document.Import`.
        await DocumentVisibility.RequirePermissionAsync(access, profile, documentId, "Document.View", ct).ConfigureAwait(false);

        // ⛔ R1-05: межа - ДО читання плану й постановки в чергу (див. `MaxOverwriteRows`).
        if (overwriteRows is { Count: > MaxOverwriteRows })
        {
            throw new BusinessRuleException(
                "ECR-IMP-0422",
                $"More than {MaxOverwriteRows} rows are marked for overwrite: nothing was applied.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = TooManyOverwriteRowsKey,
                    ["maxRows"] = MaxOverwriteRows.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        var pendingCount = await importer
            .CountPendingChangesAsync(documentId, previewToken, overwriteRows, ct).ConfigureAwait(false);

        if (pendingCount > LargeImportThreshold)
        {
            // ⛔ F-01: автор — у завданні. Задача виконується поза HTTP-запитом,
            // і без нього запис комірок бачив «анонімного» користувача та падав
            // на `ECR-AUTH-0401` щоразу, не застосувавши нічого.
            var actor = new JobActor(
                currentUser.UserId ?? profile.UserId,
                currentUser.UserName,
                currentUser.Language,
                [.. currentUser.GroupSids],
                currentUser.CorrelationId);

            var jobId = await jobs
                .EnqueueAsync<IExcelImportJob>(
                    new ExcelImportTask(documentId, previewToken, actor, overwriteRows), ct, currentUser.UserId)
                .AskedByAsync(jobs, currentUser.UserId, ct)
                .ConfigureAwait(false);

            return ImportApplyResult.Queued(jobId);
        }

        var applied = await importer.ApplyAsync(documentId, previewToken, overwriteRows, ct).ConfigureAwait(false);

        return ImportApplyResult.Applied(applied);
    }

    /// <summary>Застосовує diff без перезапису конфліктних рядків (AN-103).</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="previewToken">Токен раніше побудованого diff.</param>
    /// <param name="ct">Скасування.</param>
    public Task<ImportApplyResult> HandleAsync(long documentId, string previewToken, CancellationToken ct)
        => HandleAsync(documentId, previewToken, null, ct);
}

/// <summary>Результат застосування імпорту: синхронно ГОТОВО, або в ЧЕРЗІ.</summary>
/// <remarks>
/// ⚠ Рівно одне з двох полів не <c>null</c> — конструктори приховані навмисно
/// (директива №11, T10 #45): виклик через <see cref="Applied"/>/<see cref="Queued"/>
/// не дає зібрати запис, у якому «застосовано» й «у черзі» правдиві одночасно.
/// </remarks>
public sealed record ImportApplyResult
{
    private ImportApplyResult(PatchCellsResponse? response, string? jobId)
    {
        Response = response;
        JobId = jobId;
    }

    /// <summary>Результат синхронного застосування; <c>null</c> — пішло в чергу.</summary>
    public PatchCellsResponse? Response { get; }

    /// <summary>Ідентифікатор фонової задачі; <c>null</c> — застосовано синхронно.</summary>
    public string? JobId { get; }

    /// <summary>Застосовано синхронно.</summary>
    public static ImportApplyResult Applied(PatchCellsResponse response) => new(response, null);

    /// <summary>Поставлено в чергу — завелике для синхронного шляху.</summary>
    public static ImportApplyResult Queued(string jobId) => new(null, jobId);
}

/// <summary>Завдання застосування великого імпорту у фоні.</summary>
/// <param name="DocumentId">Документ.</param>
/// <param name="PreviewToken">Токен раніше побудованого diff.</param>
/// <param name="Actor">
/// Хто поставив задачу — від його імені вона й пише (F-01); <c>null</c> лише в
/// завданні, поставленому до цієї правки, і таке завдання відмовляє
/// <c>ECR-AUTH-0401</c>, як і досі.
/// </param>
/// <param name="OverwriteRows">
/// ✎ AN-114: рядки, свідомо перезаписані поверх чужих правок; <c>null</c> — немає
/// (і в завданні, поставленому до цієї правки).
/// </param>
public sealed record ExcelImportTask(
    long DocumentId, string PreviewToken, JobActor? Actor = null, IReadOnlyList<ImportOverwriteRow>? OverwriteRows = null);
