// src/Ecr.Application/Ports/IRegistryStore.cs

using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.Dictionaries;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до довідників: визначення, записи, зв'язки і — окремо — перевірка
/// посилань на запис.
/// </summary>
/// <remarks>
/// ⚠ Новий порт, як <c>IDocumentStore</c> на Етапі 1 (`D1-05`). Наявними його
/// виразити не можна: <c>IMetadataCache</c> віддає знімок ВЕРСІЇ ШАБЛОНУ, а
/// довідник версією шаблону не обмежений і живе за власною ревізією даних.
/// <para>
/// <see cref="CountReferencesAsync"/> винесений окремо тому, що це єдине
/// місце, де застосунок питає базу «чи можна видаляти» (ФВ-8.6). Сам запрет
/// тримає зовнішній ключ <c>doc.CellValue.ValueRegistryEntryId</c> (ФВ-8.7);
/// цей метод потрібен, щоб віддати <c>ECR-REG-0409</c> замість помилки
/// провайдера.
/// </para>
/// </remarks>
public interface IRegistryStore
{
    /// <summary>Визначення довідника за кодом; <c>null</c> — немає.</summary>
    public Task<RegistryDef?> FindDefinitionAsync(string code, CancellationToken ct);

    /// <summary>Визначення довідника за ідентифікатором; <c>null</c> — немає.</summary>
    public Task<RegistryDef?> FindDefinitionByIdAsync(int registryDefId, CancellationToken ct);

    /// <summary>
    /// Бере блокування на рядок опису довідника до кінця транзакції й каже, чи опис уже пішов
    /// далі за <paramref name="loadedVersion"/> — версію, яку обробник прочитав раніше.
    /// </summary>
    /// <remarks>
    /// ⛔ Лише всередині транзакції (<c>UPDLOCK, HOLDLOCK</c>): паралельне збереження опису чекає
    /// коміту, а після нього бачить нову версію й відмовляється (<c>409</c>), замість мовчки
    /// затерти чужу правку. Читання опису до цього — під RCSI, тож саме цей запит і є рішенням.
    /// </remarks>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="loadedVersion">Версія опису, з якої обробник почав.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>true</c> — версія в базі інша (опис змінили після читання).</returns>
    public Task<bool> LockDefinitionIsStaleAsync(int registryDefId, int loadedVersion, CancellationToken ct);

    /// <summary>Whether the registry is archived now, whatever the request has read before. Asked only to say why a save is refused.</summary>
    /// <param name="registryDefId">Registry.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<bool> IsArchivedNowAsync(int registryDefId, CancellationToken ct) => Task.FromResult(false);

    /// <summary>
    /// B167: виключний замок ідемпотентного розгортання <paramref name="resource"/> до кінця поточної транзакції (між запитами й
    /// інстансами застосунку).
    /// </summary>
    /// <remarks>
    /// ⛔ Розгортання — «перевір, чи вже є, і створи». Без замка два одночасні виклики обидва бачать «немає» (RCSI) і обидва
    /// створюють; другого відбиває унікальний індекс, тобто відмова там, де послідовний повтор — «нічого не змінено» (200).
    /// Під замком другий чекає коміту першого, читає його рядки й нічого не робить — та сама відповідь, що й послідовно.
    /// Лише всередині транзакції; не дочекалися — <c>409 lockTimeout</c>.
    /// </remarks>
    /// <param name="resource">Що розгортається (код типу чи довідника).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task LockProvisioningAsync(string resource, CancellationToken ct);

    /// <summary>
    /// Перше з полів набору, у якого є хоч одне збережене значення-посилання на запис довідника
    /// (<c>ValueRefEntryId</c> не порожній); <c>null</c> — жодного. Одним <c>EXISTS</c>-запитом
    /// по <c>dic.RegistryValue</c>: рахуються значення ВСІХ записів, включно з видаленими, і
    /// стелі вибірки немає.
    /// </summary>
    /// <remarks>
    /// ⚠ Усередині транзакції читає під <c>SERIALIZABLE</c> (нове значення-посилання чекає
    /// коміту), поза нею — звичайне читання.
    /// </remarks>
    /// <param name="registryFieldDefIds">Поля, чия ціль змінюється.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<int?> FindFieldHoldingReferenceAsync(IReadOnlyCollection<int> registryFieldDefIds, CancellationToken ct);

    /// <summary>
    /// Визначення довідників за набором кодів — <b>одним запитом</b>.
    /// </summary>
    /// <param name="codes">Коди; порожній набір — порожній результат.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Ті, що знайшлися. Відсутні просто не потрапляють у результат — рішення,
    /// що робити з невідомим кодом, ухвалює викликач, і воно різне: перемикання
    /// master відхиляє весь набір, інші могли б і пропустити.
    /// </returns>
    /// <remarks>
    /// ⛔ Рядок <c>RD-06</c>: перемикання master робило
    /// <see cref="FindDefinitionAsync"/> у циклі — по запиту на кожен код
    /// набору, тобто тридцять запитів на перемикання блоку з тридцяти.
    ///
    /// ⛔ Результат <b>відстежуваний</b>, як і в <see cref="FindDefinitionAsync"/>,
    /// і це не недогляд. Єдиний споживач — <c>SwitchRegistrySourceHandler</c>,
    /// який кличе <c>RegistryDef.SwitchSource</c> і зберігає зміну; з
    /// <c>AsNoTracking</c> перемикання мовчки не збереглося б, а тест на
    /// «скільки змінилося» лишився б зеленим, бо рахує він доменні об'єкти в
    /// пам'яті. Те, що <see cref="ListDefinitionsAsync"/> поруч —
    /// невідстежуваний, різниці не скасовує: той віддає перелік на ЧИТАННЯ.
    /// </remarks>
    public Task<IReadOnlyList<RegistryDef>> FindDefinitionsAsync(
        IReadOnlyCollection<string> codes, CancellationToken ct);

    /// <summary>Усі визначення довідників — це метадані, їх десятки.</summary>
    public Task<IReadOnlyList<RegistryDef>> ListDefinitionsAsync(CancellationToken ct);

    /// <summary>
    /// Скільки записів кожного довідника чинні на дату (UI-35, «Entries» у переліку): один запит
    /// на всі довідники. Довідник без чинних записів у словнику відсутній.
    /// </summary>
    /// <remarks>
    /// ⛔ Чинність — те саме вікно, що в пікері (<see cref="RegistryEntryStanding.IsValidOn"/>) плюс
    /// <c>IsActive</c> і не видалений; у SQL умови вікна немає навмисно (два визначення «чинний»).
    /// </remarks>
    /// <param name="asOf">Дата, на яку рахується чинність.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<int, int>> CountCurrentEntriesAsync(DateOnly asOf, CancellationToken ct);

    /// <summary>
    /// Скільки колонок шаблонів і скількох шаблонів посилаються на кожен довідник
    /// (<c>UsedInColumns</c>/<c>UsedInTemplates</c>); два агрегати на весь перелік.
    /// </summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<int, RegistryTemplateUsage>> CountTemplateUsageAsync(CancellationToken ct);

    /// <summary>Довідники, що мають незавершену чернетку опису.</summary>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlySet<int>> ListDefinitionIdsWithDraftAsync(CancellationToken ct);

    /// <summary>
    /// Відображувані імена (не логіни) користувачів за ідентифікаторами; користувача, якого вже
    /// немає, у словнику немає.
    /// </summary>
    /// <param name="userIds">Ідентифікатори.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyDictionary<int, string>> GetUserDisplayNamesAsync(
        IReadOnlyCollection<int> userIds, CancellationToken ct);

    /// <summary>
    /// Ставить нове визначення довідника в чергу на вставку; ідентифікатор
    /// з'являється після збереження.
    /// </summary>
    /// <param name="definition">Довідник-контейнер — без жодного поля.</param>
    public void AddDefinition(RegistryDef definition);

    /// <summary>
    /// Записи довідника **без темпорального фільтра**.
    /// </summary>
    /// <remarks>
    /// Фільтрує <c>RegistryResolver</c>, а не сховище: те саме правило потрібне
    /// в UI, у валідації та в резолвінгу посилань виразів, і три різні
    /// реалізації «чинності» розійшлися б на межах вікна.
    /// </remarks>
    public Task<IReadOnlyList<RegistryEntry>> ListEntriesAsync(int registryDefId, CancellationToken ct);

    /// <summary>Запис за ідентифікатором; <c>null</c> — немає.</summary>
    public Task<RegistryEntry?> FindEntryAsync(long registryEntryId, CancellationToken ct);

    /// <summary>
    /// Які з переданих ідентифікаторів справді існують серед записів
    /// довідників.
    /// </summary>
    /// <remarks>
    /// ⛔ Директива registry-lookup, PR A2. Один запит на весь батч комірок
    /// <c>Lookup</c>, а не по одному на комірку (<c>FindEntryAsync</c>) —
    /// бюджет запису лишається p95 300 мс на 100 комірок (tz/08 §8.2)
    /// незалежно від того, скільки з них Lookup-типу.
    /// </remarks>
    public Task<IReadOnlySet<long>> FindExistingEntryIdsAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);

    /// <summary>
    /// Стан обігу переданих записів — <b>одним запитом</b>: довідник,
    /// активність, логічне видалення, вікно чинності.
    /// </summary>
    /// <param name="registryEntryIds">Записи; порожній набір — порожній результат.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Ті, що існують. Відсутній у результаті ідентифікатор — запису немає
    /// (та сама відповідь, що й <see cref="FindExistingEntryIdsAsync"/>).
    /// </returns>
    /// <remarks>
    /// ⛔ <c>C7</c>: шлях запису комірки <c>Lookup</c> перевіряв лише ІСНУВАННЯ
    /// запису, тож приймав запис чужого довідника, вимкнений, видалений чи
    /// нечинний на дату періоду — усе, чого пікер не пропонує. Рішення
    /// «придатний» ухвалює викликач: сховище не знає ні колонки, ні періоду.
    /// </remarks>
    public Task<IReadOnlyList<RegistryEntryStanding>> FindEntryStandingsAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);

    /// <summary>Запис за кодом у межах довідника; <c>null</c> — немає.</summary>
    public Task<RegistryEntry?> FindEntryByCodeAsync(int registryDefId, string code, CancellationToken ct);

    /// <summary>
    /// Зв'язки, у яких <b>праворуч</b> стоять записи цього довідника: саме
    /// вони звужують список каскадом (ФВ-8.4).
    /// </summary>
    public Task<IReadOnlyList<RegistryEntryLink>> ListInboundLinksAsync(
        int registryDefId, CancellationToken ct);

    /// <summary>
    /// Хто посилається на запис — за видами. Усі нулі — видаляти можна.
    /// </summary>
    /// <remarks>
    /// ⛔ V-08 (третій раунд UX, 2026-09-24). Доти рахувалися самі комірки
    /// документів, і видалення запису, на який посилались інші записи
    /// (<c>dic.RegistryValue.ValueRefEntryId</c>, поле Lookup) чи константи
    /// методологій (<c>calc.MethodologyConstant.SubstanceEntryId</c>),
    /// проходило мовчки (<c>204</c>, <c>IsDeleted = 1</c>). Зовнішні ключі цього
    /// не ловлять: видалення логічне, рядок лишається, і посилання мовчки
    /// починає вказувати на запис поза обігом.
    /// </remarks>
    public Task<RegistryEntryReferences> CountReferencesAsync(long registryEntryId, CancellationToken ct);

    /// <summary>
    /// Хто посилається на НАБІР записів <b>ззовні</b> набору — за видами (RT-12, каскадне
    /// видалення композиції, FEATURE-REGISTRY-TABLES §4.8).
    /// </summary>
    /// <param name="registryEntryIds">Записи, що видаляються разом: батько й усі його частини.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Посилання членів набору один на одного НЕ рахуються: частина композиції посилається на
    /// свого батька полем <c>Lookup</c>, і без цього виключення каскад не видалив би жодного
    /// батька з частинами — підрахунок іде запитом до бази, де незбережене видалення частин ще
    /// не видно. Посилання ззовні (комірка документа на частину, запис іншого довідника,
    /// частина з <c>Restrict</c>, яка в набір не входить) рахуються як у
    /// <see cref="CountReferencesAsync(long, CancellationToken)"/>.
    /// </remarks>
    public Task<RegistryEntryReferences> CountReferencesFromOutsideAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);

    /// <summary>
    /// The same references, entry by entry: which entries of the set are in use, and by what. One question for the whole set, because each question
    /// scans the archive.
    /// </summary>
    /// <param name="registryEntryIds">Entries that are deleted together.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Only the entries something outside the set refers to; their numbers add up to <see cref="CountReferencesFromOutsideAsync"/>.</returns>
    public Task<IReadOnlyDictionary<long, RegistryEntryReferences>> CountReferencesByEntryAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);

    /// <summary>
    /// «Де вживається» перед ФІЗИЧНИМ видаленням запису (purge, NAE restore/purge): усі сліди id запису поза рядками, якими
    /// він володіє сам, — за видами (<see cref="RegistryEntryHardReferences"/>). Порожньо — видаляти можна.
    /// </summary>
    /// <param name="entry">Запис (його довідник і момент створення звужують пошук у зрізах подання).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Суворіше за <see cref="CountReferencesAsync"/>: рахуються посилання й від ЛОГІЧНО ВИДАЛЕНИХ власників, діти в будь-якому
    /// стані, архів <c>arc.CellValue</c> і незмінні зрізи подання (D-67: зріз не видаляється ніколи, і id у ньому мусить
    /// резолвитися). Журнал <c>aud.*</c> не блокує.
    /// </remarks>
    public Task<IReadOnlyDictionary<string, int>> FindHardReferencesAsync(RegistryEntry entry, CancellationToken ct);

    /// <summary>
    /// Фізично видаляє запис і рядки, якими він володіє (значення, рядки ключів, зовнішні ключі), — у транзакції виклику.
    /// </summary>
    /// <param name="registryEntryId">Запис.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns><c>false</c> — базу зупинив зовнішній ключ (SQL 547): посилання з'явилося між перевіркою й видаленням.</returns>
    public Task<bool> PurgeEntryAsync(long registryEntryId, CancellationToken ct);

    /// <summary>
    /// Живі (не видалені логічно) частини композиції переданих батьків — <b>з відстеженням</b>
    /// і з політикою видалення поля композиції (RT-12, <c>D-155</c>).
    /// </summary>
    /// <param name="parentEntryIds">Батьки; порожній набір — порожній результат.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ З відстеженням: каскад видаляє знайдене логічно (<c>SoftDelete</c>) і зберігає. Частина —
    /// це запис, значення поля композиції (<c>RelationKind = Composition</c>) якого вказує на
    /// батька.
    /// </remarks>
    public Task<IReadOnlyList<RegistryCompositionChild>> ListCompositionChildrenAsync(
        IReadOnlyCollection<long> parentEntryIds, CancellationToken ct);

    /// <summary>
    /// Резервує <paramref name="count"/> послідовних номерів <c>dic.RegistryEntryCodeSeq</c> —
    /// коди нових записів довідника з <c>CodeMode = Auto</c> (<c>D-157</c>) — одним зверненням.
    /// </summary>
    /// <param name="count">Скільки номерів; більше нуля.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Перший номер діапазону; далі — <paramref name="count"/> − 1 наступних.</returns>
    /// <remarks>
    /// ⚠ Невикористані номери (рядок пакета відхилено, пакет не збережено) пропадають: код
    /// унікальний лише в межах довідника, і дірка в шкалі нічого не ламає — так само, як у
    /// будь-якої послідовності.
    /// </remarks>
    public Task<long> NextEntryCodesAsync(int count, CancellationToken ct);

    /// <summary>
    /// «Де використано» ВИЗНАЧЕННЯ довідника: хто посилається на сам довідник,
    /// а не на окремий його запис (директива №15, <c>BE-24</c>).
    /// </summary>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="take">Скільки посилань віддати переліком.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⛔ Це ІНШЕ питання, ніж <see cref="CountReferencesAsync"/>. Той питає
    /// «чи можна прибрати цей рядок довідника»; цей — «що зламається, якщо
    /// чіпати довідник цілком»: колонки шаблонів із типом <c>Lookup</c>, поля
    /// сусідніх довідників, речовини методологій і сутності зовнішніх джерел.
    /// Сьогодні перевипустити чи перезібрати довідник можна наосліп.
    ///
    /// ⚠ <c>doc.CellValue</c> потрапляє сюди ОДНИМ рядком, без підрахунку —
    /// так само, як в <c>UnitStore</c>. Таблиця партиціонована й найбільша в
    /// системі: точне число коштувало б повного проходу по партиціях, а для
    /// відповіді «дані вже написані з цього довідника» досить факту.
    /// </remarks>
    public Task<Common.UsageResponse> FindDefinitionUsageAsync(
        int registryDefId, int take, CancellationToken ct);

    /// <summary>
    /// Документи, у комірках або шапці яких стоїть запис <paramref name="registryEntryId"/> (ФВ-8.14), —
    /// лише документи проєктів <paramref name="projectIds"/>.
    /// </summary>
    /// <param name="registryEntryId">Запис довідника.</param>
    /// <param name="projectIds">Проєкти, документи яких читач бачить; порожньо — нічого.</param>
    /// <param name="take">Скільки документів віддати переліком.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <param name="seen">The documents in which the reader finds the entry, when they are known already; <c>null</c> - all that use it.</param>
    /// <remarks>
    /// Один рядок на документ (вид <c>document</c>); <c>Total</c> — усі такі документи, не лише показані.
    /// </remarks>
    public Task<Common.UsageResponse> FindEntryDocumentsAsync(
        long registryEntryId, IReadOnlyCollection<int> projectIds, int take, CancellationToken ct, IReadOnlyCollection<long>? seen = null);

    /// <summary>
    /// Чи є хоч один період у стані <c>Open</c> або <c>Grace</c>.
    /// </summary>
    /// <remarks>
    /// Потрібно для ФВ-8.9: перемикати master довідника у відкритому періоді
    /// заборонено. Питання ставиться глобально, а не по проєкту, бо довідник
    /// один на всі проєкти — перемикання у «закритому» проєкті змінило б набір
    /// записів у сусідньому, відкритому.
    /// </remarks>
    public Task<bool> HasOpenPeriodAsync(CancellationToken ct);

    /// <summary>Значення полів запису.</summary>
    public Task<IReadOnlyList<RegistryValue>> ListValuesAsync(long registryEntryId, CancellationToken ct);

    /// <summary>
    /// Правила довідників, формули шаблонів і версії методологій, що читають АТРИБУТИ цілі через
    /// поля-посилання довідника (<c>FIELD.attr</c> у <c>cfg.RegistryUse.FieldPath</c>) — ФВ-8.12.
    /// </summary>
    /// <remarks>
    /// ⚠ Тип шляху <c>поле.атрибут</c> виводиться з цілі посилання, тож перенацілення поля тихо
    /// ламає кожного, хто йде через нього. Ребра <c>cfg.RegistryUse</c> пишуть збереження правил
    /// (<c>SourceKind = 2</c>), публікація методологій (<c>1</c>) і шаблонів (<c>0</c>). Шлях,
    /// що дорівнює самому полю (читання значення без переходу), сюди не входить.
    /// </remarks>
    /// <param name="registryDefId">Довідник-власник полів.</param>
    /// <param name="fieldCodes">Коди полів, чия ціль змінюється.</param>
    /// <param name="switchedOffRuleIds">Rules that the same save switches off: they do not count. A rule that is already off never counts.</param>
    /// <param name="take">Скільки назв повернути в переліку; повна кількість — у <c>Total</c>.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Common.UsageResponse> FindFieldChainConsumersAsync(
        int registryDefId, IReadOnlyCollection<string> fieldCodes, IReadOnlyCollection<int> switchedOffRuleIds, int take,
        CancellationToken ct);

    /// <summary>Додає запис; ідентифікатор з'являється після збереження.</summary>
    public void Add(RegistryEntry entry);

    /// <summary>Додає значення поля запису.</summary>
    public void AddValue(RegistryValue value);

    /// <summary>
    /// Правила довідника — усі, включно з вимкненими (<c>ФВ-8.12</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Вимкнені теж: конструктор має показувати правило, яке колись діяло,
    /// інакше пояснити стан наявних записів нічим. Фільтрує споживач.
    /// </remarks>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<RegistryRuleDef>> ListRulesAsync(int registryDefId, CancellationToken ct);

    /// <summary>Додає правило; ідентифікатор з'являється після збереження.</summary>
    /// <param name="rule">Правило.</param>
    public void AddRule(RegistryRuleDef rule);

    /// <summary>
    /// Мапінг зовнішніх полів на поля цього довідника (<c>ФВ-8.11</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Читається, а не редагується. Мапінг заводять на екрані джерела, де
    /// поруч є перелік тегів; у конструкторі довідника він потрібен, щоб
    /// відповісти на питання «звідки береться це поле» — без нього поле
    /// <c>IsExternallyManaged</c> виглядає як звичайне, а правити його марно.
    /// </remarks>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<RegistryFieldMapping>> ListFieldMappingsAsync(
        int registryDefId, CancellationToken ct);

    /// <summary>
    /// Види зв'язків M:N, які насправді трапляються в записах цього довідника.
    /// </summary>
    /// <remarks>
    /// ⛔ Питається БАЗА, а не опис: таблиці <c>cfg.RegistryRelationDef</c> у
    /// схемі немає (`02a-db-schema.md` §5, <c>Q-027</c>), і вид зв'язку живе
    /// рядком у <c>dic.RegistryEntryLink.LinkKind</c>. Тому «зв'язки» в
    /// конструкторі — це те, що є в даних, а не те, що хтось оголосив.
    ///
    /// ⚠ Повертаються згорнуті пари «вид → кількість», а не самі зв'язки:
    /// їх у <c>Permit</c> десятки тисяч, і тягти їх заради переліку видів
    /// означало б вивантажити половину довідника на кожне відкриття екрана.
    /// </remarks>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<RegistryLinkKindStat>> ListLinkKindsAsync(
        int registryDefId, CancellationToken ct);

    /// <summary>
    /// Записи довідника за набором бізнес-кодів — пакетом, а не по одному
    /// (<c>B-10</c>, імпорт CSV).
    /// </summary>
    /// <remarks>
    /// ⚠ З відстеженням, як <see cref="FindEntryByCodeAsync"/>, який цей метод
    /// замінює в циклі: імпорт змінює знайдені записи й зберігає їх.
    /// Порівняння кодів — колацією бази (регістронезалежне), тобто тим самим,
    /// що й у <see cref="FindEntryByCodeAsync"/>. Видалені логічно записи
    /// теж повертаються — рішення про них за викликачем.
    /// </remarks>
    /// <param name="registryDefId">Довідник.</param>
    /// <param name="codes">Коди; дублікати й порожній набір допустимі.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<RegistryEntry>> FindEntriesByCodesAsync(
        int registryDefId, IReadOnlyCollection<string> codes, CancellationToken ct);

    /// <summary>
    /// Записи за набором Id — пакетом, з відстеженням (NAE N3b, масове видалення). Видалені логічно
    /// теж повертаються; чого немає в базі, того немає й у відповіді.
    /// </summary>
    /// <param name="registryEntryIds">Записи; дублікати допустимі.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<RegistryEntry>> FindEntriesByIdsAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);

    /// <summary>
    /// Значення полів набору записів — пакетом (<c>B-10</c>), з відстеженням,
    /// як <see cref="ListValuesAsync"/>.
    /// </summary>
    /// <param name="registryEntryIds">Записи.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<RegistryValue>> ListValuesForEntriesAsync(
        IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);

    /// <summary>
    /// Переписує ребра <c>cfg.RegistryUse</c> правил довідника (<c>SourceKind = 2</c>, RT-17a): ребра
    /// ВСІХ правил довідника <paramref name="ruleRegistryDefId"/> (і вимкнених теж) прибираються,
    /// <paramref name="uses"/> ставляться в чергу вставки.
    /// </summary>
    /// <param name="ruleRegistryDefId">Довідник, якому належать правила.</param>
    /// <param name="uses">
    /// Нові ребра — лише <see cref="Domain.Entities.Configuration.RegistryUse.ForRegistryRule"/>
    /// правил цього довідника (id правил уже відомі).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    /// <remarks>
    /// ⚠ Зберігає викликач (<c>SaveChanges</c> у транзакції збереження опису): видалення й вставка
    /// лягають одним збереженням, тож проміжного стану «ребер немає» ніхто не бачить.
    /// </remarks>
    public Task ReplaceRuleUsesAsync(
        int ruleRegistryDefId, IReadOnlyCollection<Domain.Entities.Configuration.RegistryUse> uses, CancellationToken ct);
}

/// <summary>Використання довідника колонками шаблонів.</summary>
/// <param name="Columns">Скільки колонок (не видалених) мають його джерелом пошуку.</param>
/// <param name="Templates">У скількох різних шаблонах ці колонки.</param>
public sealed record RegistryTemplateUsage(int Columns, int Templates);

/// <summary>Стан обігу запису довідника (<c>C7</c>).</summary>
/// <param name="Id">Запис.</param>
/// <param name="RegistryDefId">Довідник, до якого належить запис.</param>
/// <param name="IsActive">Чи активний.</param>
/// <param name="IsDeleted">Чи видалений логічно.</param>
/// <param name="ValidFrom">Перший чинний день; <c>null</c> — від початку.</param>
/// <param name="ValidTo">Перший НЕчинний день (виключно); <c>null</c> — без обмеження.</param>
/// <param name="LevelCode">Код рівня запису ієрархічного довідника (HSE401: фільтр <c>level=</c>); <c>null</c> - плоский чи без рівня.</param>
public sealed record RegistryEntryStanding(
    long Id, int RegistryDefId, bool IsActive, bool IsDeleted, DateOnly? ValidFrom, DateOnly? ValidTo, string? LevelCode = null)
{
    /// <summary>Чинний на дату — те саме вікно, що <c>RegistryEntry.IsValidOn</c>.</summary>
    /// <param name="date">Дата.</param>
    /// <remarks>
    /// ⛔ Умова не переписується, а береться з <see cref="Ecr.Domain.ValueObjects.ValidityWindow"/>:
    /// друге формулювання розійшлося б із пікером на межі дня.
    /// </remarks>
    public bool IsValidOn(DateOnly date) => new Ecr.Domain.ValueObjects.ValidityWindow(ValidFrom, ValidTo).Contains(date);
}

/// <summary>Частина композиції (<c>D-155</c>) — запис, що належить батькові.</summary>
/// <param name="Entry">Запис-частина (відстежуваний).</param>
/// <param name="ParentEntryId">Батько, на якого вказує поле композиції.</param>
/// <param name="OnParentDelete">Що робити з частиною, коли видаляють батька.</param>
public sealed record RegistryCompositionChild(
    RegistryEntry Entry, long ParentEntryId, Ecr.Domain.Enums.ParentDeletePolicy OnParentDelete);

/// <summary>Вид зв'язку M:N і скільки таких зв'язків у довіднику.</summary>
/// <param name="LinkKind">Вид відношення: <c>permit-water-body</c>, <c>permit-pollutant</c>.</param>
/// <param name="Count">Скільки зв'язків цього виду.</param>
public sealed record RegistryLinkKindStat(string LinkKind, int Count);

/// <summary>
/// Одне правило мапінгу, що наповнює поле довідника із зовнішнього джерела.
/// </summary>
/// <param name="FieldMapId">Запис <c>ext.EntityFieldMap</c>.</param>
/// <param name="RegistryFieldDefId">Поле довідника, куди лягає значення.</param>
/// <param name="SourceCode">Код сутності джерела (<c>ext.SourceEntity.Code</c>).</param>
/// <param name="SourceField">Поле або тег у джерелі.</param>
/// <param name="TransformCode">Згортання точок періоду; <c>null</c> — не згортається.</param>
/// <param name="SourceUnitCode">Одиниця джерела; <c>null</c> — безрозмірне.</param>
/// <param name="TargetUnitCode">Одиниця поля; <c>null</c> — безрозмірне.</param>
/// <param name="IsActive">Чи діє мапінг.</param>
public sealed record RegistryFieldMapping(
    int FieldMapId,
    int RegistryFieldDefId,
    string SourceCode,
    string SourceField,
    string? TransformCode,
    string? SourceUnitCode,
    string? TargetUnitCode,
    bool IsActive);

/// <summary>Посилання на запис довідника за видами (<c>ФВ-8.6</c>, V-08).</summary>
/// <param name="Cells">Комірки документів (<c>doc.CellValue</c>).</param>
/// <param name="HeaderValues">Поля шапки документів (<c>doc.DocumentHeaderValue</c>).</param>
/// <param name="RegistryValues">
/// Значення полів Lookup інших ЖИВИХ записів довідників (<c>dic.RegistryValue</c>).
/// </param>
/// <param name="ChildEntries">Живі дочірні записи ієрархії (<c>ParentEntryId</c>).</param>
/// <param name="Links">Зв'язки каскаду й M:N (<c>dic.RegistryEntryLink</c>), з будь-якого боку.</param>
/// <param name="MethodologyConstants">Константи методологій, звужені цією речовиною.</param>
/// <param name="MethodologySubstances">Речовини, оголошені у версіях методологій.</param>
/// <remarks>
/// ⚠ Посилання з записів, які самі вже видалені логічно, не рахуються: інакше
/// два записи, що посилаються один на одного, не видалити ніколи.
/// </remarks>
public sealed record RegistryEntryReferences(
    int Cells,
    int HeaderValues,
    int RegistryValues,
    int ChildEntries,
    int Links,
    int MethodologyConstants,
    int MethodologySubstances)
{
    /// <summary>Посилань немає.</summary>
    public static RegistryEntryReferences None { get; } = new(0, 0, 0, 0, 0, 0, 0);

    /// <summary>These references and the others, kind by kind.</summary>
    /// <param name="other">The others.</param>
    public RegistryEntryReferences Plus(RegistryEntryReferences other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return new(
            Cells + other.Cells, HeaderValues + other.HeaderValues, RegistryValues + other.RegistryValues, ChildEntries + other.ChildEntries,
            Links + other.Links, MethodologyConstants + other.MethodologyConstants, MethodologySubstances + other.MethodologySubstances);
    }

    /// <summary>Усього посилань.</summary>
    public int Total =>
        Cells + HeaderValues + RegistryValues + ChildEntries + Links + MethodologyConstants + MethodologySubstances;

    /// <summary>
    /// Ненульові види за стабільними ключами — те, що клієнт показує переліком
    /// (<c>registries.referenceKind.{ключ}</c>).
    /// </summary>
    public IReadOnlyDictionary<string, int> ByKind()
    {
        var kinds = new Dictionary<string, int>(StringComparer.Ordinal);

        void Add(string kind, int count)
        {
            if (count > 0)
            {
                kinds[kind] = count;
            }
        }

        Add("cells", Cells);
        Add("headerValues", HeaderValues);
        Add("registryValues", RegistryValues);
        Add("childEntries", ChildEntries);
        Add("links", Links);
        Add("methodologyConstants", MethodologyConstants);
        Add("methodologySubstances", MethodologySubstances);

        return kinds;
    }
}

/// <summary>
/// Види слідів id запису для <see cref="IRegistryStore.FindHardReferencesAsync"/> (ключі <c>referenceKinds</c> у
/// <c>409 entryUsed</c>; клієнт підписує їх <c>registries.referenceKind.{вид}</c>).
/// </summary>
/// <remarks>
/// ⛔ Кожен зовнішній ключ на <c>dic.RegistryEntry</c> — або вид тут, або рядок, яким запис володіє сам і який purge видаляє
/// разом із ним (<see cref="OwnedForeignKeys"/>). Сторож <c>RegistryEntryForeignKeyCoverageTests</c> (Architecture) звіряє з
/// моделлю EF: новий FK без рішення тут — червоний.
/// </remarks>
public static class RegistryEntryHardReferences
{
    /// <summary><c>doc.CellValue.ValueRegistryEntryId</c> (FK_CellValue_Entry).</summary>
    public const string Cells = "cells";

    /// <summary><c>doc.DocumentHeaderValue.ValueRegistryEntryId</c> (FK_DocumentHeaderValue_Entry).</summary>
    public const string HeaderValues = "headerValues";

    /// <summary><c>dic.RegistryValue.ValueRefEntryId</c> іншого власника, також видаленого логічно (FK_RegValue_Ref).</summary>
    public const string RegistryValues = "registryValues";

    /// <summary><c>dic.RegistryEntry.ParentEntryId</c> — діти в будь-якому стані (FK_RegEntry_Parent).</summary>
    public const string ChildEntries = "childEntries";

    /// <summary><c>dic.RegistryEntryLink</c> зліва чи справа (FK_RegLink_Left, FK_RegLink_Right).</summary>
    public const string Links = "links";

    /// <summary><c>calc.MethodologyConstant.SubstanceEntryId</c> (FK_MC_Substance).</summary>
    public const string MethodologyConstants = "methodologyConstants";

    /// <summary>
    /// <c>calc.MethodologySubstance.SubstanceEntryId</c> (FK_MS_Substance). ⚠ Покриває й <c>calc.CalculationResult</c> /
    /// <c>calc.CalculationStep</c> / їхні <c>arc.*</c>: <c>SubstanceEntryId</c> результату береться лише з речовин версії
    /// методології (<c>GenericCalculationModule</c>), а речовина опублікованої версії тримає FK.
    /// </summary>
    public const string MethodologySubstances = "methodologySubstances";

    /// <summary><c>itg.SourceEventValueMap.RegistryEntryId</c> (FK_SEVM_Entry).</summary>
    public const string SourceEventValueMaps = "sourceEventValueMaps";

    /// <summary>
    /// E05: a component of a gas composition (FK_GasCompositionValue_Component), also one that only the history has: an approved month reads it. Without a
    /// foreign key: the entry a flow or a version of a composition has its number from.
    /// </summary>
    public const string GasComposition = "gasComposition";

    /// <summary>Без FK: id у <c>calc.SubmissionSnapshot.PayloadJson</c> (<c>"value":"id","type":"ref"</c>), D-67.</summary>
    public const string Snapshots = "snapshots";

    /// <summary>Без FK: <c>arc.CellValue.ValueRegistryEntryId</c>, <c>arc.CellPermitPart.RegistryEntryId</c> (архів року, холодна файлова група).</summary>
    public const string ArchivedCells = "archivedCells";

    /// <summary>Без FK: id як текст у <c>MatchJson</c> правил методології, прив'язок розрахунку й зв'язків таблиць.</summary>
    public const string MatchRules = "matchRules";

    /// <summary>No foreign key: the id in a rule an approved month was approved with (<c>cfg.ApprovedBindingSetItem.MatchJson</c>).</summary>
    public const string ApprovedMatchRules = "approvedMatchRules";

    /// <summary>No foreign key: the id in a rule an archived month keeps (<c>arc.CalcSnapshotBinding.MatchJson</c>).</summary>
    public const string ArchivedMatchRules = "archivedMatchRules";

    /// <summary>Запасний вид: FK 547 на самому видаленні (посилання з'явилося після перевірки).</summary>
    public const string Other = "other";

    /// <summary>
    /// FK на <c>dic.RegistryEntry</c>, рядки яких належать самому запису й видаляються разом із ним (не блокують purge).
    /// </summary>
    public static IReadOnlySet<string> OwnedForeignKeys { get; } = new HashSet<string>(StringComparer.Ordinal)
    {
        "FK_RegValue_Entry",
        "FK_RegEntryKey_Entry",
        "FK_RegExtKey_Entry",
    };

    /// <summary>FK на <c>dic.RegistryEntry</c> → вид, яким його рахує <see cref="IRegistryStore.FindHardReferencesAsync"/>.</summary>
    public static IReadOnlyDictionary<string, string> CheckedForeignKeys { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["FK_CellValue_Entry"] = Cells,

        // Feature (j): a permit in a row/header history or a month part is a document's use of the entry — counted as cells.
        ["FK_PermitSegment_Entry"] = Cells,
        ["FK_CellPermitPart_Entry"] = Cells,
        ["FK_DocumentHeaderValue_Entry"] = HeaderValues,
        ["FK_RegValue_Ref"] = RegistryValues,
        ["FK_RegEntry_Parent"] = ChildEntries,
        ["FK_RegLink_Left"] = Links,
        ["FK_RegLink_Right"] = Links,
        ["FK_MC_Substance"] = MethodologyConstants,
        ["FK_MS_Substance"] = MethodologySubstances,
        ["FK_SEVM_Entry"] = SourceEventValueMaps,
        ["FK_GasCompositionValue_Component"] = GasComposition,
    };
}
