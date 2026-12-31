// src/Ecr.Application/Integration/IntegrationHandlers.cs
using System.Globalization;
using System.Text.Json;
using Ecr.Application.Common;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Templates;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Errors;

namespace Ecr.Application.Integration;

/// <summary>
/// Запуск збору для сутності джерела. Право <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// ⛔ Парного «опублікувати в AF» не існує: PI AF — виключно джерело (D-44).
/// <para>
/// Збір ідемпотентний за природним ключем: повторний запуск того самого
/// діапазону не дублює даних (ФВ-11.3). Відмова джерела — не збій операції:
/// діапазон іде в наздоганяння, а прогін завершується.
/// </para>
/// </remarks>
public sealed class CollectFromSourceHandler(
    ICollectionStore sources,
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на керування інтеграцією (`02-contracts.md` §9).</summary>
    public const string Permission = "Integration.Manage";

    /// <summary>Ставить збір у чергу.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="fromUtc">Початок діапазону; <c>null</c> — за розкладом.</param>
    /// <param name="toUtc">Кінець діапазону; <c>null</c> — «зараз».</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Ідентифікатор задачі.</returns>
    /// <exception cref="NotFoundException">Сутності джерела немає або вона вимкнена.</exception>
    /// <exception cref="BusinessRuleException">Проміжок порожній або перевернутий.</exception>
    public async Task<string> HandleAsync(
        int sourceEntityId, DateTime? fromUtc, DateTime? toUtc, CancellationToken ct)
    {
        // ⚠ Права — ПЕРШИМИ: відмова за змістом запиту (422) не має
        // випереджати відмову за правом (403) тому, хто збирати не може.
        var profile = await PermissionCheck
            .RequireAsync(access, currentUser, Permission, ct)
            .ConfigureAwait(false);

        // ⛔ Аудит 2026-09-28, B7. Час без зони (`Unspecified`) і час зі
        // зміщенням (`Local`, у поясі СЕРВЕРА) ішли в задачу як є: Web API
        // перераховував їх у UTC за поясом сервера (`ToUniversalTime`), а
        // покриття писалося за сирими значеннями як UTC — «покрито» те, що не
        // прочитано, і наздоганяння цієї дірки вже не бачить. PiSqlClient
        // узагалі передавав без конверсії, тобто транспорти розходились.
        // Нормалізація — так само, як у `CollectionRunsController`.
        var from = ToUtc(fromUtc);
        var to = ToUtc(toUtc);

        // Перевернутий або порожній проміжок не «виправляється» обміном меж: той,
        // хто його надіслав, помилився в одному з полів.
        if (from is { } start && to is { } end && start >= end)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Проміжок збору порожній: початок {start:O} не раніший за кінець {end:O}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.collectionRunRange",
                    ["from"] = start.ToString("O", CultureInfo.InvariantCulture),
                    ["to"] = end.ToString("O", CultureInfo.InvariantCulture),
                });
        }

        // ⚠ Існування сутності перевіряється ТУТ. Задача, поставлена на
        // неіснуючу сутність, завершилася б помилкою через хвилину, і
        // користувач шукав би причину в джерелі, а не в номері, який щойно
        // ввів.
        var entity = await sources.FindSourceEntityAsync(sourceEntityId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException(
                ErrorCodes.SourceEntityNotFound,
                $"Сутності джерела {sourceEntityId} немає або вона вимкнена.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-INT-0404.sourceEntity",
                    ["id"] = sourceEntityId.ToString(CultureInfo.InvariantCulture),
                });

        // F391: such a job reads nothing and ends as "Succeeded".
        if (await sources.CollectsNothingAsync(entity, ct).ConfigureAwait(false))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"A collection of source entity {entity.Code} would read nothing.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.sourceEntityNothingToRead",
                    ["code"] = entity.Code,
                });
        }

        return await jobs
            .EnqueueAsync<ICollectionJob>(new CollectionTask(sourceEntityId, from, to, Manual: true), ct, profile.UserId)
            .AskedByAsync(jobs, profile.UserId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Час без зони читається як UTC; зі зміщенням — переводиться в UTC.</summary>
    private static DateTime? ToUtc(DateTime? value) => value switch
    {
        null => null,
        { Kind: DateTimeKind.Unspecified } v => DateTime.SpecifyKind(v, DateTimeKind.Utc),
        { } v => v.ToUniversalTime(),
    };
}

/// <summary>Завдання на збір.</summary>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="FromUtc">Початок; <c>null</c> — за <c>LookbackDays</c> розкладу.</param>
/// <param name="ToUtc">Кінець; <c>null</c> — «зараз».</param>
/// <param name="Manual">
/// <c>true</c> — поставила людина (кнопка «Зібрати»); <c>null</c> — за розкладом. ⚠ <c>null</c> НЕ
/// серіалізується: payload планового збору — ключ періодичної задачі, і зайве поле
/// розійшлося б зі збереженими тригерами (дубль розкладу після оновлення).
/// </param>
public sealed record CollectionTask(
    int SourceEntityId,
    DateTime? FromUtc,
    DateTime? ToUtc,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    bool? Manual = null);

/// <summary>
/// Перелік сутностей збору. Право <c>Integration.View</c> або <c>Integration.Manage</c>.
/// </summary>
/// <remarks>
/// D9: лише читання, без секретів (код, шлях, стан останнього прогону) — як і перелік
/// джерел <see cref="ListDataSourcesHandler"/>, журнал прогонів і мапінги. Раніше
/// користувач лише з View бачив червоний 403 на <c>/admin/sources</c>, хоча сторінка
/// для нього «лише перегляд».
///
/// ⚠ Ендпоінт додано після аудиту (`A7-03`): екран конфігуратора викликав
/// <c>GET /api/v1/sources</c>, якого не існувало, і завжди показував помилку.
/// Таблиця ендпоінтів контракту оголошувала лише запуск збору — але вимога
/// ФВ-13.13 («імена обираються зі списку, а не вводяться руками») без
/// переліку невиконувана.
/// </remarks>
public sealed class ListSourceEntitiesHandler(
    ICollectionStore sources,
    IAccessDecisionService access,
    ICurrentUser currentUser)
{
    /// <summary>Право на керування інтеграцією (`02-contracts.md` §9).</summary>
    public const string Permission = "Integration.Manage";

    /// <summary>Право на перегляд конфігурації інтеграції (D9).</summary>
    public const string ViewPermission = "Integration.View";

    /// <summary>Віддає сутності разом зі станом останнього прогону і прогалиною.</summary>
    /// <param name="ct">Скасування.</param>
    public async Task<IReadOnlyList<SourceEntityStatus>> HandleAsync(CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireAnyAsync(access, currentUser, [ViewPermission, Permission], ct)
            .ConfigureAwait(false);

        var rows = await sources.ListSourceEntitiesAsync(ct).ConfigureAwait(false);
        var targets = await sources.ListSourceEntityTargetsAsync(ct).ConfigureAwait(false);

        return [.. rows.Select(row => row with { Target = targets.TryGetValue(row.Id, out var target) ? Visible(target, profile) : null })];
    }

    /// <summary>
    /// The names of calculations and registries need their own rights, as in their own lists; without them the answer says only that the
    /// entity writes to one.
    /// </summary>
    private static SourceEntityTarget Visible(SourceEntityTarget target, AccessProfile profile)
        => PermissionCheck.IsGranted(
            profile,
            target.Kind == SourceEntityTargetKind.Registry
                ? Registries.GetRegistryTargetHandler.Permission
                : Calculations.Subjects.CalcSubjectService.ViewPermission)
            ? target
            : new SourceEntityTarget(target.Kind, null, null);
}

/// <summary>
/// Стан фонової задачі. Право <c>System.ViewHealth</c>.
/// </summary>
/// <remarks>
/// Усе, що довше за ~5 с, іде у фон і повертає <c>jobId</c>; саме через цей
/// шлях інтерфейс показує прогрес.
/// </remarks>
public sealed class GetJobStatusHandler(
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUiStringCatalog catalog,
    IJobProgressStore? progressStore = null,
    IJobQueuePosition? queuePosition = null,
    Localization.ReadableNames? names = null,

    // The sheets of the document of a job, for the months its message names; `null` - factories of tests.
    IDocumentStore? documents = null,

    // The kind of the periods its message names; `null` - factories of tests.
    IPeriodStore? periods = null)
{
    /// <summary>Право на перегляд стану системи (`02-contracts.md` §9).</summary>
    public const string Permission = "System.ViewHealth";

    /// <summary>Стан задачі; <c>null</c> — такої задачі немає.</summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⚠ Невідома задача — це <c>null</c>, який контролер перетворює на 404, а
    /// не порожній стан: інакше клієнт нескінченно опитував би ідентифікатор,
    /// якого не існує, і показував би вічний прогрес.
    /// <para>
    /// ⛔ Q-156 (конфлікт, Етап I). До цього метод вимагав `System.ViewHealth`
    /// — право на стан СИСТЕМИ — навіть щоб дізнатися стан ВЛАСНОЇ задачі
    /// експорту чи перерахунку: автор отримував <c>jobId</c> у відповіді
    /// <c>202</c> і одразу після — <c>403</c> на першому ж опитуванні
    /// (`S-28`). Рішення людини: автор задачі читає її стан завжди,
    /// `System.ViewHealth` лишається для стеження за ЧУЖИМИ задачами.
    /// Існування перевіряється ПЕРЕД грантом (той самий порядок, що й у
    /// Q-179/Q-180) — інакше невідомий `jobId` завжди впав би на «немає
    /// права», ховаючи справжню причину (задачі просто немає) за 403.
    /// </para>
    /// <para>
    /// ⚠ <c>Q-326</c> (лишалося відкладеним з lane6 медіум-аудиту, `Q-325`):
    /// <c>status.Message</c> резолвиться каталогом рядків ТУТ, а не в момент
    /// запису прогресу. Задача пише структурований конверт
    /// (<see cref="JobProgressMessageEnvelope"/>) без відомої мови ЧИТАЧА;
    /// цей обробник — request-scope з `[Authorize]`, де мова читача
    /// (<c>currentUser.Language</c>) вже точно відома. Стара пряма форма
    /// запису (готовий український текст ДО цієї картки) і нетекстові дані
    /// в тому самому стовпці (<c>exportId</c> у 100 % `ExcelExportJob`)
    /// проходять крізь резолвер без змін (<see cref="JobProgressMessageResolver"/>).
    /// </para>
    /// </remarks>
    public async Task<JobStatus?> HandleAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?> { ["messageKey"] = "err.ECR-AUTH-0401.anonymous" });

        var status = await jobs.GetStatusAsync(jobId, ct).ConfigureAwait(false);

        if (string.Equals(status.State, "Unknown", StringComparison.Ordinal))
        {
            return null;
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        // ⚠ AN-108 / P2-03: автора несе вже прочитаний стан (журнал прогресу проєктує його тим самим SELECT).
        // Окреме читання — лише для перевірки права, коли стан автора не приніс (системна задача, інший планувальник).
        var createdByUserId = status.CreatedByUserId;

        if (!PermissionCheck.IsGranted(profile, Permission))
        {
            createdByUserId ??= await jobs.GetCreatedByUserIdAsync(jobId, ct).ConfigureAwait(false);

            // F390: the job of another person (or of the system) that this one asked for too is theirs to follow; read only where it is refused otherwise.
            if (createdByUserId != userId && !await jobs.WasAskedByAsync(jobId, userId, ct).ConfigureAwait(false))
            {
                throw new AccessDeniedException(
                    "ECR-AUTH-0403", $"Permission {Permission} required.",
                    new Dictionary<string, object?>
                    {
                        ["messageKey"] = "err.ECR-AUTH-0403.jobNotYours",
                        ["permission"] = Permission,
                    });
            }
        }

        // ⛔ Розклад на дочірні задачі (P4): батько `Succeeded` = «розкладено», не «пораховано».
        // Похідний стан — при читанні, без схеми; для задачі без дочірніх не змінюється.
        // Розкладає лише проєктна задача (без DocumentId): документна дітей не має, і без цієї відсічки
        // кожне опитування її статусу скановувало б журнал (вимір 2026-10-01).
        var fanOut = progressStore is null || status.State is not ("Succeeded" or "Running") || status.DocumentId is > 0
            ? null
            : await progressStore.GetFanOutAsync(jobId, ct).ConfigureAwait(false);

        // Of a job whose document or project the person may no longer read only the state is told, as in the list.
        var content = new JobContentByRight(access, profile);
        await content.ReadAsync([status.DocumentId], ct).ConfigureAwait(false);
        var asksProject = status.DocumentId is null && !PermissionCheck.IsGranted(profile, Permission);

        // The whole reason is long and only a failed job may have one: a read of its own, not a column of the polled state. The key of the
        // target names the project of a job without a document.
        var (details, targetKey) = progressStore is not null && (asksProject || string.Equals(status.State, "Failed", StringComparison.Ordinal))
            ? await progressStore.GetErrorDetailsAsync(jobId, ct).ConfigureAwait(false) ?? default
            : default;
        var projectId = asksProject ? JobListKinds.ProjectIdOfTarget(targetKey) ?? JobListKinds.ProjectIdOfTarget(jobId) : null;
        if (content.Hides(status.DocumentId, projectId))
        {
            return status with
            {
                Message = null, Error = null, ResultUrl = null, FanOut = null, WrittenCount = null, WrittenPeriods = null,
                EventRemovalBlocked = null, CreatedByUserId = createdByUserId,
                EffectiveState = JobContentByRight.StateOf(status.State, status.Message, fanOut),
                WaitsForPerson = JobGivenUp.Is(status.State, status.Error) ? true : null,
                ErrorDetailsWithheld = details is { Length: > 0 } ? true : null,
            };
        }

        // Months outside the role are not named; what is computed from the message below still reads it as it is stored.
        var months = new JobMonthsByRight(access, profile, documents);
        var kinds = new JobPeriodKinds(periods);
        var resolvedMessage = await JobProgressMessageResolver
            .ResolveAsync(
                catalog, currentUser.Language, await months.MessageAsync(status.Message, status.DocumentId, ct).ConfigureAwait(false), ct,
                periodKind: await kinds.OfAsync(status.Message, status.DocumentId, ct).ConfigureAwait(false))
            .ConfigureAwait(false);

        // ✎ PERF-10 (D-564c): задача, що чекає в черзі перерахунку, — місце й орієнтовний старт.
        var position = queuePosition is not null && string.Equals(status.State, "Queued", StringComparison.Ordinal)
            ? await queuePosition.GetAsync(jobId, ct).ConfigureAwait(false)
            : null;

        var withheld = details is { Length: > 0 }
            && !await SeesAllOfAsync(profile, targetKey ?? jobId, status.DocumentId, ct).ConfigureAwait(false);

        // The reason is stored with numbers: what they are called is decided by what THIS reader may see.
        async Task<string?> ReasonAsync(string? stored) => await JobProgressMessageResolver.ResolveAsync(
            catalog, currentUser.Language, stored, ct,
            names is null ? null : parameters => names.OfAsync(profile, parameters, currentUser.Language, ct),
            await kinds.OfAsync(stored, status.DocumentId, ct).ConfigureAwait(false)).ConfigureAwait(false);

        return status with
        {
            ErrorDetails = withheld ? null : await ReasonAsync(details).ConfigureAwait(false),
            ErrorDetailsWithheld = withheld ? true : null,
            QueuePosition = position?.Position,
            EstimatedStartAt = position?.EstimatedStartAt,
            Message = resolvedMessage,
            // ✎ fx-live-1214-texts AC-2: помилка проваленої задачі — конвертом ключа каталогу (мовою читача тут); старий текст — як є.
            Error = await ReasonAsync(await months.MessageAsync(status.Error, status.DocumentId, ct).ConfigureAwait(false)).ConfigureAwait(false),
            ResultUrl = JobResultUrl.For(
                profile, jobId, null, status.State, status.Message, status.DocumentId),
            CreatedByUserId = createdByUserId,
            FanOut = fanOut,
            EffectiveState = JobContentByRight.StateOf(status.State, status.Message, fanOut),
            // ⚠ AN-108 / P2-02: з СИРОГО конверта — `Message` вище вже перекладений, `written` із нього не дістати.
            WrittenCount = FormulaRecalcOutcome.WrittenCountOf(status.State, status.Message),
            // L3: періоди, де задача формул документа справді записала; порожньо = невідомо -> null.
            WrittenPeriods = await months
                .SeenAsync(FormulaRecalcOutcome.WrittenPeriodsOf(status.State, status.Message), status.DocumentId, ct)
                .ConfigureAwait(false) is { Count: > 0 } wp
                ? wp
                : null,
            // D-464: блок ліміту видалення синку подій — теж із сирого конверта.
            EventRemovalBlocked = SourceEvents.SourceEventSyncOutcome.RemovalBlockOf(status.State, status.Message),
            WaitsForPerson = JobGivenUp.Is(status.State, status.Error) ? true : null,
        };
    }

    /// <summary>
    /// Whether the reader sees every sheet of every document of the project the job worked in: the whole reason may name them, also for a job
    /// of one document, and it is text, so one of them cannot be taken out for one reader. A job whose document or project is not known, or is
    /// gone, is closed to everybody but an administrator of everything.
    /// </summary>
    /// <param name="profile">The reader.</param>
    /// <param name="target">What the job was put for: the key of its target, or its identifier, which begins with it in the queue in memory.</param>
    /// <param name="documentId">Document of the job.</param>
    /// <param name="ct">Cancellation.</param>
    private async Task<bool> SeesAllOfAsync(AccessProfile profile, string target, long? documentId, CancellationToken ct)
    {
        if (profile.AdministersAll)
        {
            return true;
        }

        if (documentId is not { } document)
        {
            return JobListKinds.ProjectIdOfTarget(target) is { } project
                   && profile.SeesDocumentsOf(project)
                   && !Documents.DocumentSheetVisibility.HasRestrictions(profile);
        }

        try
        {
            return (await access.CanReadDocumentAsync(profile, document, ct).ConfigureAwait(false)).IsAllowed
                   && !await Documents.DocumentSheetVisibility
                       .IsRestrictedInAsync(access, profile, document, periodKey: 0, ct, values: true).ConfigureAwait(false);
        }
        catch (NotFoundException)
        {
            // Deleted since: the job itself is still there to be read.
            return false;
        }
    }
}

/// <summary>
/// Посилання на файл результату завершеної задачі (UX-09, «Мої задачі»):
/// зараз — лише книга експорту, <c>GET /api/v1/documents/{id}/export/{exportId}</c>.
/// </summary>
/// <remarks>
/// ⚠ Ключ файлу задача експорту кладе в повідомлення прогресу
/// (<c>ExcelExportJob</c>, 32 hex-символи); тому посилання рахується з СИРОГО
/// повідомлення, до резолвера каталогу. Видимість — функціональне право
/// маршруту завантаження (<c>Document.Export</c>); грант на документ той
/// маршрут перевіряє сам при завантаженні.
/// </remarks>
public static class JobResultUrl
{
    private static readonly string ExportCode = typeof(IExcelExportJob).FullName!;
    private static readonly string ExportIdPrefix = nameof(IExcelExportJob) + "-";

    /// <summary>Відносний шлях API до файлу або <c>null</c>.</summary>
    public static string? For(
        AccessProfile profile, string jobId, string? jobCode, string state, string? rawMessage, long? documentId)
    {
        var isExport = jobCode is null
            ? jobId.StartsWith(ExportIdPrefix, StringComparison.Ordinal)
            : string.Equals(jobCode, ExportCode, StringComparison.Ordinal);

        if (!isExport
            || !string.Equals(state, "Succeeded", StringComparison.Ordinal)
            || documentId is not { } doc
            || rawMessage is not { Length: 32 } exportId
            || !exportId.All(Uri.IsHexDigit)
            // ⚠ ФВ-6.14: лише підказка-посилання; саме завантаження
            // (`DownloadExportHandler`) перевіряє право в проєкті документа.
            || !profile.HasInAnyProject(Documents.DownloadExportHandler.Permission))
        {
            return null;
        }

        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"/api/v1/documents/{doc}/export/{exportId}");
    }
}

/// <summary>
/// Перелік останніх фонових задач. Право <c>System.ViewHealth</c>.
/// </summary>
/// <remarks>
/// ⛔ До цього обробника задачу можна було побачити лише знаючи її GUID
/// (`GET /jobs/{jobId}`): збій перерахунку був видимий у базі й недосяжний з
/// інтерфейсу — оператор бачив «щось не порахувалося» без жодного способу
/// дізнатися, яка задача і чому (директива №09 §6.5, `S-25`; `ФВ-12.4`).
/// </remarks>
public sealed class ListJobsHandler(
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IUiStringCatalog catalog,
    IJobQueuePosition? queuePosition = null,

    // The sheets of the document of a job, for the months its message names; `null` - factories of tests.
    IDocumentStore? documents = null,

    // The kind of the periods its message names; `null` - factories of tests.
    IPeriodStore? periods = null)
{
    /// <summary>✎ PERF-10: стеля задач переліку, яким рахується місце в черзі (по запиту на задачу).</summary>
    public const int MaxPositioned = 10;

    /// <summary>The most jobs in one answer; older ones are read page by page (<see cref="JobListScope.Before"/>).</summary>
    public const int MaxLimit = 50;

    /// <summary>
    /// Стани, які задача може мати в <c>itg.JobProgress</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Невідомий стан — це <c>422</c>, а не порожній перелік. Порожній
    /// перелік на друкарську помилку у фільтрі читається як «таких задач
    /// немає», тобто бреше рівно там, де людина шукає збій.
    /// <para>
    /// ⚠ Рядки звірені з тим, ХТО їх пише: <c>JobProgress.Queue</c> →
    /// <c>Queued</c>, <c>Begin</c> → <c>Running</c>, <c>Finish</c> →
    /// <c>Succeeded</c>/<c>Failed</c>/<c>Cancelled</c>
    /// (<c>IntegrationLogs.cs</c>, <c>QuartzJobAdapter.cs</c>).
    /// <c>Unknown</c> і <c>Unavailable</c> сюди не входять: це відповіді
    /// планувальника про ВІДСУТНІСТЬ запису, а не стани, які можна знайти в
    /// переліку.
    /// </para>
    /// </remarks>
    public static readonly string[] KnownStates =
        ["Queued", "Running", "Succeeded", "Failed", "Cancelled"];

    /// <summary>The place the page goes on from; <c>null</c> - the newest page.</summary>
    private static JobListCursor? CursorOf(string? before, string? beforeId)
    {
        if (string.IsNullOrEmpty(before) && string.IsNullOrEmpty(beforeId))
        {
            return null;
        }

        // The column holds UTC: a value without an offset is read as such, not as the server's local time.
        if (!string.IsNullOrEmpty(beforeId)
            && DateTime.TryParse(
                before, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at))
        {
            return new JobListCursor(at, beforeId);
        }

        throw new BusinessRuleException(
            ErrorCodes.RequestInvalid,
            "The place to go on the job list from is incomplete.",
            new Dictionary<string, object?> { ["messageKey"] = "err.ECR-REQ-0422.jobCursor" });
    }

    /// <summary>
    /// The access rule and the filter of the job list, one place for the list and for its total
    /// (<see cref="CountJobsHandler"/>): a total under a weaker rule would tell how busy other people are.
    /// </summary>
    internal static async Task<(int UserId, JobListFilter Filter)> AuthorizedFilterAsync(
        IAccessDecisionService access, ICurrentUser currentUser,
        string? state, string? code, bool mine, bool hideRoutine, JobListScope scope, CancellationToken ct)
    {
        // ⚠ Анонім не має «своїх» задач за визначенням: `mine` для нього не
        // послаблення права, а порожнє поняття. Тому 401 стоїть ПЕРЕД
        // розгалуженням — інакше `?mine=true` без сеансу давав би 200 і
        // порожній перелік, тобто відповідь замість запиту на вхід.
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?>
                         {
                             ["messageKey"] = "err.ECR-AUTH-0401.anonymous",
                         });

        // ⛔ Право вимагається рівно тоді, коли запит виходить за межі власних
        // задач. Перевірити його ДО розгалуження означало б скасувати весь
        // сенс `mine`; не перевіряти взагалі — віддати чергу системи будь-кому.
        if (!mine)
        {
            await ListTemplatesHandler
                .RequireAsync(access, currentUser, GetJobStatusHandler.Permission, ct)
                .ConfigureAwait(false);
        }

        if (state is { Length: > 0 } && !KnownStates.Contains(state, StringComparer.Ordinal))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Стан «{state}» не існує; відомі: {string.Join(", ", KnownStates)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.jobState",
                    ["state"] = state,
                });
        }

        if (scope.Kind is { Length: > 0 } kind && !JobListKinds.All.Contains(kind, StringComparer.Ordinal))
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Вид задачі «{kind}» не існує; відомі: {string.Join(", ", JobListKinds.All)}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.jobKind",
                    ["kind"] = kind,
                });
        }

        // ⛔ `userId` — з `ICurrentUser`, і це єдине джерело автора в усьому
        // ланцюгу. Мутація «підставити сюди число з запиту» неможлива: такого
        // числа в сигнатурі немає.
        return (userId, new JobListFilter(
            state, code, mine ? userId : null, hideRoutine,
            scope.ProjectId, scope.ParentJobId is { Length: > 0 } p ? p : null, scope.HideChildren,
            scope.Kind is { Length: > 0 } k ? k : null));
    }

    /// <summary>
    /// Останні задачі, найновіші перші.
    /// </summary>
    /// <param name="state">Стан із <see cref="KnownStates"/>; <c>null</c> — будь-який.</param>
    /// <param name="code">Код (тип) задачі; <c>null</c> — будь-який.</param>
    /// <param name="mine">
    /// <c>true</c> — лише ВЛАСНІ задачі поточного користувача, без права
    /// <c>System.ViewHealth</c>.
    /// </param>
    /// <param name="limit">Скільки повернути, 1…<see cref="MaxLimit"/>; <c>null</c> — стеля.</param>
    /// <param name="hideRoutine">
    /// <c>true</c> — без успішних каскадних перерахунків формул (F4-01, <see cref="JobListFilter.HideRoutine"/>).
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ <b>Межа доступу, а не зручність</b> (та сама, що в
    /// <see cref="GetJobStatusHandler"/> і <see cref="CancelJobHandler"/>,
    /// Q-156). Автор бачить СВОЇ задачі без <c>System.ViewHealth</c> — права
    /// на стан СИСТЕМИ: інакше оператор, який щойно отримав <c>jobId</c> у
    /// відповіді <c>202</c>, не має жодного способу побачити перелік власних
    /// перерахунків, і шухляда «Мої задачі» порожня для всіх, крім
    /// адміністраторів.
    /// <para>
    /// ⛔ Ідентифікатор власника береться ЛИШЕ з <c>ICurrentUser</c>. У цього
    /// методу немає параметра, яким можна назвати іншого автора, і в дії
    /// контролера теж — тому підставити чужий ідентифікатор нічим: ані
    /// параметром, ані заголовком. Параметр «чиї задачі» перетворив би
    /// звільнення від права на спосіб читати чужу чергу.
    /// </para>
    /// <para>
    /// ⛔ Без <c>mine</c> і без права — <c>403</c>, а НЕ порожній перелік.
    /// Порожній перелік означає «задач немає» і є неправдою: задачі є, їх
    /// просто не можна показувати цьому читачеві.
    /// </para>
    /// </remarks>
    /// <exception cref="AccessDeniedException">Анонім, або чужі задачі без права.</exception>
    /// <exception cref="BusinessRuleException">Невідомий стан або розмір поза межами.</exception>
    public Task<IReadOnlyList<JobSummary>> HandleAsync(
        string? state, string? code, bool mine, int? limit, bool hideRoutine, CancellationToken ct)
        => HandleAsync(state, code, mine, limit, hideRoutine, JobListScope.None, ct);

    /// <summary>Останні задачі з додатковим звуженням (UAT recalc-progress, 08.11).</summary>
    /// <param name="state">Стан із <see cref="KnownStates"/>; <c>null</c> — будь-який.</param>
    /// <param name="code">Код (тип) задачі; <c>null</c> — будь-який.</param>
    /// <param name="mine"><c>true</c> — лише власні задачі, без права <c>System.ViewHealth</c>.</param>
    /// <param name="limit">Скільки повернути, 1…<see cref="MaxLimit"/>; <c>null</c> — стеля.</param>
    /// <param name="hideRoutine"><c>true</c> — без успішних каскадних перерахунків формул.</param>
    /// <param name="scope">Проєкт, батько розкладу, без дітей, вид.</param>
    /// <param name="ct">Скасування.</param>
    /// <remarks>
    /// ⛔ Звуження НЕ послаблює межу доступу: <c>projectId</c> чи <c>parentJobId</c> без <c>mine</c> вимагають
    /// того самого <c>System.ViewHealth</c>, що й увесь журнал.
    /// </remarks>
    public async Task<IReadOnlyList<JobSummary>> HandleAsync(
        string? state, string? code, bool mine, int? limit, bool hideRoutine, JobListScope scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);

        var (userId, filter) = await AuthorizedFilterAsync(access, currentUser, state, code, mine, hideRoutine, scope, ct)
            .ConfigureAwait(false);

        if (limit is < 1 or > MaxLimit)
        {
            throw new BusinessRuleException(
                ErrorCodes.RequestInvalid,
                $"Розмір переліку поза межами 1..{MaxLimit}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REQ-0422.jobLimit",
                    ["limit"] = limit,
                });
        }

        var cursor = CursorOf(scope.Before, scope.BeforeId);

        var items = await jobs.ListRecentAsync(filter with { Before = cursor }, limit ?? MaxLimit, ct).ConfigureAwait(false);

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var content = new JobContentByRight(access, profile);
        await content.ReadAsync(items.Select(i => i.DocumentId), ct).ConfigureAwait(false);
        items = [.. items.Select(content.Shown)];

        // The same rule as in the state of one job; the limits of all documents of the page are read once, together.
        var months = new JobMonthsByRight(access, profile, documents);
        await months.ReadLimitsAsync(items.Select(i => (i.Message, i.DocumentId)), ct).ConfigureAwait(false);
        var shown = new List<string?>(items.Count);
        foreach (var item in items)
        {
            shown.Add(await months.MessageAsync(item.Message, item.DocumentId, ct).ConfigureAwait(false));
        }

        var kinds = new JobPeriodKinds(periods);
        await kinds.ReadAsync(items.Select((item, i) => (shown[i], item.DocumentId)), ct).ConfigureAwait(false);
        var kindOf = new List<string?>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            kindOf.Add(await kinds.OfAsync(shown[i], items[i].DocumentId, ct).ConfigureAwait(false));
        }

        var messages = await JobProgressMessageResolver
            .ResolveManyAsync(catalog, currentUser.Language, shown, ct, kindOf)
            .ConfigureAwait(false);

        // ✎ PERF-10 (D-564c): «Мої задачі» — місце й орієнтовний старт задач, що чекають у черзі (перші MaxPositioned).
        var positions = new Dictionary<string, JobQueuePosition>(StringComparer.Ordinal);
        if (queuePosition is not null)
        {
            foreach (var queued in items.Where(i => string.Equals(i.State, "Queued", StringComparison.Ordinal)).Take(MaxPositioned))
            {
                if (await queuePosition.GetAsync(queued.JobId, ct).ConfigureAwait(false) is { } found)
                {
                    positions[queued.JobId] = found;
                }
            }
        }

        return
        [
            .. items.Select((item, i) => item with
            {
                Message = messages[i],
                QueuePosition = positions.GetValueOrDefault(item.JobId)?.Position,
                EstimatedStartAt = positions.GetValueOrDefault(item.JobId)?.EstimatedStartAt,

                // ⛔ P4: батько розкладу `Succeeded` = «розкладено», не «пораховано» — як у `GetJobStatusHandler`.
                EffectiveState = item.EffectiveState ?? JobContentByRight.StateOf(item.State, item.Message, item.FanOut),
                ResultUrl = JobResultUrl.For(
                    profile, item.JobId, item.JobCode, item.State, item.Message, item.DocumentId),
                CanRepeat = string.Equals(item.State, "Failed", StringComparison.Ordinal) && RestartJobHandler.Offers(profile, userId, item),
            }),
        ];
    }
}

/// <summary>
/// Ручний перезапуск проваленої фонової задачі. Чужу чи системну — право <c>System.RunJob</c>
/// (S-2, D-496); свою — автор (з <c>System.ViewHealth</c> або за L1-19; директива №11, T10 #40; UX-09).
/// </summary>
/// <remarks>
/// ⛔ До цього обробника провалену задачу МІГ повторити лише автоматичний
/// ретрай (<c>QuartzJobAdapter</c>) — а той зупиняється на межі спроб навмисно
/// (D-134): систематично зламана задача не має спамити чергу вічно. Після
/// цього людина, що полагодила причину (недоступне джерело, зайняте
/// з'єднання), не мала способу сказати системі «спробуй знову» — лишалося
/// ставити нову задачу вручну й губити її історію прогресу.
/// <para>
/// ⚠ Межа права — та сама, що в <see cref="CancelJobHandler"/> (Q-156):
/// до UX-09 тут вимагався лише <c>System.ViewHealth</c>, і автор проваленого
/// експорту бачив у шухляді «Мої задачі» кнопку «Повторити», яка давала 403.
/// Чужі й системні задачі (автор <c>null</c>) — як і раніше, лише з правом.
/// </para>
/// <para>
/// ⛔ R9-F3 / F3-02. <c>System.ViewHealth</c> — безпечне право (його має й «Аудитор»), і доти
/// його власник повторював будь-яку задачу без права на САМУ дію: провалений збір (пише
/// значення в проєкти) — без небезпечного <c>Integration.Manage</c>, перевірку узгодженості —
/// без небезпечного <c>System.RunJob</c> і його обов'язкової причини. Тепер ці дві дії вимагають
/// свого права від КОЖНОГО, хто повторює (<see cref="DangerousActionPermission"/>), а кожен
/// повтор лягає в <c>aud.SecurityEvent</c> (<see cref="RestartedEventType"/>): хто повторив,
/// чию задачу. ✎ S-2 (рішення PO 11.11, D-496): для чужої чи системної задачі — <c>System.RunJob</c>.
/// </para>
/// </remarks>
public sealed class RestartJobHandler(
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Тип події журналу безпеки: ручний перезапуск задачі.</summary>
    public const string RestartedEventType = "JobRestarted";

    /// <summary>Код помилки: задачу можна перезапустити, лише коли вона провалилась.</summary>
    public const string NotFailedErrorCode = ErrorCodes.JobStateConflict;

    /// <summary>Перезапускає провалену задачу.</summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="ct">Скасування.</param>
    /// <exception cref="NotFoundException">Задачі немає, або деталь зникла з планувальника.</exception>
    /// <exception cref="BusinessRuleException">Задача не в стані <c>Failed</c>.</exception>
    public async Task HandleAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?>
                         {
                             ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite",
                         });

        // Існування ПЕРЕД правом — той самий порядок, що в `CancelJobHandler`.
        var status = await jobs.GetStatusAsync(jobId, ct).ConfigureAwait(false);

        if (string.Equals(status.State, "Unknown", StringComparison.Ordinal))
        {
            throw new NotFoundException(
                ErrorCodes.JobNotFound, $"Job {jobId} does not exist.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0404.job",
                    ["jobId"] = jobId,
                });
        }

        // ⛔ S-2 (рішення PO 11.11, D-496): ЧУЖУ чи системну (автор `null`) задачу повторює лише носій
        // `System.RunJob` (вбудований `SystemAdministrator` — із сіду `FP:sysadmin-rights`). СВОЮ — як і раніше:
        // з `System.ViewHealth` або за L1-19 (`MayRepeatOwnAsync`: право на саму дію ще за автором; UX-09).
        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);

        var ownerId = await jobs.GetCreatedByUserIdAsync(jobId, ct).ConfigureAwait(false);
        var own = ownerId is { } owner && owner == userId;

        var allowed = own
            ? PermissionCheck.IsGranted(profile, GetJobStatusHandler.Permission)
              || await MayRepeatOwnAsync(profile, jobId, status.DocumentId, ct).ConfigureAwait(false)
            : PermissionCheck.IsGranted(profile, CancelJobHandler.ForeignJobPermission);

        if (!allowed)
        {
            // L1-19: відмова автору — та сама, що для чужої задачі: нічого про цільовий документ чи право на дію.
            var required = own ? GetJobStatusHandler.Permission : CancelJobHandler.ForeignJobPermission;
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Permission {required} required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.jobNotYours",
                    ["permission"] = required,
                });
        }

        // ⛔ R9-F3 / F3-02: збір, синк подій і перевірка узгодженості прав під час виконання не
        // перевіряють — право на саму дію потрібне від КОЖНОГО, хто повторює (і від носія `System.RunJob`).
        if (DangerousActionPermission(jobId) is { } action && !PermissionCheck.IsGranted(profile, action))
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Permission {action} required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.permission",
                    ["permission"] = action,
                });
        }

        // ⛔ Аудит BL-4: перерахунок «з затвердженими» (B80 N5, `IncludeApproved` у payload) повтор виконує від імені й
        // з причиною ПЕРШОГО автора, а під час виконання право не перевіряється — тож `Calculation.RecalculateApprovedDependents`
        // потрібне від того, хто повторює. Payload невідомий — закрито (те саме право).
        if (await RepeatsApprovedOverrideAsync(jobId, ct).ConfigureAwait(false)
            && !PermissionCheck.IsGranted(profile, Workflow.SourceImpactCheck.RecalculateApprovedPermission))
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Permission {Workflow.SourceImpactCheck.RecalculateApprovedPermission} required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.permission",
                    ["permission"] = Workflow.SourceImpactCheck.RecalculateApprovedPermission,
                });
        }

        if (!string.Equals(status.State, "Failed", StringComparison.Ordinal))
        {
            throw new BusinessRuleException(
                NotFailedErrorCode,
                $"Задача {jobId} у стані «{status.State}», перезапустити можна лише провалену.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0409.notFailed",
                    ["jobId"] = jobId,
                    ["state"] = status.State,
                });
        }

        var restarted = await jobs.RestartAsync(jobId, ct).ConfigureAwait(false);

        if (!restarted)
        {
            // ⚠ Стан у базі каже Failed, а деталі в планувальнику вже немає —
            // сховище Quartz В ПАМ'ЯТІ (D-66) і не пережило перезапуск процесу
            // між провалом і спробою перезапуску.
            throw new NotFoundException(
                ErrorCodes.JobNotFound,
                $"Задачу {jobId} не можна перезапустити: деталі задачі не пережили перезапуск сервера.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0404.restartUnavailable",
                    ["jobId"] = jobId,
                });
        }

        // F390: who has repeated it sees how it ends, whoever queued it first.
        await jobs.MarkAskedAsync(jobId, userId, ct).ConfigureAwait(false);

        // ⛔ R9-F3 / F3-02: хто ініціював повтор — доти не писалось ніде (імпорт пише комірки від
        // імені автора з payload). Після успішного перезапуску, як і решта подій безпеки.
        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow,
                RestartedEventType,
                TargetUserId: ownerId,
                TargetRoleId: null,
                JsonSerializer.Serialize(new { jobId, state = status.State, foreign = ownerId != userId }),
                userId,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Небезпечне право на САМУ дію задачі, яке під час виконання не перевіряється: збір і синк
    /// подій — <c>Integration.Manage</c>, перевірка узгодженості — <c>System.RunJob</c>;
    /// <c>null</c> — для решти типів.
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі (<c>{Тип}-{guid}</c> або <c>{Тип}~{ціль}~{guid}</c>).</param>
    /// <returns>Код права або <c>null</c>.</returns>
    internal static string? DangerousActionPermission(string jobId)
    {
        var code = JobCodeOf(jobId);

        if (code is nameof(ICollectionJob) or nameof(ISourceEventSyncJob))
        {
            return SaveDataSourceHandler.Permission;
        }

        return code == nameof(IConsistencyCheckJob)
            ? Consistency.RunConsistencyCheckHandler.Permission
            : null;
    }

    /// <summary>
    /// ✎ Аудит BL-4: чи повтор задачі — перерахунок «з затвердженими» (перекриття адміністратора, B80 N5): ціль
    /// <c>…-dependents-approved</c> або <c>includeApproved: true</c> у payload. Лише для задач перерахунку; payload такої
    /// задачі невідомий чи нечитабельний — <c>true</c> (закрито).
    /// </summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="ct">Скасування.</param>
    private async Task<bool> RepeatsApprovedOverrideAsync(string jobId, CancellationToken ct)
    {
        var code = JobCodeOf(jobId);
        if (code is not (nameof(IRecalculationJob) or nameof(IRegistryImpactRecalculationJob)))
        {
            return false;
        }

        if (jobId.Contains(Calculations.CalculationTrigger.DependentsApprovedSuffix, StringComparison.Ordinal))
        {
            return true;
        }

        var payload = await jobs.GetPayloadJsonAsync(jobId, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(payload))
        {
            return true;
        }

        try
        {
            using var document = JsonDocument.Parse(payload);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return true;
            }

            // ⚠ Без урахування регістру: payload пишуть і camelCase (Web), і як є (анонімні об'єкти постановки).
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (string.Equals(property.Name, "includeApproved", StringComparison.OrdinalIgnoreCase))
                {
                    return property.Value.ValueKind != JsonValueKind.False;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return true;
        }
    }

    /// <summary>Тип задачі — до першого <c>-</c> або <c>~</c>.</summary>
    /// <remarks>
    /// Черга БД і старі id: <c>{Тип}-{guid}</c>; Quartz, цільові задачі: <c>{Тип}~{ціль}~{guid}</c>
    /// (QuartzJobScheduler.TargetPrefixOf). Імена типів не містять жодного з роздільників.
    /// </remarks>
    private static string JobCodeOf(string jobId)
    {
        var dash = jobId.AsSpan().IndexOfAny('-', '~');
        return dash > 0 ? jobId[..dash] : jobId;
    }

    /// <summary>
    /// Whether a list shows "Repeat" for this failed job: the rule of <see cref="HandleAsync"/> as far as it can be told without a command for each row,
    /// so that nobody is offered a button that answers 403. A kind the author may not repeat (the return of a project from the archive: its own page
    /// starts a new one) has no button for him.
    /// </summary>
    /// <remarks>
    /// Two things stay for the press itself: a right in the document alone (here the right in its project counts), and a recalculation whose payload names
    /// approved months.
    /// </remarks>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="userId">The reader.</param>
    /// <param name="job">Job of the list.</param>
    internal static bool Offers(AccessProfile profile, int userId, JobSummary job)
    {
        var allowed = job.CreatedByUserId == userId
            ? PermissionCheck.IsGranted(profile, GetJobStatusHandler.Permission) || OffersOwn(profile, job)
            : PermissionCheck.IsGranted(profile, CancelJobHandler.ForeignJobPermission);

        return allowed
               && (DangerousActionPermission(job.JobId) is not { } action || PermissionCheck.IsGranted(profile, action))
               && (!job.JobId.Contains(Calculations.CalculationTrigger.DependentsApprovedSuffix, StringComparison.Ordinal)
                   || PermissionCheck.IsGranted(profile, Workflow.SourceImpactCheck.RecalculateApprovedPermission));
    }

    /// <summary><see cref="MayRepeatOwnAsync"/> without a command.</summary>
    private static bool OffersOwn(AccessProfile profile, JobSummary job)
        => JobCodeOf(job.JobId) switch
        {
            nameof(IRecalculationJob) or nameof(IFormulaRecalculationJob)
                => job.DocumentId is not null && job.ProjectId is { } project
                   && PermissionCheck.IsGrantedIn(profile, Documents.RecalculateDocumentHandler.Permission, project),
            nameof(IExcelExportJob) or nameof(IExcelImportJob) => true,
            _ => DangerousActionPermission(job.JobId) is not null,
        };

    /// <summary>
    /// Чи ще має автор право на САМУ дію задачі (L1-19): за типом задачі (префікс
    /// <c>{Тип}-{guid}</c>) і її документом.
    /// </summary>
    /// <remarks>
    /// ⚠ Експорт та імпорт права перевіряють самі під час виконання — для них перевірки
    /// тут немає. Невідомий тип — закрито: свою задачу невідомого типу автор повторює лише з
    /// <c>System.ViewHealth</c>; чужу — лише носій <c>System.RunJob</c> (S-2). Типи без документа й проєкту в стані (імпакт довідника,
    /// скан сиріт) теж закриті: проєктне право без проєкту дало б «будь-де».
    /// </remarks>
    private async Task<bool> MayRepeatOwnAsync(
        AccessProfile profile, string jobId, long? documentId, CancellationToken ct)
    {
        if (DangerousActionPermission(jobId) is { } required)
        {
            return PermissionCheck.IsGranted(profile, required);
        }

        var code = JobCodeOf(jobId);

        // Каскад власної правки (PatchCells) — як перерахунок: документ іде зі стану задачі.
        if (code is nameof(IRecalculationJob) or nameof(IFormulaRecalculationJob))
        {
            if (documentId is not { } doc)
            {
                return false;
            }

            try
            {
                await Documents.DocumentVisibility
                    .RequireVisibleAsync(access, profile, doc, Documents.RecalculateDocumentHandler.Permission, ct)
                    .ConfigureAwait(false);

                return true;
            }
            catch (Exception ex) when (ex is NotFoundException or AccessDeniedException)
            {
                return false;
            }
        }

        return code is nameof(IExcelExportJob) or nameof(IExcelImportJob);
    }
}

/// <summary>
/// Скасування фонової задачі. Чужу чи системну задачу — право <c>System.RunJob</c> (S-2, D-496); свою —
/// автор без права (Q-156).
/// </summary>
/// <remarks>
/// ⛔ До цього обробника довгу задачу не можна було зупинити НІЯК. Річний
/// перерахунок іде двадцять хвилин, і єдиним способом його обірвати було
/// ВИТІСНЕННЯ — повторний запуск тієї самої роботи
/// (<see cref="IBackgroundJobScheduler.EnqueueExclusiveAsync{TJob}"/>, <c>D2-64</c>),
/// тобто «щоб зупинити, запусти ще раз». Кнопки не було, бо маршрут не був
/// оголошений у контракті §9, а сторож «жоден маршрут поза контрактом»
/// блокуючий; тепер оголошений.
/// <para>
/// ⚠ Межа для ЧУЖОЇ задачі — <c>System.RunJob</c> (S-2, рішення PO 11.11): перегляд
/// (<c>System.ViewHealth</c>) не змінює стан чужої роботи. Свою задачу автор скасовує без права —
/// інакше помилково запущений двадцятихвилинний перерахунок нічим не спинити.
/// </para>
/// <para>
/// ⚠ Скасування — ПРОХАННЯ, не вбивство: задача бачить
/// <c>CancellationToken</c> і закриває свій прогін станом <c>Cancelled</c> на
/// найближчій межі батчу (<c>QuartzJobAdapter</c>). Тому відповідь — <c>202</c>,
/// а стан клієнт дочитує тим самим <c>GET /jobs/{jobId}</c>.
/// </para>
/// </remarks>
public sealed class CancelJobHandler(
    IBackgroundJobScheduler jobs,
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IAuditWriter audit,
    IClock clock)
{
    /// <summary>Тип події журналу безпеки: скасування задачі.</summary>
    /// <remarks>
    /// ⛔ R9-F3 / F3-02: власник <c>System.RunJob</c> скасовує чужі задачі (S-2),
    /// але доти без жодного сліду — хто зупинив чужий перерахунок чи збір.
    /// </remarks>
    public const string CancelledEventType = "JobCancelled";

    /// <summary>Код помилки: скасувати можна лише задачу, що ще не завершилась.</summary>
    /// <remarks>
    /// ⚠ Значення збігається з <see cref="RestartJobHandler.NotFailedErrorCode"/>
    /// НАВМИСНО: це одна природа відмови («стан задачі не дозволяє дію») і один
    /// HTTP-статус, а конвеєр (<c>ExceptionHandlingMiddleware</c>) мапить саме
    /// код. Окрема константа лишається тому, що причина в текст відповіді
    /// підставляється різна, і шукати «звідки цей 409» треба від дії, а не від
    /// сусіднього обробника.
    /// </remarks>
    public const string NotActiveErrorCode = ErrorCodes.JobStateConflict;

    /// <summary>
    /// Право скасувати чи повторити ЧУЖУ або системну задачу (S-2, рішення PO 11.11, D-496): каталог — «Запуск і
    /// скасування фонових задач». Вбудований <c>SystemAdministrator</c> має його з сіду (<c>FP:sysadmin-rights</c>,
    /// D-388), тож «або роль адміністратора» окремої гілки не потребує (перевірка ролі — архітектурне правило 7).
    /// </summary>
    public const string ForeignJobPermission = Consistency.RunConsistencyCheckHandler.Permission; // "System.RunJob"

    /// <summary>Стани, у яких задачу ще є що скасовувати.</summary>
    /// <remarks>
    /// ⚠ Рядки звірені з тим, ХТО їх пише: <c>JobProgress.Queue</c> ставить
    /// <c>Queued</c>, <c>JobProgress.Begin</c> — <c>Running</c>
    /// (<c>IntegrationLogs.cs</c>). Решта (<c>Succeeded</c>, <c>Failed</c>,
    /// <c>Cancelled</c>) термінальні, а <c>Unknown</c>/<c>Unavailable</c> —
    /// відповіді планувальника про відсутність запису, не стани задачі.
    /// </remarks>
    private static readonly string[] Active = ["Queued", "Running"];

    /// <summary>Просить задачу завершитися.</summary>
    /// <param name="jobId">Ідентифікатор задачі.</param>
    /// <param name="ct">Скасування самого запиту (не задачі).</param>
    /// <exception cref="NotFoundException">Задачі з таким ідентифікатором немає.</exception>
    /// <exception cref="AccessDeniedException">Чужа чи системна задача без <c>System.RunJob</c>.</exception>
    /// <exception cref="BusinessRuleException">Задача вже в термінальному стані.</exception>
    public async Task HandleAsync(string jobId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        // ⚠ Кожна відмова цього обробника несе `messageKey` (Q-341): мови
        // продукту — `en`/`ru`/`kz`, української серед них немає, і готове
        // українське речення нижче лишається ЗАПАСНИМ на випадок, коли ключа в
        // каталозі не знайдено. Підстановки йдуть сирими полями поруч, а не
        // вклеєними в текст, — інакше локалізувати нічого.
        var userId = currentUser.UserId
                     ?? throw new AccessDeniedException(
                         "ECR-AUTH-0401", "Authentication required.",
                         new Dictionary<string, object?>
                         {
                             ["messageKey"] = "err.ECR-AUTH-0401.anonymousWrite",
                         });

        // ⚠ Існування перевіряється ПЕРЕД правом — той самий порядок, що в
        // `GetJobStatusHandler` (Q-156, Q-179/Q-180): інакше невідомий `jobId`
        // завжди падав би на «немає права», ховаючи справжню причину за 403.
        var status = await jobs.GetStatusAsync(jobId, ct).ConfigureAwait(false);

        if (string.Equals(status.State, "Unknown", StringComparison.Ordinal))
        {
            throw new NotFoundException(
                ErrorCodes.JobNotFound, $"Job {jobId} does not exist.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0404.job",
                    ["jobId"] = jobId,
                });
        }

        var profile = await access.BuildProfileAsync(userId, ct).ConfigureAwait(false);
        var ownerId = await jobs.GetCreatedByUserIdAsync(jobId, ct).ConfigureAwait(false);

        // ⛔ S-2 (рішення PO 11.11, D-496): автор скасовує СВОЮ задачу без жодного права (Q-156); ЧУЖУ чи системну —
        // лише носій `System.RunJob`. Безпечне `System.ViewHealth` («Аудитор», адміністратори шаблонів і періодів) —
        // лише перегляд. ⚠ `null` (системна задача за розкладом) автором не є нікому — тест на це є.
        var own = ownerId is { } owner && owner == userId;
        if (!own && !PermissionCheck.IsGranted(profile, ForeignJobPermission))
        {
            throw new AccessDeniedException(
                "ECR-AUTH-0403", $"Permission {ForeignJobPermission} required.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-AUTH-0403.jobNotYours",
                    ["permission"] = ForeignJobPermission,
                });
        }

        // ⚠ Стан перевіряється ПІСЛЯ права: «задача вже завершилась» — це
        // відомість про чужу задачу, і віддавати її тому, хто не має права її
        // бачити, означало б зробити з 409 оракул існування.
        if (!Active.Contains(status.State, StringComparer.Ordinal) && !JobGivenUp.Is(status.State, status.Error))
        {
            throw new BusinessRuleException(
                NotActiveErrorCode,
                $"Задача {jobId} у стані «{status.State}» — скасовувати нічого.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-JOB-0409.notActive",
                    ["jobId"] = jobId,
                    ["state"] = status.State,
                });
        }

        await jobs.CancelAsync(jobId, ct).ConfigureAwait(false);

        await audit.WriteSecurityEventAsync(
            new SecurityEventRecord(
                clock.UtcNow,
                CancelledEventType,
                TargetUserId: ownerId,
                TargetRoleId: null,
                JsonSerializer.Serialize(new { jobId, state = status.State, foreign = ownerId != userId }),
                userId,
                currentUser.CorrelationId),
            ct).ConfigureAwait(false);
    }
}
