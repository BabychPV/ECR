using System.Text.Json;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Documents;

/// <summary>Проєкт — звітний рік або інший діапазон.</summary>
public sealed class Project : Entity<int>
{
    private readonly List<Period> _periods = [];
    private readonly List<ProjectTemplate> _templates = [];

    private Project() { }

    /// <param name="code">Код проєкту.</param>
    /// <param name="name">Назва мовами каталогу.</param>
    /// <param name="periodStart">Перший день проєкту.</param>
    /// <param name="periodEnd">Останній день проєкту.</param>
    /// <param name="templateVersionId">Версія шаблону, за якою заповнюються документи.</param>
    /// <param name="periodKind">Періодичність.</param>
    /// <param name="periodPolicyId">Політика зсувів періодів.</param>
    /// <param name="timeZoneId">Пояс майданчика — ідентифікатор IANA.</param>
    /// <param name="windowOffsetDays">
    /// ✎ project-window (етап 2, M1): власне зміщення вікна проєкту — днів після <paramref name="periodEnd"/>, доки
    /// дані року ще правляться й перераховуються (<c>IProjectWindowResolver</c>). <c>null</c> — «як у системі»
    /// (<c>Projects.WindowOffsetDays</c>, типово 90), значення обчислюється наживо, без копії.
    /// </param>
    /// <param name="customPeriodCount">
    /// Кількість періодів для <see cref="Enums.PeriodKind.Custom"/> (T6/#36);
    /// для решти періодичностей ігнорується. Зберігається В
    /// <see cref="ExternalSettingsJson"/>, а не окремою колонкою: колонка вже
    /// існує, задокументована як «разові налаштування, зібрані ззовні при
    /// створенні» — рівно цей випадок, — і завести під одне ціле число нову
    /// колонку означало б міграцію схеми заради значення, для якого вже є
    /// призначене місце.
    /// </param>
    public Project(EcrCode code, LocalizedText name, DateOnly periodStart, DateOnly periodEnd,
                   int templateVersionId, PeriodKind periodKind, int periodPolicyId, string timeZoneId,
                   int? windowOffsetDays = null, int? customPeriodCount = null)
    {
        Code = code.Value;
        NameL10n = name;
        PeriodStart = periodStart;
        PeriodEnd = periodEnd;
        TemplateVersionId = templateVersionId;
        PeriodKind = periodKind;
        PeriodPolicyId = periodPolicyId;

        // ⛔ Пояс перевіряється В КОНСТРУКТОРІ, а не лише в обробнику. Він
        // вічний (ФВ-1.1a), тобто помилка тут лишається з проєктом назавжди, а
        // шляхів створення більше одного: обробник, клонування, фікстури,
        // сідінг. Перевірка в одному з них означала б, що решта заводить
        // проєкти, межі періодів яких не порахує ніхто.
        TimeZoneId = SiteTimeZone.Create(timeZoneId);
        Status = ProjectStatus.Draft;
        CurrentPeriodMode = CurrentPeriodMode.Auto;
        WindowOffsetDays = EnsureWindowOffset(windowOffsetDays);

        ExternalSettingsJson = customPeriodCount is { } count
            ? JsonSerializer.Serialize(new ExternalSettingsPayload(count))
            : null;
    }

    public string Code { get; private set; } = null!;
    public LocalizedText NameL10n { get; private set; } = null!;

    /// <summary>Джерело істини про межі проєкту.</summary>
    public DateOnly PeriodStart { get; private set; }
    public DateOnly PeriodEnd { get; private set; }

    /// <summary>Лише підпис для UI. **Не ідентичність.**</summary>
    public short? Year { get; private set; }

    public string? TagsJson { get; private set; }
    public int TemplateVersionId { get; private set; }
    public PeriodKind PeriodKind { get; private set; }
    public int PeriodPolicyId { get; private set; }

    /// <summary>
    /// ✎ project-window (M1): власне зміщення вікна проєкту, днів; <c>null</c> — «як у системі». Чинне число дає лише
    /// <c>IProjectWindowResolver</c> (архітектурний сторож забороняє рахувати вікно повз нього).
    /// </summary>
    public int? WindowOffsetDays { get; private set; }

    /// <summary>✎ project-window (M1): власник проєкту (<c>sec.User</c>); <c>null</c> — не призначено.</summary>
    public int? OwnerUserId { get; private set; }

    /// <summary>Найбільше власне зміщення вікна, днів (десять років; та сама межа, що в системного типового).</summary>
    public const int MaxWindowOffsetDays = 3660;

    /// <summary>
    /// Пояс майданчика — ідентифікатор IANA (<c>Asia/Atyrau</c>). У ньому
    /// рахуються межі періодів, offsets і <c>IsLateEdit</c> — не в UTC (D-68).
    /// </summary>
    /// <remarks>
    /// ⛔ Саме IANA, а не зсув: зсув міняється (перехід на літній час), і
    /// збережене число почало б брехати рівно тоді, коли межа періоду
    /// зсунеться на годину. Тип лишається <c>string</c>, бо це колонка бази;
    /// правило про допустимі значення живе в <see cref="SiteTimeZone"/>.
    /// </remarks>
    public string TimeZoneId { get; private set; } = null!;

    /// <summary>Режим визначення поточного періоду (D-77).</summary>
    public CurrentPeriodMode CurrentPeriodMode { get; private set; }

    /// <summary>Поточний звітний період — **наша конфігурація**, а не значення з AF.</summary>
    public int? CurrentPeriodId { get; private set; }

    public string? CurrentPeriodPinnedReason { get; private set; }
    public DateTime? CurrentPeriodChangedAt { get; private set; }
    public int? CurrentPeriodChangedByUserId { get; private set; }

    /// <summary>Разові налаштування, зібрані ззовні при створенні. **Не постійна залежність.**</summary>
    public string? ExternalSettingsJson { get; private set; }

    /// <summary>
    /// Кількість періодів для <see cref="Enums.PeriodKind.Custom"/> (T6/#36);
    /// <c>null</c> для решти періодичностей.
    /// </summary>
    /// <remarks>
    /// ⛔ Обчислюється з <see cref="ExternalSettingsJson"/>, а не власною
    /// колонкою. Get-only властивість без бекінг-поля EF Core не мапить (той
    /// самий прийом, що й <see cref="Period.Key"/>) — тому додавання цього
    /// поля не потребує міграції схеми: значення живе в колонці, яка вже є.
    /// </remarks>
    public int? CustomPeriodCount
        => ExternalSettingsJson is { } json
            ? JsonSerializer.Deserialize<ExternalSettingsPayload>(json)?.CustomPeriodCount
            : null;

    public ProjectStatus Status { get; private set; }

    /// <summary>Прапорець виконання архівації: читання має брати джерело за станом, не за датою.</summary>
    public bool IsArchiving { get; private set; }

    /// <summary>
    /// ✎ project-window (етап 4, M2; §7.1): правила потоків PI на проєкті — типово <see cref="StreamEnforcement.Legacy"/>
    /// (жодної зміни поведінки); <see cref="StreamEnforcement.Enforced"/> вмикає адміністратор після чистого звіту
    /// перед-перевірки (<c>tools/calc-streams/precheck-stream-enforcement.sql</c>).
    /// </summary>
    public StreamEnforcement StreamEnforcement { get; private set; }

    /// <summary>✎ project-window (етап 4): перемикає правила потоків PI на проєкті.</summary>
    /// <param name="level">Новий рівень.</param>
    /// <exception cref="ArgumentOutOfRangeException">Невідомий рівень.</exception>
    public void ChangeStreamEnforcement(StreamEnforcement level)
    {
        if (!Enum.IsDefined(level))
        {
            throw new ArgumentOutOfRangeException(nameof(level), level, "Невідомий рівень правил потоків.");
        }

        StreamEnforcement = level;
    }

    /// <summary>
    /// ✎ project-window (етап 5, M3; §8.1): проєкт попереднього року, з якого цей створено переходом року; <c>null</c> —
    /// створено вручну. У попередника — щонайбільше один наступник (унікальний фільтрований індекс).
    /// </summary>
    public int? PredecessorProjectId { get; private set; }

    /// <summary>
    /// ✎ project-window (етап 5, M3): автоматичне створення проєкту наступного року для цього проєкту; <c>null</c> — «як у
    /// системі» (<c>Projects.Rollover.Enabled</c>).
    /// </summary>
    public bool? RolloverEnabled { get; private set; }

    /// <summary>
    /// ✎ project-window (етап 5, M3): за скільки днів до кінця року створювати чернетку; <c>null</c> — «як у системі»
    /// (<c>Projects.Rollover.LeadDays</c>).
    /// </summary>
    public short? RolloverLeadDays { get; private set; }

    /// <summary>Найбільше власне випередження переходу року, днів.</summary>
    public const short MaxRolloverLeadDays = 366;

    /// <summary>✎ project-window (етап 5): позначає проєкт наступником <paramref name="predecessorProjectId"/>.</summary>
    /// <param name="predecessorProjectId">Проєкт попереднього року.</param>
    /// <exception cref="ArgumentOutOfRangeException">Id не додатний або це сам проєкт.</exception>
    public void SetPredecessor(int predecessorProjectId)
    {
        if (predecessorProjectId <= 0 || (Id != 0 && predecessorProjectId == Id))
        {
            throw new ArgumentOutOfRangeException(
                nameof(predecessorProjectId), predecessorProjectId, "Попередник — інший наявний проєкт.");
        }

        PredecessorProjectId = predecessorProjectId;
    }

    /// <summary>✎ project-window (етап 5): налаштування переходу року на проєкті; <c>null</c> — «як у системі».</summary>
    /// <param name="enabled">Увімкнено/вимкнено.</param>
    /// <param name="leadDays">Випередження, днів (1…<see cref="MaxRolloverLeadDays"/>).</param>
    /// <exception cref="ArgumentOutOfRangeException">Випередження поза межами.</exception>
    public void ChangeRollover(bool? enabled, short? leadDays)
    {
        if (leadDays is < 1 or > MaxRolloverLeadDays)
        {
            throw new ArgumentOutOfRangeException(
                nameof(leadDays), leadDays, $"Випередження переходу року — від 1 до {MaxRolloverLeadDays} днів.");
        }

        RolloverEnabled = enabled;
        RolloverLeadDays = leadDays;
    }

    /// <summary>
    /// ✎ no-hardcode-templates (квіз 14.12 п. 3): документи проєкту НЕ є джерелом даних для інших шаблонів (проєкт
    /// золотих тестів із синтетичним вводом) — замість коду проєкту в коді читачів джерел.
    /// </summary>
    public bool ExcludeFromSources { get; private set; }

    /// <summary>✎ no-hardcode-templates: позначає проєкт «не є джерелом даних».</summary>
    /// <param name="exclude">Нове значення.</param>
    public void SetExcludeFromSources(bool exclude) => ExcludeFromSources = exclude;

    /// <summary>✎ P-1129-ACCESS: режим доступу до документів проєкту; типово <see cref="DocumentAccessMode.Legacy"/>.</summary>
    public DocumentAccessMode DocumentAccessMode { get; private set; }

    /// <summary>
    /// ✎ P-1129-ACCESS: перемикає режим доступу до документів. Перевірки «чи можна зараз» (подані аркуші, заповнені
    /// передачі, передачі від не-власника — 409 <c>accessModeBusy</c>) робить обробник перемикання (порція 4).
    /// </summary>
    /// <param name="mode">Новий режим.</param>
    public void ChangeDocumentAccessMode(DocumentAccessMode mode)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Невідомий режим доступу до документів.");
        }

        DocumentAccessMode = mode;
    }

    public DateTime? ClosedAt { get; private set; }
    public int? ClosedByUserId { get; private set; }

    public IReadOnlyList<Period> Periods => _periods;

    /// <summary>B74: шаблони проєкту (<c>doc.ProjectTemplate</c>); навігація, завантажується явно.</summary>
    public IReadOnlyList<ProjectTemplate> Templates => _templates;

    /// <summary>
    /// B74 P1: приєднує шаблон до проєкту з чинною версією (подвійний запис поруч із <c>TemplateVersionId</c>).
    /// </summary>
    /// <param name="templateId">Шаблон (<c>cfg.Template.Id</c>).</param>
    /// <param name="currentTemplateVersionId">Чинна версія цього шаблону.</param>
    /// <remarks>
    /// ⚠ Версію передає викликач, а не береться з поля проєкту: сторож B74 не пускає нових читань поля, а в P3 шаблон
    /// приєднуватиметься з власною версією. Повторне приєднання того самого шаблону ігнорується (у межах завантаженої
    /// навігації; унікальність тримає <c>UQ_ProjectTemplate</c>). Налаштувань шаблону в проєкті (робочий процес,
    /// блокування рядків власника - B75) тут свідомо немає: вони лягатимуть колонками <c>doc.ProjectTemplate</c>.
    /// </remarks>
    /// <param name="templateYearEditWindow">
    /// ✎ project-window (етап 2): прапорець шаблону <c>cfg.Template.YearEditWindow</c> — лише типове правило при
    /// приєднанні (<see cref="ProjectTemplate.DefaultRuleKind"/>).
    /// </param>
    public void AttachTemplate(int templateId, int currentTemplateVersionId, bool templateYearEditWindow = false)
    {
        if (_templates.Exists(t => t.TemplateId == templateId))
        {
            return;
        }

        _templates.Add(new ProjectTemplate(
            Id, templateId, currentTemplateVersionId, ProjectTemplate.DefaultRuleKind(templateYearEditWindow, PeriodKind)));
    }

    /// <summary>
    /// Переводить проєкт із <c>Draft</c> у <c>Active</c>.
    /// </summary>
    /// <param name="utcNow">Момент переходу; лишається в журналі аудиту.</param>
    /// <exception cref="InvalidOperationException">Проєкт уже не чернетка.</exception>
    /// <remarks>
    /// ⛔ До `A7-25` цього переходу не існувало ЗОВСІМ. Проєкт створювався
    /// чернеткою, а <c>PeriodStateJob</c> обробляє лише активні — тобто
    /// періоди жодного проєкту не відкривалися ніколи, і жодну комірку не
    /// можна було заповнити. Стан <c>Active</c> траплявся тільки в
    /// параметрі за замовчуванням тестової фікстури: перевірки жили в
    /// системі, якої не існувало.
    ///
    /// ⚠ Чернетка — стан осмислений і лишається: між створенням проєкту й
    /// активацією заводять періоди й прив'язують версію шаблону. Активація —
    /// свідома дія людини, яка каже «налаштування завершено»; робити її
    /// автоматично при створенні означало б відкрити періоди раніше, ніж
    /// з'явиться те, що в них заповнювати.
    ///
    /// ⚠ Повторна активація — помилка, а не «нічого не сталося»: вона майже
    /// завжди означає, що викликач вважає стан іншим, ніж він є.
    /// </remarks>
    public void Activate(DateTime utcNow)
    {
        if (Status != ProjectStatus.Draft)
        {
            throw new InvalidOperationException(
                $"Активувати можна лише чернетку; проєкт у стані {Status}.");
        }

        // ⚠ Момент переходу тут не зберігається: колонки під нього в
        // `doc.Project` немає (`02a` §Project), і додавати її заради підпису
        // означало б розійтися зі схемою. Хто і коли активував — у журналі
        // аудиту, який пише обробник.
        _ = utcNow;
        Status = ProjectStatus.Active;
    }

    /// <summary>
    /// Позначає проєкт заархівованим.
    /// </summary>
    /// <param name="utcNow">Момент операції.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-PRD-0409</c> — проєкт уже заархівований або ще не активний.
    /// </exception>
    /// <remarks>
    /// ⛔ Це ПОЗНАЧКА, а не перенесення даних: фізично в <c>arc.*</c> їх
    /// переносить <c>ArchiveJob</c>, і робить це окремим свідомим кроком.
    /// Об'єднати їх означало б, що натиснута кнопка одразу починає
    /// багатогодинну операцію над мільйонами рядків.
    ///
    /// ⚠ Умову «всі періоди закриті» перевіряє обробник, а не домен: періоди
    /// тут — навігація, яку могли не завантажити, і мовчазний дозвіл на
    /// неповному графі гірший за перевірку в одному місці.
    /// </remarks>
    public void Archive(DateTime utcNow)
    {
        EnsureCanBeArchived();
        Status = ProjectStatus.Archived;
        ClosedAt = utcNow;
    }

    /// <summary>Refuses a project whose own state does not let it be archived. Asked before its months: of an archived project they say nothing.</summary>
    /// <exception cref="DomainException">Archived already, or not active.</exception>
    public void EnsureCanBeArchived()
    {
        // ⛔ F-12 (UX-прохід, четвертий раунд): `DomainException` з кодом, а не
        // `InvalidOperationException`. Повторна архівація проходила перевірку
        // «усі періоди закриті» (вони й закриті) і падала ТУТ — конвеєр не знає
        // `InvalidOperationException`, тож клієнт отримував `500` на цілком
        // людську дію «натиснув удруге». Родина `PRD` — та сама, що в сусідній
        // відмові архівації (`err.ECR-PRD-0409.openPeriods`).
        if (Status == ProjectStatus.Archived)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Проєкт {Code} уже заархівований.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.projectAlreadyArchived",
                    ["projectCode"] = Code,
                });
        }

        if (Status != ProjectStatus.Active)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Заархівувати можна лише активний проєкт; стан {Status}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.archiveNotActive",
                    ["status"] = Status.ToString(),
                });
        }
    }

    /// <summary>
    /// ✎ project-window (етап 7, порція 2, P8a, §10.5): повертає заархівований проєкт у роботу (<c>Archived → Active</c>).
    /// </summary>
    /// <param name="utcNow">Момент операції (хто й коли — у журналі обробника).</param>
    /// <exception cref="DomainException">
    /// <c>ECR-PRD-0409</c> — проєкт не заархівований або саме переноситься в архів чи з архіву (<see cref="IsArchiving"/>).
    /// </exception>
    /// <remarks>
    /// ⛔ Лише ПОЗНАЧКА: дані року з <c>arc.*</c> повертає <c>arc.usp_RestoreYear</c> окремим кроком (нічний диригент) — до
    /// цього виклику. Вікно продовжує той самий обробник (<see cref="ChangeWindowOffset"/>), інакше автопозначка одразу
    /// поставила б позначку знову.
    /// </remarks>
    public void Unarchive(DateTime utcNow)
    {
        EnsureUnarchivable();
        _ = utcNow;
        Status = ProjectStatus.Active;
        ClosedAt = null;
        ClosedByUserId = null;
    }

    /// <summary>Перевірка <see cref="Unarchive"/> без зміни стану — для запиту, що ставить нічне повернення року в чергу.</summary>
    /// <exception cref="DomainException"><c>ECR-PRD-0409</c> — як у <see cref="Unarchive"/>.</exception>
    public void EnsureUnarchivable() => EnsureUnarchivable(Status, IsArchiving, Code);

    /// <summary>The same check of a state read again, for instance under the lock of the project.</summary>
    /// <param name="status">State of the project.</param>
    /// <param name="isArchiving">The project is being moved to or from the archive.</param>
    /// <param name="code">Code of the project, for the text of the refusal.</param>
    /// <exception cref="DomainException"><c>ECR-PRD-0409</c>, as in <see cref="Unarchive"/>.</exception>
    public static void EnsureUnarchivable(ProjectStatus status, bool isArchiving, string code)
    {
        if (status != ProjectStatus.Archived)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Повернути в роботу можна лише заархівований проєкт; стан {status}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.unarchiveNotArchived",
                    ["status"] = status.ToString(),
                });
        }

        if (isArchiving)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Проєкт {code} саме переноситься в архів чи з архіву: повторіть після завершення.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.unarchiveInProgress",
                    ["projectCode"] = code,
                });
        }
    }

    /// <summary>Межа причини фіксації — довжина колонки <c>CurrentPeriodPinnedReason</c>.</summary>
    public const int MaxPinReasonLength = 400;

    /// <summary>
    /// Фіксує поточний період вручну. Причина обов'язкова: стан неочевидний
    /// і має бути видимим в UI.
    /// </summary>
    /// <param name="periodId">Період, який фіксується поточним.</param>
    /// <param name="reason">Причина; показується в UI поруч зі станом.</param>
    /// <param name="userId">Хто зафіксував.</param>
    /// <param name="utcNow">Момент операції.</param>
    /// <exception cref="DomainException">Період чужий або причина порожня.</exception>
    public void PinCurrentPeriod(int periodId, string reason, int userId, DateTime utcNow)
    {
        EnsureNotArchived();

        if (_periods.All(p => p.Id != periodId))
        {
            throw new DomainException(
                "ECR-PRD-0422", $"Period {periodId} does not belong to project {Code}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.periodNotInProject",
                    ["periodId"] = periodId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["projectCode"] = Code,
                });
        }

        if (string.IsNullOrWhiteSpace(reason))
        {
            throw new DomainException(
                "ECR-PRD-0422", "The current period pin reason is required.",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRD-0422.pinReasonRequired" });
        }

        // ⛔ Межа колонки `CurrentPeriodPinnedReason`: задовга причина падала обрізанням рядка в
        // SQL під час збереження — 500 замість «скоротіть причину».
        if (reason.Length > MaxPinReasonLength)
        {
            throw new DomainException(
                "ECR-PRD-0422", $"The current period pin reason is longer than {MaxPinReasonLength} characters.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0422.pinReasonTooLong",
                    ["max"] = MaxPinReasonLength.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        CurrentPeriodMode = CurrentPeriodMode.Pinned;
        CurrentPeriodId = periodId;
        CurrentPeriodPinnedReason = reason;
        CurrentPeriodChangedAt = utcNow;
        CurrentPeriodChangedByUserId = userId;
    }

    /// <summary>Повертає автоматичне визначення поточного періоду.</summary>
    /// <param name="userId">Хто зняв фіксацію.</param>
    /// <param name="utcNow">Момент операції.</param>
    public void UnpinCurrentPeriod(int userId, DateTime utcNow)
    {
        EnsureNotArchived();

        CurrentPeriodMode = CurrentPeriodMode.Auto;
        CurrentPeriodPinnedReason = null;
        CurrentPeriodChangedAt = utcNow;
        CurrentPeriodChangedByUserId = userId;

        // CurrentPeriodId лишається як є: до наступного прогону PeriodStateJob
        // краще показувати останнє відоме значення, ніж порожнечу.
    }

    /// <summary>Оновлює поточний період у режимі <c>Auto</c>. Викликає лише <c>PeriodStateJob</c>.</summary>
    /// <param name="periodId">Обраний період; <c>null</c> — відкритих немає.</param>
    /// <param name="utcNow">Момент операції.</param>
    public void SetCurrentPeriodAutomatically(int? periodId, DateTime utcNow)
    {
        // ⚠ Ручний пін має пріоритет над задачею: людина зафіксувала період
        // свідомо і з причиною, і нічна задача не має права це скасувати.
        if (CurrentPeriodMode == CurrentPeriodMode.Pinned)
        {
            return;
        }

        // W15f (Аудит-2): той самий період - не зміна. Інакше кожен прохід задачі переписував позначку, і «змінено о»
        // означало «перевірено о» (живий стенд: Project 4 переписаний на старті 11:05Z і 11:51Z без зміни періоду).
        if (CurrentPeriodId == periodId)
        {
            return;
        }

        CurrentPeriodId = periodId;
        CurrentPeriodChangedAt = utcNow;
    }

    /// <summary>
    /// Змінює пояс майданчика. Дозволено лише поки жоден період не відкривався.
    /// </summary>
    /// <param name="timeZoneId">Новий пояс — ідентифікатор IANA.</param>
    /// <exception cref="DomainException">
    /// <c>ECR-CFG-4221</c> — значення не є відомим ідентифікатором IANA;
    /// <c>ECR-PRD-0409</c> — перший період уже відкривався.
    /// </exception>
    /// <remarks>
    /// ⚠ Ретроактивна зміна зсунула б межі **закритих** періодів і переписала
    /// б <c>IsLateEdit</c> на **поданих** формах (ФВ-1.1a, D-110). Тобто змінила
    /// б минуле: запис, який був вчасним, став би пізнім заднім числом.
    /// </remarks>
    public void ChangeTimeZone(string timeZoneId)
    {
        // ⚠ Незмінність перевіряється ПЕРШОЮ, а не після значення. Коли період
        // уже відкритий, операція відхиляється за будь-якого значення, і
        // відповідь «пояс не є IANA» обіцяла б, що з правильним значенням вона
        // пройде. Не пройде — це вже нічия властивість, а спільна.
        //
        // Ознака — не статус проєкту, а факт, що якийсь період уже виходив зі
        // Scheduled: саме з цієї миті межі стали чиїмись зобов'язаннями.
        if (_periods.Any(p => p.State != PeriodState.Scheduled))
        {
            throw new DomainException(
                "ECR-PRD-0409",
                "Пояс майданчика не змінюється після відкриття першого періоду (ФВ-1.1a).",
                new Dictionary<string, object?> { ["messageKey"] = "err.ECR-PRD-0409.timeZoneLocked" });
        }

        // ⛔ Перевірка та сама, що й у конструкторі, і зроблена тим самим
        // значеннєвим об'єктом. Тут стояла лише перевірка «непорожньо», тобто
        // цей шлях приймав і `Central Asia Standard Time`, і `+05:00`, і
        // будь-яке слово. Два формулювання одного правила розходяться на першій
        // правці одного з них, і розбіжність видно лише тоді, коли період
        // закриється не тоді, коли всі чекали.
        TimeZoneId = SiteTimeZone.Create(timeZoneId);
    }

    /// <summary>
    /// Поточний період архівованого проєкту не змінюється (F-12).
    /// </summary>
    /// <remarks>
    /// ⛔ Заміна поточного періоду в архівованому проєкті приймалася (<c>204</c>)
    /// і лягала в журнал структурних змін — правка конфігурації проєкту, який
    /// оголошено завершеним. Архів — кінцевий стан: жодна дія над проєктом,
    /// крім читання, у ньому не має сенсу. Перевірка в сутності, а не в
    /// обробнику: правило належить стану проєкту, і наступний викликач
    /// <c>Pin</c>/<c>Unpin</c> не зобов'язаний про нього пам'ятати.
    /// </remarks>
    /// <exception cref="DomainException"><c>ECR-PRD-0409</c>.</exception>
    private void EnsureNotArchived()
    {
        if (Status == ProjectStatus.Archived)
        {
            throw new DomainException(
                "ECR-PRD-0409",
                $"Проєкт {Code} заархівований: поточний період не змінюється.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-PRD-0409.projectArchivedCurrentPeriod",
                    ["projectCode"] = Code,
                });
        }
    }

    /// <summary>
    /// ✎ project-window (етап 2, §5.2 п. 4): нове власне зміщення вікна (<c>null</c> — «як у системі»). Перевірки «шаблон
    /// ширший», архів і журнал — в обробнику дії; тут — межі числа.
    /// </summary>
    /// <param name="days">Нове зміщення.</param>
    /// <exception cref="ArgumentOutOfRangeException">Поза 0…<see cref="MaxWindowOffsetDays"/>.</exception>
    public void ChangeWindowOffset(int? days) => WindowOffsetDays = EnsureWindowOffset(days);

    /// <summary>✎ project-window (етап 2, рішення 24-A): власник проєкту; <c>null</c> — зняти.</summary>
    /// <param name="userId">Користувач.</param>
    /// <exception cref="ArgumentOutOfRangeException">Id не додатний.</exception>
    public void AssignOwner(int? userId)
    {
        if (userId is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(userId), userId, "Id власника має бути додатним.");
        }

        OwnerUserId = userId;
    }

    /// <summary>Власне зміщення вікна — у межах <c>0…3660</c> або <c>null</c>.</summary>
    /// <param name="days">Значення.</param>
    /// <exception cref="ArgumentOutOfRangeException">Поза межами (вхід перевіряє обробник; тут — інваріант).</exception>
    private static int? EnsureWindowOffset(int? days)
        => days is { } value && (value < 0 || value > MaxWindowOffsetDays)
            ? throw new ArgumentOutOfRangeException(
                nameof(days), value, $"Зміщення вікна проєкту поза межами 0…{MaxWindowOffsetDays}.")
            : days;

    /// <summary>Перевіряє, що дата належить проєкту (ФВ-1.11).</summary>
    public bool ContainsDate(DateOnly date) => date >= PeriodStart && date <= PeriodEnd;

    /// <summary>Форма <see cref="ExternalSettingsJson"/> (T6/#36).</summary>
    /// <remarks>
    /// ⚠ Один параметр сьогодні, а не довільний словник: інших разових
    /// налаштувань цей клас поки не використовує, і поле для них заводять,
    /// коли з'явиться друге, а не наперед.
    /// </remarks>
    private sealed record ExternalSettingsPayload(int? CustomPeriodCount);
}
