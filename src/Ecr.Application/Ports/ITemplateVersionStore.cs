// src/Ecr.Application/Ports/ITemplateVersionStore.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Операції над версією шаблону, які неможливо виразити через
/// <see cref="IRepository{T,TId}"/>, бо вони мусять бути атомарними в базі.
/// </summary>
/// <remarks>
/// ⚠ Порт уведений за тією самою причиною, що й порти <c>Q-018</c>: обробник
/// не має права знати про SQL, але <c>R-B7</c> вимагає саме атомарної
/// операції.
///
/// <b>Чому не read-modify-write у застосунку.</b> Інстансів застосунку
/// щонайменше два (<c>D-32</c>). Якби ревізію читали, додавали одиницю і
/// записували, два одночасні патчі дали б однакове нове значення, і другий
/// мовчки затер би перший — при цьому ключ кешу <c>v{id}:r{rev}</c> у клієнтів
/// збігся б із застарілою структурою. Тому інкремент робиться одним
/// <c>UPDATE … SET PresentationRevision = PresentationRevision + 1 OUTPUT
/// inserted.PresentationRevision</c>, і застосунок дізнається результат, а не
/// призначає його.
/// </remarks>
public interface ITemplateVersionStore
{
    /// <summary>
    /// Інкрементує <c>PresentationRevision</c> одним statement і повертає
    /// <b>нове</b> значення з <c>OUTPUT</c>.
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Нова ревізія.</returns>
    public Task<int> IncrementPresentationRevisionAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Бере блок оновлення на рядок версії до кінця поточної транзакції й
    /// повертає її <b>закомічений</b> стан, прочитаний під цим блоком (C5).
    /// </summary>
    /// <remarks>
    /// ⛔ Публікація й кожна структурна правка чернетки беруть цей блок
    /// ПЕРШОЮ дією своєї транзакції: правка, що почалася до публікації,
    /// комітиться до її перевірок і потрапляє в них; правка, що прийшла
    /// після, дочікується коміту публікації й бачить <c>Published</c>. Без
    /// блоку колонка чи формула, закомічена між перевірками публікації та її
    /// комітом, лягала в опубліковану версію неперевіреною, а
    /// <c>cfg.FormulaDependency</c> про нову формулу не знав.
    ///
    /// ⚠ Порядок блокувань — рядок версії завжди першим; жоден шлях не бере
    /// його після блоків на дочірніх рядках структури.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Стан версії під блоком.</returns>
    /// <exception cref="Errors.NotFoundException"><c>ECR-TMPL-0404</c> — версії немає.</exception>
    /// <exception cref="InvalidOperationException">Виклик поза транзакцією.</exception>
    public Task<Domain.Enums.TemplateVersionStatus> LockVersionForUpdateAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Чи існують документи, прив'язані до цієї версії.
    /// </summary>
    /// <remarks>
    /// Від відповіді залежить класифікація структурної зміни (ФВ-7.4):
    /// та сама зміна коду колонки без документів <c>Safe</c>, з документами —
    /// <c>Breaking</c> і відмова операції.
    /// </remarks>
    public Task<bool> HasDocumentsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ B75: чи має версія власний діючий маршрут погодження з кроками (<c>wf.ApprovalRoute.TemplateVersionId</c>).
    /// Типова реалізація (двійники в тестах) — ні.
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> HasApprovalRouteStepsAsync(int templateVersionId, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// Скільки документів прив'язано до цієї версії (X-12, четвертий раунд UX).
    /// </summary>
    /// <remarks>
    /// ⚠ Окремо від <see cref="HasDocumentsAsync"/>: там питання про ФАКТ
    /// (класифікація зміни), тут — про МАСШТАБ, який порівняння версій показує
    /// людині перед рішенням про міграцію. Доти діалог порівняння показував
    /// «1» для будь-якої кількості документів — прапорець, виданий за число.
    /// </remarks>
    public Task<int> CountDocumentsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Версія разом із <b>усією</b> структурою: аркуші → таблиці → колонки,
    /// рядки, формули, правила валідації.
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Відстежувана сутність із заповненими навігаціями.</returns>
    /// <exception cref="Errors.NotFoundException">
    /// <c>ECR-TMPL-0404</c> — версії немає.
    /// </exception>
    /// <remarks>
    /// ⛔ Метод існує тому, що <c>IRepository.GetAsync</c> — це <c>FindAsync</c>
    /// БЕЗ жодного <c>Include</c>, а ліниве завантаження вимкнене. Публікація
    /// брала версію звідти й отримувала <b>порожню</b> колекцію <c>Sheets</c>:
    /// дванадцять перевірок §12 не бачили жодної формули, перевірки правил —
    /// жодного правила, граф залежностей виходив порожнім. Версія з
    /// незакритою дужкою І посиланням на неіснуючу колонку публікувалася
    /// кодом <c>204</c>.
    ///
    /// ⚠ Наслідок ширший за публікацію: на тому самому порожньому знімку
    /// <c>GET /expressions/metadata</c> віддавав <c>"headers":[]</c>, а
    /// <c>POST /expressions/validate</c> — <c>ECR-TMPL-4222</c> «таблиці, у
    /// якій живе формула, немає у знімку». Редактор виразів на реальній версії
    /// не працював узагалі.
    ///
    /// ⛔ Сутність ВІДСТЕЖУВАНА, на відміну від <see cref="CloneAsync"/>:
    /// публікація міняє стан версії й порядок обчислення формул, і копія без
    /// відстеження прийняла б зміни та не записала жодної.
    ///
    /// ⚠ Узагальнити <c>IRepository</c> замість цього не можна: він
    /// параметризований типом, і «вантажити з навігаціями» довелося б
    /// оголошувати для кожної сутності окремо — тобто зробити з нього другу,
    /// гіршу копію LINQ, чого його коментар прямо уникає.
    /// </remarks>
    public Task<Domain.Entities.Configuration.TemplateVersion> GetWithStructureAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>Створює порожню чернетку версії.</summary>
    public Task<int> CreateDraftAsync(
        int templateId, string versionNumber, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Глибокий клон структури версії зі **збереженням** <c>Code</c> і
    /// <c>RowKey</c> (ФВ-2.8).
    /// </summary>
    /// <remarks>
    /// Клонування живе у сховищі, а не в обробнику: воно неминуче знає про
    /// порядок вставки і призначення ключів базою. Обробник знає лише, що
    /// ідентичності зберігаються — інакше формули клону посилалися б у
    /// порожнечу.
    /// </remarks>
    public Task<int> CloneAsync(
        int sourceVersionId, string newVersion, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// ✎ D-603: звірка прив'язок комірок до PI чернетки з версією, з якої її клоновано (<c>ClonedFromVersionId</c>),
    /// перед публікацією: прив'язки, заведені на джерелі ПІСЛЯ клону, копіюються (за правилами клону), а зняті там після
    /// клону — знімаються в копії чернетки. Set-based, у транзакції публікації; чернетка без джерела — нічого.
    /// </summary>
    /// <param name="draftVersionId">Чернетка, що публікується.</param>
    /// <param name="userId">Хто публікує (автор доданих копій).</param>
    /// <param name="utcNow">Коли (UTC).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скопійовано й знято разом.</returns>
    public Task<int> ReconcileCellBindingsAsync(int draftVersionId, int userId, DateTime utcNow, CancellationToken ct);

    /// <summary>Версії шаблону зі станом і ревізією.</summary>
    public Task<Common.PagedResult<TemplateVersionSummary>> ListVersionsAsync(
        int templateId, Common.CursorRequest page, CancellationToken ct);

    /// <summary>
    /// Перші <paramref name="perTemplateLimit"/> версій КОЖНОГО з
    /// <paramref name="templateIds"/> — одним зверненням до бази (`BR-07`).
    /// </summary>
    /// <param name="templateIds">Шаблони; повтори й невідомі ідентифікатори допустимі.</param>
    /// <param name="perTemplateLimit">Скільки версій на один шаблон (від 1).</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>
    /// Версії за шаблоном, у порядку <see cref="ListVersionsAsync"/> (за
    /// <c>Id</c>). Шаблону без версій або невідомого в словнику просто немає.
    /// </returns>
    /// <remarks>
    /// ⛔ Окремий метод, а не <see cref="ListVersionsAsync"/> у циклі: цикл
    /// давав N SQL-запитів на один пакетний HTTP-виклик. Тут запит один, і
    /// його число не залежить від N. Порядок відповіді відновлює викликач:
    /// сховище не знає, чому запит упорядкований саме так.
    /// </remarks>
    public Task<IReadOnlyDictionary<int, IReadOnlyList<TemplateVersionSummary>>> ListVersionsForTemplatesAsync(
        IReadOnlyCollection<int> templateIds, int perTemplateLimit, CancellationToken ct);

    /// <summary>Створює шаблон і повертає його ідентифікатор.</summary>
    public Task<int> CreateTemplateAsync(
        string code,
        IReadOnlyDictionary<string, string> name,
        int userId,
        DateTime utcNow,
        CancellationToken ct);

    /// <summary>Сторінка шаблонів.</summary>
    /// <param name="page">Курсорна пагінація.</param>
    /// <param name="query">Пошук за кодом або назвою (підрядок, без урахування регістру); порожньо — без фільтра.</param>
    /// <param name="visibleProjectIds">
    /// Проєкти, документи яких бачить читач: за ними рахується <c>DocumentCount</c> (документ
    /// проєкту без гранта в лічильник не входить).
    /// </param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Common.PagedResult<TemplateSummary>> ListTemplatesAsync(
        Common.CursorRequest page, string? query, IReadOnlyCollection<int> visibleProjectIds, CancellationToken ct);

    /// <summary>
    /// Картка шаблону разом із лічильниками залежних; <c>null</c> — шаблону немає.
    /// </summary>
    /// <remarks>
    /// ⛔ Лічильники віддаються ТІЄЮ САМОЮ відповіддю, що й картка, і саме
    /// заради архівування: «не пропонувати для нових документів» без числа
    /// «на цьому шаблоні вже 412 документів» — це кнопка, яку натискають
    /// наосліп.
    ///
    /// ⚠ Залежність рахується через ПРОЄКТ: версію шаблону тримає
    /// <c>doc.Project.TemplateVersionId</c> — тим самим шляхом, що вже ходить
    /// <see cref="HasDocumentsAsync"/>.
    /// </remarks>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<TemplateCard?> FindCardAsync(int templateId, CancellationToken ct);

    /// <summary>
    /// ✎ B151: документи шаблону в проєктах, де їх більше одного (дублікати для правила «один документ на проєкт»).
    /// </summary>
    /// <remarks>
    /// Лише в транзакції ПІСЛЯ збереження прапорця (X-замок рядка <c>cfg.Template</c>): створення, що читає прапорець
    /// під спільним замком, тоді або вже закомітилось і видне тут, або чекає й побачить увімкнений прапорець.
    /// </remarks>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<TemplateDuplicateDocument>> FindDuplicateDocumentsAsync(int templateId, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (AC-7): документи шаблону в проєктах, де їх БІЛЬШЕ за <paramref name="limit"/> (ліміт 1 — те саме,
    /// що <see cref="FindDuplicateDocumentsAsync"/>). Лише в транзакції, після запису ліміту.
    /// </summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="limit">Ліміт (≥ 1).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<TemplateDuplicateDocument>> FindDocumentsOverLimitAsync(
        int templateId, int limit, CancellationToken ct);

    /// <summary>
    /// ✎ P-1129-ACCESS (3c, B4): проєкти, до яких приєднано шаблон і які охоплюють більше одного року, — ліміт документів
    /// «на рік» для них не визначений. Діє й для зміни ліміту числом.
    /// </summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<int>> FindMultiYearProjectsAsync(int templateId, CancellationToken ct);

    /// <summary>
    /// ✎ project-window (етап 2, рішення координатора A): перемикач «вікно року» картки шаблону веде правило вже приєднаного
    /// шаблону в МІСЯЧНИХ неархівованих проєктах — увімкнено: «як у проєкті» (0) → «усе вікно — річні дані» (2), вимкнено:
    /// навпаки. Правила 1 і 3 (задані окремо) не чіпаються. Та сама транзакція, що й прапорець.
    /// </summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="enabled">Нове значення прапорця.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки рядків <c>doc.ProjectTemplate</c> змінено.</returns>
    /// <remarks>За замовчуванням — нічого (сховища-підміни в тестах).</remarks>
    public Task<int> SyncYearEditWindowRuleAsync(int templateId, bool enabled, CancellationToken ct) => Task.FromResult(0);

    /// <summary>
    /// ВІДСТЕЖУВАНИЙ шаблон для правки; <c>null</c> — такого немає.
    /// </summary>
    /// <remarks>
    /// ⛔ Саме відстежуваний, на відміну від <see cref="FindCardAsync"/>: копія
    /// без відстеження прийняла б <c>Rename</c>/<c>Archive</c> і не записала б
    /// нічого — правка «пройшла б» і зникла (той самий вибір, що в
    /// <see cref="FindTableRelationAsync"/>).
    /// </remarks>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Domain.Entities.Configuration.Template?> FindTemplateAsync(
        int templateId, CancellationToken ct);

    /// <summary>
    /// Шаблон, якому належить версія; <c>null</c> — версії немає.
    /// </summary>
    /// <remarks>
    /// ⚠ Потрібен там, де з мережі приходить <c>templateVersionId</c>
    /// (створення документа), а правило про архів сформульоване на ШАБЛОНІ.
    /// Знімок метаданих відповісти не може: <c>TemplateVersionSnapshot</c> не
    /// несе <c>TemplateId</c>.
    /// </remarks>
    /// <param name="templateVersionId">Версія шаблону.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<Domain.Entities.Configuration.Template?> FindTemplateOfVersionAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// F250: the first of the versions that has a column for a single month in a table in use; <c>null</c> - none has.
    /// </summary>
    /// <remarks>One command, whatever the number of versions.</remarks>
    /// <param name="versionIds">The versions asked about.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<TemplateVersionName?> FindWithMonthColumnsAsync(IReadOnlyCollection<int> versionIds, CancellationToken ct);

    /// <summary>
    /// The projects in use on the version whose periods are neither months nor a year (<see cref="Ecr.Domain.Services.MonthColumnFit"/>), by id; the first
    /// hundred.
    /// </summary>
    /// <param name="templateVersionId">The version.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<IReadOnlyList<ProjectName>> ListProjectsWithoutMonthsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Замінює розкриті залежності формул версії.
    /// </summary>
    /// <remarks>
    /// ⛔ Таблиця <c>cfg.FormulaDependency</c> не наповнювалася НІЧИМ, і
    /// наслідок був найтихішим з можливих: граф залежностей порожній, тож
    /// каскадний перерахунок не бачив похідних комірок — числа лишалися
    /// старими без жодної помилки на екрані (<c>A7-63</c>).
    ///
    /// ⚠ Заміна, а не додавання: публікація фіксує граф версії цілком, і
    /// «доліплювати» до попереднього набору означало б тримати в таблиці
    /// залежності формул, яких у версії вже немає.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="dependencies">Розкриті залежності всіх її формул.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Скільки залежностей збережено.</returns>
    public Task<int> ReplaceFormulaDependenciesAsync(
        int templateVersionId,
        IReadOnlyList<Domain.Entities.Configuration.FormulaDependency> dependencies,
        CancellationToken ct);

    /// <summary>
    /// Розкриті залежності формул версії — основа інкрементного перерахунку.
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    public Task<IReadOnlyList<Domain.Entities.Configuration.FormulaDependency>>
        ListFormulaDependenciesAsync(int templateVersionId, CancellationToken ct);

    /// <summary>The live formulas of the version that read one of the registries (<c>cfg.RegistryUse</c>, written by the publish).</summary>
    /// <param name="templateVersionId">Version.</param>
    /// <param name="registryCodes">Codes of the registries.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Ids of the formulas, each with the last change of these registries it reads, UTC.</returns>
    public Task<IReadOnlyDictionary<int, DateTime>> ListFormulasReadingRegistriesAsync(
        int templateVersionId, IReadOnlyCollection<string> registryCodes, CancellationToken ct)
        => Task.FromResult<IReadOnlyDictionary<int, DateTime>>(new Dictionary<int, DateTime>());

    /// <summary>
    /// Правила доступу до періоду цієї версії (<c>ФВ-2.15</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ Межі сторінки тут немає навмисно: правил доступу в одній версії
    /// одиниці — це частина СТРУКТУРИ шаблону, а не дані. Пагінація
    /// структури зробила б матрицю <c>ФВ-2.18</c> неповною, а неповна
    /// матриця гірша за відсутню: вона показує зелене там, де замок.
    /// </remarks>
    public Task<IReadOnlyList<Domain.Entities.Configuration.PeriodAccessRuleDef>>
        ListPeriodAccessRulesAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Зв'язки між таблицями цієї версії (<c>ФВ-2.12</c>).
    /// </summary>
    /// <remarks>
    /// ⚠ <c>cfg.TableRelationDef</c> не має власного <c>TemplateVersionId</c>:
    /// версія дістається через <c>TableDef → SheetDef</c>. Тому питати цю
    /// таблицю без з'єднання не можна — вибірка «за кодом» повернула б зв'язок
    /// чужої версії, а код унікальний у межах усієї бази.
    ///
    /// ⚠ Межі сторінки немає з тієї самої причини, що й у правил доступу:
    /// зв'язків у версії одиниці, і це СТРУКТУРА, а не дані.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Зв'язки в порядку коду.</returns>
    public Task<IReadOnlyList<Domain.Entities.Configuration.TableRelationDef>>
        ListTableRelationsAsync(int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Знаходить зв'язок версії за кодом; <c>null</c> — такого немає.
    /// </summary>
    /// <remarks>
    /// ⛔ Повертає ВІДСТЕЖУВАНУ сутність: її змінює <c>PUT</c>. Копія без
    /// відстеження прийняла б <c>Update</c> і не записала б нічого — правка
    /// «пройшла б» і зникла.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="code">Код зв'язку.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Зв'язок або <c>null</c>.</returns>
    public Task<Domain.Entities.Configuration.TableRelationDef?>
        FindTableRelationAsync(int templateVersionId, string code, CancellationToken ct);

    /// <summary>
    /// Коди таблиць версії: ідентифікатор → код.
    /// </summary>
    /// <remarks>
    /// ⛔ Це і є перевірка належності. Ідентифікатори таблиць приходять із
    /// мережі, і без неї зв'язок можна було б завести між таблицями РІЗНИХ
    /// версій: обмеження зовнішнього ключа таке прийняло б, а версія перестала
    /// б бути замкненою одиницею — клон переніс би половину зв'язку.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Ідентифікатор таблиці → її код.</returns>
    public Task<IReadOnlyDictionary<int, string>> ListTableCodesAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// Застосовує презентаційні зміни до структури версії.
    /// </summary>
    /// <remarks>
    /// ⛔ Без цього методу <c>PATCH …/presentation</c> був **переконливою
    /// заглушкою**: він розбирав патч, класифікував кожну зміну, відхиляв
    /// структурні, піднімав <c>PresentationRevision</c> і писав аудит — і не
    /// змінював жодного поля. Тобто підпис колонки лишався старим, ключ кешу
    /// ставав новим, і всі клієнти перечитували структуру, щоб побачити те
    /// саме. П'ять тестів були зелені: вони перевіряли ревізію і аудит.
    ///
    /// ⚠ Дозволені поля — <b>білий список</b> у реалізації, а не назва поля
    /// з запиту в тексті SQL. Клас зміни перевіряє обробник, але сховище не
    /// має покладатися на чужу перевірку: назва поля приходить із мережі.
    ///
    /// ⚠ Кожен UPDATE обмежений ВЕРСІЄЮ. Ідентифікатор колонки теж приходить
    /// із мережі, і без цієї умови патч однієї версії міняв би підписи в
    /// будь-якій іншій.
    /// </remarks>
    /// <param name="templateVersionId">Версія, якій належать сутності.</param>
    /// <param name="changes">Зміни; усі мають бути презентаційними.</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки рядків справді змінилося.</returns>
    public Task<int> ApplyPresentationAsync(
        int templateVersionId, IReadOnlyList<PresentationChange> changes, CancellationToken ct);

    /// <summary>
    /// Замінює ВСЕ дерево груп заголовків таблиці (презентаційна операція; опублікована версія теж). Групи
    /// зіставляються за кодом (Id стабільний), відсутні у вході — прибираються, колонки прибраних груп втрачають групу.
    /// Викликається в транзакції обробника.
    /// </summary>
    /// <exception cref="Errors.NotFoundException">Таблиці немає в цій версії — <c>ECR-TMPL-0404</c>.</exception>
    /// <exception cref="Errors.BusinessRuleException">Дерево порушує правила — <c>ECR-TMPL-4229</c>.</exception>
    public Task<IReadOnlyList<HeaderGroupRow>> ReplaceHeaderGroupsAsync(
        int templateVersionId, int tableDefId, IReadOnlyList<HeaderGroupInput> groups, CancellationToken ct);

    /// <summary>
    /// ✎ R-3 (рішення PO 11.11, D-478): типи живих колонок ОПУБЛІКОВАНИХ і ЗАСТАРІЛИХ версій шаблону — ті самі версії
    /// й сутності, які обʼєднує стабільна вʼюха <c>rpt.usp_GenerateStableViews</c> (живі аркуш, таблиця, колонка).
    /// </summary>
    /// <param name="templateId">Шаблон.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Рядок на кожну живу колонку кожної такої версії.</returns>
    public Task<IReadOnlyList<PublishedColumnType>> ListPublishedColumnTypesAsync(int templateId, CancellationToken ct);

    /// <summary>The current published version of the template (the latest one); <c>null</c> - none.</summary>
    /// <param name="templateId">Template.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<int?> FindPublishedVersionIdAsync(int templateId, CancellationToken ct);

    /// <summary>
    /// ✎ LAND-YEAR L0a: псевдоніми місячних входів методологій (<c>cfg.MonthInputAlias</c>) таблиць версії — вхід
    /// перевірки публікації <c>PublishChecks.CheckMonthInputAliases</c>. Таблиця версії — через <c>TableDef → SheetDef</c>
    /// (власного <c>TemplateVersionId</c> псевдонім не має).
    /// </summary>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Псевдоніми в порядку Id.</returns>
    public Task<IReadOnlyList<Domain.Entities.Configuration.MonthInputAlias>> ListMonthInputAliasesAsync(
        int templateVersionId, CancellationToken ct);

    /// <summary>
    /// ✎ LAND-YEAR L0b: замінює ВЕСЬ набір псевдонімів місячних входів версії (<c>PUT …/month-input-aliases</c>):
    /// наявні видаляються одразу (у поточній транзакції), нові додаються до контексту — зберігає <c>SaveChanges</c>
    /// викликача.
    /// </summary>
    /// <param name="templateVersionId">Версія-чернетка.</param>
    /// <param name="aliases">Новий набір (уже перевірений).</param>
    /// <param name="ct">Токен скасування.</param>
    public Task ReplaceMonthInputAliasesAsync(
        int templateVersionId, IReadOnlyList<Domain.Entities.Configuration.MonthInputAlias> aliases, CancellationToken ct);
}

/// <summary>✎ R-3: тип колонки опублікованої/застарілої версії шаблону (вхід перевірки родини типу при публікації).</summary>
/// <param name="SheetCode">Код аркуша.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="DataType">Тип даних колонки в цій версії.</param>
/// <param name="Version">Номер версії шаблону.</param>
public sealed record PublishedColumnType(
    string SheetCode, string TableCode, string ColumnCode, Domain.Enums.CellDataType DataType, string Version);

/// <summary>Група у вході заміни дерева: батько — кодом, порядок — серед сусідів.</summary>
public sealed record HeaderGroupInput(
    string Code, string? ParentCode, int Ordinal, Ecr.Domain.ValueObjects.LocalizedText HeaderL10n);

/// <summary>Збережена група заголовків.</summary>
public sealed record HeaderGroupRow(
    int Id, int? ParentGroupId, string Code, int Ordinal, Ecr.Domain.ValueObjects.LocalizedText HeaderL10n);

/// <summary>Одна презентаційна зміна.</summary>
/// <param name="EntityType">Тип сутності: <c>ColumnDef</c>, <c>RowDef</c>, <c>SheetDef</c>, <c>TableDef</c>.</param>
/// <param name="EntityId">Ідентифікатор сутності.</param>
/// <param name="Field">Поле; має належати презентаційному шару.</param>
/// <param name="Value">Нове значення в текстовому вигляді; <c>null</c> — стерти.</param>
public sealed record PresentationChange(string EntityType, int EntityId, string Field, string? Value);

/// <summary>A project as a person knows it.</summary>
/// <param name="ProjectId">The project.</param>
/// <param name="Code">Its code.</param>
public sealed record ProjectName(int ProjectId, string Code);

/// <summary>A version of a template as a person knows it.</summary>
/// <param name="VersionId">The version.</param>
/// <param name="TemplateCode">Code of the template.</param>
/// <param name="Version">Number of the version.</param>
public sealed record TemplateVersionName(int VersionId, string TemplateCode, string Version);

/// <summary>Версія шаблону в переліку.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Version">Номер версії.</param>
/// <param name="Status">Стан: чернетка, опублікована, застаріла.</param>
/// <param name="PresentationRevision">Ревізія презентаційного шару; частина ключа кешу.</param>
/// <param name="ClonedFromVersionId">Версія-джерело, якщо це клон.</param>
/// <param name="PublishedAt">Момент публікації.</param>
public sealed record TemplateVersionSummary(
    int Id,
    string Version,
    Domain.Enums.TemplateVersionStatus Status,
    int PresentationRevision,
    int? ClonedFromVersionId,
    DateTime? PublishedAt)
{
    /// <summary>D-474: розкладка версії (копія на місяць або рік із місяцями в колонках).</summary>
    public Domain.Enums.TemplateLayout Layout { get; init; }

    /// <summary>✎ B75: режим погодження версії (з поданням і затвердженням або без них).</summary>
    public Domain.Enums.WorkflowMode WorkflowMode { get; init; }
}

/// <summary>Шаблон у переліку.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код.</param>
/// <param name="VersionCount">Скільки версій має шаблон.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="IsArchived"><c>true</c> — шаблон архівований (<c>!IsActive</c>).</param>
/// <param name="DocumentCount">
/// Документів у проєктах шаблону, які бачить саме цей читач; проєкти без гранта не рахуються.
/// </param>
/// <param name="UpdatedAt">
/// Остання відома зміна, UTC: найпізніша з створення шаблону, створення/публікації/виведення з
/// обігу будь-якої його версії. Також правки чернетки (<c>TemplateVersion.UpdatedAt</c>); правки стилів і умовного форматування не покриті.
/// </param>
/// <param name="DraftAuthorDisplayName">
/// Відображуване ім'я (не логін) автора найновішої чернетки; <c>null</c> — чернетки немає.
/// </param>
/// <param name="DraftCreatedAt">Коли чернетку створено, UTC; <c>null</c> — чернетки немає.</param>
/// <param name="ArchivedAt">
/// Коли шаблон архівовано, UTC; <c>null</c> — не архівований або архівований до появи колонки.
/// </param>
/// <param name="DraftEditedAt">
/// Остання правка найновішої чернетки, UTC (якщо її не правили — момент створення); <c>null</c> —
/// чернетки немає.
/// </param>
public sealed record TemplateSummary(
    int Id,
    string Code,
    int VersionCount,
    Domain.ValueObjects.LocalizedText? NameL10n = null,
    bool IsArchived = false,
    int DocumentCount = 0,
    DateTime? UpdatedAt = null,
    string? DraftAuthorDisplayName = null,
    DateTime? DraftCreatedAt = null,
    DateTime? ArchivedAt = null,
    DateTime? DraftEditedAt = null);

/// <summary>✎ B151: документ шаблону в проєкті, де документів цього шаблону більше одного.</summary>
/// <param name="ProjectId">Проєкт.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="ProjectCode">Code of the project, for the sentence of the refusal.</param>
/// <param name="DocumentName">Key of the document, as the lists of documents show it.</param>
public sealed record TemplateDuplicateDocument(int ProjectId, long DocumentId, string ProjectCode = "", string DocumentName = "");

/// <summary>Картка шаблону.</summary>
/// <param name="Id">Ідентифікатор.</param>
/// <param name="Code">Код — бізнес-ключ; <b>незмінний</b>.</param>
/// <param name="NameL10n">Назва мовами каталогу.</param>
/// <param name="IsActive">
/// <c>false</c> — шаблон архівований: для нових документів не пропонується,
/// наявні працюють далі.
/// </param>
/// <param name="CreatedAt">Момент створення, UTC.</param>
/// <param name="Dependents">Скільки всього посилається на шаблон.</param>
/// <param name="SingleDocumentPerProject">
/// ✎ B151: <c>true</c> — у проєкті щонайбільше один документ цього шаблону.
/// </param>
/// <param name="YearEditWindow">
/// ✎ b14 (D-579): <c>true</c> — річні дані документів шаблону в місячному проєкті правляться у вікні «рік проєкту +
/// зміщення», а не за станом місяця-якоря.
/// </param>
/// <param name="MaxDocumentsPerProject">
/// ✎ P-1129-ACCESS (AC-7): ліміт документів шаблону на проєкт (на рік); <c>null</c> — без ліміту.
/// </param>
public sealed record TemplateCard(
    int Id,
    string Code,
    Domain.ValueObjects.LocalizedText NameL10n,
    bool IsActive,
    DateTime CreatedAt,
    TemplateDependents Dependents,
    bool SingleDocumentPerProject = false,
    bool YearEditWindow = false,
    int? MaxDocumentsPerProject = null);

/// <summary>Скільки всього посилається на шаблон — ціна архівування.</summary>
/// <param name="Versions">Версій шаблону всього.</param>
/// <param name="PublishedVersions">Із них опублікованих.</param>
/// <param name="Projects">Проєктів, прив'язаних до будь-якої з версій.</param>
/// <param name="Documents">Документів у цих проєктах.</param>
public sealed record TemplateDependents(
    int Versions, int PublishedVersions, int Projects, int Documents);
