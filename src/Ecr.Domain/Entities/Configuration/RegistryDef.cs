using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>
/// Визначення реєстру. **Один механізм на всі довідники** — від плоского
/// списку до <c>Permit</c> із каскадами і M:N (ФВ-8.1).
/// </summary>
public sealed class RegistryDef : Entity<int>
{
    private readonly List<RegistryFieldDef> _fields = [];

    private RegistryDef() { }

    public RegistryDef(EcrCode code, LocalizedText name, bool isTemporal)
    {
        Code = code.Value;
        NameL10n = name;
        IsTemporal = isTemporal;
        SourceKind = RegistrySourceKind.Local;
        DataRevision = 0;
        DefinitionVersion = 1;
        IsActive = true;
    }

    public string Code { get; private set; } = null!;
    public LocalizedText NameL10n { get; private set; } = null!;

    /// <summary>Чи мають записи період дії (резолвінг «станом на дату періоду»).</summary>
    public bool IsTemporal { get; private set; }

    /// <summary>Хто master: зовнішня система, гібрид або ECR (ФВ-8.9).</summary>
    public RegistrySourceKind SourceKind { get; private set; }

    /// <summary>
    /// Ревізія **даних**. Входить у ключ кешу списків: без неї кеш або
    /// застаріває після синку, або потребує інвалідації між інстансами.
    /// </summary>
    public int DataRevision { get; private set; }

    /// <summary>Версія **визначення** (склад полів).</summary>
    public int DefinitionVersion { get; private set; }

    public bool IsActive { get; private set; }
    public IReadOnlyList<RegistryFieldDef> Fields => _fields;

    /// <summary>Entries form a tree with declared <see cref="RegistryLevelDef"/> levels (NAE plan N1).</summary>
    public bool IsHierarchical { get; private set; }

    /// <summary>Switches hierarchy on or off (the handler checks that no entry holds a level before switching off).</summary>
    /// <param name="isHierarchical">New value.</param>
    public void UseHierarchy(bool isHierarchical) => IsHierarchical = isHierarchical;

    /// <summary>✎ no-hardcode-templates: як ставиться до довідника штатне видалення (замість переліку кодів у коді).</summary>
    public RegistryDeletionPolicy DeletionPolicy { get; private set; }

    /// <summary>
    /// ✎ no-hardcode-templates (квіз 14.12 п. 4): системна роль довідника (<c>gas.stream</c>, <c>nae.tree</c>…) — за нею
    /// функція застосунку знаходить СВІЙ довідник; код довідника задають дані. <c>null</c> — звичайний довідник. Роль
    /// унікальна серед довідників.
    /// </summary>
    public string? SystemRole { get; private set; }

    /// <summary>Задає політику видалення.</summary>
    /// <param name="policy">Політика.</param>
    /// <exception cref="ArgumentOutOfRangeException">Невідома політика.</exception>
    public void ChangeDeletionPolicy(RegistryDeletionPolicy policy)
    {
        if (!Enum.IsDefined(policy))
        {
            throw new ArgumentOutOfRangeException(nameof(policy), policy, "Невідома політика видалення довідника.");
        }

        DeletionPolicy = policy;
    }

    /// <summary>Призначає системну роль (<c>null</c> — зняти).</summary>
    /// <param name="role">Роль.</param>
    public void AssignSystemRole(string? role)
    {
        if (role is not null && (string.IsNullOrWhiteSpace(role) || role.Length > 64))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "Системна роль довідника — 1..64 символи.");
        }

        SystemRole = role;
    }

    /// <summary>Звідки береться код нового запису (<c>D-157</c>).</summary>
    public RegistryCodeMode CodeMode { get; private set; }

    /// <summary>
    /// Момент (UTC) останньої зміни <b>даних</b> — те саме, що зростання
    /// <see cref="DataRevision"/>, але в шкалі часу (<c>D-163</c>, §5.10).
    /// <c>null</c> — дані не змінювалися з моменту міграції <c>RK02</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ Ставить <c>UnitOfWork</c>, а не обробники: ревізію піднімають
    /// чотири різні шляхи запису (upsert, CSV, вікно чинності, видалення,
    /// далі — пакет і імпорт), і мітка, яку кожен ставить сам, розійшлася б
    /// з ревізією рівно в тому шляху, де її забули. Свіжість результату
    /// порівнює цю мітку з початком прогону — пропущена мітка означала б
    /// «результат свіжий» після правки довідника.
    /// </remarks>
    public DateTime? DataChangedAt { get; private set; }

    /// <summary>Інкремент ревізії даних після зміни записів.</summary>
    public void BumpDataRevision() => DataRevision++;

    /// <summary>Фіксує момент зміни даних (<see cref="DataChangedAt"/>).</summary>
    /// <param name="utcNow">Момент у UTC.</param>
    /// <remarks>
    /// ⚠ Викликає <c>UnitOfWork</c> рівно тоді, коли зросла
    /// <see cref="DataRevision"/>; напряму з обробника не викликати.
    /// </remarks>
    public void MarkDataChanged(DateTime utcNow)
    {
        if (utcNow.Kind != DateTimeKind.Utc)
        {
            throw new ArgumentException("Момент зміни даних має бути в UTC.", nameof(utcNow));
        }

        DataChangedAt = utcNow;
    }

    /// <summary>Задає режим коду записів.</summary>
    /// <param name="mode">Ручний чи з послідовності.</param>
    /// <remarks>
    /// ⚠ Лише під час створення довідника (як <see cref="RegistryFieldDef.PointTo"/>):
    /// перемикання на наявних записах лишило б дві шкали кодів в одному
    /// довіднику, і пошук запису за кодом при імпорті перестав би бути
    /// однозначним.
    /// </remarks>
    public void UseCodeMode(RegistryCodeMode mode) => CodeMode = mode;

    /// <summary>
    /// Інкремент версії <b>визначення</b> — складу полів і правил (ФВ-8.12).
    /// </summary>
    /// <remarks>
    /// ⛔ Окремо від <see cref="BumpDataRevision"/>, і це не дублювання: перша
    /// росте від зміни ЗАПИСІВ і входить у ключ кешу списків, друга — від
    /// зміни ОПИСУ. Змішати їх означало б скидати кеш тисяч записів на кожне
    /// перейменування поля і не скидати нічого там, де поле з'явилося.
    /// </remarks>
    public void BumpDefinitionVersion() => DefinitionVersion++;

    /// <summary>
    /// Момент (UTC) останнього збереження <b>опису</b> довідника (склад полів і правил);
    /// <c>null</c> — опис не змінювали після появи колонки.
    /// </summary>
    public DateTime? DefinitionUpdatedAt { get; private set; }

    /// <summary>Хто востаннє зберіг опис; <c>null</c> — як <see cref="DefinitionUpdatedAt"/>.</summary>
    public int? DefinitionUpdatedByUserId { get; private set; }

    /// <summary>Фіксує, хто й коли зберіг опис (разом із <see cref="BumpDefinitionVersion"/>).</summary>
    /// <param name="userId">Хто зберіг.</param>
    /// <param name="utcNow">Момент (UTC).</param>
    public void MarkDefinitionUpdated(int userId, DateTime utcNow)
    {
        DefinitionUpdatedAt = utcNow;
        DefinitionUpdatedByUserId = userId;
    }

    /// <summary>Додає поле до опису довідника.</summary>
    /// <param name="field">Поле; має належати цьому ж довіднику.</param>
    /// <exception cref="DomainException">
    /// Поле належить іншому довіднику або код повторюється — <c>ECR-REG-0422</c>.
    /// </exception>
    public void AddField(RegistryFieldDef field)
    {
        ArgumentNullException.ThrowIfNull(field);

        if (field.RegistryDefId != Id)
        {
            throw new DomainException(
                "ECR-REG-0422",
                $"Поле «{field.Code}» належить довіднику {field.RegistryDefId}, а не {Id}.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.fieldWrongRegistry",
                    ["fieldCode"] = field.Code,
                    ["ownerRegistryDefId"] = field.RegistryDefId.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["registryDefId"] = Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
                });
        }

        // ⚠ Дубль коду ловиться тут, а не лише унікальним індексом. Індекс
        // віддав би помилку провайдера на SaveChanges — тобто після того, як
        // решта змін набору вже пройшла валідацію, і без назви поля в тексті.
        if (_fields.Exists(f => string.Equals(f.Code, field.Code, StringComparison.OrdinalIgnoreCase)))
        {
            throw new DomainException(
                "ECR-REG-0422",
                $"Поле з кодом «{field.Code}» у довіднику «{Code}» вже є.",
                new Dictionary<string, object?>
                {
                    ["messageKey"] = "err.ECR-REG-0422.fieldCodeTaken",
                    ["fieldCode"] = field.Code,
                    ["registryCode"] = Code,
                });
        }

        _fields.Add(field);
    }

    /// <summary>
    /// Перемикає master. Дозволено **лише поза відкритим періодом** —
    /// перевірка виконується в use-case, тут лише зміна стану (ФВ-8.9).
    /// </summary>
    public void SwitchSource(RegistrySourceKind kind) => SourceKind = kind;

    /// <summary>Вмикає чи вимикає довідник (для прихованого реєстру групи дозволів - разом із групою).</summary>
    /// <param name="isActive">Новий стан.</param>
    public void SetActive(bool isActive) => IsActive = isActive;

    /// <summary>Змінює назву (для прихованого реєстру групи дозволів - разом із групою).</summary>
    /// <param name="name">Нова назва.</param>
    public void Rename(LocalizedText name)
    {
        ArgumentNullException.ThrowIfNull(name);
        NameL10n = name;
    }
}
