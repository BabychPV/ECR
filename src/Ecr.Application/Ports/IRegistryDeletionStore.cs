using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): архівування й остаточне видалення невикористаного довідника (<c>RegistryDeletionHandler</c>).
/// </summary>
/// <remarks>
/// ⛔ Перелік посилань на довідник НЕ записаний руками: сховище читає з каталогу бази кожен зовнішній ключ на
/// <c>cfg.RegistryDef</c>, <c>dic.RegistryEntry</c>, поля, ключі й рівні довідника, а також кожен стовпець
/// <c>*RegistryDefId</c>/<c>*RegistryEntryId</c> без ключа (колонки шаблонів, архів). Рядок поза власними таблицями
/// довідника — посилання (блокер). Нова таблиця з посиланням блокує видалення сама, без правки цього коду.
/// </remarks>
public interface IRegistryDeletionStore
{
    /// <summary>Факти для попереднього перегляду й перевірки в транзакції; <c>null</c> — довідника немає.</summary>
    /// <param name="code">Код довідника (порівняння — як у базі, без урахування регістру).</param>
    /// <param name="lockForChange">
    /// <c>true</c> — у транзакції архівування/видалення: замок застосунку на довідник, рядок під <c>UPDLOCK, HOLDLOCK</c>,
    /// посилання з таблиць конфігурації — під <c>HOLDLOCK</c> (нове посилання чекає кінця транзакції).
    /// </param>
    /// <param name="ct">Скасування.</param>
    public Task<RegistryDeletionFacts?> ReadFactsAsync(string code, bool lockForChange, CancellationToken ct);

    /// <summary>Архівовані довідники (для списку на сторінці «Довідники» адміністратора).</summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<ArchivedRegistryDto>> ListArchivedAsync(CancellationToken ct);

    /// <summary>Архівує (<c>IsActive = 0</c>) або повертає (<c>IsActive = 1</c>) довідник.</summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="archived">Новий стан.</param>
    /// <param name="ct">Скасування.</param>
    public Task SetArchivedAsync(int registryDefId, bool archived, CancellationToken ct);

    /// <summary>
    /// Видаляє довідник з усіма власними рядками (записи, значення, ключі, зв'язки, поля, правила, рівні, профілі
    /// імпорту, чернетку, ребра використання власних правил, гранти на довідник). Історія темпоральних таблиць
    /// (<c>dic.RegistryEntryHistory</c>, <c>dic.RegistryValueHistory</c>) і журнали <c>aud.*</c> лишаються.
    /// </summary>
    /// <param name="registryDefId">Довідник (викликач уже перевірив блокери в цій самій транзакції).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки рядків видалено.</returns>
    /// <exception cref="Errors.ConcurrencyConflictException">
    /// 409: під час видалення з'явилось посилання, якого не було у фактах (FK 547) — нічого не видалено.
    /// </exception>
    public Task<RegistryDeletionCounts> PurgeAsync(int registryDefId, CancellationToken ct);
}

/// <summary>
/// ✎ 29.11 (P-1129-REGDEL): замок прив'язки Lookup-колонки чи поля шапки проти архівування/видалення довідника.
/// </summary>
/// <remarks>
/// ⛔ Перевірка цілі в <c>LookupRegistryGuard</c> іде ДО транзакції запису і без замка: прив'язка, що прочитала
/// довідник активним до архіву, без цього дописала б колонку на щойно видалений довідник (у <c>cfg.ColumnDef</c> ключа
/// на довідник немає). Тут — той самий замок застосунку, що бере видалення (<c>ecr.registry-deletion</c>), але
/// <c>Shared</c>: прив'язки одна одній не заважають, а архів/видалення (<c>Exclusive</c>) і прив'язка чекають одне
/// одного; стан довідника перечитується ВЖЕ під замком.
/// </remarks>
public interface IRegistryBindingLock
{
    /// <summary>У відкритій транзакції бере спільний замок і перечитує довідник.</summary>
    /// <param name="registryDefId">Довідник-ціль прив'язки.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns><c>true</c> — довідник існує й активний (не архівований); прив'язка може записуватись.</returns>
    public Task<bool> EnterBindAsync(int registryDefId, CancellationToken ct);
}

/// <summary>Посилання на довідник, яке не дає архівувати чи видалити його.</summary>
/// <param name="Kind">Вид (<c>templateColumn</c>, <c>headerField</c>, <c>registryField</c>, <c>registryUse</c>,
/// <c>methodologyScript</c>, <c>expression</c>, <c>externalSource</c>, <c>externalKey</c>,
/// <c>permit</c>, <c>documentData</c>, <c>methodology</c>, <c>registryLink</c>, <c>system</c>, <c>foreignKey</c>).</param>
/// <param name="Location">Де саме: <c>схема.таблиця.стовпець</c>, методологія з версією тощо.</param>
/// <param name="Count">Скільки рядків (стеля — 1000, для переліку досить).</param>
public sealed record RegistryDeletionBlocker(string Kind, string Location, long Count);

/// <summary>Власні рядки довідника — те, що зникне при видаленні.</summary>
/// <param name="Entries">Записи.</param>
/// <param name="Values">Значення полів записів.</param>
/// <param name="EntryKeys">Рядки ключів записів.</param>
/// <param name="EntryLinks">Зв'язки M:N між записами довідника.</param>
/// <param name="Fields">Поля опису.</param>
/// <param name="KeyDefs">Ключі опису.</param>
/// <param name="Rules">Правила.</param>
/// <param name="Levels">Рівні ієрархії.</param>
/// <param name="ImportProfiles">Профілі імпорту.</param>
/// <param name="RegistryUses">Ребра використання (власні правила, що читають довідники).</param>
/// <param name="Grants">Гранти/заборони ролей на цей довідник.</param>
/// <param name="Drafts">Чернетка опису (0 або 1).</param>
/// <param name="HistoryRows">Рядки історії записів і значень (лишаються в темпоральній історії).</param>
public sealed record RegistryDeletionCounts(
    long Entries,
    long Values,
    long EntryKeys,
    long EntryLinks,
    long Fields,
    long KeyDefs,
    long Rules,
    long Levels,
    long ImportProfiles,
    long RegistryUses,
    long Grants,
    long Drafts,
    long HistoryRows);

/// <summary>Текст (скрипт, вираз, JSON налаштування), що МОЖЕ називати довідник: остаточне рішення — у застосунку.</summary>
/// <param name="Location">Де саме.</param>
/// <param name="Text">Текст.</param>
/// <param name="IsScript">Скрипт методології (ECR Script): вирішує компілятор (<c>CompiledScript.RegistryCodes</c>).</param>
/// <param name="NumericMode">Числовий режим версії (для компіляції скрипта).</param>
/// <param name="IsLibrary">Методологія — бібліотека.</param>
/// <param name="IsModuleLevel">Версія рівня <c>Module</c>.</param>
/// <param name="Blocks">
/// ✎ P4: <c>false</c> — текст виведеного з ужитку довідника у НЕЖИВІЙ версії (чернетка, замінена, виведена без проєктів):
/// показується, але не блокує (<c>RegistryDeletionHandler.Reported</c>).
/// </param>
public sealed record RegistryTextSource(
    string Location,
    string Text,
    bool IsScript,
    NumericMode NumericMode = NumericMode.Strict,
    bool IsLibrary = false,
    bool IsModuleLevel = false,
    bool Blocks = true);

/// <summary>Факти про довідник для архівування й видалення.</summary>
/// <param name="RegistryDefId">Довідник.</param>
/// <param name="Code">Код (точно як у базі — його людина набирає для підтвердження).</param>
/// <param name="NameL10n">Назва.</param>
/// <param name="IsArchived">Архівований (<c>IsActive = 0</c>).</param>
/// <param name="SourceKind">Master-джерело.</param>
/// <param name="Counts">Власні рядки.</param>
/// <param name="References">Посилання з таблиць бази (зовнішні ключі й стовпці-посилання).</param>
/// <param name="Texts">Тексти, у яких трапляється код довідника (перевіряє застосунок).</param>
/// <param name="ReportedReferences">✎ P4: посилання неживих версій на виведений довідник (ребра використання) — не блокують.</param>
/// <param name="DeletionPolicy">✎ no-hardcode-templates PR6: політика видалення довідника (дані, не перелік кодів).</param>
/// <param name="SystemRole">✎ no-hardcode-templates PR6: системна роль — довідник функції застосунку, отже захищений.</param>
public sealed record RegistryDeletionFacts(
    int RegistryDefId,
    string Code,
    LocalizedText NameL10n,
    bool IsArchived,
    RegistrySourceKind SourceKind,
    RegistryDeletionCounts Counts,
    IReadOnlyList<RegistryDeletionBlocker> References,
    IReadOnlyList<RegistryTextSource> Texts,
    IReadOnlyList<RegistryDeletionBlocker>? ReportedReferences = null,
    Ecr.Domain.Enums.RegistryDeletionPolicy DeletionPolicy = Ecr.Domain.Enums.RegistryDeletionPolicy.Normal,
    string? SystemRole = null);

/// <summary>Архівований довідник у переліку.</summary>
/// <param name="Id">Довідник.</param>
/// <param name="Code">Код.</param>
/// <param name="NameL10n">Назва.</param>
public sealed record ArchivedRegistryDto(int Id, string Code, LocalizedText NameL10n);
