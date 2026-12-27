using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Errors;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// Одиниця роботи поверх <see cref="EcrDbContext"/>.
/// </summary>
/// <remarks>
/// ⚠ Довгі транзакції заборонені (<c>D-29</c>): архівація, міграція документа
/// і масовий імпорт ідуть батчами з окремим commit — інакше version store під
/// RCSI росте необмежено.
///
/// Постановка перерахунку в чергу відбувається <b>поза</b> транзакцією запису:
/// інакше воркер починає читати рядки, яких ще не видно, і отримує або старі
/// значення, або блокування на піку останнього дня періоду.
/// </remarks>
public sealed class UnitOfWork(
    EcrDbContext db, IClock? clock = null, Application.Common.ICurrentUser? currentUser = null,
    Application.Security.AdminBypassRecorder? bypass = null,
    Application.Registries.LockedMonthsAtCommit? lockedMonths = null) : IUnitOfWork
{
    // ⚠ Годинник необов'язковий лише для тестів, що будують одиницю роботи
    // руками (`new UnitOfWork(db)`, їх десятки); контейнер завжди підставляє
    // зареєстрований `IClock`.
    private readonly IClock _clock = clock ?? new SystemClock();

    /// <summary>
    /// Довідники, чия ревізія даних зросла в поточній (ще не закомічені) транзакції — за контекстом,
    /// а не за екземпляром одиниці роботи: кілька <see cref="UnitOfWork"/> над одним контекстом (тести,
    /// служба ключів) пишуть в одну транзакцію, і переставити мітку має той, хто її комітить (D1-03).
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<EcrDbContext, HashSet<int>>
        RegistryChangesInTransaction = new();

    private HashSet<int> ChangedRegistries => RegistryChangesInTransaction.GetValue(db, _ => []);

    /// <inheritdoc />
    public bool BypassedClosedPeriod(int periodKey) => bypass?.Journal.BypassedClosedPeriod(periodKey) == true;

    /// <inheritdoc />
    public void DiscardTracked() => db.ChangeTracker.Clear();

    /// <inheritdoc />
    public void ReleaseSavedRegistryRows()
    {
        foreach (var entry in db.ChangeTracker.Entries().ToList())
        {
            if (entry.State == EntityState.Unchanged
                && entry.Entity is Domain.Entities.Dictionaries.RegistryEntry
                    or Domain.Entities.Dictionaries.RegistryValue
                    or Domain.Entities.Dictionaries.RegistryEntryKey)
            {
                entry.State = EntityState.Detached;
            }
        }
    }

    /// <inheritdoc />
    public async Task<int> SaveChangesAsync(CancellationToken ct)
    {
        // ✎ AC-45: збереження поза транзакцією з обходом адміністратора — у транзакції разом із подією безпеки.
        if (bypass is { HasPending: true } && db.Database.CurrentTransaction is null && db.ChangeTracker.HasChanges())
        {
            var savedWithBypass = 0;
            await ExecuteInTransactionAsync(
                    async token => savedWithBypass = await SaveChangesAsync(token).ConfigureAwait(false), ct)
                .ConfigureAwait(false);
            return savedWithBypass;
        }

        StampRegistryDataChanges();
        StampRegistryAuthors();
        var bumps = TakeRegistryRevisionBumps();
        var created = db.ChangeTracker.Entries<RegistryDef>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();
        var references = db.ChangeTracker.Entries<RegistryFieldDef>()
            .Where(e => e.Entity.RefRegistryDefId is not null
                        && (e.State == EntityState.Added
                            || (e.State == EntityState.Modified && e.Property(f => f.RefRegistryDefId).IsModified)))
            .Select(e => e.Entity)
            .ToList();

        try
        {
            if (bumps.Count == 0 && created.Count == 0 && references.Count == 0)
            {
                return await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            // ⛔ L5-05: ревізія росте відносним `UPDATE … DataRevision + n` В ТІЙ САМІЙ транзакції, що й
            // дані. Абсолютне `SET DataRevision = N+1` від значення, прочитаного на початку запиту, при
            // двох паралельних записах давало N+1 замість N+2: кеш переліків довідника (ключ несе
            // ревізію) до 15 хв віддавав застарілий перелік.
            var saved = 0;
            await ExecuteInTransactionAsync(
                async token =>
                {
                    await ApplyRegistryRevisionBumpsAsync(bumps, token).ConfigureAwait(false);
                    saved = await db.SaveChangesAsync(token).ConfigureAwait(false);
                    await RegistryArrivalUses.RecordAsync(db, created, token).ConfigureAwait(false);
                    await RegistryArrivalUses.RecordReferencesAsync(db, references, token).ConfigureAwait(false);

                    // D1-03: мітку `DataChangedAt` буде переставлено перед КОМІТОМ транзакції.
                    foreach (var bump in bumps)
                    {
                        ChangedRegistries.Add(bump.Id);
                    }
                },
                ct).ConfigureAwait(false);
            return saved;
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Клієнт має побачити, ЩО саме розійшлося: «409» без переліку не
            // дає йому нічого, крім пропозиції спробувати ще раз наосліп.
            var conflicts = ex.Entries
                .Select(e => new
                {
                    entity = e.Metadata.DisplayName(),
                    key = string.Join(
                        ",",
                        e.Metadata.FindPrimaryKey()?.Properties
                            .Select(p => $"{p.Name}={e.Property(p.Name).CurrentValue}") ?? []),
                })
                .ToList();

            throw new Application.Errors.ConcurrencyConflictException(
                "ECR-CELL-0409",
                "Дані змінилися після того, як ви їх прочитали.",
                new Dictionary<string, object?>
                {
                    ["conflicts"] = conflicts,
                    ["messageKey"] = "err.ECR-CELL-0409.concurrentChange",
                });
        }
        catch (DbUpdateException ex) when (SqlConflict.IsTemporalPeriodRace(ex))
        {
            // ⛔ B150: два одночасні оновлення того самого рядка системно-версійованої таблиці (13535) — гонитва
            // «одночасна зміна», а не збій: 409, як у гілці DbUpdateConcurrencyException вище. Доти — голий 500.
            throw new Application.Errors.ConcurrencyConflictException(
                "ECR-CELL-0409",
                "Дані змінилися після того, як ви їх прочитали.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.concurrentChange",
                });
        }
        catch (DbUpdateException ex) when (SqlConflict.IsUniqueConstraintViolation(ex))
        {
            // ⛔ Integration-pending фікс findings 2-3: `CreateProjectHandler`
            // не має перевірки коду заздалегідь (`UQ_Project_Code`), а
            // `UpsertRegistryEntryHandler.CreateAsync` перевіряє дублікат
            // проти знімка, прочитаного НА ПОЧАТКУ обробки запиту (TOCTOU,
            // той самий клас, що й Q-241/Q-245) — подвійний клік на
            // «Зберегти» посилає два запити тим самим кодом майже одночасно,
            // обидва проходять перевірку ДО того, як перший закомітиться, і
            // другий падає на `UQ_RegistryEntry` тут. В обох випадках без
            // цієї гілки виняток ішов НЕОБРОБЛЕНИМ до
            // `ExceptionHandlingMiddleware` голим `500 ECR-SYS-0500`.
            //
            // ⚠ Мапиться за ТИПОМ доданої сутності (`ex.Entries`), а не за
            // назвою індексу з тексту `SqlException.Message`: розбір рядка
            // повідомлення СУБД крихкий до локалізації сервера й версії, тип
            // .NET-об'єкта — ні.
            var sidHolder = await FindSidHolderAsync(ex, ct).ConfigureAwait(false);
            if (TryMapDuplicateKey(ex, sidHolder) is { } mapped)
            {
                throw mapped;
            }

            // ⛔ B158 (a): гонки конфігуратора методологій (код, номер версії, upsert складу версії).
            if (await MethodologyDuplicateKeys.TryMapAsync(db, ex, ct).ConfigureAwait(false) is { } methodologyRefusal)
            {
                throw methodologyRefusal;
            }

            // ⛔ B158 (b): гонки шаблонів, версій, структури версії, політик і календаря періодів.
            if (TemplateDuplicateKeys.TryMap(ex) is { } templateRefusal)
            {
                throw templateRefusal;
            }

            // Дублікат ключа сутності, для якої немає доменного
            // повідомлення, — краще необроблений 500 із CorrelationId, ніж
            // вигадана відповідь про те, чого перевірка тут не знає.
            throw;
        }
    }

    /// <summary>
    /// Ставить <see cref="RegistryDef.DataChangedAt"/> кожному довіднику, чия
    /// <see cref="RegistryDef.DataRevision"/> зросла в цьому збереженні
    /// (<c>D-163</c>, FEATURE-REGISTRY-TABLES §5.10).
    /// </summary>
    /// <remarks>
    /// ⛔ Умова — саме ЗРОСТАННЯ ревізії, а не «сутність змінена»: той самий
    /// рядок <c>cfg.RegistryDef</c> змінюється й від опису
    /// (<c>DefinitionVersion</c>, перейменування), і мітка від такої зміни
    /// оголосила б застарілими результати всіх документів, що читають
    /// довідник, хоча жодне значення в ньому не змінилося.
    ///
    /// ⚠ Одна мітка на все збереження: кілька довідників, змінених разом,
    /// отримують однаковий момент, як і належить одній транзакції.
    /// </remarks>
    private void StampRegistryDataChanges()
    {
        DateTime? now = null;
        foreach (var entry in db.ChangeTracker.Entries<RegistryDef>())
        {
            if (entry.State != EntityState.Modified)
            {
                continue;
            }

            var revision = entry.Property(r => r.DataRevision);
            if (revision.CurrentValue > revision.OriginalValue)
            {
                now ??= JournalOrder.OfRegistry(_clock.UtcNow);
                entry.Entity.MarkDataChanged(now.Value);
            }
        }
    }

    /// <summary>
    /// Переставляє <see cref="RegistryDef.DataChangedAt"/> довідникам, зміненим у цій транзакції, на
    /// момент безпосередньо ПЕРЕД комітом (D1-03).
    /// </summary>
    /// <remarks>
    /// ⛔ Мітка, поставлена в <c>SaveChangesAsync</c>, — момент ПОЧАТКУ запису, а транзакція пакета чи
    /// CSV триває після неї ще секунди (правила довідника, перерахунок сиріт, синк). Прогін розрахунку,
    /// що стартував у цьому вікні, читає знімок без незакомічених рядків — тобто рахує на СТАРОМУ
    /// довіднику, — а умова «застаріло» (`DataChangedAt &gt; StartedAt` у <c>StaleResultsQuery</c>,
    /// <c>RegistryImpactStore</c>, <c>MethodologyStore</c>) гасилася, бо мітка була РАНІША за старт.
    /// Мітка перед комітом пізніша за старт будь-якого прогону, який міг не побачити цих рядків, тож
    /// такий результат тепер позначається застарілим. Рядок <c>cfg.RegistryDef</c> уже під X-блокуванням
    /// цієї транзакції (<c>UPDATE … DataRevision</c>), тож новий <c>UPDATE</c> нікого не чекає.
    /// <para>
    /// ⚠ Залишкове вікно — мілісекунди між цим оператором і самим комітом плюс розбіжність годинників
    /// машин API і Worker (NTP). Повна відтворюваність <c>replay</c> того самого <c>AS OF</c> цим не
    /// гарантується: прогін, що не побачив правки, тепер ПОЗНАЧЕНИЙ застарілим, а не виправлений.
    /// </para>
    /// </remarks>
    /// <param name="ct">Токен скасування.</param>
    private async Task RestampRegistryDataChangesAsync(CancellationToken ct)
    {
        var changed = ChangedRegistries;
        if (changed.Count == 0)
        {
            return;
        }

        var ids = changed.Order().ToList();
        changed.Clear();

        var now = _clock.UtcNow;
        var changedAt = JournalOrder.OfRegistry(now);
        await db.RegistryDefs
            .Where(d => ids.Contains(d.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DataChangedAt, (DateTime?)changedAt), ct)
            .ConfigureAwait(false);

        // fx-registry-change-month-without-run: the months without a run that these registries make out of date are marked by a job; the
        // intent is written here, in the transaction of the change, so it is never lost. Only a registry that template formulas read.
        await db.Database.ExecuteSqlRawAsync(
            """
            INSERT INTO itg.RecalcOutbox (Kind, DedupKey, PayloadJson, CreatedAt, AvailableAt, Attempts)
            SELECT @kind, N'registry' + CAST(j.Id AS nvarchar(20)), (SELECT j.Id AS registryDefId FOR JSON PATH, WITHOUT_ARRAY_WRAPPER), @now, @now, 0
              FROM OPENJSON(@ids) WITH (Id int '$') AS j
             WHERE EXISTS (SELECT 1 FROM cfg.RegistryUse AS u WHERE u.RegistryDefId = j.Id AND u.SourceKind = 0)
               AND NOT EXISTS (SELECT 1 FROM itg.RecalcOutbox AS o WITH (UPDLOCK, HOLDLOCK)
                                WHERE o.Kind = @kind AND o.DedupKey = N'registry' + CAST(j.Id AS nvarchar(20))
                                  AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL)
            """,
            [
                new Microsoft.Data.SqlClient.SqlParameter("@kind", System.Data.SqlDbType.VarChar, 40) { Value = Ecr.Application.Calculations.RecalcIntents.RegistryMonthMark },
                new Microsoft.Data.SqlClient.SqlParameter("@now", now),
                new Microsoft.Data.SqlClient.SqlParameter("@ids", System.Text.Json.JsonSerializer.Serialize(ids)),
            ],
            ct).ConfigureAwait(false);

        // D-430: кеш відбитка довідників (60 с) скидається власною правкою - у транзакції епоха піднімається на
        // коміті, поза нею - одразу (після UPDATE).
        StaleCountsEpoch.Find(db)?.Invalidate(db);

        // Відстежувані екземпляри — у той самий стан, що й рядок у базі, без позначки «змінено».
        // ⚠ Знімок переліку (`ToList`): запис значень властивості переводить запис трекера між
        // станами, а `Entries<T>()` лінійно обходить внутрішні словники станів — без знімка
        // «Collection was modified» на першому ж зміненому довіднику (інтеграція batch5).
        foreach (var entry in db.ChangeTracker.Entries<RegistryDef>().ToList())
        {
            if (!ids.Contains(entry.Entity.Id))
            {
                continue;
            }

            var property = entry.Property(d => d.DataChangedAt);
            property.CurrentValue = changedAt;
            property.OriginalValue = changedAt;
            property.IsModified = false;
        }
    }

    /// <summary>
    /// Забирає з відстежуваних <see cref="RegistryDef"/> приріст <see cref="RegistryDef.DataRevision"/>
    /// й повертає властивість до початкового значення, щоб звичайний <c>UPDATE</c> її не перезаписав
    /// абсолютним числом (L5-05).
    /// </summary>
    private List<(int Id, int Delta, Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry<RegistryDef, int> Property)> TakeRegistryRevisionBumps()
    {
        var bumps = new List<(int, int, Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry<RegistryDef, int>)>();
        foreach (var entry in db.ChangeTracker.Entries<RegistryDef>())
        {
            if (entry.State != EntityState.Modified)
            {
                continue;
            }

            var revision = entry.Property(r => r.DataRevision);
            if (revision.CurrentValue > revision.OriginalValue)
            {
                bumps.Add((entry.Entity.Id, revision.CurrentValue - revision.OriginalValue, revision));
                revision.CurrentValue = revision.OriginalValue;
            }
        }

        return bumps;
    }

    /// <summary>
    /// Піднімає ревізію даних відносним оновленням і підтягує актуальне значення в трекер (без
    /// помітки «змінено»), щоб подальші читання в цьому запиті бачили справжню ревізію.
    /// </summary>
    private async Task ApplyRegistryRevisionBumpsAsync(
        List<(int Id, int Delta, Microsoft.EntityFrameworkCore.ChangeTracking.PropertyEntry<RegistryDef, int> Property)> bumps,
        CancellationToken ct)
    {
        foreach (var (id, delta, property) in bumps)
        {
            await db.RegistryDefs
                .Where(d => d.Id == id)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.DataRevision, d => d.DataRevision + delta), ct)
                .ConfigureAwait(false);

            var fresh = await db.RegistryDefs
                .AsNoTracking()
                .Where(d => d.Id == id)
                .Select(d => d.DataRevision)
                .SingleAsync(ct)
                .ConfigureAwait(false);
            property.OriginalValue = fresh;
            property.CurrentValue = fresh;
        }
    }

    /// <summary>
    /// Ставить <c>ChangedByUserId</c> кожному доданому чи зміненому запису й
    /// значенню довідника (<c>D-158</c>, FEATURE-REGISTRY-TABLES §3.3).
    /// </summary>
    /// <remarks>
    /// ⛔ Автор ставиться й тоді, коли він НЕВІДОМИЙ (<c>null</c>): інакше
    /// рядок, змінений фоновою задачею без автора, успадкував би автора
    /// попередньої версії, і історія (<c>dic.*History</c>) приписала б зміну
    /// людині, яка її не робила.
    ///
    /// ⚠ Контейнер <c>Ecr.Api</c> (єдиний хост) підставляє <c>ICurrentUser</c>
    /// завжди, без змін у <c>DependencyInjection</c> (у фоновій задачі —
    /// її автора через <c>JobAwareCurrentUser</c>); <c>null</c> тут лише в
    /// тестах, що будують одиницю роботи руками.
    ///
    /// ⚠ Видалення рядка (<c>DELETE</c>) автора не отримує: історичний рядок
    /// несе автора ОСТАННЬОЇ зміни перед видаленням. Для записів це не
    /// обмеження — вони видаляються логічно (<c>SoftDelete</c>, тобто UPDATE).
    /// </remarks>
    private void StampRegistryAuthors()
    {
        var userId = currentUser?.UserId;

        foreach (var entry in db.ChangeTracker.Entries<Domain.Entities.Dictionaries.RegistryEntry>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.MarkChangedBy(userId);
            }
        }

        foreach (var entry in db.ChangeTracker.Entries<Domain.Entities.Dictionaries.RegistryValue>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified)
            {
                entry.Entity.MarkChangedBy(userId);
            }
        }
    }

    /// <summary>Доданий чи змінений обліковий запис, чию вставку/зміну SID відбив <c>UX_User_Sid</c>; інакше <c>null</c>.</summary>
    /// <param name="ex">Відмова збереження.</param>
    private static Domain.Entities.Security.User? SidRace(DbUpdateException ex)
        => SqlConflict.ViolatesIndex(ex, "UX_User_Sid")
           && ex.Entries.FirstOrDefault(e => e.Entity is Domain.Entities.Security.User { WindowsSid: not null }
                                             && e.State is EntityState.Added or EntityState.Modified)
               is { Entity: Domain.Entities.Security.User user }
            ? user
            : null;

    /// <summary>
    /// B161: ім'я ВЛАСНИКА SID, на якому програв запис (<c>UX_User_Sid</c>), — закомічений запис з тим самим SID, крім
    /// самого запису, що програв (виправлення SID наявного запису). <c>null</c> — це не гонка за SID або власника вже
    /// немає (тоді відмова називає сам SID, а не програшний запис).
    /// </summary>
    /// <param name="ex">Відмова збереження.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Окремий запит після відмови — лише на цій гілці: інші унікальні індекси назву переможця беруть з доданої
    /// сутності (значення в них однакові), а тут однаковий лише SID, і ім'я переможця інше.
    /// </remarks>
    private async Task<string?> FindSidHolderAsync(DbUpdateException ex, CancellationToken ct)
    {
        if (SidRace(ex) is not { WindowsSid: { } sid } loser)
        {
            return null;
        }

        var loserId = loser.Id;
        return await db.Users
            .AsNoTracking()
            .Where(u => u.WindowsSid == sid && u.Id != loserId)
            .Select(u => u.UserName)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Дублікат унікального ключа проєкту/запису довідника/документа — у чисту
    /// відмову з кодом. <c>null</c>, якщо серед доданих сутностей немає
    /// жодної з відомих (виклик мусить перекинути оригінальний виняток).
    /// </summary>
    /// <remarks>
    /// ⚠ Тип результату — <see cref="EcrException"/>, а не
    /// <c>BusinessRuleException</c>: статус відповіді задає ТИП винятку
    /// (<c>ExceptionHandlingMiddleware.Map</c>), і «хтось випередив» — це
    /// <c>409</c>, а не <c>422</c>. Звужувати тип назад означало б або
    /// повернути документу «дані невірні», або заводити для нього точковий
    /// арм у middleware — тобто описувати те саме двічі.
    /// </remarks>
    private static EcrException? TryMapDuplicateKey(DbUpdateException ex, string? sidHolder)
    {
        // ⛔ L4-08. Зовнішній ключ запису довідника вибирається за ІНДЕКСОМ, який порушено, а не за
        // першою доданою сутністю: пакет синку несе запис, його ключі й значення разом, і `ex.Entries`
        // перелічує їх усіх — арм `RegistryEntry` нижче перехопив би чужу відмову й назвав її гонкою
        // за кодом запису. Ключ — той самий, що в `RegistryExternalKeyStore.AddAsync`
        // (ручна прив'язка): паралельна прив'язка того самого GUID джерела між знімком синку й
        // збереженням давала сирий `DbUpdateException`, який не входить в `IsBatchFailure`, і падав
        // увесь прогін.
        //
        // ⚠ `BusinessRuleException`, а не `ConcurrencyConflictException`: так само, як у ручної
        // прив'язки, — синк розрізняє відмову рядка (`IsBatchFailure`) за обома, а клієнт ручної
        // прив'язки бачить один і той самий код `ECR-REG-0409` незалежно від того, хто програв.
        if (SqlConflict.ViolatesIndex(ex, "UQ_RegistryExternalKey")
            && ex.Entries.FirstOrDefault(e =>
                e.State is EntityState.Added or EntityState.Modified
                && e.Entity is Domain.Entities.Dictionaries.RegistryExternalKey)
                is { Entity: Domain.Entities.Dictionaries.RegistryExternalKey externalKey })
        {
            return new BusinessRuleException(
                ErrorCodes.RegistryEntryInUse,
                $"Ідентифікатор «{externalKey.ExternalId}» щойно прив'язав інший запит.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0409.externalKeyTakenConcurrently",
                    ["externalId"] = externalKey.ExternalId,
                });
        }

        // ⛔ A1-05. `PUT /notifications/rules` без `If-Match`: дві паралельні заміни матриці читають «клітинки немає»
        // обидві й обидві додають правило пари «подія + канал»; другу відбиває лише `UQ_NotificationRule_EventChannel` —
        // голий 500 на звичайну гонку. Конфлікт стану (409): повторний PUT уже перепише клітинку, що з'явилась.
        // ⚠ Код і ключ ЗАГАЛЬНІ («дані змінилися після того, як ви їх прочитали») — ті самі, що дає
        // `DbUpdateConcurrencyException` вище; окремого коду каталог для матриці правил не має, а вигаданий
        // потребував би рядка в §7 контракту.
        if (SqlConflict.ViolatesIndex(ex, "UQ_NotificationRule_EventChannel"))
        {
            return new ConcurrencyConflictException(
                "ECR-CELL-0409",
                "Матрицю правил сповіщень щойно змінив хтось інший: перечитайте її й збережіть ще раз.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.concurrentChange",
                });
        }

        // ⛔ CELL-STYLE L3b (клас A1-05). `PATCH …/cell-styles`: два користувачі (або подвійний клік) фарбують ще
        // нефарбовану комірку — обидва читають «рядка оформлення немає» й додають його; другого відбиває лише PK_CellStyle
        // (2627) — голий 500. Це звичайна гонка: 409, повторний запит уже оновить наявний рядок.
        // ⚠ Код і ключ ЗАГАЛЬНІ (ті самі, що в `DbUpdateConcurrencyException` вище); лише цей ключ, за ім'ям.
        if (SqlConflict.ViolatesIndex(ex, "PK_CellStyle")
            && ex.Entries.Any(e => e.State == EntityState.Added && e.Entity is Domain.Entities.Documents.CellStyle))
        {
            return new ConcurrencyConflictException(
                "ECR-CELL-0409",
                "Оформлення цієї комірки щойно змінив хтось інший: повторіть дію.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.concurrentChange",
                });
        }

        // ⛔ PA4-S-01 (клас A1-05). `PUT /me/preferences/{key}`: дві сесії одного користувача пишуть ПЕРШЕ значення
        // ключа — обидві читають «налаштування немає» й додають його; другого відбиває лише PK_UserPreference (2627) —
        // голий 500. Обробник на цей конфлікт перечитує рядок і оновлює його (upsert), тож клієнт бачить 200.
        // ⚠ Код і ключ ЗАГАЛЬНІ (ті самі, що в `DbUpdateConcurrencyException` вище); лише цей ключ, за ім'ям.
        if (SqlConflict.ViolatesIndex(ex, "PK_UserPreference")
            && ex.Entries.Any(e => e.State == EntityState.Added && e.Entity is Domain.Entities.Security.UserPreference))
        {
            return new ConcurrencyConflictException(
                "ECR-CELL-0409",
                "Налаштування щойно записала інша сесія: повторіть дію.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.concurrentChange",
                });
        }

        // ⛔ B158 (лінія c): одиниці, канали сповіщень, джерела даних, розклади збору — арми в окремому файлі.
        if (DuplicateCreateRefusals.TryMap(ex) is { } collection)
        {
            return collection;
        }

        // ⛔ Permits PM-03/PM-04. Два одночасні `POST /permit-types` з тим самим кодом проходять `FindByCodeAsync` обидва, і
        // другий відбивають `UQ_RegistryDef` (реєстр шапки `PRM_<код>` створюється ПЕРШИМ) або `UQ_PermitTypeDef` - голий 500
        // на звичайну гонку. Та сама відмова, що й перевірка обробника (`409 ECR-PRM-4091`); публікація, яку випередили на
        // реєстрі таблиці, перетворює її на 4093 сама (`PublishPermitTypeHandler`). Лише ці індекси й лише `PRM_`-реєстри.
        if (SqlConflict.ViolatesIndex(ex, "UQ_PermitTypeDef")
            && ex.Entries.FirstOrDefault(e => e.State == EntityState.Added && e.Entity is Domain.Entities.Configuration.PermitTypeDef)
                is { Entity: Domain.Entities.Configuration.PermitTypeDef permitType })
        {
            return new BusinessRuleException(
                ErrorCodes.PermitTypeDuplicate,
                $"Тип дозволу «{permitType.Code}» уже існує.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-4091.code", ["code"] = permitType.Code });
        }

        if (SqlConflict.ViolatesIndex(ex, "UQ_RegistryDef")
            && ex.Entries.FirstOrDefault(e =>
                e.State == EntityState.Added
                && e.Entity is Domain.Entities.Configuration.RegistryDef { Code: var code } && code.StartsWith("PRM_", StringComparison.Ordinal))
                is { Entity: Domain.Entities.Configuration.RegistryDef permitRegistry })
        {
            return new BusinessRuleException(
                ErrorCodes.PermitTypeDuplicate,
                $"Код реєстру «{permitRegistry.Code}» зайнятий.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-4091.registryCode", ["registryCode"] = permitRegistry.Code, ["concurrent"] = "true" });
        }

        // ⛔ Permits PRMG: той самий клас, що й `PRM_` вище. Два одночасні `POST /permit-groups` з тим самим кодом проходять
        // перевірку обробника обидва, і другий відбиває `UQ_RegistryDef` (прихований реєстр `PRMG_<код>` створюється ПЕРШИМ)
        // або `UQ_PermitGroup` - голий 500. Та сама відмова, що й перевірка обробника (`409 ECR-PRM-4097`). Лише ці індекси.
        if (SqlConflict.ViolatesIndex(ex, "UQ_PermitGroup")
            && ex.Entries.FirstOrDefault(e => e.State == EntityState.Added && e.Entity is Domain.Entities.Configuration.PermitGroup)
                is { Entity: Domain.Entities.Configuration.PermitGroup permitGroup })
        {
            return new BusinessRuleException(
                ErrorCodes.PermitGroupDuplicate,
                $"Група дозволів «{permitGroup.Code}» уже існує.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-4097.code", ["code"] = permitGroup.Code, ["concurrent"] = "true" });
        }

        if (SqlConflict.ViolatesIndex(ex, "UQ_RegistryDef")
            && ex.Entries.FirstOrDefault(e =>
                e.State == EntityState.Added
                && e.Entity is Domain.Entities.Configuration.RegistryDef { Code: var groupCode } && groupCode.StartsWith("PRMG_", StringComparison.Ordinal))
                is { Entity: Domain.Entities.Configuration.RegistryDef groupRegistry })
        {
            return new BusinessRuleException(
                ErrorCodes.PermitGroupDuplicate,
                $"Код реєстру «{groupRegistry.Code}» зайнятий.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRM-4097.registryCode", ["registryCode"] = groupRegistry.Code, ["concurrent"] = "true" });
        }

        // ⛔ Permits PA-A-06/PA-A-11 (аудит, прохід A). Десять паралельних `PUT …/permit-bindings/{код}` на ту саму таблицю
        // аркуша проходять `EnsureNoDuplicateAsync` обидва (check-then-insert ДО блоку чернетки), і програвших відбивав лише
        // `UQ_PermitSheetBinding_Sheet` - голий 500 `ECR-SYS-0500` (7-9 з 10). Та сама відмова, що й перевірка обробника
        // (`409 ECR-PRM-4101`); код зайнятий паралельним запитом - так само (`UQ_PermitSheetBinding_Code`). Лише ці індекси.
        // ⚠ Хто переміг, база не каже, а запит по нього тут - зайвий обмін (як у `RegistryEntryKey` нижче), тому для «таблиця»
        // власний ключ `.sheetConcurrent` без коду переможця, а не `.sheet` з вигаданим `bindingCode`.
        if (SqlConflict.ViolatesIndex(ex, "UQ_PermitSheetBinding_Sheet")
            && ex.Entries.FirstOrDefault(e => e.State == EntityState.Added && e.Entity is PermitSheetBinding)
                is { Entity: PermitSheetBinding sheetBinding })
        {
            return new BusinessRuleException(
                ErrorCodes.PermitBindingDuplicate,
                $"Таблицю {sheetBinding.SheetTableDefId} цієї версії щойно прив'язав інший запит: одна таблиця аркуша - один дозвіл.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRM-4101.sheetConcurrent",
                    ["tableDefId"] = sheetBinding.SheetTableDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        if (SqlConflict.ViolatesIndex(ex, "UQ_PermitSheetBinding_Code")
            && ex.Entries.FirstOrDefault(e => e.State == EntityState.Added && e.Entity is PermitSheetBinding)
                is { Entity: PermitSheetBinding codeBinding })
        {
            return new BusinessRuleException(
                ErrorCodes.PermitBindingDuplicate,
                $"Код прив'язки «{codeBinding.Code}» уже зайнятий (код унікальний по всій системі).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRM-4101.code",
                    ["bindingCode"] = codeBinding.Code,
                });
        }

        // ⛔ B150. Два одночасні `POST /users` з тим самим іменем проходять `FindByUserNameAsync` обидва
        // (check-then-insert, `CreateUserHandler`), і другого відбиває лише `UQ_User_Name` — голий 500.
        // Та сама відмова, що й перевірка обробника (`409 ECR-USR-0409`, ключ `userNameTaken` з `{userName}`):
        // клієнт бачить один контракт незалежно від того, хто програв. Лише цей індекс (за ім'ям).
        if (SqlConflict.ViolatesIndex(ex, "UQ_User_Name")
            && ex.Entries.FirstOrDefault(e => e.State == EntityState.Added && e.Entity is Domain.Entities.Security.User)
                is { Entity: Domain.Entities.Security.User user })
        {
            return new BusinessRuleException(
                ErrorCodes.UserDuplicate,
                $"Користувач з іменем «{user.UserName}» уже існує.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-USR-0409.userNameTaken",
                    ["userName"] = user.UserName,
                });
        }

        // ⛔ B150 (рішення координатора 16.11). Той самий SID у двох одночасних записах — перший вхід Windows того
        // самого доменного користувача двічі (JIT `User.CreateDomain`), або `POST /users` з SID, який щойно забрав
        // інший запит. Відбиває `UX_User_Sid` — доти голий 500. Відмова — та сама, що й перевірки
        // (`WindowsSidFormat`: `409 ECR-USR-0409 windowsSidTaken`); вхід Windows ловить її й бере запис переможця.
        // ⛔ B161: `{userName}` — ВЛАСНИК SID (закомічений запис, `FindSidHolderAsync`), як у `EnsureFreeAsync`, а не
        // запис програшного запиту: той у базі не існує (або це запис, якому SID лише намагалися виправити).
        if (SidRace(ex) is { WindowsSid: { } takenSid })
        {
            var holderName = sidHolder ?? takenSid;
            return new BusinessRuleException(
                ErrorCodes.UserDuplicate,
                $"SID {takenSid} уже прив'язаний до запису «{holderName}».",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-USR-0409.windowsSidTaken",
                    ["sid"] = takenSid,
                    ["userName"] = holderName,
                });
        }

        // ⛔ B150. Перший `PUT /projects/{id}/approval-route` проєкту без маршруту: обидва одночасні запити читають
        // «маршруту немає» й додають `PRJ_{id}`; другого відбиває лише `UQ_ApprovalRoute` — голий 500. Та сама відмова,
        // що й у гонки за НАЯВНИМ маршрутом (`DbUpdateConcurrencyException` вище: `409 ECR-CELL-0409 concurrentChange`).
        if (SqlConflict.ViolatesIndex(ex, "UQ_ApprovalRoute")
            && ex.Entries.Any(e => e.State == EntityState.Added && e.Entity is Domain.Entities.Workflow.ApprovalRoute))
        {
            return new ConcurrencyConflictException(
                "ECR-CELL-0409",
                "Маршрут погодження щойно змінив хтось інший: перечитайте його й збережіть ще раз.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-CELL-0409.concurrentChange",
                });
        }

        // ⛔ B158 (лінія d): довідники, профілі імпорту, версії звітів, групові призначення, перейменування ролі.
        if (DuplicateRefusalsAdmin.TryMap(ex) is { } admin)
        {
            return admin;
        }

        foreach (var entry in ex.Entries)
        {
            switch (entry.Entity)
            {
                case Domain.Entities.Documents.Document document when entry.State == EntityState.Modified:
                    // Зміна ключа (ФВ-3.9): `UPDLOCK, HOLDLOCK` у `DocumentKeyStore.IsKeyTakenAsync`
                    // закриває гонитву, але якщо `UQ_Document` таки спрацює — та сама відмова,
                    // що й у перевірки до запису, а не 500.
                    return new ConcurrencyConflictException(
                        "ECR-DOC-0409",
                        $"Ключ «{document.BusinessKey}» уже має інший документ проєкту.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-DOC-0409.rekeyDuplicate",
                            ["businessKey"] = document.BusinessKey,
                        });

                case Domain.Entities.Documents.Document document:
                    // ⛔ `DAT-09`. `DocumentStore.NextBusinessKeyAsync` підбирає
                    // номер запитом `COUNT` + «чи вільний» — TOCTOU: два
                    // одночасні `POST /documents` в один проєкт отримують
                    // ОДНАКОВИЙ ключ, перший комітиться, другий падає на
                    // `UQ_Document`. Цієї гілки тут не було, тож виняток ішов
                    // повз обидві сусідні і доїжджав до
                    // `ExceptionHandlingMiddleware` голим `500 ECR-SYS-0500`.
                    //
                    // ⚠ `ConcurrencyConflictException`, а не
                    // `BusinessRuleException`: у середнього `BusinessRuleException`
                    // арм у middleware — `422` («дані невірні»), а тут дані
                    // правильні, просто хтось випередив. `409` — і код це
                    // повторює (`ECR-DOC-0409`, той самий, що вже кидає
                    // `NextBusinessKeyAsync`, коли вільного номера не лишилось:
                    // одна подія — один код).
                    //
                    // ⚠ Нормальний шлях сюди не доходить: `CreateDocumentHandler`
                    // ловить цей самий виняток і пробує ще з новим ключем.
                    // Клієнт бачить `409` лише тоді, коли гонитва програна і
                    // всіма повторами.
                    return new ConcurrencyConflictException(
                        "ECR-DOC-0409",
                        $"Документ із ключем «{document.BusinessKey}» у цьому проєкті вже створено.",
                        new Dictionary<string, object?>
                        {
                            ["businessKey"] = document.BusinessKey,
                            ["projectId"] = document.ProjectId,
                            ["messageKey"] = "err.ECR-DOC-0409.businessKeyDuplicate",
                        });

                case Domain.Entities.Documents.Project project:
                    return new BusinessRuleException(
                        ErrorCodes.ProjectDuplicate, $"A project with code '{project.Code}' already exists.",
                        // ⛔ Q-30x: the generalized ExceptionHandlingMiddleware path
                        // (messageKey), not a point arm for this one code -
                        // without it the detail reached the client as a raw
                        // Ukrainian sentence regardless of the UI language.
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-PRJ-0409.projectCodeTaken", ["code"] = project.Code,
                        });

                case TableRelationDef relation
                    when entry.State == EntityState.Added && SqlConflict.ViolatesIndex(ex, "UQ_TableRelationDef"):
                    // ⛔ T2-03: `UQ_TableRelationDef` унікальний лише по `Code` — на ВСЮ
                    // систему, а не в межах версії, тож той самий код в іншому
                    // шаблоні/версії давав голий `500`. Перехоплюється ЛИШЕ цей індекс
                    // (за ім'ям), не будь-яке порушення унікальності.
                    // ⚠ Унікальність у межах версії потребує міграції індексу —
                    // окрема задача під токен міграцій.
                    return new ConcurrencyConflictException(
                        "ECR-TMPL-0409",
                        $"Зв'язок із кодом «{relation.Code}» уже існує в системі (код зв'язку унікальний по всіх шаблонах і версіях).",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-TMPL-0409.relationCodeTaken",
                            ["relationCode"] = relation.Code,
                        });

                case Domain.Entities.Dictionaries.RegistryEntryKey registryKey:
                    // ⛔ RT-10b (Д-3): гонку за складеним ключем, яку не закрило блокування
                    // `RegistryKeyStore.FindLiveHoldersForUpdateAsync`, ловить
                    // `UX_RegistryEntryKey_Live`. Без цієї гілки — голий 500.
                    //
                    // ⚠ Це не теоретичний випадок: дві одночасні перевірки того самого ВІЛЬНОГО
                    // ключа одна одну не зупиняють (блокування тримає діапазон проти вставки, а
                    // не проти другої такої самої перевірки), обидві проходять, і розводить їх
                    // лише індекс — виміряно `RegistryKeyRaceTests.Одночасні_записи_…`.
                    //
                    // ⚠ `ConcurrencyConflictException`, а не `BusinessRuleException` (як
                    // `keyTaken`): дані правильні, хтось випередив — 409 без переліку полів.
                    // Відомий лише ПЕРЕМОЖЕНИЙ запис і його ключ; хто переміг, база не каже, а
                    // запит по нього тут, де вона щойно відмовила, — зайвий обмін (та сама
                    // причина, що в `.entryCodeTakenConcurrently` нижче).
                    return new ConcurrencyConflictException(
                        ErrorCodes.RegistryKeyConflict,
                        $"Ключ {registryKey.KeyText} щойно зайняв інший запис довідника.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REG-4092.keyTakenConcurrently",
                            ["keyText"] = registryKey.KeyText,
                            ["code"] = registryKey.Entry?.Code,
                        });

                // ⚠ Лише доданий запис: код запису не змінюється (`RegistryEntry` не має сетера),
                // тож змінений запис на `UQ_RegistryEntry` не впаде ніколи. Умова захисна: у
                // пакеті команд поруч із рядком ключа змінений запис буває (правка значень міняє
                // ключ), і якби EF поклав його в `ex.Entries` першим, гонку за ключем
                // перехопила б гілка гонки за кодом. На поточній версії EF такий порядок не
                // відтворився (`RegistryKeyRaceTests.Гонка_при_зміні_ключа_…` зелений і без
                // умови) — тобто тест тримає результат, а не саму умову.
                case Domain.Entities.Dictionaries.RegistryEntry registryEntry when entry.State == EntityState.Added:
                    // ⚠ Той самий код, що й перевірка «до запису» в
                    // `UpsertRegistryEntryHandler.CreateAsync` (`ECR-REG-0409`):
                    // клієнт бачить ОДНУ причину незалежно від того, який із
                    // двох одночасних запитів програв гонитву за унікальним
                    // індексом.
                    //
                    // ⛔ Ключ ОКРЕМИЙ від `.entryCodeTaken`: той шаблон називає
                    // `{id}` запису-переможця, а тут відомий лише ПЕРЕМОЖЕНИЙ
                    // (його Id база так і не видала). Без поля резолвер лишав
                    // `(Id {id})` фігурними дужками на екрані. Добувати Id
                    // переможця окремим запитом під час мапінгу збою — зайвий
                    // обмін із базою саме там, де вона щойно відмовила; змінити
                    // спільний шаблон — втратити Id у частому послідовному
                    // шляху, де він є.
                    return new BusinessRuleException(
                        ErrorCodes.RegistryEntryInUse,
                        $"Запис із кодом «{registryEntry.Code}» у цьому довіднику вже існує.",
                        new Dictionary<string, object?>
                        {
                            ["messageKey"] = "err.ECR-REG-0409.entryCodeTakenConcurrently",
                            ["code"] = registryEntry.Code,
                        });
            }
        }

        return null;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Q-243. <c>EnableRetryOnFailure</c> увімкнено на реальному
    /// DbContext (`DependencyInjection.cs`), і EF Core забороняє ручний
    /// <c>Database.BeginTransactionAsync</c> ПОЗА <c>ExecuteAsync</c>
    /// стратегії повторів — кидає <c>InvalidOperationException</c> одразу
    /// на виклику (точно той самий прийом, що вже рятує
    /// <c>UserStore.CreateRoleAsync</c> від тієї ж помилки). До цього рядка
    /// порт ніхто не викликав, тому дефект був живий, але не спостережний:
    /// перший-таки виклик у проді впав би на самому <c>BeginTransaction</c>.
    ///
    /// ⚠ Стратегія тут обгортає ЛИШЕ сам <c>BeginTransactionAsync</c>, не
    /// решту блоку роботи виклику: подальші кроки (кілька збережень,
    /// сторонні виклики портів) виконуються ПОЗА цим <c>ExecuteAsync</c>, і
    /// це свідомо — ретрай усього блоку тут неможливий без зміни контракту
    /// порту (він розділяє «відкрити» і «зробити роботу» на різні виклики,
    /// на відміну від <c>UserStore</c>, де все одним замиканням). Наслідок:
    /// транзієнтний збій ПІСЛЯ відкриття не ретраїться автоматично — весь
    /// виклик просто впаде, а <c>TransactionScope.DisposeAsync</c> відкотить
    /// незакомічене. Це не регресія: до цієї правки виклику не було взагалі.
    /// </remarks>
    public async Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken ct)
    {
        var strategy = db.Database.CreateExecutionStrategy();
        var transaction = await strategy
            .ExecuteAsync(() => db.Database.BeginTransactionAsync(ct))
            .ConfigureAwait(false);
        ChangedRegistries.Clear();
        return new TransactionScope(transaction, BeforeCommitAsync, bypass is null ? null : bypass.Committed);
    }

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Q-243. На відміну від <see cref="BeginTransactionAsync"/> (де
    /// стратегія обгортає ЛИШЕ сам <c>BeginTransaction</c>), тут стратегія
    /// обгортає ВЕСЬ блок: відкриття, <paramref name="operation"/> і коміт —
    /// одним замиканням, точно як уже робить <c>UserStore.CreateRoleAsync</c>.
    /// Без цього перший-таки EF-виклик (<c>ExecuteUpdateAsync</c>,
    /// <c>SaveChangesAsync</c>) усередині <paramref name="operation"/> кидає
    /// <c>InvalidOperationException</c> проти реального DbContext з
    /// <c>EnableRetryOnFailure</c> — виміряно прогоном
    /// <c>Ecr.Scenarios.Tests</c> проти реально піднятого <c>Ecr.Api</c>
    /// (перший варіант фіксу з окремими Begin/Commit впав РІВНО на цьому).
    ///
    /// ⛔ Якщо транзакція вже відкрита ЗОВНІ (вкладений виклик у межах
    /// ширшого блоку) — просто виконуємо: другий <c>BeginTransaction</c> на
    /// тому самому <c>DbContext</c> SQL Server не підтримує (`Вкладені
    /// транзакції заборонені`, <c>UnitOfWorkTests</c>), і коміт/відкат тоді
    /// належить ЗОВНІШНЬОМУ виклику.
    /// </remarks>
    public async Task ExecuteInTransactionAsync(Func<CancellationToken, Task> operation, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (db.Database.CurrentTransaction is not null)
        {
            await TranslatingLockWaitAsync(() => operation(ct)).ConfigureAwait(false);
            return;
        }

        // ⛔ L6-15 (аудит 2026-10-03) / N1-03 (аудит 2026-10-09). Стратегія повторів (1205, обрив
        // з'єднання) виконує замикання вдруге над ТИМ САМИМ трекером змін, а база відкотила все,
        // що зробила перша спроба. Сутності, які перша спроба завантажила чи додала, лишалися в
        // ньому: запит другої спроби повертав уже змінений екземпляр (подання → `wrongState`), а
        // доданий запис (`ApprovalEvent`) вставлявся двічі. Сутність, завантажена ДО транзакції
        // і змінена в замиканні, після першого успішного збереження ставала `Unchanged`: коли відкат
        // наставав пізніше, повтор не бачив різниці — зміна мовчки губилася, а обробник відповідав 200.
        //
        // ⚠ Перед повтором трекер ВІДНОВЛЮЄТЬСЯ до стану на початок транзакції
        // (<see cref="ChangeTrackerCheckpoint"/>): нове відчіплюється, змінене й збережене
        // повертається до значень ДО першої спроби. Не `ChangeTracker.Clear()` — сутність, завантажену
        // викликачем ДО транзакції, повтор має зберегти. І не `SaveChanges(acceptAllChangesOnSuccess:
        // false)` + `AcceptAllChanges()` після коміту — замикання зберігає по кілька разів, і друге
        // збереження вставило б доданий першим запис удруге.
        ChangeTrackerCheckpoint? checkpoint = null;
        var strategy = db.Database.CreateExecutionStrategy();
        try
        {
            await strategy.ExecuteAsync(async () =>
            {
                if (checkpoint is null)
                {
                    checkpoint = new ChangeTrackerCheckpoint(db);
                }
                else
                {
                    checkpoint.Restore();
                }

                // H06: approvals of months that read a changed list - before this transaction holds anything, and without holding them after.
                if (lockedMonths is { HasEdits: true })
                {
                    await using var wait = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);
                    await lockedMonths.WaitForApprovalsAsync(ct).ConfigureAwait(false);
                }

                await using var transaction = await db.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

                // Повтор стратегії починає транзакцію з нуля: довідники першої спроби вже відкочено.
                ChangedRegistries.Clear();
                await TranslatingLockWaitAsync(async () =>
                {
                    await operation(ct).ConfigureAwait(false);

                    // ⛔ D1-03: мітка `DataChangedAt` — перед самим комітом, а не на початку запису.
                    await BeforeCommitAsync(ct).ConfigureAwait(false);
                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                    bypass?.Committed();
                }).ConfigureAwait(false);
            }).ConfigureAwait(false);
        }
        finally
        {
            checkpoint?.Dispose();
        }
    }

    /// <summary>Останнє перед комітом: мітка змінених довідників (D1-03) і подія обходів адміністратора (AC-45).</summary>
    private async Task BeforeCommitAsync(CancellationToken ct)
    {
        // H06: the months a changed list of the flares or of the gas composition may not touch, once more, after the approvals under way.
        // Before the stamp of the lists: that one has to be as near to the commit as it can.
        if (lockedMonths is { HasEdits: true })
        {
            await lockedMonths.EnsureUnlockedAsync(ct).ConfigureAwait(false);
        }

        await RestampRegistryDataChangesAsync(ct).ConfigureAwait(false);
        if (bypass is { HasPending: true })
        {
            await bypass.WriteAsync(ct).ConfigureAwait(false);
        }

        await OwnerCellsAtCommit.BeforeCommitAsync(db, ct).ConfigureAwait(false);
        await RecalcIntentsAtCommit.BeforeCommitAsync(db, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Вичерпане очікування блокування (<c>SqlException 1222</c>) будь-якого оператора транзакції —
    /// <c>409 ECR-DOC-4091</c> <c>lockTimeout</c>, а не сирий виняток (500).
    /// </summary>
    /// <remarks>
    /// ⛔ AN-106 (P1-01, аудит 2026-10-09b). <c>SET LOCK_TIMEOUT</c> запису комірок
    /// (<see cref="LockWaitGuard"/>) — налаштування сеансу: після охоронця воно діє й на аудит
    /// <c>aud.CellChange</c>, «дотик» документа і <c>SaveChanges</c>. Їхній 1222 (під ескальованим
    /// блокуванням аудиту чи переносу версії) виходив сирим <c>SqlException</c> /
    /// <c>DbUpdateException</c> → 500. 1222 буває лише після <c>SET LOCK_TIMEOUT</c>, тож чужих
    /// таймаутів (клієнтський <c>-2</c>) переклад не ховає.
    ///
    /// ⚠ Усередині замикання стратегії повторів: відмова — не транзієнтна, повторювати її
    /// (ще 15 с очікування на тому самому блокуванні) нема сенсу.
    /// </remarks>
    private static async Task TranslatingLockWaitAsync(Func<Task> body)
    {
        try
        {
            await body().ConfigureAwait(false);
        }
        catch (Exception ex) when (LockWaitGuard.FindLockWaitTimeout(ex) is { } timeout)
        {
            throw LockWaitGuard.Busy(timeout);
        }
    }

    /// <summary>
    /// Обгортка, чий <c>DisposeAsync</c> відкочує незакомічену транзакцію.
    /// </summary>
    /// <remarks>
    /// «Забули закомітити» має відкотитися, а не лишити відкриту транзакцію:
    /// під RCSI забута транзакція тримає версії рядків у tempdb і псує життя
    /// всій базі, а не тільки своєму запиту.
    /// </remarks>
    private sealed class TransactionScope(
        IDbContextTransaction transaction, Func<CancellationToken, Task> beforeCommit, Action? afterCommit) : IAsyncDisposable, IEcrTransaction
    {
        private bool _committed;

        public async Task CommitAsync(CancellationToken ct)
        {
            // D1-03: мітка `DataChangedAt` змінених довідників — перед самим комітом.
            await beforeCommit(ct).ConfigureAwait(false);
            await transaction.CommitAsync(ct).ConfigureAwait(false);
            _committed = true;
            afterCommit?.Invoke();
        }

        public async ValueTask DisposeAsync()
        {
            if (!_committed)
            {
                await transaction.RollbackAsync().ConfigureAwait(false);
            }

            await transaction.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Транзакція, яку можна закомітити явно.</summary>
/// <remarks>
/// <see cref="IUnitOfWork.BeginTransactionAsync"/> за контрактом повертає
/// <see cref="IAsyncDisposable"/>. Щоб закомітити, виклик приводить результат
/// до цього інтерфейсу — так контракт лишається незмінним, а «забули
/// закомітити» і далі означає відкат.
/// </remarks>
public interface IEcrTransaction
{
    /// <summary>Фіксує транзакцію.</summary>
    public Task CommitAsync(CancellationToken ct);
}
