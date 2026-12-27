// src/Ecr.Application/Ports/IRowStore.cs

using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Рядки таблиці документа: ідентичність, версія, створення.
/// </summary>
/// <remarks>
/// ⚠ Порт додано, а не вбудовано в <see cref="ICellStore"/>: той віддає
/// <b>значення</b> комірок, а тут потрібні <b>версії рядків</b>. Розширювати
/// <c>ICellStore</c> означало б змінити контракт (`02-contracts.md` §5), тоді
/// як додавання сусіднього порту нічого не ламає.
///
/// Без цього порту неможливо виконати найважчу вимогу запису: звірити
/// <c>baseVersion</c> кожного зачепленого рядка і відхилити <b>весь</b> батч
/// при розбіжності (B04 §2.3). Читати версії разом зі значеннями не можна —
/// зріз повертає лише непорожні комірки, а рядок може бути зачеплений і
/// таким, у якого всі комірки порожні.
/// </remarks>
public interface IRowStore
{
    /// <summary>
    /// Ідентичність екземпляра таблиці: до якого документа і якої версії
    /// шаблону він належить.
    /// </summary>
    /// <remarks>
    /// Потрібно, бо <c>PatchCellsRequest</c> несе лише <c>TableInstanceId</c>,
    /// а щоб резолвити коди колонок у <c>ColumnDefId</c>, обробнику потрібен
    /// знімок структури — тобто <c>TemplateVersionId</c>. Класти його в запит
    /// не можна: клієнт не має диктувати, за якою версією тлумачити дані.
    /// </remarks>
    public Task<TableInstanceRef> ResolveTableInstanceAsync(long tableInstanceId, CancellationToken ct);

    /// <summary>
    /// Ідентичність КІЛЬКОХ екземплярів таблиць ОДНИМ запитом (P8, застосування
    /// імпорту книги).
    /// </summary>
    /// <returns>Екземпляр → ідентичність; кожен запитаний присутній.</returns>
    /// <remarks>
    /// ⛔ Відсутній екземпляр — та сама відмова <c>ECR-DOC-0404</c>, що й у
    /// <see cref="ResolveTableInstanceAsync"/>, а не мовчазний пропуск.
    /// Поштучний метод і є цим методом з одним екземпляром.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, TableInstanceRef>> ResolveTableInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct);

    /// <summary>
    /// Поточні версії рядків таблиці: <c>RowKey</c> → <c>rowversion</c> у Base64.
    /// </summary>
    /// <remarks>
    /// Один виклик на батч, не на рядок: бюджет запису — 300 мс на 100 комірок,
    /// і N запитів у нього не вкладаються.
    /// </remarks>
    public Task<IReadOnlyDictionary<string, string>> GetRowVersionsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Ідентифікатори рядків за ключами: <c>RowKey</c> → <c>TableRow.Id</c>.
    /// </summary>
    public Task<IReadOnlyDictionary<string, long>> GetRowIdsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Живі рядки таблиці ОДНИМ запитом: ключ, <c>TableRow.Id</c>, версія
    /// (Base64, як у <see cref="GetRowVersionsAsync"/>) і ознака осиротілості.
    /// </summary>
    /// <remarks>
    /// ⚠ <c>WR-04</c> п. 3: той самий предикат, що в
    /// <see cref="GetRowVersionsAsync"/> і <see cref="GetRowIdsAsync"/>, — тож
    /// викликач, якому потрібні обидві мапи (запис комірок), платить одним
    /// зверненням, а не двома.
    /// </remarks>
    public Task<IReadOnlyList<RowState>> GetRowsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Живі рядки КІЛЬКОХ таблиць одного періоду ОДНИМ запитом — те саме, що
    /// <see cref="GetRowsAsync"/> на кожну; екземпляр без жодного рядка в
    /// результат не потрапляє.
    /// </summary>
    /// <remarks>
    /// ⛔ P8 (застосування імпорту книги): <see cref="GetRowsAsync"/> у циклі по
    /// ~91 таблиці книги — звернення на кожну. Поштучний метод і є цим методом
    /// з одним екземпляром (тест еквівалентності — <c>RowStoreBatchEquivalenceTests</c>).
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<RowState>>> GetRowsBatchAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Ідентифікатори рядків кількох таблиць ОДНИМ запитом; екземпляр без
    /// жодного рядка в результат не потрапляє.
    /// </summary>
    /// <remarks>
    /// ⛔ Q-165 (аудит фази 2, продуктивність), той самий випадок, що й
    /// <see cref="ICellStore.ReadSlicesAsync(IReadOnlyList{long}, CancellationToken)"/> поруч: <see cref="GetRowIdsAsync"/>
    /// у циклі по таблицях документа коштує другого походу в базу НА КОЖНУ з
    /// ~90 таблиць.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>> GetRowIdsBatchAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Поточні версії рядків кількох таблиць ОДНИМ запитом; екземпляр без
    /// жодного рядка в результат не потрапляє.
    /// </summary>
    /// <remarks>
    /// ⛔ Q-168 (аудит фази 2, продуктивність), той самий випадок, що й
    /// <see cref="GetRowIdsBatchAsync"/> поруч: <see cref="GetRowVersionsAsync"/>
    /// у циклі по таблицях книги імпорту коштує другого походу в базу НА
    /// КОЖНУ з ~90 таблиць.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, IReadOnlyDictionary<string, string>>> GetRowVersionsBatchAsync(
        IReadOnlyList<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Створює рядок і повертає його <c>Id</c>.
    /// </summary>
    /// <remarks>
    /// <c>Id</c> береться з <c>SEQUENCE</c> <b>до</b> вставки — це те, що
    /// дозволяє вантажити <c>TableRow</c> і <c>CellValue</c> одним проходом
    /// <c>SqlBulkCopy</c>. З <c>IDENTITY</c> довелося б вставляти рядки,
    /// зчитувати ключі й лише потім комірки.
    /// </remarks>
    public Task<long> CreateRowAsync(
        long tableInstanceId, PeriodKey periodKey, RowKey rowKey, int ordinal, CancellationToken ct);

    /// <summary>
    /// Найбільший <c>Ordinal</c> серед УСІХ рядків екземпляра в періоді, включно з
    /// видаленими; <c>0</c> — рядків немає (D3).
    /// </summary>
    /// <remarks>
    /// ⛔ Включно з видаленими навмисно: «живих + 1» після видалення дає номер, що вже
    /// носив видалений рядок, і порядковий номер у аудиті перестає вказувати на один
    /// рядок. Запит несе <c>PeriodKey</c> (ключ партиції).
    /// </remarks>
    public Task<int> GetMaxOrdinalAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Живий (не видалений) рядок екземпляра за ключем; <c>null</c> — такого немає
    /// АБО його вже видалено (D3: зовні це одна й та сама відповідь).
    /// </summary>
    public Task<LiveRowRef?> FindLiveRowAsync(
        long tableInstanceId, PeriodKey periodKey, string rowKey, CancellationToken ct);

    /// <summary>
    /// М'яко видаляє рядок (<c>TableRow.SoftDelete</c>) і зберігає зміну в поточній
    /// транзакції; <c>false</c> — живого рядка з таким <c>Id</c> уже немає (D3).
    /// </summary>
    /// <remarks>
    /// ⚠ Комірки й <c>RowKey</c> лишаються: <c>UQ_TableRow_Key</c> не знає
    /// <c>IsDeleted</c>, тож ключ видаленого рядка ЗАЙНЯТИЙ, а читачі (усі з
    /// <c>!IsDeleted</c>) рядок не бачать.
    /// </remarks>
    public Task<bool> SoftDeleteRowAsync(long rowId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Чи має рядок значення, ОСТАННІ (за кожною коміркою, крім перерахунку) від інтеграції, імпорту книги чи
    /// збору (<c>aud.CellChange</c>/<c>arc.AuditCellChange</c>, <c>Origin = CellChangeOrigins.Integration</c>) (D3, P1-3).
    /// </summary>
    /// <remarks>
    /// Рядок із такими значеннями людина «рукою» не видаляє: машинні дані «відродить» наступний прогін.
    /// ⚠ Імпорт книги (<c>Import</c>/<c>ImportOverwrite</c>) — ПРАВКА ЛЮДИНИ (D2-01/AN-115, <c>CellChangeOrigins.IsHuman</c>)
    /// і блокування не дає.
    /// </remarks>
    public Task<bool> HasMachineOriginAsync(long documentId, PeriodKey periodKey, long rowId, CancellationToken ct);

    /// <summary>
    /// Створює кілька рядків ОДНИМ пакетом; <c>Id</c> повертаються в тому
    /// самому порядку, що й <paramref name="rowKeys"/>.
    /// </summary>
    /// <remarks>
    /// ⛔ Q-164 (аудит фази 2, продуктивність). Той самий прийом, що вже
    /// застосований для екземплярів таблиць
    /// (<c>EnsureTableInstancesAsync</c>/<c>MaterializeFixedRowsAsync</c>):
    /// ОДИН діапазон <c>SEQUENCE</c> на весь набір, ОДИН
    /// <c>SaveChangesAsync</c>. Виклик <see cref="CreateRowAsync"/> у циклі
    /// коштує двох походів у базу НА КОЖЕН рядок — на батчі в 100 рядків це
    /// вихід за бюджет запису (300 мс на 100 комірок) ще до першої комірки.
    /// </remarks>
    public Task<IReadOnlyList<long>> CreateRowsAsync(
        long tableInstanceId, PeriodKey periodKey, IReadOnlyList<RowKey> rowKeys, int ordinal, CancellationToken ct);

    /// <summary>
    /// Створює рядки КІЛЬКОХ екземплярів ОДНИМ пакетом (P8, застосування
    /// імпорту книги); результат — <c>Id</c> на кожен набір у порядку входу,
    /// усередині набору — у порядку його ключів.
    /// </summary>
    /// <remarks>
    /// ⛔ <see cref="CreateRowsAsync"/> у циклі по ~91 таблиці книги — два
    /// звернення на кожну. Тут: один діапазон <c>SEQUENCE</c> і одна вставка на
    /// весь пакет. Поштучний метод і є цим методом з одним набором
    /// (<c>RowStoreCreateBatchEquivalenceTests</c>).
    ///
    /// ⚠ Не комітить сам: у транзакції викликача (DAT-05 «усе або нічого»)
    /// невдалий пакет не лишає жодного рядка. Зайнятий ключ — та сама
    /// <c>ECR-ROW-0409</c>, що дав би поштучний виклик на першому (у порядку
    /// входу) винному наборі; на пакеті з кількох екземплярів відмова несе ще
    /// й <c>tableInstanceId</c>.
    /// </remarks>
    public Task<IReadOnlyList<IReadOnlyList<long>>> CreateRowsBatchAsync(
        IReadOnlyList<RowCreationBatch> batches, CancellationToken ct);

    /// <summary>
    /// Піднімає <c>ModifiedAt</c> зачеплених рядків.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме це змінює <c>RowVersion</c>. Забути — означає зламати
    /// оптимістичне блокування <b>тихо</b>: наступний запис зі застарілою
    /// <c>baseVersion</c> пройде як коректний, і чужа правка зникне без сліду
    /// (B04 §2.4).
    ///
    /// ⚠ <c>periodKey</c> тут не для адресації, а тому що це ключ партиції:
    /// кластерний ключ <c>doc.TableRow</c> — <c>(PeriodKey, Id)</c>, і без
    /// <c>PeriodKey</c> у <c>WHERE</c> запит не має чим засікатися й іде по
    /// ВСІХ партиціях. Те саме міркування, що вже зафіксоване в
    /// <c>NormalizedCellStore.PeriodKeyOf</c>: усі рядки одного
    /// <c>TableInstance</c> лежать в одній партиції, тож період у виклику
    /// завжди відомий, і не передати його — це віддати сканування там, де
    /// доступний пошук.
    /// </remarks>
    public Task TouchRowsAsync(
        IReadOnlyList<long> rowIds, PeriodKey periodKey, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Збережені ознаки «осиротілості» рядків: <c>TableRow.Id</c> → <c>IsOrphaned</c>.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме <b>читання збереженого поля</b>, а не обчислення. Перевіряти
    /// чинність записів реєстру на кожен зріз означало б додати запит на
    /// кожен рядок і вийти за бюджет 400 мс (ФВ-8.13, <c>D-98</c>).
    /// Ознаку ставить <c>OrphanScanJob</c> уночі.
    /// </remarks>
    public Task<IReadOnlyDictionary<long, bool>> GetOrphanFlagsAsync(
        long tableInstanceId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// doc-server-paging: ids of the live rows of ONE table instance whose saved flag says that their reference is lost. The flag is read,
    /// not computed (<see cref="GetOrphanFlagsAsync"/>); the archive has none.
    /// </summary>
    public async Task<IReadOnlyList<long>> GetOrphanedRowIdsOfTableAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct)
        => [.. (await GetOrphanFlagsAsync(tableInstanceId, periodKey, ct).ConfigureAwait(false)).Where(r => r.Value).Select(r => r.Key)];

    /// <summary>Екземпляри таблиць документа за період.</summary>
    /// <remarks>
    /// Потрібні валідації і поданню: обидві працюють із ДОКУМЕНТОМ цілком, а
    /// не з окремою таблицею, і без цього переліку довелося б або
    /// перебирати структуру шаблону запитом на кожну таблицю, або тягнути
    /// <c>DbContext</c> у застосунок.
    /// </remarks>
    public Task<IReadOnlyList<TableInstanceRef>> GetTableInstancesAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Створює екземпляри таблиць документа за період, яких ще немає.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період; екземпляр існує окремо на кожен (R-A6).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки екземплярів створено.</returns>
    /// <remarks>
    /// ⛔ Без цього документ, створений через API, НЕ МАЄ ЖОДНОЇ ТАБЛИЦІ і
    /// ніколи її не отримає (`A7-30`): у всій системі <c>doc.TableInstance</c>
    /// лише читався. Екран документа показував порожнечу, а заповнити його не
    /// було куди — при тому, що аркуші документа існували й <c>sheetCount</c>
    /// їх чесно рахував.
    ///
    /// ⚠ Створення ЛІНИВЕ, при першому відкритті періоду. Заводити наперед
    /// усі періоди × усі таблиці означало б тисячу рядків на документ, якого
    /// ніхто не відкривав; та сама схема вже застосована до календаря періодів.
    ///
    /// ⚠ Ідемпотентність тримає <c>UQ_TableInstance</c>, а не перевірка перед
    /// вставкою: два одночасні відкриття документа — звичайна річ.
    /// </remarks>
    public Task<int> EnsureTableInstancesAsync(long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Рядки документа з ознакою <c>IsOrphaned</c> за період.
    /// </summary>
    /// <remarks>
    /// ⚠ Окремий метод від <see cref="GetOrphanFlagsAsync"/>, а не «той самий
    /// із іншим числом»: там перший аргумент — <c>TableInstanceId</c>, тут —
    /// <c>DocumentId</c>. Обидва <c>long</c>, тож переплутати їх компілятор не
    /// заважає — і саме так у <c>SubmitSheetHandler</c> з'явилася перевірка,
    /// яка мовчки нічого не знаходила.
    /// </remarks>
    public Task<IReadOnlyList<long>> GetOrphanedRowIdsAsync(
        long documentId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Таблиця кожного з рядків одного періоду ОДНИМ запитом:
    /// <c>TableRow.Id</c> → <c>TableDefId</c> його екземпляра.
    /// </summary>
    /// <remarks>
    /// ⛔ S6 (ФВ-6.6): відмова подання через осиротілі рядки не має називати
    /// рядків таблиць, прихованих від того, хто подає, — а
    /// <see cref="GetOrphanedRowIdsAsync"/> дає самі ідентифікатори. Рядка, якого
    /// немає в періоді, у результаті немає (для викликача — «таблиця невідома»,
    /// тобто невидима).
    /// </remarks>
    public Task<IReadOnlyDictionary<long, int>> GetTableDefIdsOfRowsAsync(
        IReadOnlyCollection<long> rowIds, PeriodKey periodKey, CancellationToken ct);

    /// <summary>
    /// Q-17: екземпляри ОДНІЄЇ таблиці документа за місяці року (ключі <c>(рік*100, рік*100+12]</c>), за зростанням
    /// ключа періоду.
    /// </summary>
    /// <remarks>
    /// ⚠ Реалізація за замовчуванням порожня: ручні обгортки порту в тестах не мусять знати про Q-17. Справжня —
    /// <c>RowStore</c>. Потрібно дзеркальному створенню/видаленню рядків («місяці в колонках»,
    /// <c>Collection:MonthColumnRouting</c>).
    /// </remarks>
    public Task<IReadOnlyList<TableInstanceRef>> GetTableInstancesOfTableInYearAsync(
        long documentId, int tableDefId, int year, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<TableInstanceRef>>([]);

    /// <summary>
    /// ⚡ b31 issues-sql: екземпляри кількох таблиць за місяці року ОДНИМ запитом — для кожної таблиці той самий перелік, що й
    /// <see cref="GetTableInstancesOfTableInYearAsync"/>; таблиця без екземплярів — порожній перелік.
    /// </summary>
    /// <remarks>Реалізація за замовчуванням — по запиту на таблицю (тестові двійники).</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>> GetTableInstancesOfTablesInYearAsync(
        long documentId, IReadOnlyCollection<int> tableDefIds, int year, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<TableInstanceRef>>();
        foreach (var tableDefId in tableDefIds.Distinct())
        {
            result[tableDefId] = await GetTableInstancesOfTableInYearAsync(documentId, tableDefId, year, ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// ⚡ b31 issues-sql: екземпляри документа за кілька періодів ОДНИМ запитом (за кожен період — те, що дає
    /// <see cref="GetTableInstancesAsync"/>, включно зі слідом архіву, коли гарячих екземплярів немає).
    /// </summary>
    /// <remarks>Реалізація за замовчуванням — по запиту на період (тестові двійники).</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<TableInstanceRef>>> GetTableInstancesOfPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyList<TableInstanceRef>>();
        foreach (var periodKey in periodKeys.Distinct())
        {
            result[periodKey] = await GetTableInstancesAsync(documentId, new PeriodKey(periodKey), ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// ⚡ b31 issues-sql: ключі живих рядків екземплярів кількох періодів ОДНИМ запитом: період → екземпляр → ключ → Id рядка
    /// (за період — те, що дає <see cref="GetRowIdsBatchAsync"/> для його екземплярів, включно зі слідом архіву).
    /// </summary>
    /// <remarks>Реалізація за замовчуванням — по запиту на період (тестові двійники).</remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>> GetRowIdsOfPeriodsAsync(
        IReadOnlyDictionary<int, IReadOnlyList<long>> tableInstanceIdsByPeriod, CancellationToken ct)
    {
        var result = new Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>();
        foreach (var (period, ids) in tableInstanceIdsByPeriod)
        {
            result[period] = await GetRowIdsBatchAsync(ids, new PeriodKey(period), ct).ConfigureAwait(false);
        }

        return result;
    }

    /// <summary>
    /// Live row keys of the wanted (period, instance, row key) triples only, in ONE statement: period -> instance -> key -> row id.
    /// </summary>
    /// <param name="tableInstanceIdsByPeriod">
    /// ALL instances of the document per period. They decide the archive fallback exactly as in
    /// <see cref="GetRowIdsOfPeriodsAsync"/> (no hot row of any of them - the period may be archived), never which keys are read.
    /// </param>
    /// <param name="wanted">The triples to look up; a key without a live row is simply absent from the answer.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The answer holds only the wanted keys, so the cost does not grow with the number of rows of the document. "No hot row with
    /// this key" is never read as "the period has no hot rows": the archive is asked only when the period has no hot row at all.
    /// The default implementation reads whole periods and filters them (test doubles).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>> GetRowIdsOfKeysAsync(
        IReadOnlyDictionary<int, IReadOnlyList<long>> tableInstanceIdsByPeriod,
        IReadOnlyCollection<RowKeyWant> wanted,
        CancellationToken ct)
    {
        var all = await GetRowIdsOfPeriodsAsync(tableInstanceIdsByPeriod, ct).ConfigureAwait(false);
        var wantedBy = wanted.ToLookup(w => (w.PeriodKey, w.TableInstanceId), w => w.RowKey);
        var result = new Dictionary<int, IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>>>();
        foreach (var (period, instances) in all)
        {
            var byInstance = new Dictionary<long, IReadOnlyDictionary<string, long>>();
            foreach (var (instance, keys) in instances)
            {
                var wantedKeys = wantedBy[(period, instance)].ToHashSet(StringComparer.Ordinal);
                var kept = keys.Where(k => wantedKeys.Contains(k.Key)).ToDictionary(k => k.Key, k => k.Value, StringComparer.Ordinal);
                if (kept.Count > 0)
                {
                    byInstance[instance] = kept;
                }
            }

            result[period] = byInstance;
        }

        return result;
    }

    /// <summary>
    /// HU-16 (Q-17): добирає в наявний екземпляр таблиці «місяці в колонках» НЕ-якірного періоду дзеркала живих рядків
    /// якоря року, яких там бракує (екземпляр створено до прапора або до появи якоря).
    /// </summary>
    /// <param name="instance">Екземпляр перегляду.</param>
    /// <param name="anchor">Якір року (авторитетний за складом рядків).</param>
    /// <param name="presentRowKeys">Ключі живих рядків екземпляра, які викликач уже прочитав (швидкий вихід без запису).</param>
    /// <param name="sheetDefId">Аркуш таблиці: зі станом Submitted/Approved склад рядків не змінюється (як <c>CreateRowHandler</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Скільки живих рядків, яких викликач НЕ бачив (<paramref name="presentRowKeys"/>), тепер є в екземплярі — створених
    /// цим викликом або паралельним (той, хто програв гонку, теж мусить перечитати склад); 0 — склад для викликача не
    /// змінився (уже повний, період закрито/заархівовано, аркуш подано/затверджено).
    /// </returns>
    /// <remarks>
    /// ⚠ Реалізація за замовчуванням нічого не робить: ручні обгортки порту в тестах не мусять знати про Q-17.
    /// Справжня — <c>RowStore</c>. Лише рядки (без комірок); під спільним <c>doc-structure</c>, у транзакції.
    /// </remarks>
    public Task<int> MirrorAnchorRowsIntoInstanceAsync(
        TableInstanceRef instance, PeriodKey anchor, IReadOnlyCollection<string> presentRowKeys, int sheetDefId, CancellationToken ct)
        => Task.FromResult(0);

    /// <summary>
    /// R4: the months in which a row created now would be later than the approval of the sheet (<c>LateRowRule</c>). One command.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet, the original.</param>
    /// <param name="periods">Months to ask about.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// The caller holds the locks of the sheet in these months. The default knows no approvals (hand-written doubles in tests).
    /// </remarks>
    public Task<IReadOnlySet<int>> MonthsApprovedBeforeNewRowsAsync(
        long documentId, int sheetDefId, IReadOnlyCollection<int> periods, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<int>>(new HashSet<int>());

    /// <summary>
    /// R4: the rows of the table instances that were added after their month was approved (<c>LateRowRule</c>). Whoever shows or counts
    /// the rows of a month leaves them out; the store itself does not, as the first month holds the rows of the whole year. One command,
    /// none where no late row is possible.
    /// </summary>
    /// <param name="tableInstanceIds">Table instances of the month.</param>
    /// <param name="periodKey">The month.</param>
    /// <param name="view">What the rows are read for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default (test doubles without month columns) knows of none; the real one is <c>RowStore</c>.</remarks>
    public Task<IReadOnlySet<long>> GetLateRowIdsAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, Security.LateRowsOf view, CancellationToken ct)
        => Task.FromResult<IReadOnlySet<long>>(new HashSet<long>());

    /// <summary>
    /// The common columns of the table instances that were added to the template after an approval (<c>LateColumnRule</c>). Whoever
    /// shows or counts the values of a month asks for them together with the late rows. One command for any number of instances.
    /// </summary>
    /// <param name="tableInstanceIds">Table instances of the month.</param>
    /// <param name="periodKey">The month.</param>
    /// <param name="view">What the values are read for.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default (test doubles that know no approvals) knows of none; the real one is <c>RowStore</c>.</remarks>
    public Task<IReadOnlyList<Security.LateColumn>> GetLateColumnsAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, Security.LateRowsOf view, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Security.LateColumn>>([]);

    /// <summary>
    /// The same for a whole document and several months, for who lays the months of a year side by side; one command. A month without
    /// table instances is told as well.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>The default (test doubles that know no approvals) knows of none; the real one is <c>RowStore</c>.</remarks>
    public Task<IReadOnlyList<Security.LateColumnOfMonth>> GetLateColumnsOfMonthsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<Security.LateColumnOfMonth>>([]);

    /// <summary>
    /// R4: gives the tables of a month the rows of the year they lack: those added while the month was approved. A row deleted in the
    /// month is not brought back. The added rows are journalled, so the results of the month count as out of date. The first month holds the rows
    /// of the year, so it lacks none: those that were left out of it while it was approved are journalled as added.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet, the original.</param>
    /// <param name="periodKey">The month.</param>
    /// <param name="approvedRowMark">The row mark of the approval that ended; <c>null</c> - not known, then no row was left out.</param>
    /// <param name="userId">Who returned the month.</param>
    /// <param name="at">When.</param>
    /// <param name="correlationId">Correlation of the request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many rows the month has that it did not have.</returns>
    /// <remarks>
    /// Inside the caller's transaction, which holds the lock of the sheet for the month. The number of commands does not depend on the
    /// number of rows. The default (test doubles without month columns) adds nothing; the real one is <c>RowStore</c>.
    /// </remarks>
    public Task<int> AddMissingRowsOfYearAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, long? approvedRowMark, int userId, DateTime at, string? correlationId, CancellationToken ct)
        => Task.FromResult(0);

    /// <summary>
    /// Q-17: ВУЗЬКО створює (або повертає наявний) екземпляр однієї таблиці за період — без створення решти таблиць
    /// документа за цей період (на відміну від <see cref="EnsureTableInstancesAsync"/>). Новий екземпляр отримує
    /// Fixed-рядки шаблону і (за прапором) дзеркала рядків якоря. Під спільним <c>doc-structure</c>, у транзакції.
    /// </summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="periodKey">Період; має належати проєкту документа (<c>ECR-PRD-0422</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<TableInstanceRef> EnsureTableInstanceAsync(
        long documentId, int tableDefId, PeriodKey periodKey, CancellationToken ct)
        => throw new NotSupportedException("EnsureTableInstanceAsync не реалізовано цим сховищем рядків.");

    /// <summary>
    /// The sheets and months that <see cref="EnsureTableInstanceAsync"/> will lock when it creates the table in this month and a permit gives
    /// it rows (<see cref="Permits.Bindings.IPermitBindingService.MonthsToEnterAsync"/>). A caller that holds locks of sheets takes them
    /// together with these: afterwards it would wait with the others in hand, or go back in the order.
    /// </summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table.</param>
    /// <param name="periodKey">Month without the table.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>In the order of all writers; empty (also by default) - no permit gives the table rows.</returns>
    public Task<IReadOnlyList<SheetPeriod>> SheetsOfFirstOpeningAsync(
        long documentId, int tableDefId, PeriodKey periodKey, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SheetPeriod>>([]);
}

/// <summary>Ідентичність екземпляра таблиці.</summary>
/// <param name="TableInstanceId">Екземпляр.</param>
/// <param name="DocumentId">Документ, якому він належить.</param>
/// <param name="TableDefId">Опис таблиці.</param>
/// <param name="TemplateVersionId">Версія шаблону — ключ знімка метаданих.</param>
/// <param name="PeriodKey">Період екземпляра; він же ключ партиції.</param>
/// <param name="SheetCopyId">
/// Копія аркуша (<c>doc.DocumentSheet.Id</c>); <c>null</c> — оригінал (RS). ⚠ Перелік екземплярів документа містить
/// і копії (оригінали першими): споживач, що ключує за <c>TableDefId</c>, мусить відібрати свою копію.
/// </param>
/// <param name="HasFormulaErrors">
/// ✎ C-1: в екземплярі є рядки <c>calc.FormulaError</c> (EXISTS у тому самому запиті екземплярів); <c>false</c> — читати
/// стан не треба.
/// </param>
/// <param name="ProjectId">✎ b25: проєкт документа — з того ж читання (<see cref="IRowStore.ResolveTableInstancesAsync"/>); <c>null</c> — не читався.</param>
/// <param name="DocumentOwnerUserId">✎ b25: власник документа, так само.</param>
public sealed record TableInstanceRef(
    long TableInstanceId, long DocumentId, int TableDefId, int TemplateVersionId, int PeriodKey, long? SheetCopyId = null,
    bool HasFormulaErrors = false, int? ProjectId = null, int? DocumentOwnerUserId = null)
{
    /// <summary>
    /// An approval of the sheet in the year of the period has late columns (<c>LateColumnRule</c>), read with the instance itself.
    /// <c>false</c> - none, nobody has to ask for them; <c>true</c> - ask <see cref="IRowStore.GetLateColumnsAsync"/>, the rule decides;
    /// <c>null</c> - not read, ask.
    /// </summary>
    public bool? HasLateColumns { get; init; }

    /// <summary>
    /// A sheet of the document is approved in the period of the instance, read with the instance itself. <c>false</c> - none, so the month has no
    /// late rows (<c>LateRowRule</c>) and nobody asks for them; <c>null</c> - not read, ask <see cref="IRowStore.GetLateRowIdsAsync"/>.
    /// </summary>
    /// <remarks>Not a column of the reads that write their own SQL (years, archive): they answer <c>null</c>.</remarks>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool? HasApprovedSheet { get; init; }
}

/// <summary>One live row key to look up in <see cref="IRowStore.GetRowIdsOfKeysAsync"/>.</summary>
/// <param name="PeriodKey">Period of the instance (partition key).</param>
/// <param name="TableInstanceId">Table instance.</param>
/// <param name="RowKey">Row key to look up.</param>
public sealed record RowKeyWant(int PeriodKey, long TableInstanceId, string RowKey);

/// <summary>Живий рядок екземпляра для видалення (D3).</summary>
/// <param name="Id"><c>TableRow.Id</c>.</param>
/// <param name="Ordinal">Порядковий номер.</param>
/// <param name="RowDefId">Опис рядка з шаблону; <c>null</c> — рядок додав користувач.</param>
/// <param name="IsSourceManaged">Рядок створила подія джерела (<c>ext.SourceEventLink</c>) і веде її синхронізація.</param>
public sealed record LiveRowRef(long Id, int Ordinal, int? RowDefId, bool IsSourceManaged);

/// <summary>Набір нових рядків одного екземпляра для <see cref="IRowStore.CreateRowsBatchAsync"/>.</summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Період екземпляра — ключ партиції.</param>
/// <param name="RowKeys">Ключі нових рядків.</param>
/// <param name="Ordinal">Порядковий номер, спільний для всіх рядків набору (як у <see cref="IRowStore.CreateRowsAsync"/>).</param>
public sealed record RowCreationBatch(
    long TableInstanceId, PeriodKey PeriodKey, IReadOnlyList<RowKey> RowKeys, int Ordinal);

/// <summary>Стан одного живого рядка таблиці.</summary>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Id"><c>TableRow.Id</c>.</param>
/// <param name="RowVersion"><c>rowversion</c> у Base64 — те, що клієнт шле в <c>baseVersion</c>.</param>
/// <param name="IsOrphaned">Збережена ознака осиротілості (<c>D-98</c>).</param>
public sealed record RowState(string RowKey, long Id, string RowVersion, bool IsOrphaned);
