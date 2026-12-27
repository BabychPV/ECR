using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// Версія шаблону. Після <see cref="Publish"/> **структурно незмінна**:
/// змінюється лише презентаційний шар, і кожна така зміна інкрементує
/// <see cref="PresentationRevision"/>.
/// </summary>
/// <remarks>
/// Саме ця незмінність робить ключ кешу <c>v{id}:r{rev}</c> самодостатнім і
/// прибирає когерентність кешу між інстансами як клас проблеми (D-16).
/// </remarks>
public sealed class TemplateVersion : Entity<int>
{
    private readonly List<SheetDef> _sheets = [];
    private readonly List<HeaderFieldDef> _headerFields = [];

    private TemplateVersion() { }

    /// <summary>Створює чернетку версії.</summary>
    public TemplateVersion(int templateId, string version, int createdByUserId, DateTime utcNow, int? clonedFromVersionId = null)
    {
        TemplateId = templateId;
        Version = version;
        Status = TemplateVersionStatus.Draft;
        ClonedFromVersionId = clonedFromVersionId;
        PresentationRevision = 0;
        CreatedAt = utcNow;
        CreatedByUserId = createdByUserId;
        EnforcesUnitLimits = true;
    }

    public int TemplateId { get; private set; }
    public string Version { get; private set; } = null!;
    public TemplateVersionStatus Status { get; private set; }
    public int? ClonedFromVersionId { get; private set; }

    /// <summary>
    /// D-474: розкладка версії. Нова версія — <see cref="TemplateLayout.PerMonthCopies"/>; клон успадковує розкладку
    /// джерела (клонується той самий об'єкт).
    /// </summary>
    public TemplateLayout Layout { get; private set; }

    /// <summary>Змінює розкладку версії — лише в чернетці (D-474 п.2).</summary>
    /// <param name="layout">Нова розкладка.</param>
    /// <returns><c>true</c>, якщо значення змінилося.</returns>
    /// <exception cref="DomainException">Версія структурно заморожена.</exception>
    public bool SetLayout(TemplateLayout layout)
    {
        EnsureStructurallyMutable();

        if (!Enum.IsDefined(layout))
        {
            throw new ArgumentOutOfRangeException(nameof(layout), layout, "Невідома розкладка версії.");
        }

        if (Layout == layout)
        {
            return false;
        }

        Layout = layout;
        return true;
    }

    /// <summary>
    /// ✎ B75: чи мають документи версії подання й затвердження. Нова версія — <see cref="WorkflowMode.SubmitApprove"/>;
    /// клон успадковує режим джерела (клонується той самий об'єкт).
    /// </summary>
    public WorkflowMode WorkflowMode { get; private set; }

    /// <summary>Змінює режим погодження версії — лише в чернетці (B75, як <see cref="SetLayout"/>).</summary>
    /// <param name="mode">Новий режим.</param>
    /// <returns><c>true</c>, якщо значення змінилося.</returns>
    /// <exception cref="DomainException">Версія структурно заморожена.</exception>
    public bool SetWorkflowMode(WorkflowMode mode)
    {
        EnsureStructurallyMutable();

        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode), mode, "Невідомий режим погодження версії.");
        }

        if (WorkflowMode == mode)
        {
            return false;
        }

        WorkflowMode = mode;
        return true;
    }

    /// <summary>
    /// A number outside the limits of its unit (<see cref="Units.Unit.MinValue"/>) is an error in this version, and stops the submission;
    /// <c>false</c> - a warning of the check. A version is made with <c>true</c>, also as a copy or from a package; versions published
    /// before the limits existed keep <c>false</c>: their documents must not stop at a rule nobody knew when they were filled in.
    /// </summary>
    public bool EnforcesUnitLimits { get; private set; }

    /// <summary>Ревізія презентаційного шару. Інкрементує застосунок одним statement (R-B7).</summary>
    public int PresentationRevision { get; private set; }

    public byte[]? SourceWorkbookHash { get; private set; }
    public DateTime? PublishedAt { get; private set; }
    public int? PublishedByUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public int CreatedByUserId { get; private set; }

    /// <summary>
    /// Остання правка чернетки, UTC; <c>null</c> — чернетку не правили після створення (або вона
    /// старша за колонку).
    /// </summary>
    public DateTime? UpdatedAt { get; private set; }

    /// <summary>Хто останнім правив чернетку; <c>null</c> — як <see cref="UpdatedAt"/>.</summary>
    public int? UpdatedByUserId { get; private set; }

    /// <summary>
    /// Фіксує правку чернетки (<see cref="UpdatedAt"/>, <see cref="UpdatedByUserId"/>).
    /// Викликається обробниками структурних правок одразу після
    /// <see cref="EnsureStructurallyMutable"/>.
    /// </summary>
    /// <param name="userId">Хто править.</param>
    /// <param name="utcNow">Момент правки (UTC).</param>
    public void TouchDraft(int userId, DateTime utcNow)
    {
        UpdatedAt = utcNow;
        UpdatedByUserId = userId;
    }

    public IReadOnlyList<SheetDef> Sheets => _sheets;

    /// <summary>Поля шапки документа — рівень усього документа, не таблиці.</summary>
    public IReadOnlyList<HeaderFieldDef> HeaderFields => _headerFields;

    /// <summary>Чи заборонені структурні зміни.</summary>
    public bool IsStructurallyFrozen => Status is TemplateVersionStatus.Published or TemplateVersionStatus.Deprecated;

    /// <summary>Ключ кешу метаданих.</summary>
    public string CacheKey => $"v{Id}:r{PresentationRevision}";

    /// <summary>
    /// Публікує версію. Валідація цілісності виконується <b>до</b> виклику
    /// (ФВ-2.9) — тут лише перехід стану.
    /// </summary>
    /// <exception cref="DomainException">Версія вже опублікована.</exception>
    public void Publish(int publishedByUserId, DateTime utcNow)
    {
        if (Status != TemplateVersionStatus.Draft)
        {
            throw new DomainException(
                "ECR-TMPL-0409",
                $"Версію {Version} вже опубліковано або виведено з обігу (стан {Status}). " +
                "Повторна публікація неможлива: опублікована версія структурно незмінна, " +
                "а зміни вносяться клонуванням у нову версію (ФВ-7.1).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.alreadyPublishedOrDeprecated",
                    ["version"] = Version,
                    ["status"] = Status.ToString(),
                });
        }

        Status = TemplateVersionStatus.Published;
        PublishedAt = utcNow;
        PublishedByUserId = publishedByUserId;

        // PresentationRevision навмисно лишається 0: публікація не є
        // презентаційною правкою, і ключ кешу свіжоопублікованої версії має
        // бути v{id}:r0.
    }

    /// <summary>
    /// Реєструє презентаційну правку. Викликається <b>після</b> успішного
    /// оновлення в БД, значення береться з <c>OUTPUT</c> (R-B7).
    /// </summary>
    public void ApplyPresentationRevision(int newRevision)
    {
        if (newRevision != PresentationRevision + 1)
        {
            // Розбіжність означає, що між читанням і записом хтось інший уже
            // інкрементував ревізію. Прийняти це значення — означало б
            // видати за поточний стан той, якого ми не бачили, і ключ кешу
            // почав би вказувати на неактуальну структуру.
            throw new DomainException(
                "ECR-TMPL-0409",
                $"Очікувалася презентаційна ревізія {PresentationRevision + 1}, отримано {newRevision}. " +
                "Розбіжність означає паралельну правку, яку ця сесія не бачила.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.presentationRevisionConflict",
                    ["expectedRevision"] = (PresentationRevision + 1)
                        .ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["actualRevision"] = newRevision.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        PresentationRevision = newRevision;
    }

    /// <summary>
    /// Виводить версію з обігу (<c>ФВ-7.8</c>): відкат без видалення.
    /// </summary>
    /// <remarks>
    /// ⛔ Версія **не видаляється**. На неї посилаються проєкти, подані форми,
    /// зрізи звітності й аудит структурних змін; видалення розірвало б цей
    /// ланцюг, а зміст відкату — «більше не використовувати», а не «стерти
    /// сліди».
    ///
    /// ⛔ Стан <c>Deprecated</c> існував від Етапу 1 і був **недосяжним**:
    /// <c>IsStructurallyFrozen</c> його враховував, публікація на нього
    /// посилалася у тексті відмови, а перевести версію в нього не міг ніхто.
    /// Тобто відкат опублікованої версії був неможливий у принципі.
    ///
    /// ⚠ Структурна заморозка ЛИШАЄТЬСЯ: виведена з обігу версія так само
    /// незмінна. Проєкти, прив'язані до неї, працюють далі — інакше відкат
    /// зупинив би заповнення форм посеред періоду (<c>ФВ-1.2</c>).
    /// </remarks>
    /// <param name="deprecatedByUserId">Хто виводить з обігу.</param>
    /// <param name="utcNow">Момент операції.</param>
    /// <exception cref="DomainException">Версія не опублікована.</exception>
    public void Deprecate(int deprecatedByUserId, DateTime utcNow)
    {
        if (Status != TemplateVersionStatus.Published)
        {
            throw new DomainException(
                "ECR-TMPL-0409",
                $"Вивести з обігу можна лише опубліковану версію; поточний стан {Status}. " +
                "Чернетку виводити нема від чого — вона ще нікуди не потрапила.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.deprecateRequiresPublished",
                    ["status"] = Status.ToString(),
                });
        }

        Status = TemplateVersionStatus.Deprecated;
        DeprecatedAt = utcNow;
        DeprecatedByUserId = deprecatedByUserId;
    }

    /// <summary>
    /// Перевіряє, чи можна відкинути (видалити) версію: лише незавершену чернетку.
    /// </summary>
    /// <remarks>
    /// ⛔ Опублікована й виведена з обігу версії не видаляються ніколи (<see cref="Deprecate"/>):
    /// на них посилаються проєкти, подані форми, зрізи й аудит. Чернетка ще нікуди не потрапила —
    /// її відкидають, щоб звільнити шаблон для нового клону.
    /// </remarks>
    /// <exception cref="DomainException">Версія не чернетка.</exception>
    public void EnsureDiscardable()
    {
        if (Status != TemplateVersionStatus.Draft)
        {
            throw new DomainException(
                "ECR-TMPL-0409",
                $"Відкинути можна лише чернетку; версія {Version} у стані {Status}. " +
                "Опубліковану версію виводять з обігу, а не видаляють (ФВ-7.8).",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.discardRequiresDraft",
                    ["version"] = Version,
                    ["status"] = Status.ToString(),
                });
        }
    }

    /// <summary>Момент виведення з обігу; <c>null</c> — версія в обігу.</summary>
    public DateTime? DeprecatedAt { get; private set; }

    /// <summary>Хто вивів версію з обігу.</summary>
    public int? DeprecatedByUserId { get; private set; }

    /// <summary>Перевіряє, чи допустима структурна зміна в поточному стані.</summary>
    /// <exception cref="DomainException">Версія структурно заморожена.</exception>
    public void EnsureStructurallyMutable()
    {
        if (IsStructurallyFrozen)
        {
            throw new DomainException(
                "ECR-TMPL-0409",
                $"Версія {Version} у стані {Status} структурно заморожена. " +
                "Структурні зміни вносяться клонуванням у нову версію (ФВ-7.1); " +
                "без клону вже подані документи мовчки змінили б свою структуру.",
                new Dictionary<string, object?>
                {
                    // ⚠ Єдине джерело цього факту: усі структурні обробники
                    // (SaveSheetDefHandler, SaveColumnDefHandler, SaveTableDefHandler,
                    // SaveRowDefHandler, SaveFormulaDefHandler, SaveValidationRuleHandler,
                    // PeriodAccessRuleHandlers, TableRelationHandlers) кличуть саме
                    // цей метод — один ключ на всіх.
                    ["messageKey"] = "err.ECR-TMPL-0409.structurallyFrozen",
                    ["version"] = Version,
                    ["status"] = Status.ToString(),
                });
        }
    }

    /// <summary>Додає аркуш до версії.</summary>
    /// <remarks>
    /// ⚠ Перевірка коду — за зразком <see cref="SheetDef.AddTable"/>: код
    /// аркуша — це його ідентичність і адреса в <c>PUT …/sheets/{code}</c>, а
    /// не лише етикетка, тому дублікат тут — помилка виклику, а не деталь
    /// подання.
    /// </remarks>
    /// <exception cref="DomainException">Аркуш із таким кодом уже є у версії.</exception>
    public void AddSheet(SheetDef sheet)
    {
        ArgumentNullException.ThrowIfNull(sheet);

        if (_sheets.Any(s => string.Equals(s.Code, sheet.Code, StringComparison.Ordinal)))
        {
            throw new DomainException(
                "ECR-TMPL-0409",
                $"Аркуш з кодом {sheet.Code} у версії {Version} уже існує: код — це ідентичність, " +
                "на нього посилається адреса PUT-запиту.",
                new Dictionary<string, object?>
                {
                    // Той самий контракт, що AddHeaderField нижче.
                    ["messageKey"] = "err.ECR-TMPL-0409.sheetCodeTaken",
                    ["sheetCode"] = sheet.Code,
                    ["sheetName"] = sheet.NameL10n.Labelled(sheet.Code),
                });
        }

        _sheets.Add(sheet);
    }

    /// <summary>Додає поле шапки до версії.</summary>
    /// <remarks>
    /// ⚠ Той самий контракт, що <see cref="AddSheet"/>: код поля — його
    /// ідентичність і адреса в <c>PUT …/header-fields/{code}</c>. Унікальність
    /// перевіряється серед УСІХ полів, включно з м'яко видаленими (той самий
    /// вибір, що <c>TableDef.AddColumn</c>) — «звільнити» код видаленого поля
    /// свідомо не можна на рівні домену; окрему, пояснювальну відмову для
    /// цього випадку дає <c>SaveHeaderFieldDefHandler</c> ДО виклику цього
    /// методу, тому сюди запит із кодом видаленого поля не доходить узагалі.
    /// </remarks>
    /// <exception cref="DomainException">Поле з таким кодом уже є у версії.</exception>
    public void AddHeaderField(HeaderFieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);

        if (_headerFields.Any(f => string.Equals(f.Code, field.Code, StringComparison.Ordinal)))
        {
            throw new DomainException(
                "ECR-TMPL-0409",
                $"Поле шапки з кодом {field.Code} у версії {Version} уже існує: код — це ідентичність, " +
                "на нього посилається адреса PUT-запиту.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-TMPL-0409.headerFieldCodeTaken",
                    ["headerFieldCode"] = field.Code,
                });
        }

        _headerFields.Add(field);
    }
}
