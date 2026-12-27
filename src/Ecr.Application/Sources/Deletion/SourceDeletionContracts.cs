// src/Ecr.Application/Sources/Deletion/SourceDeletionContracts.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Sources.Deletion;

/// <summary>Один пункт групи наслідків: що саме зачеплено.</summary>
/// <param name="Code">Код (документа, потоку, методології, розкладу…).</param>
/// <param name="Label">Підпис для людини; <c>null</c> — показати код.</param>
/// <param name="Status">Стан (<c>Draft</c>, <c>Approved</c>, <c>Archived</c>, <c>notApproved</c>…); <c>null</c> — без стану.</param>
/// <param name="Detail">Подробиці одним рядком мовою даних (місяці, кількості); <c>null</c> — немає.</param>
public sealed record SourceDeleteImpactItem(string Code, string? Label = null, string? Status = null, string? Detail = null);

/// <summary>Група наслідків одного виду.</summary>
/// <param name="Kind">Вид групи (<see cref="SourceDeleteImpactKinds"/>); клієнт бере підпис з каталогу <c>sources.delete.group.{kind}</c>.</param>
/// <param name="Count">Скільки всього (пунктів може бути менше — стеля переліку).</param>
/// <param name="Items">Пункти (не більше <see cref="SourceDeleteImpactBuilder.MaxItems"/>).</param>
public sealed record SourceDeleteImpactGroup(string Kind, int Count, IReadOnlyList<SourceDeleteImpactItem> Items);

/// <summary>Види груп наслідків.</summary>
public static class SourceDeleteImpactKinds
{
    /// <summary>Сутності збору, що видаляються разом.</summary>
    public const string Entities = "entities";

    /// <summary>Потоки зовнішніх розрахунків (колонка «Feeds»), що видаляються разом.</summary>
    public const string Streams = "streams";

    /// <summary>Документи, що читають сутності (мапи полів, подій, вікон рядків), за станом.</summary>
    public const string Documents = "documents";

    /// <summary>Проєкти, до яких прив'язані потоки.</summary>
    public const string Projects = "projects";

    /// <summary>Методології й шаблони: <c>STREAMVALUE</c> на потік, мапи полів сутностей.</summary>
    public const string Methodologies = "methodologies";

    /// <summary>Довідники, розклади збору, набори звітів і вʼюхи <c>rpt</c>.</summary>
    public const string Configuration = "configuration";
}

/// <summary>Ключі причин відмови (409) і стану «зайнято».</summary>
public static class SourceDeleteKeys
{
    /// <summary>Є погоджений місяць потоку чи погоджений документ, що читає сутність — спершу Reopen.</summary>
    public const string Approved = "err.ECR-JOB-0409.sourceDeleteApproved";

    /// <summary>Дані в архіві (B69: архів незмінний) — лише «Вимкнути».</summary>
    public const string Archived = "err.ECR-JOB-0409.sourceDeleteArchived";

    /// <summary>Потік читає <c>STREAMVALUE</c> в іншій методології — прогін споживача впав би.</summary>
    public const string StreamValue = "err.ECR-JOB-0409.sourceDeleteStreamValue";

    /// <summary>F198: another stream is a shadow of this one - without it the shadow would get into the reports.</summary>
    public const string ShadowExists = "err.ECR-JOB-0409.sourceDeleteShadow";

    /// <summary>Іде збір, синк чи розрахунок — видалення лишило б недописані рядки.</summary>
    public const string Busy = "err.ECR-JOB-0409.deleteBusy";

    /// <summary>Перелік наслідків змінився після того, як людина його побачила.</summary>
    public const string ImpactChanged = "err.ECR-JOB-0409.deleteImpactChanged";

    /// <summary>Об'єкт змінили після читання (<c>If-Match</c>).</summary>
    public const string Changed = "err.ECR-JOB-0409.sourceDeleteChanged";

    /// <summary>Відновлення неможливе: стирання почалося або минув строк утримання.</summary>
    public const string RestoreExpired = "err.ECR-JOB-0409.sourceRestoreExpired";

    /// <summary>Відновлення неможливе: батьківське з'єднання чи сутність видалені — спершу відновити їх.</summary>
    public const string RestoreParentDeleted = "err.ECR-JOB-0409.sourceRestoreParentDeleted";

    /// <summary>422: набрана назва не збіглася.</summary>
    public const string NameMismatch = "err.ECR-REQ-0422.sourceDeleteNameMismatch";

    /// <summary>422: причини немає або вона задовга.</summary>
    public const string ReasonRequired = "err.ECR-REQ-0422.sourceDeleteReasonRequired";

    /// <summary>422: немає <c>If-Match</c> чи хешу наслідків.</summary>
    public const string IfMatchRequired = "err.ECR-REQ-0422.sourceDeleteIfMatch";

    /// <summary>404: об'єкт уже видалено (у кошику).</summary>
    public const string AlreadyDeleted = "err.ECR-INT-0404.sourceDeleted";

    /// <summary>404: об'єкта немає.</summary>
    public const string NotFound = "err.ECR-INT-0404.sourceDeleteTarget";

    /// <summary>Подія журналу безпеки: м'яке видалення.</summary>
    public const string DeletedEvent = "SourceObjectDeleted";

    /// <summary>Подія журналу безпеки: відновлення.</summary>
    public const string RestoredEvent = "SourceObjectRestored";

    /// <summary>Подія журналу безпеки: остаточне стирання.</summary>
    public const string PurgedEvent = "SourceObjectPurged";

    /// <summary>Подія журналу: стирання зупинено блоком (L-рев'ю #1300 HIGH-1).</summary>
    public const string PurgeBlockedEvent = "SourceObjectPurgeBlocked";
}

/// <summary>Попередній перегляд видалення — що зникне, що заважає, що зараз іде.</summary>
/// <param name="Kind">Вид об'єкта.</param>
/// <param name="Id">Об'єкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва — саме її людина набирає для підтвердження (точно, з регістром).</param>
/// <param name="Version">Значення для <c>If-Match</c>.</param>
/// <param name="ImpactHash">Хеш переліку наслідків — у тіло видалення (<c>impactHash</c>).</param>
/// <param name="Blocker">Перша причина відмови (ключ каталогу); <c>null</c> — видаляти можна.</param>
/// <param name="Blockers">Усі причини відмови з переліком того, що заважає.</param>
/// <param name="Groups">Групи наслідків.</param>
/// <param name="Counts">Кількості рядків, що буде стерто, за таблицями (<c>schema.Table</c>).</param>
/// <param name="Running">Що зараз іде (збір, синк, розрахунок); непорожньо — видалення відмовить <c>deleteBusy</c>.</param>
/// <param name="RetentionDays">Скільки днів видалене можна відновити.</param>
public sealed record SourceDeleteImpactDto(
    SourceDeletionKind Kind,
    int Id,
    string Code,
    string Name,
    string Version,
    string ImpactHash,
    string? Blocker,
    IReadOnlyList<SourceDeleteBlocker> Blockers,
    IReadOnlyList<SourceDeleteImpactGroup> Groups,
    IReadOnlyDictionary<string, long> Counts,
    IReadOnlyList<SourceDeleteImpactItem> Running,
    int RetentionDays);

/// <summary>Причина відмови з переліком того, що заважає.</summary>
/// <param name="Key">Ключ каталогу причини.</param>
/// <param name="Items">Що саме заважає.</param>
public sealed record SourceDeleteBlocker(string Key, IReadOnlyList<SourceDeleteImpactItem> Items);

/// <summary>Тіло видалення.</summary>
/// <param name="ConfirmName">Назва, набрана людиною (точний збіг з <see cref="SourceDeleteImpactDto.Name"/>).</param>
/// <param name="Reason">Причина (обов'язкова, до 500 символів; іде в журнал безпеки).</param>
/// <param name="ImpactHash">Хеш наслідків з попереднього перегляду.</param>
public sealed record SourceDeleteRequest(string? ConfirmName, string? Reason, string? ImpactHash);

/// <summary>Відповідь 202: об'єкт видалено м'яко, стирання поставлено.</summary>
/// <param name="DeletionId">Запис кошика.</param>
/// <param name="JobId">Задача фонового стирання (стартує не раніше <paramref name="PurgeAfter"/>).</param>
/// <param name="PurgeAfter">Коли дані буде стерто остаточно (UTC).</param>
public sealed record SourceDeleteAccepted(int DeletionId, string JobId, DateTime PurgeAfter);

/// <summary>Рядок кошика.</summary>
/// <param name="Id">Запис кошика.</param>
/// <param name="Kind">Вид об'єкта.</param>
/// <param name="ObjectId">Об'єкт.</param>
/// <param name="Code">Код.</param>
/// <param name="Name">Назва.</param>
/// <param name="DeletedAt">Коли видалено.</param>
/// <param name="DeletedByUserId">Хто видалив.</param>
/// <param name="Reason">Причина.</param>
/// <param name="PurgeAfter">Коли буде стерто.</param>
/// <param name="State">Стан.</param>
/// <param name="RowsPurged">Стерто рядків.</param>
/// <param name="RowsTotal">Усього рядків на початку стирання.</param>
/// <param name="JobId">Задача стирання.</param>
/// <param name="DataSourceId">З'єднання об'єкта (для фільтра на сторінці з'єднання).</param>
/// <param name="CanRestore">Чи можна відновити зараз.</param>
/// <param name="Blocked">Що зупинило стирання (стан <see cref="SourceDeletionState.PurgeBlocked"/>); <c>null</c> — нічого.</param>
/// <param name="BlockedAt">Коли стирання зупинено.</param>
public sealed record SourceDeletionView(
    int Id,
    SourceDeletionKind Kind,
    int ObjectId,
    string Code,
    string Name,
    DateTime DeletedAt,
    int DeletedByUserId,
    string Reason,
    DateTime PurgeAfter,
    SourceDeletionState State,
    long RowsPurged,
    long RowsTotal,
    string? JobId,
    int? DataSourceId,
    bool CanRestore,
    SourceDeleteBlocker? Blocked = null,
    DateTime? BlockedAt = null);

/// <summary>
/// Що саме видаляється: об'єкт і все, що йде разом із ним (сутності з'єднання, підлеглі сутності, потоки, що їх читають).
/// </summary>
/// <param name="Kind">Вид кореня.</param>
/// <param name="ObjectId">Корінь.</param>
/// <param name="Code">Код кореня.</param>
/// <param name="Name">Назва кореня (для підтвердження).</param>
/// <param name="Version">Версія кореня для <c>If-Match</c>.</param>
/// <param name="DataSourceId">З'єднання кореня.</param>
/// <param name="EntityIds">Сутності збору, що видаляються.</param>
/// <param name="StreamIds">Потоки, що видаляються.</param>
/// <param name="DeletedAt">Корінь уже видалено м'яко; <c>null</c> — ні.</param>
public sealed record SourceDeletionScope(
    SourceDeletionKind Kind,
    int ObjectId,
    string Code,
    string Name,
    string Version,
    int? DataSourceId,
    IReadOnlyList<int> EntityIds,
    IReadOnlyList<int> StreamIds,
    DateTime? DeletedAt);

/// <summary>Налаштування кошика: <c>Sources:DeleteRetentionDays</c>, <c>Sources:PurgeBatchSize</c>.</summary>
/// <param name="RetentionDays">Скільки днів видалене відновлюване (0 — стирання одразу).</param>
/// <param name="BatchSize">Рядків в одній порції стирання (<c>DELETE TOP (N)</c>).</param>
public sealed record SourceDeletionPolicy(int RetentionDays, int BatchSize)
{
    /// <summary>Ключ строку утримання.</summary>
    public const string RetentionDaysKey = "Sources:DeleteRetentionDays";

    /// <summary>Ключ розміру порції.</summary>
    public const string BatchSizeKey = "Sources:PurgeBatchSize";

    /// <summary>Типовий строк — рішення людини 17.12 («Кошик 30 днів»).</summary>
    public const int DefaultRetentionDays = 30;

    /// <summary>Типова порція: кожна — своя транзакція, журнал транзакцій не росте.</summary>
    public const int DefaultBatchSize = 5_000;

    /// <summary>Типова політика.</summary>
    public static SourceDeletionPolicy Default { get; } = new(DefaultRetentionDays, DefaultBatchSize);
}

/// <summary>
/// Збирач одного виду залежностей (точки, мапи, розклади, потоки, <c>STREAMVALUE</c>, звіти, довідники, документи, що йде).
/// </summary>
/// <remarks>
/// ⛔ Жодних кодів, типів джерела чи імен таблиць у правилах: збирач працює за ключами обсягу
/// (<see cref="SourceDeletionScope.EntityIds"/>, <see cref="SourceDeletionScope.StreamIds"/>), транспорт значення не має.
/// </remarks>
public interface ISourceDeleteImpactProvider
{
    /// <summary>Додає свої групи, лічильники, причини відмови й «що йде».</summary>
    /// <param name="impact">Перегляд, що збирається.</param>
    /// <param name="ct">Скасування.</param>
    public Task ContributeAsync(SourceDeleteImpactBuilder impact, CancellationToken ct);
}

/// <summary>
/// ✎ L-рев'ю #1300 HIGH-1/HIGH-2: збирач, що дає причини відмови (погоджене, архів, <c>STREAMVALUE</c>). Його проганяють і в
/// транзакції видалення, і перед кожною порцією стирання — під замками <see cref="ISourceDeletionStore.LockBlockersAsync"/>.
/// </summary>
public interface ISourceDeleteBlockerProvider : ISourceDeleteImpactProvider;

/// <summary>Збирач «що йде зараз» (збір, синк, розрахунок): стирання чекає, доки воно закінчиться.</summary>
public interface ISourceDeleteBusyProvider : ISourceDeleteImpactProvider;

/// <summary>
/// Перевірка перед порцією стирання — у транзакції порції, під замками блоків. Повертає причину, що зупиняє стирання, або
/// <c>null</c>.
/// </summary>
/// <param name="scope">Обсяг (як його бачить стирання зараз).</param>
/// <param name="ct">Скасування.</param>
public delegate Task<SourceDeleteBlocker?> SourcePurgeGuard(SourceDeletionScope scope, CancellationToken ct);

/// <summary>Перегляд, що збирається збирачами.</summary>
/// <param name="scope">Обсяг видалення.</param>
public sealed class SourceDeleteImpactBuilder(SourceDeletionScope scope)
{
    /// <summary>Стеля пунктів у групі (решта — лише в лічильнику групи).</summary>
    public const int MaxItems = 200;

    private readonly List<SourceDeleteImpactGroup> _groups = [];
    private readonly SortedDictionary<string, long> _counts = new(StringComparer.Ordinal);
    private readonly List<SourceDeleteBlocker> _blockers = [];
    private readonly List<SourceDeleteImpactItem> _running = [];

    /// <summary>Обсяг.</summary>
    public SourceDeletionScope Scope { get; } = scope;

    /// <summary>Додає групу (порожня — теж: людина бачить «0»).</summary>
    /// <param name="kind">Вид.</param>
    /// <param name="items">Пункти.</param>
    /// <param name="count">Усього; <c>null</c> — кількість пунктів.</param>
    public void AddGroup(string kind, IReadOnlyList<SourceDeleteImpactItem> items, int? count = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        var existing = _groups.FindIndex(g => g.Kind == kind);
        if (existing >= 0)
        {
            var merged = _groups[existing].Items.Concat(items).Take(MaxItems).ToList();
            _groups[existing] = new SourceDeleteImpactGroup(kind, _groups[existing].Count + (count ?? items.Count), merged);
            return;
        }

        _groups.Add(new SourceDeleteImpactGroup(kind, count ?? items.Count, [.. items.Take(MaxItems)]));
    }

    /// <summary>Додає лічильник рядків.</summary>
    /// <param name="key">Ключ (<c>schema.Table</c> чи назва лічильника).</param>
    /// <param name="value">Значення (додається до наявного).</param>
    public void AddCount(string key, long value)
        => _counts[key] = _counts.TryGetValue(key, out var current) ? current + value : value;

    /// <summary>Причина відмови з переліком.</summary>
    /// <param name="key">Ключ каталогу.</param>
    /// <param name="items">Що заважає (порожньо — причини немає, нічого не додається).</param>
    public void Block(string key, IReadOnlyList<SourceDeleteImpactItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count > 0)
        {
            _blockers.Add(new SourceDeleteBlocker(key, [.. items.Take(MaxItems)]));
        }
    }

    /// <summary>Що зараз іде.</summary>
    /// <param name="item">Пункт.</param>
    public void Busy(SourceDeleteImpactItem item) => _running.Add(item);

    /// <summary>Групи в порядку показу.</summary>
    public IReadOnlyList<SourceDeleteImpactGroup> Groups => _groups;

    /// <summary>Лічильники.</summary>
    public IReadOnlyDictionary<string, long> Counts => _counts;

    /// <summary>Причини відмови.</summary>
    public IReadOnlyList<SourceDeleteBlocker> Blockers => _blockers;

    /// <summary>Що йде.</summary>
    public IReadOnlyList<SourceDeleteImpactItem> Running => _running;
}

/// <summary>Сховище кошика й стирання.</summary>
public interface ISourceDeletionStore
{
    /// <summary>Обсяг видалення об'єкта.</summary>
    /// <param name="kind">Вид.</param>
    /// <param name="id">Об'єкт.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>null</c> — об'єкта немає.</returns>
    public Task<SourceDeletionScope?> ResolveScopeAsync(SourceDeletionKind kind, int id, CancellationToken ct);

    /// <summary>Обсяг запису кошика (як його бачить стирання зараз); <c>null</c> — запису чи кореня вже немає.</summary>
    /// <param name="deletionId">Запис.</param>
    /// <param name="ct">Скасування.</param>
    public Task<SourceDeletionScope?> ScopeOfDeletionAsync(int deletionId, CancellationToken ct);

    /// <summary>Чи об'єкт у кошику (сам або разом із батьком): будь-яка зміна, запуск чи синк за ідентифікатором — відмова.</summary>
    /// <param name="kind">Вид.</param>
    /// <param name="id">Об'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> IsTrashedAsync(SourceDeletionKind kind, int id, CancellationToken ct);

    /// <summary>
    /// ✎ L-рев'ю #1300 HIGH-2: у ПОТОЧНІЙ транзакції бере <c>UPDLOCK, HOLDLOCK</c> на те, що змінюють погодження, подання й
    /// публікація: стани аркушів документів обсягу (ті самі документи, що й у переліку та стиранні), місяці потоків, опубліковані
    /// версії методологій. Доки транзакція жива, блок не з'явиться й не зникне.
    /// </summary>
    /// <param name="scope">Обсяг.</param>
    /// <param name="ct">Скасування.</param>
    public Task LockBlockersAsync(SourceDeletionScope scope, CancellationToken ct);

    /// <summary>Живий запис кошика (видалено чи стирається) об'єкта; <c>null</c> — немає.</summary>
    /// <param name="kind">Вид.</param>
    /// <param name="id">Об'єкт.</param>
    /// <param name="ct">Скасування.</param>
    public Task<SourceDeletionView?> FindLiveAsync(SourceDeletionKind kind, int id, CancellationToken ct);

    /// <summary>
    /// М'яке видалення в ПОТОЧНІЙ транзакції: позначка <c>DeletedAt</c> на корені, сутностях і потоках обсягу, вимкнення
    /// сутностей, потоків, розкладів, мап полів і подій (що було ввімкнено — у знімок для відновлення), рядок кошика.
    /// </summary>
    /// <param name="scope">Обсяг.</param>
    /// <param name="request">Хто, чому, що бачив.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Запис кошика.</returns>
    public Task<int> SoftDeleteAsync(SourceDeletionScope scope, SourceSoftDelete request, CancellationToken ct);

    /// <summary>Записує задачу стирання в рядок кошика.</summary>
    /// <param name="deletionId">Запис.</param>
    /// <param name="jobId">Задача.</param>
    /// <param name="ct">Скасування.</param>
    public Task SetJobAsync(int deletionId, string jobId, CancellationToken ct);

    /// <summary>
    /// Відновлення в ПОТОЧНІЙ транзакції: лише запис у стані «видалено» (під <c>UPDLOCK</c>); повертає те, що було
    /// ввімкнено, знімає <c>DeletedAt</c>.
    /// </summary>
    /// <param name="deletionId">Запис.</param>
    /// <param name="userId">Хто відновлює.</param>
    /// <param name="utcNow">Зараз.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Відновлені сутності й потоки (для повернення розкладів у планувальник); <c>null</c> — запис уже не «видалено».</returns>
    public Task<SourceRestored?> RestoreAsync(int deletionId, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>Записи кошика (видалені, що стираються, і стерті/відновлені за строк утримання).</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<SourceDeletionView>> ListAsync(CancellationToken ct);

    /// <summary>Записи, яким настав час стирання (або стирання обірвалось).</summary>
    /// <param name="utcNow">Зараз.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> DueAsync(DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Одна порція стирання у СВОЇЙ транзакції: <c>DELETE TOP (N)</c> з найглибшої залежної таблиці, що ще має рядки обсягу;
    /// коли залежних не лишилось — рядки потоків, сутностей і з'єднання, і запис стає «стерто».
    /// </summary>
    /// <param name="deletionId">Запис.</param>
    /// <param name="batchSize">Розмір порції.</param>
    /// <param name="utcNow">Зараз.</param>
    /// <param name="guard">
    /// ⛔ L-рев'ю #1300 HIGH-1: перевірка блоків у транзакції порції під <see cref="LockBlockersAsync"/>; причина — порції немає,
    /// запис стає <see cref="SourceDeletionState.PurgeBlocked"/>.
    /// </param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Стан після порції.</returns>
    public Task<SourcePurgeStep> PurgeStepAsync(int deletionId, int batchSize, DateTime utcNow, SourcePurgeGuard guard, CancellationToken ct);
}

/// <summary>Хто, чому й що бачив при м'якому видаленні.</summary>
/// <param name="UserId">Хто.</param>
/// <param name="Reason">Причина.</param>
/// <param name="ImpactHash">Хеш наслідків.</param>
/// <param name="ImpactJson">Знімок наслідків.</param>
/// <param name="DeletedAt">Коли.</param>
/// <param name="PurgeAfter">Не раніше коли стирати.</param>
public sealed record SourceSoftDelete(
    int UserId, string Reason, string ImpactHash, string ImpactJson, DateTime DeletedAt, DateTime PurgeAfter);

/// <summary>Що повернуто відновленням.</summary>
/// <param name="EntityIds">Сутності, що знову активні.</param>
/// <param name="StreamIds">Потоки, що знову активні.</param>
public sealed record SourceRestored(IReadOnlyList<int> EntityIds, IReadOnlyList<int> StreamIds);

/// <summary>Стан стирання після порції.</summary>
/// <param name="Deleted">Скільки рядків стерто цією порцією.</param>
/// <param name="Table">Таблиця порції (<c>schema.Table</c>); <c>null</c> — нічого не стерто.</param>
/// <param name="Done">Стирання завершено.</param>
/// <param name="RowsPurged">Стерто всього.</param>
/// <param name="StreamIds">Потоки, рядки яких прибрано (для вʼюх <c>rpt.cs_*</c>); заповнено лише на останній порції.</param>
/// <param name="DeletedByUserId">Хто видаляв (для журналу).</param>
/// <param name="Blocked">Що зупинило стирання; <c>null</c> — не зупинено.</param>
/// <param name="BlockedNow">Зупинено саме цим кроком (або причина змінилась) — подія журналу пишеться лише тоді.</param>
/// <param name="Finished">Запис став «стерто» саме цим кроком (повторне стирання вже стертого — <c>false</c>, без другої події).</param>
public sealed record SourcePurgeStep(
    long Deleted,
    string? Table,
    bool Done,
    long RowsPurged,
    IReadOnlyList<int> StreamIds,
    int DeletedByUserId = 0,
    SourceDeleteBlocker? Blocked = null,
    bool BlockedNow = false,
    bool Finished = false);

/// <summary>Маркер фонової задачі стирання з кошика.</summary>
public interface ISourceDeletionPurgeJob : IBackgroundJob;

/// <summary>Завдання задачі стирання.</summary>
/// <param name="DeletionId">Запис кошика; <c>null</c> — усі, яким настав час.</param>
public sealed record SourceDeletionPurgeRequest(int? DeletionId);
