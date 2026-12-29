// src/Ecr.Domain/Entities/Integration/IntegrationLogs.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Integration;

/// <summary>Прогін збору з зовнішнього джерела (<c>itg.CollectionRun</c>).</summary>
public sealed class CollectionRun : Entity<long>
{
    private CollectionRun() { }

    /// <summary>Починає прогін збору.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="rangeFrom">Початок інтервалу.</param>
    /// <param name="rangeTo">Кінець інтервалу.</param>
    /// <param name="isCatchUp">Чи це наздоганяння пропущеного вікна.</param>
    /// <param name="triggeredByUserId">Хто запустив; <c>null</c> — за розкладом.</param>
    /// <param name="utcNow">Час початку в UTC.</param>
    public CollectionRun(
        int sourceEntityId,
        DateTime rangeFrom,
        DateTime rangeTo,
        bool isCatchUp,
        int? triggeredByUserId,
        DateTime utcNow)
    {
        SourceEntityId = sourceEntityId;
        RangeFrom = rangeFrom;
        RangeTo = rangeTo;
        IsCatchUp = isCatchUp;
        TriggeredByUserId = triggeredByUserId;
        StartedAt = utcNow;
        Status = "Running";
    }

    public int SourceEntityId { get; private set; }
    public DateTime RangeFrom { get; private set; }
    public DateTime RangeTo { get; private set; }
    public DateTime StartedAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }
    public int PointsRetrieved { get; private set; }
    public string Status { get; private set; } = null!;

    /// <summary>Чи це наздоганяння пропущеного вікна (ІНТ-3.2).</summary>
    public bool IsCatchUp { get; private set; }

    public string? ErrorMessage { get; private set; }
    public int? TriggeredByUserId { get; private set; }

    /// <summary>Фіксує завершення збору.</summary>
    /// <param name="status">"Succeeded" або "Failed".</param>
    /// <param name="pointsRetrieved">Скільки точок отримано.</param>
    /// <param name="utcNow">Час завершення в UTC.</param>
    /// <param name="errorMessage">Текст помилки при провалі.</param>
    /// <remarks>
    /// ⚠ Нуль точок — не «успіх без даних». Джерело, яке нічого не віддало,
    /// і джерело, якого не спитали, для звіту виглядають однаково, а це різні
    /// стани: перший — привід дивитися на джерело, другий — на розклад.
    /// Розрізняє їх саме журнал покриття (ІНТ-3.3).
    /// </remarks>
    public void Complete(string status, int pointsRetrieved, DateTime utcNow, string? errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);

        Status = status;
        PointsRetrieved = pointsRetrieved;
        FinishedAt = utcNow;
        ErrorMessage = errorMessage;
    }
}

/// <summary>
/// Покритий інтервал збору (<c>itg.CollectionCoverage</c>).
/// </summary>
/// <remarks>
/// ⚠ **Ознака здоров'я — саме журнал покриття, а не тиша** (ІНТ-3.3).
/// Відсутність помилок означає лише те, що ніхто не скаржився; дірка в
/// покритті означає, що даних за проміжок немає — і це видно, лише якщо
/// покриття записується.
/// </remarks>
public sealed class CollectionCoverage : Entity<long>
{
    private CollectionCoverage() { }

    /// <summary>Період уже закрито — значення за нього не перенесено в комірки.</summary>
    public const string SkippedPeriodClosed = "SkippedPeriodClosed";

    /// <summary>У комірці ручне значення — зібране не перезаписало його.</summary>
    public const string ConflictKeptManual = "ConflictKeptManual";

    /// <summary>Точок на поле більше за стелю — інтервал не згорнуто (<c>D16-03</c>).</summary>
    public const string SkippedPointCeiling = "SkippedPointCeiling";

    /// <summary>
    /// Рядок змінювали під час запису — повтори вичерпано, значення збору не
    /// записано; наступний прогін спробує знову.
    /// </summary>
    /// <remarks>
    /// ⚠ Не <see cref="ConflictKeptManual"/>: людина комірку не правила, і
    /// «має правку людини» тут було б неправдою в журналі.
    /// </remarks>
    public const string SkippedWriteConflict = "SkippedWriteConflict";

    /// <summary>
    /// Правило періоду дозволяє запис лише з підтвердженням людини
    /// (<c>ФВ-2.16</c>, <c>AllowWithConfirmation</c>) — інтеграція не підтверджує,
    /// значення збору не записано.
    /// </summary>
    public const string SkippedNeedsConfirmation = "SkippedNeedsConfirmation";

    /// <summary>
    /// Синк довідника (<c>RegistrySyncJob</c>, <c>ФВ-8.11</c>): значення в джерелі
    /// інше, а писати синк не має права — довідник <c>Local</c> або мапінг вимкнено.
    /// </summary>
    public const string RegistryDiverged = "RegistryDiverged";

    /// <summary>
    /// Синк довідника: джерело змінило поле, яке останньою правила людина —
    /// лишається людське (<c>D-118</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Не <see cref="ConflictKeptManual"/>: той — про комірку документа, цей —
    /// про поле запису довідника; фільтр журналу мусить їх розрізняти.
    /// </remarks>
    public const string RegistryConflictKeptManual = "RegistryConflictKeptManual";

    /// <summary>
    /// Синк довідника: прив'язаного елемента немає в ПОВНОМУ знімку джерела
    /// (<c>D-187</c>); запис не видаляється.
    /// </summary>
    public const string RegistrySourceMissing = "RegistrySourceMissing";

    /// <summary>
    /// Синк довідника: елемент джерела без зв'язку <c>dic.RegistryExternalKey</c>;
    /// запис не створюється (прив'язує людина).
    /// </summary>
    public const string RegistryElementUnlinked = "RegistryElementUnlinked";

    /// <summary>
    /// Синк довідника: значення не приводиться до типу поля (<c>ECR-REG-0422</c>)
    /// або атрибут не прочитано (<c>ECR-INT-0404</c>/<c>ECR-INT-0503</c>).
    /// </summary>
    public const string RegistryValueRejected = "RegistryValueRejected";

    /// <summary>
    /// Синк довідника в режимі лише звірки: оновлення, яке синк ЗАПИСАВ би, якби
    /// писав (поле або шлях елемента). Нічого не записано.
    /// </summary>
    /// <remarks>
    /// ⚠ З S7 для <c>External</c>/<c>Hybrid</c> оновлення пишуться через
    /// <c>RegistryEntryWriter</c> і цієї події не дають; лишилась для <c>Local</c>
    /// (зміна шляху елемента, <c>D-49</c>).
    /// </remarks>
    public const string RegistryPendingUpdate = "RegistryPendingUpdate";

    /// <summary>
    /// Синк довідника <c>External</c> (<c>D-212</c> (1)): новий елемент джерела —
    /// синк сам створив запис (код — за <c>CodeMode</c>, назва — ім'я елемента AF).
    /// </summary>
    public const string RegistryAutoCreated = "RegistryAutoCreated";

    /// <summary>
    /// Синк довідника: прив'язаного елемента немає в повному знімку, а політика
    /// <c>OnMissingInSource = Deactivate</c> — запис вимкнено, не видалено (<c>D-212</c>).
    /// </summary>
    public const string RegistryDeactivated = "RegistryDeactivated";

    /// <summary>
    /// Синк довідника <c>External</c>: елемент повернувся в джерело після
    /// <see cref="RegistryDeactivated"/> — запис увімкнено знову (<c>D-212</c> Q6;
    /// для <c>Hybrid</c> вмикає людина, і цієї події синк не пише).
    /// </summary>
    public const string RegistryReactivated = "RegistryReactivated";

    /// <summary>
    /// Синк довідника: значення з джерела порушує правило довідника
    /// (<c>RegistryRuleEngine</c>, <c>ФВ-8.18</c>); запис не змінено.
    /// </summary>
    public const string RegistryRuleViolation = "RegistryRuleViolation";

    /// <summary>
    /// Синк довідника: зв'язок за ключем <c>(DataSourceId, ExternalId)</c> не
    /// знайдено, і запис переприв'язано за запасним <c>ExternalPath</c> (<c>D-212</c> (7)).
    /// </summary>
    public const string RegistryExternalKeyRelinked = "RegistryExternalKeyRelinked";

    /// <summary>
    /// Усі статуси подій журналу покриття (<c>D-118</c>, ФВ-5.23).
    /// </summary>
    /// <remarks>
    /// ⚠ Рядки дослівно ті, що пишуть <c>MaterializeCollectedDataJob</c> і
    /// <c>RegistrySyncJob</c>: фільтр журналу відмовляє на всьому поза цим
    /// переліком, тож новий статус без рядка тут був би невидимим для
    /// адміністратора — саме тим мовчазним пропуском, від якого цей перелік і рятує.
    /// </remarks>
    public static readonly IReadOnlyList<string> KnownStatuses =
    [
        SkippedPeriodClosed, ConflictKeptManual, SkippedPointCeiling, SkippedWriteConflict, SkippedNeedsConfirmation,
        RegistryDiverged, RegistryConflictKeptManual, RegistrySourceMissing, RegistryElementUnlinked,
        RegistryValueRejected, RegistryPendingUpdate, SourceDataRefused,
        RegistryAutoCreated, RegistryDeactivated, RegistryReactivated, RegistryRuleViolation,
        RegistryExternalKeyRelinked, SkippedDependency, PartialCoverage, SkippedNoData,
    ];

    /// <summary>
    /// Матеріалізація (D2-02, HU-13 Q2 варіант A): згортка за часом скінченого періоду
    /// покрила менше порогу (<c>MinPercentGood</c>, HSE301 §4.1/§4.4 «Partial») —
    /// число ЗАПИСАНО, але воно неповне; частка покриття — у <c>Details</c>.
    /// </summary>
    public const string PartialCoverage = "PartialCoverage";

    /// <summary>
    /// Матеріалізація (D2-02): у скінченому періоді немає придатних точок поля —
    /// комірку НЕ оновлено й не очищено, і в ній може лишатися значення попереднього прогону.
    /// </summary>
    public const string SkippedNoData = "SkippedNoData";

    /// <summary>
    /// Збір: плановий запуск пропущено за залежністю (<c>ФВ-13.15</c>) — розклад
    /// чекає успішного прогону розкладу-залежності. Це затримка, а не втрата.
    /// </summary>
    public const string SkippedDependency = "SkippedDependency";

    /// <summary>
    /// Збір: джерело відмовило віддати дані інтервалу з кодом каталогу (дані
    /// нечитабельні — напр. <c>ECR-INT-0422</c> <c>.timestampUnreadable</c>), а не
    /// було недоступне. Інтервал лишається прогалиною; подія — нульової довжини
    /// в момент відмови, інтервал і причина — конвертом у <c>Details</c>
    /// (<c>CollectionStore.RecordCoverageEventAsync</c>).
    /// </summary>
    public const string SourceDataRefused = "SourceDataRefused";

    /// <summary>
    /// ✎ Аудит 31.10 (G4, D-462): СЛУЖБОВА позначка «за інтервал [<c>CoveredFrom</c>, <c>CoveredTo</c>) з атрибута
    /// <c>Details</c> видалено зниклі в джерелі сирі точки». Пише її те саме SQL, що видаляє точки
    /// (<c>CollectionStore.DeleteMissingRawPointsAsync</c>), у тій самій транзакції. Матеріалізація очищує комірку
    /// лише тоді, коли у вікні згортки немає точок І є така позначка, — інакше «точок не було ніколи» (новий
    /// мапінг, місяць поза наздоганянням) мовчки стирав би значення комірки.
    /// </summary>
    /// <remarks>
    /// ⚠ НЕ подія для людини: поза <see cref="KnownStatuses"/>, журнал подій і зведення сповіщень її не показують;
    /// острови покриття (<c>Status IS NULL</c>) її не бачать.
    /// </remarks>
    public const string PointsRemoved = "PointsRemoved";

    /// <summary>Статуси подій синку довідника — підмножина <see cref="KnownStatuses"/>.</summary>
    public static readonly IReadOnlyList<string> RegistryStatuses =
    [
        RegistryDiverged, RegistryConflictKeptManual, RegistrySourceMissing, RegistryElementUnlinked,
        RegistryValueRejected, RegistryPendingUpdate,
        RegistryAutoCreated, RegistryDeactivated, RegistryReactivated, RegistryRuleViolation,
        RegistryExternalKeyRelinked,
    ];

    /// <summary>Записує покритий інтервал.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="coveredFrom">Початок покриття.</param>
    /// <param name="coveredTo">Кінець покриття.</param>
    /// <param name="collectionRunId">Прогін, що його дав.</param>
    public CollectionCoverage(
        int sourceEntityId, DateTime coveredFrom, DateTime coveredTo, long collectionRunId)
    {
        SourceEntityId = sourceEntityId;
        CoveredFrom = coveredFrom;
        CoveredTo = coveredTo;
        CollectionRunId = collectionRunId;
    }

    /// <summary>Той самий конструктор, але без прогону (для <see cref="Skipped"/>).</summary>
    private CollectionCoverage(int sourceEntityId, DateTime coveredFrom, DateTime coveredTo)
    {
        SourceEntityId = sourceEntityId;
        CoveredFrom = coveredFrom;
        CoveredTo = coveredTo;
        CollectionRunId = null;
    }

    /// <summary>
    /// Причина, чому інтервал НЕ перенесено в комірки (<c>D-118</c>).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="periodKey">Період, якого це стосується.</param>
    /// <param name="status">Статус із <see cref="KnownStatuses"/>.</param>
    /// <param name="details">Пояснення для людини; без стеків (ФВ-6.11).</param>
    /// <param name="utcNow">Момент запису.</param>
    /// <remarks>
    /// ⛔ Це ОКРЕМИЙ вид рядка: інтервал зібрано, але значення не лягли в
    /// комірки. Мовчазний пропуск тут — найдорожчий із можливих: збір
    /// відпрацював, звіт склався, а числа за пізній інтервал у ньому немає, і
    /// дізнаються про це на звірці через місяць.
    ///
    /// ⚠ Записується в ТУ САМУ таблицю покриття, а не в окрему: питання «що з
    /// цим інтервалом» має одну відповідь в одному місці.
    ///
    /// ⛔ Q-186. Раніше тут стояв `collectionRunId: 0` — значення-«заглушка»
    /// проти РЕАЛЬНОГО `FK_CCov_Run` на `itg.CollectionRun.Id`, якого з таким
    /// `Id` не існує НІКОЛИ (`IDENTITY` не видає `0`). Кожен виклик падав на
    /// цьому ключі: подія «пропуск»/«конфлікт» НЕ прив'язана до жодного
    /// прогону збору за визначенням, і мала лишатися `NULL`, а не мати
    /// вигаданий ідентифікатор.
    /// </remarks>
    public static CollectionCoverage Skipped(
        int sourceEntityId, int periodKey, string status, string details, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);

        return new CollectionCoverage(sourceEntityId, utcNow, utcNow)
        {
            PeriodKey = periodKey,
            Status = status,
            Details = details,
        };
    }

    /// <summary>
    /// Подія синхронізації довідника (<c>RegistrySyncJob</c>, <c>ФВ-8.10</c>/<c>ФВ-8.11</c>).
    /// </summary>
    /// <param name="sourceEntityId">Сутність джерела, прив'язана до довідника.</param>
    /// <param name="status">Статус із <see cref="RegistryStatuses"/>.</param>
    /// <param name="details">Пояснення для людини; без стеків (ФВ-6.11). Обрізається до <see cref="MaxDetailsLength"/>.</param>
    /// <param name="utcNow">Момент запису.</param>
    /// <remarks>
    /// ⚠ <c>PeriodKey = null</c>: довідник не живе за періодами, і вигаданий
    /// період зробив би подію видимою у фільтрі періоду, до якого вона не має
    /// стосунку. Прогону теж немає (<c>CollectionRunId = null</c>, як у
    /// <see cref="Skipped"/>, Q-186).
    /// </remarks>
    /// <exception cref="ArgumentException">Статус не з <see cref="RegistryStatuses"/>.</exception>
    public static CollectionCoverage SkippedRegistry(
        int sourceEntityId, string status, string details, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);

        // ⛔ Статус матеріалізації тут був би неправдою: подія синку довідника
        // не стосується жодної комірки й жодного періоду.
        if (!RegistryStatuses.Contains(status, StringComparer.Ordinal))
        {
            throw new ArgumentException($"Статус «{status}» не є статусом синку довідника.", nameof(status));
        }

        return new CollectionCoverage(sourceEntityId, utcNow, utcNow)
        {
            PeriodKey = null,
            Status = status,
            Details = details is { Length: > MaxDetailsLength } ? details[..MaxDetailsLength] : details,
        };
    }

    /// <summary>Межа стовпця <c>itg.CollectionCoverage.Details</c> — <c>nvarchar(1000)</c>.</summary>
    public const int MaxDetailsLength = 1000;

    public int SourceEntityId { get; private set; }
    public DateTime CoveredFrom { get; private set; }
    public DateTime CoveredTo { get; private set; }

    /// <summary>Прогін, що дав це покриття; <c>null</c> — подія «пропуск»/«конфлікт» (<see cref="Skipped"/>).</summary>
    public long? CollectionRunId { get; private set; }

    /// <summary>Період, якого стосується статус; <c>null</c> — звичайне покриття.</summary>
    public int? PeriodKey { get; private set; }

    /// <summary>
    /// Статус матеріалізації; <c>null</c> — інтервал покрито звичайним шляхом.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>null</c> тут не «невідомо», а «нічого незвичайного»: рядків
    /// покриття на порядки більше, ніж пропусків, і заповнювати їх усіх
    /// словом «Ok» означало б платити місцем за відсутність інформації.
    /// </remarks>
    public string? Status { get; private set; }

    /// <summary>Пояснення для людини; без стеків (ФВ-6.11).</summary>
    public string? Details { get; private set; }
}

/// <summary>
/// Прогін архівації (<c>itg.ArchiveRun</c>).
/// </summary>
/// <remarks>
/// ⚠ <see cref="LastDonePeriodKey"/> — не діагностика, а те, що робить
/// архівацію **відновлюваною** (АРХ-3a, D-24). Обрив посередині має
/// продовжуватися з наступної партиції, а не починатися спочатку: рік — це
/// десятки мільйонів рядків, і другий прохід не вкладеться у вікно.
/// </remarks>
public sealed class ArchiveRun : Entity<long>
{
    /// <summary>Напрям: у архів.</summary>
    public const string ToArchive = "ToArchive";

    /// <summary>Напрям: з архіву.</summary>
    public const string FromArchive = "FromArchive";

    private ArchiveRun() { }

    /// <summary>Починає прогін архівації.</summary>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="direction"><see cref="ToArchive"/> або <see cref="FromArchive"/>.</param>
    /// <param name="fromPeriodKey">Перший період діапазону.</param>
    /// <param name="toPeriodKey">Останній період діапазону.</param>
    /// <param name="triggeredByUserId">Хто запустив.</param>
    /// <param name="utcNow">Час початку в UTC.</param>
    public ArchiveRun(
        int projectId,
        string direction,
        int fromPeriodKey,
        int toPeriodKey,
        int? triggeredByUserId,
        DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(direction);

        ProjectId = projectId;
        Direction = direction;
        FromPeriodKey = fromPeriodKey;
        ToPeriodKey = toPeriodKey;
        TriggeredByUserId = triggeredByUserId;
        StartedAt = utcNow;
        Status = "Running";
    }

    public int ProjectId { get; private set; }
    public string Direction { get; private set; } = null!;
    public int FromPeriodKey { get; private set; }
    public int ToPeriodKey { get; private set; }

    /// <summary>Останній перенесений період; звідси продовжується після збою.</summary>
    public int? LastDonePeriodKey { get; private set; }

    public DateTime StartedAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }
    public long RowsMoved { get; private set; }

    /// <summary>Три суми джерела: <c>COUNT</c>, <c>CHECKSUM_AGG</c>, <c>SUM</c>.</summary>
    public string? ChecksumSourceJson { get; private set; }

    /// <summary>Ті самі три суми цілі — звіряються перед видаленням джерела.</summary>
    public string? ChecksumTargetJson { get; private set; }

    public string Status { get; private set; } = null!;
    public string? ErrorMessage { get; private set; }
    public int? TriggeredByUserId { get; private set; }

    /// <summary>Фіксує успішно перенесену партицію.</summary>
    /// <param name="periodKey">Період, який щойно завершено.</param>
    /// <param name="rowsMoved">Скільки рядків перенесено.</param>
    /// <remarks>
    /// Викликається ПІСЛЯ звірки контрольних сум цієї партиції: позначити
    /// період завершеним до звірки означало б, що відновлення пропустить
    /// партицію, дані якої не збіглися.
    /// </remarks>
    public void MarkPeriodDone(int periodKey, long rowsMoved)
    {
        LastDonePeriodKey = periodKey;
        RowsMoved += rowsMoved;
    }

    /// <summary>Записує контрольні суми поточної партиції.</summary>
    /// <param name="sourceJson">Суми джерела.</param>
    /// <param name="targetJson">Суми цілі.</param>
    public void RecordChecksums(string? sourceJson, string? targetJson)
    {
        ChecksumSourceJson = sourceJson;
        ChecksumTargetJson = targetJson;
    }

    /// <summary>Фіксує завершення прогону.</summary>
    /// <param name="status">"Succeeded" або "Failed".</param>
    /// <param name="utcNow">Час завершення в UTC.</param>
    /// <param name="errorMessage">Текст помилки при провалі.</param>
    public void Complete(string status, DateTime utcNow, string? errorMessage)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);

        Status = status;
        FinishedAt = utcNow;
        ErrorMessage = errorMessage;
    }
}

/// <summary>
/// ✎ D-582: відкладена постановка Quartz, що ще чекає свого старту (<c>itg.PendingDelayedJob</c>) — автоперерахунок після
/// правки (<c>-auto</c>, ~20 с), ланки джерел і залежні періоди (~10 с).
/// </summary>
/// <remarks>
/// ⛔ Черга Quartz — у пам'яті процесу: триґер, що чекав вікна злиття, зникав разом із процесом, і споживачі лишались
/// мовчки застарілими. Рядок пишеться ДО планування, тіло оновлюється на кожному злитті, а знімається, коли задача стартує
/// чи її скасовано; на старті процесу рядки, чий процес-власник зник, ставляться знову (<c>QuartzDelayedJobRecovery</c>).
/// Пише й читає лише <c>QuartzDelayedJobStore</c> сирим SQL, тому доменних методів немає.
/// </remarks>
public sealed class PendingDelayedJob
{
    private PendingDelayedJob() { }

    /// <summary>Задача Quartz (<c>Тип~ціль~GUID</c>) — вона ж ключ і <c>itg.JobProgress.JobId</c>.</summary>
    public string JobId { get; private set; } = null!;

    /// <summary>Код задачі (повне ім'я маркера).</summary>
    public string JobCode { get; private set; } = null!;

    /// <summary>Актуальне (злите) тіло задачі, JSON.</summary>
    public string Payload { get; private set; } = null!;

    /// <summary>Коли задача мала стартувати, UTC.</summary>
    public DateTime DueAt { get; private set; }

    /// <summary>Хто поставив; <c>null</c> — системна.</summary>
    public int? CreatedByUserId { get; private set; }

    /// <summary>Номер злиття: пізніший запис тіла не затирається ранішим, що прийшов у базу пізніше.</summary>
    public long Revision { get; private set; }

    /// <summary>Момент першої постановки, UTC.</summary>
    public DateTime CreatedAt { get; private set; }
}

/// <summary>
/// Позиція відновлюваного сканування таблиці, що не вміщається в один прогін
/// (<c>itg.ScanCursor</c>).
/// </summary>
/// <remarks>
/// ⛔ ЧОМУ ЦЕ ВЗАГАЛІ ІСНУЄ. Нічна перевірка осиротілих рядків
/// (<c>OrphanScanner</c>) брала <c>Take(20_000)</c> БЕЗ упорядкування, без
/// курсора й без циклу — один запит на ніч проти таблиці, розрахованої на
/// ~108 млн рядків на рік. Тобто щоночі оглядалося одне й те саме довільне
/// вікно, а решта не перевірялася НІКОЛИ, і задача звітувала про успіх в
/// обох випадках. Перевірка, яка не може провалитися, бо майже не дивиться, —
/// це не перевірка, а рядок у розкладі.
///
/// ⚠ Позиція — це ПОВНИЙ ключ рядка <c>(PeriodKey, Id)</c>, а не самий
/// <c>Id</c>, і не «скільки вже пройшли». Первинний ключ <c>doc.TableRow</c>
/// складений і саме в цьому порядку кластерний, тож курсор цієї форми
/// перетворює кожну пачку на засічку по діапазону (<c>Seek</c>), а не на
/// сканування. Лічильник «скільки пройшли» (<c>OFFSET</c>) не дав би ні
/// засічки, ні стійкості до вставок і видалень — після кожної зміни набору
/// він указував би на інший рядок.
///
/// ⚠ Стан ЖИВЕ В БАЗІ, а не в пам'яті процесу: інстансів застосунку кілька, і
/// ніч, яку відпрацював інстанс A, не має починатися спочатку тільки тому, що
/// наступну ніч узяв інстанс B. З тієї ж причини це ОКРЕМА сутність, а не
/// поле <c>MaintenanceRun</c>: прогін — це подія в журналі, яких багато, а
/// позиція — один довгоживучий стан на сканування.
///
/// ⚠ І це НЕ друге серцебиття. Живість задачі тримає
/// <see cref="JobProgress.HeartbeatAt"/> (<c>Q-331</c>) — курсор про життя
/// процесу не знає нічого й знати не повинен: він рухається лише після того,
/// як пачку вже ЗАПИСАНО, тож обірвана посеред пачки ніч просто повторить цю
/// пачку наступного разу (записи сканера ідемпотентні — ознака рахується з
/// даних, а не накопичується).
/// </remarks>
public sealed class ScanCursor
{
    private ScanCursor() { }

    /// <summary>Заводить курсор на початку набору.</summary>
    /// <param name="scanCode">Код сканування — він же ключ.</param>
    /// <param name="utcNow">Момент створення в UTC.</param>
    public ScanCursor(string scanCode, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scanCode);

        ScanCode = scanCode;
        PeriodKeyValue = StartPeriodKeyValue;
        RowId = StartRowId;
        UpdatedAt = utcNow;
    }

    /// <summary>
    /// Ключ періоду, ДО якого включно набір уже пройдено.
    /// </summary>
    /// <remarks>
    /// Початок — <c>0</c>: він строго менший за будь-який реальний
    /// <c>PeriodKey</c> (<c>Year*100 + Sequence</c>), тож «нічого не пройдено»
    /// не потребує окремого прапорця й окремої гілки в предикаті.
    /// </remarks>
    public const int StartPeriodKeyValue = 0;

    /// <summary>Рядок, ДО якого включно пройдено. Початок — <c>0</c>.</summary>
    public const long StartRowId = 0;

    /// <summary>Код сканування; ключ.</summary>
    public string ScanCode { get; private set; } = null!;

    /// <summary>Ключ періоду останнього пройденого рядка.</summary>
    public int PeriodKeyValue { get; private set; }

    /// <summary>Ідентифікатор останнього пройденого рядка в цьому періоді.</summary>
    public long RowId { get; private set; }

    /// <summary>Коли позицію востаннє зрушено.</summary>
    public DateTime UpdatedAt { get; private set; }

    /// <summary>Скільки разів набір пройдено від початку до кінця.</summary>
    /// <remarks>
    /// ⚠ Не декорація. Це єдине число, за яким видно, що сканування справді
    /// ОБХОДИТЬ набір, а не тупцює. Курсор, що росте, і курсор, що замикає
    /// цикли, — різні речі: перший міг би вічно повзти набором, який росте
    /// швидше за нього, і жодного повного обходу так і не зробити.
    /// </remarks>
    public int CyclesCompleted { get; private set; }

    /// <summary>Коли завершено останній повний обхід; <c>null</c> — жодного.</summary>
    public DateTime? LastCycleCompletedAt { get; private set; }

    /// <summary>
    /// Зсуває позицію на останній оброблений рядок.
    /// </summary>
    /// <param name="periodKeyValue">Ключ періоду останнього обробленого рядка.</param>
    /// <param name="rowId">Ідентифікатор останнього обробленого рядка.</param>
    /// <param name="utcNow">Момент зсуву в UTC.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Нова позиція не пізніша за поточну.
    /// </exception>
    /// <remarks>
    /// ⛔ Рух СТРОГО вперед, і порушення — виняток, а не тихе ігнорування.
    /// Курсор, який можна відкотити назад, перетворюється рівно на той дефект,
    /// заради якого писався: сканування, що щоночі починає з того самого
    /// місця. Такий відкат — помилка виклику, і вона має бути чутною в тесті,
    /// а не проявитися через рік як «чомусь не покривається хвіст таблиці».
    /// Обернення на початок — окрема дія (<see cref="CompleteCycle"/>), бо це
    /// інша подія: не помилка, а завершений обхід.
    /// </remarks>
    public void AdvanceTo(int periodKeyValue, long rowId, DateTime utcNow)
    {
        if (periodKeyValue < PeriodKeyValue
            || (periodKeyValue == PeriodKeyValue && rowId <= RowId))
        {
            throw new ArgumentOutOfRangeException(
                nameof(rowId),
                rowId,
                $"Курсор '{ScanCode}' може рухатися лише вперед: "
                + $"поточна позиція ({PeriodKeyValue}, {RowId}), задана ({periodKeyValue}, {rowId}).");
        }

        PeriodKeyValue = periodKeyValue;
        RowId = rowId;
        UpdatedAt = utcNow;
    }

    /// <summary>
    /// Фіксує повний обхід набору і повертає курсор на початок.
    /// </summary>
    /// <param name="utcNow">Момент завершення обходу в UTC.</param>
    /// <remarks>
    /// ⚠ Обернення обов'язкове саме тому, що набір ЖИВИЙ. Рядки додаються
    /// позаду курсора (нові періоди дістають менші <c>Id</c> не завжди, а
    /// закриття періоду взагалі прибирає його рядки з набору), і курсор, що
    /// дійшов до кінця й там залишився, більше не оглянув би нічого ніколи.
    /// </remarks>
    public void CompleteCycle(DateTime utcNow)
    {
        PeriodKeyValue = StartPeriodKeyValue;
        RowId = StartRowId;
        CyclesCompleted++;
        LastCycleCompletedAt = utcNow;
        UpdatedAt = utcNow;
    }
}

/// <summary>Прогін службової задачі (<c>itg.MaintenanceRun</c>).</summary>
/// <remarks>
/// Записується **завжди**, зокрема успішний і порожній. Задача, яка мовчить,
/// коли нічого не знайшла, і мовчить, коли не запустилася, — це задача, про
/// зупинку якої дізнаються з наслідків.
/// </remarks>
public sealed class MaintenanceRun : Entity<long>
{
    private MaintenanceRun() { }

    /// <summary>Починає прогін.</summary>
    /// <param name="jobCode">Код задачі.</param>
    /// <param name="utcNow">Час початку в UTC.</param>
    public MaintenanceRun(string jobCode, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobCode);

        JobCode = jobCode;
        StartedAt = utcNow;
        Status = "Running";
    }

    public string JobCode { get; private set; } = null!;
    public DateTime StartedAt { get; private set; }
    public DateTime? FinishedAt { get; private set; }
    public string Status { get; private set; } = null!;

    /// <summary>Що саме знайдено; читається людиною.</summary>
    public string? DetailsJson { get; private set; }

    /// <summary>Фіксує завершення.</summary>
    /// <param name="status">"Succeeded", "Degraded" або "Failed".</param>
    /// <param name="detailsJson">Подробиці знахідок.</param>
    /// <param name="utcNow">Час завершення в UTC.</param>
    public void Complete(string status, string? detailsJson, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(status);

        Status = status;
        DetailsJson = detailsJson;
        FinishedAt = utcNow;
    }
}

/// <summary>
/// Прогрес фонової задачі (<c>itg.JobProgress</c>).
/// </summary>
/// <remarks>
/// Живе в базі, а не в пам'яті планувальника: інстансів застосунку кілька, і
/// клієнт, що опитує прогрес, потрапляє не обов'язково на той, який задачу
/// виконує.
/// </remarks>
public sealed class JobProgress
{
    private JobProgress() { }

    /// <summary>Створює запис прогресу.</summary>
    /// <param name="jobId">Ідентифікатор задачі — він же ключ.</param>
    /// <param name="jobCode">Код задачі.</param>
    /// <param name="utcNow">Час початку в UTC.</param>
    /// <param name="createdByUserId">
    /// Хто поставив задачу; <c>null</c> — системна задача (за розкладом,
    /// або постановка без інтерактивного користувача). Автор власної
    /// задачі читає її стан без права <c>System.ViewHealth</c> (Q-156).
    /// </param>
    public JobProgress(string jobId, string jobCode, DateTime utcNow, int? createdByUserId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        ArgumentException.ThrowIfNullOrWhiteSpace(jobCode);

        JobId = jobId;
        JobCode = jobCode;
        StartedAt = utcNow;
        UpdatedAt = utcNow;
        HeartbeatAt = utcNow;
        State = "Running";
        CreatedByUserId = createdByUserId;
    }

    public string JobId { get; private set; } = null!;
    public string JobCode { get; private set; } = null!;
    public int Percent { get; private set; }
    public string? Message { get; private set; }
    public string State { get; private set; } = null!;
    public DateTime StartedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }
    public string? Error { get; private set; }

    /// <summary>
    /// The whole reason of the failure when <see cref="Error"/> had to leave entries of a list out; <c>null</c> - there is nothing to add. May be long:
    /// only the details of one job read it, never a list or a poll of a state.
    /// </summary>
    public string? ErrorDetails { get; private set; }

    /// <summary>Хто поставив задачу; <c>null</c> — системна (Q-156).</summary>
    public int? CreatedByUserId { get; private set; }

    /// <summary>
    /// Коли процес-власник востаннє підтвердив, що задача ЖИВА.
    /// </summary>
    /// <remarks>
    /// ⛔ Колонка існує тому, що прибирання на старті (<c>FailStaleAsync</c>)
    /// раніше не мало ЖОДНОГО предиката застарілості й валило кожен рядок у
    /// стані <c>Running</c>/<c>Queued</c>. Інстанс у розгортанні не один
    /// (ціль — 100 одночасних користувачів), тож перезапуск інстанса B
    /// позначав <c>Failed</c> перерахунки й імпорти, які в цю саму мить
    /// виконував інстанс A. Мертвий процес нічого не пише — і тільки це
    /// відрізняє покинуту задачу від чужої живої.
    ///
    /// ⚠ Окремо від <see cref="UpdatedAt"/> НАВМИСНО. <c>UpdatedAt</c> — це
    /// «коли стан востаннє ЗМІНИВСЯ», і за ним упорядкована стрічка останніх
    /// задач; якби биття писалося туди, задача пересувалася б угору списку від
    /// самого факту, що вона ще жива, без жодної нової інформації для читача.
    ///
    /// ⚠ <c>null</c> — рядок, створений до появи цієї колонки. Такий процес
    /// уже точно не існує (він зупинявся, щоб розгорнути цю міграцію), тож
    /// <c>null</c> читається як «биття не було ніколи» = покинута.
    /// </remarks>
    public DateTime? HeartbeatAt { get; private set; }

    /// <summary>Межа стовпця <see cref="CorrelationId"/> — як у <c>aud.*</c> і в <c>X-Correlation-Id</c>.</summary>
    public const int MaxCorrelationIdLength = 64;

    /// <summary>
    /// Номер спроби поточного/останнього прогону: 1 — перший запуск, далі +1 на
    /// кожен автоматичний повтор після збою (BE-08).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>null</c> — задача ще не стартувала або рядок старший за колонку.
    /// Ручний перезапуск починає нову серію з 1 — так само, як лічильник
    /// ретраїв Quartz (<c>QuartzJobScheduler.RestartAsync</c>).
    /// </remarks>
    public int? Attempt { get; private set; }

    /// <summary>
    /// Ідентифікатор кореляції: той самий, під яким у лог пишуться запит, що
    /// поставив задачу, і рядки самої задачі (BE-08).
    /// </summary>
    public string? CorrelationId { get; private set; }

    /// <summary>
    /// Момент ПЕРШОЇ постановки в чергу, UTC (BE-08). Не перезаписується ні
    /// стартом (<see cref="StartedAt"/> перезаписується), ні ручним перезапуском.
    /// </summary>
    /// <remarks>⚠ <c>null</c> — задача за розкладом (її ніхто не ставив) або рядок старший за колонку.</remarks>
    public DateTime? CreatedAt { get; private set; }

    /// <summary>Код каталогу помилок останнього провалу (BE-08); <c>null</c> — не провалювалась.</summary>
    public string? ErrorCode { get; private set; }

    /// <summary>Документ, якого стосується задача (BE-08); <c>null</c> — задача не документна.</summary>
    public long? DocumentId { get; private set; }

    /// <summary>Межа стовпця <see cref="ErrorCode"/>.</summary>
    public const int MaxErrorCodeLength = 32;

    /// <summary>Межа стовпця <see cref="InstanceId"/>.</summary>
    public const int MaxInstanceIdLength = 64;

    /// <summary>
    /// Процес, що тримає задачу в черзі або виконує її: <c>{машина}/{GUID процесу}</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Потрібен прибиранню на старті: рядки ПОПЕРЕДНЬОГО процесу цієї ж
    /// машини зі свіжим биттям без нього не відрізнити від живих рядків сусіда
    /// (<c>AbandonedWorkSweeper</c>). <c>null</c> — рядок старший за колонку;
    /// такий закриває лише прибирання за віком биття.
    /// </remarks>
    public string? InstanceId { get; private set; }

    private void SetInstance(string? instanceId)
    {
        if (instanceId is null)
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(instanceId.Length, MaxInstanceIdLength);
        InstanceId = instanceId;
    }

    /// <summary>Межа стовпця <see cref="Lane"/> (<c>varchar(32)</c>).</summary>
    public const int MaxLaneLength = 32;

    /// <summary>Межа стовпця <see cref="TargetKey"/>.</summary>
    public const int MaxTargetKeyLength = 200;

    /// <summary>Length of <see cref="JobId"/>. In Quartz mode the id carries the target too.</summary>
    public const int MaxJobIdLength = 100;

    // ── Черга в базі (MI-02, D-208). Пише й читає лише IJobQueue сирим SQL,
    // тому доменних методів немає; усі колонки nullable, без backfill.

    /// <summary>
    /// Лейн черги; <c>null</c> — рядок-дзеркало Quartz (старий світ), черга
    /// його не бере, прибирання на старті — навпаки, лише такі.
    /// </summary>
    public string? Lane { get; private set; }

    /// <summary>Аргументи задачі, JSON; <c>null</c> — дзеркало Quartz.</summary>
    public string? Payload { get; private set; }

    /// <summary>
    /// Коли задачу можна брати (годинник СУБД). Для рядка черги обов'язковий —
    /// <c>CK_JobProgress_QueueShape</c>.
    /// </summary>
    public DateTime? AvailableAt { get; private set; }

    /// <summary>
    /// ✎ JQ-FIFO (b10): порядок вставки рядка — значення послідовності <c>itg.JobProgressEnqueueSeq</c>, яке ставить база
    /// (DEFAULT). Розв'язує рівність <see cref="AvailableAt"/> (точність — мілісекунда) у claim черги: доти нічию розв'язував
    /// випадковий GUID у <c>JobId</c>, і FIFO двох постановок однієї мілісекунди не трималося. <c>null</c> — рядок до міграції.
    /// </summary>
    public long? EnqueueSeq { get; private set; }

    /// <summary>Кінець оренди <c>Running</c>; прострочена — підлягає переклейму.</summary>
    public DateTime? LeaseUntil { get; private set; }

    /// <summary>Токен поточної оренди: кожне захоплення видає новий (fencing).</summary>
    public Guid? ClaimToken { get; private set; }

    /// <summary>
    /// Ціль <c>{ТипМаркера}~{ціль}</c>: щонайбільше одна <c>Queued</c> і одна
    /// <c>Running</c> на ціль (<c>UX_JobProgress_Target_*</c>).
    /// </summary>
    public string? TargetKey { get; private set; }

    /// <summary>
    /// Батько розкладу: persisted-проєкція <c>$.fanOutParentJobId</c> з <see cref="Payload"/>
    /// (стовпець обчислює база, код його не пише) — лише щоб шукати дітей за індексом.
    /// </summary>
    public string? FanOutParentJobId { get; private set; }

    /// <summary>Коли попросили скасувати <c>Running</c>; <c>null</c> — не просили.</summary>
    public DateTime? CancelRequestedAt { get; private set; }

    /// <summary>
    /// Скільки разів задачу переклеймили після втраченої оренди — окремо від
    /// <see cref="Attempt"/> (ретраї виконавця); <c>null</c> — жодного.
    /// </summary>
    public int? ReclaimCount { get; private set; }

    /// <summary>
    /// Підтверджує, що задача досі виконується.
    /// </summary>
    /// <param name="utcNow">Момент биття в UTC.</param>
    /// <remarks>
    /// ⚠ НЕ чіпає ні <see cref="Percent"/>, ні <see cref="Message"/>, ні
    /// <see cref="UpdatedAt"/>: биття — це ознака життя, а не прогрес. Довгий
    /// імпорт, який годину не повідомляє відсотків, лишається живим саме
    /// завдяки цьому, і при цьому не вдає, ніби щось порахував.
    /// </remarks>
    public void Heartbeat(DateTime utcNow) => HeartbeatAt = utcNow;

    /// <summary>
    /// Позначає рядок-дзеркало Quartz дитиною розкладу <paramref name="parentJobId"/> (UAT recalc-progress, 08.11).
    /// </summary>
    /// <param name="parentJobId">Батьківська задача-розклад.</param>
    /// <remarks>
    /// ⛔ Стовпець <see cref="FanOutParentJobId"/> база обчислює з <see cref="Payload"/>. Рядок черги в базі несе
    /// payload задачі; дзеркало Quartz не несло нічого, тож у типовому режимі (<c>Jobs:Queue:Mode = Quartz</c>)
    /// батько перерахунку проєкту не мав жодної дитини, і стан «завершено» з'являвся за секунду після
    /// розкладу, поки 92 документи ще рахувались. Тут — лише позначка батька, не тіло задачі: дзеркалу воно
    /// не потрібне (його виконує Quartz із власного JobDataMap). Рядок черги (<see cref="Lane"/> задано) не
    /// чіпається — його payload пише черга.
    /// </remarks>
    public void TagFanOutParent(string parentJobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parentJobId);

        if (Lane is not null)
        {
            return;
        }

        Payload = System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, string>(StringComparer.Ordinal) { ["fanOutParentJobId"] = parentJobId });
    }

    /// <summary>
    /// Ставить стан «у черзі».
    /// </summary>
    /// <param name="utcNow">Момент постановки в UTC.</param>
    /// <remarks>
    /// ⚠ Запис зʼявляється вже при ПОСТАНОВЦІ, а не при запуску. Інакше між
    /// відповіддю <c>202</c> з <c>jobId</c> і фактичним стартом задачі стан
    /// не існує — і клієнт, який опитує його одразу, отримує <c>404</c> на
    /// задачу, яку щойно прийняли.
    /// </remarks>
    /// <param name="correlationId">Кореляція запиту-постановника; <c>null</c> — лишити наявну.</param>
    /// <param name="documentId">Документ задачі; <c>null</c> — лишити наявний.</param>
    /// <param name="instanceId">Процес, у чиїй черзі задача; <c>null</c> — лишити наявний.</param>
    public void Queue(DateTime utcNow, string? correlationId = null, long? documentId = null, string? instanceId = null)
    {
        SetCorrelation(correlationId);
        SetInstance(instanceId);
        CreatedAt ??= utcNow;
        DocumentId = documentId ?? DocumentId;
        Attempt = null;
        State = "Queued";
        Percent = 0;
        Message = null;
        Error = null;
        ErrorDetails = null;
        ErrorCode = null;
        UpdatedAt = utcNow;

        // ⚠ Биття оновлюється і тут. Задача в черзі ще не має власника, який
        // би його оновлював, але щойно поставлена в чергу задача — ЖИВА, і
        // прибирання, що йде паралельно на сусідньому інстансі, не сміє її
        // забрати. Те саме стосується ручного перезапуску (`RestartAsync`).
        HeartbeatAt = utcNow;
    }

    /// <summary>Ставить стан «виконується».</summary>
    /// <param name="utcNow">Момент старту в UTC.</param>
    /// <param name="attempt">Номер спроби, від 1.</param>
    /// <param name="correlationId">Кореляція прогону; <c>null</c> — лишити наявну.</param>
    /// <param name="instanceId">Процес, що виконує задачу; <c>null</c> — лишити наявний.</param>
    public void Begin(DateTime utcNow, int attempt = 1, string? correlationId = null, string? instanceId = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);

        SetCorrelation(correlationId);
        SetInstance(instanceId);
        Attempt = attempt;
        State = "Running";
        Percent = 0;
        Message = null;
        Error = null;
        ErrorDetails = null;
        ErrorCode = null;
        StartedAt = utcNow;
        UpdatedAt = utcNow;
        HeartbeatAt = utcNow;
    }

    /// <summary>Оновлює прогрес.</summary>
    /// <param name="percent">Відсоток 0…100.</param>
    /// <param name="message">Що зараз відбувається.</param>
    /// <param name="utcNow">Момент оновлення в UTC.</param>
    public void Report(int percent, string? message, DateTime utcNow)
    {
        Percent = Math.Clamp(percent, 0, 100);
        Message = message;
        UpdatedAt = utcNow;

        // Повідомлення прогресу — теж доказ життя, і найдешевший: задача, що
        // регулярно звітує, не потребує окремого биття взагалі.
        HeartbeatAt = utcNow;
    }

    /// <summary>Limit of <see cref="ErrorDetails"/>.</summary>
    public const int MaxErrorDetailsLength = 100_000;

    /// <summary>
    /// The whole reason as it may be stored. A longer one is left out: the end of it cut off would show a piece of an envelope, and
    /// <see cref="Error"/> tells the reason anyway.
    /// </summary>
    /// <param name="details">The whole reason.</param>
    public static string? WithinDetails(string? details) => details is { Length: > MaxErrorDetailsLength } ? null : details;

    /// <summary>Фіксує завершення задачі.</summary>
    /// <param name="state">"Succeeded" або "Failed".</param>
    /// <param name="error">Текст помилки при провалі.</param>
    /// <param name="utcNow">Момент завершення в UTC.</param>
    /// <param name="errorCode">Код каталогу помилок при провалі (BE-08).</param>
    /// <param name="errorDetails">The whole reason (<see cref="ErrorDetails"/>); <c>null</c> - <paramref name="error"/> is whole.</param>
    public void Finish(string state, string? error, DateTime utcNow, string? errorCode = null, string? errorDetails = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(state);

        if (errorCode is not null)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(errorCode.Length, MaxErrorCodeLength);
        }

        State = state;
        Error = error;
        ErrorDetails = WithinDetails(errorDetails);
        ErrorCode = errorCode;
        UpdatedAt = utcNow;
        Percent = error is null ? 100 : Percent;
    }

    /// <summary>Ставить кореляцію, якщо її передали; довша за стовпець — відмова, не обрізання.</summary>
    private void SetCorrelation(string? correlationId)
    {
        if (string.IsNullOrWhiteSpace(correlationId))
        {
            return;
        }

        ArgumentOutOfRangeException.ThrowIfGreaterThan(correlationId.Length, MaxCorrelationIdLength);
        CorrelationId = correlationId;
    }
}
