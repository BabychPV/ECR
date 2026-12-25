using Ecr.Domain.Abstractions;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.Configuration;

/// <summary>Поле реєстру.</summary>
public sealed class RegistryFieldDef : Entity<int>
{
    private RegistryFieldDef() { }

    public RegistryFieldDef(int registryDefId, EcrCode code, LocalizedText name, CellDataType dataType, int ordinal)
    {
        RegistryDefId = registryDefId;
        Code = code.Value;
        NameL10n = name;
        DataType = dataType;
        Ordinal = ordinal;
    }

    public int RegistryDefId { get; private set; }
    public string Code { get; private set; } = null!;
    public LocalizedText NameL10n { get; private set; } = null!;
    public CellDataType DataType { get; private set; }
    public int Ordinal { get; private set; }
    public bool IsRequired { get; private set; }

    /// <summary>Чи входить у бізнес-ключ запису.</summary>
    public bool IsKey { get; private set; }

    /// <summary>Одиниця значення поля (напр. ліміт дозволу в м³).</summary>
    public int? UnitId { get; private set; }

    /// <summary>Посилання на інший реєстр: вкладеність або M:N.</summary>
    public int? RefRegistryDefId { get; private set; }

    /// <summary>
    /// Посилання чи композиція (<c>D-155</c>). Для будь-якого типу, крім
    /// <see cref="CellDataType.Lookup"/>, — завжди <see cref="RegistryRelationKind.Reference"/>.
    /// </summary>
    public RegistryRelationKind RelationKind { get; private set; }

    /// <summary>
    /// Що стається з записом, коли видаляють батька композиції. Для
    /// <see cref="RegistryRelationKind.Reference"/> значення не читається.
    /// </summary>
    public ParentDeletePolicy OnParentDelete { get; private set; }

    /// <summary>Змінює підпис, порядок і обов'язковість поля (ФВ-8.12).</summary>
    /// <param name="name">Новий підпис мовами каталогу.</param>
    /// <param name="ordinal">Новий порядок у переліку.</param>
    /// <param name="isRequired">Чи обов'язкове поле.</param>
    /// <remarks>
    /// ⛔ <see cref="Code"/>, <see cref="DataType"/>, <see cref="IsKey"/> і
    /// <see cref="RefRegistryDefId"/> тут НЕ змінюються, і це рішення, а не
    /// недогляд (<c>D2-202</c>). Кожне з них перетлумачує вже збережені
    /// значення: код — те, чим на поле посилаються вирази і мапінг; тип —
    /// те, як читається колонка <c>dic.RegistryValue</c>; <see cref="IsKey"/>
    /// входить у бізнес-ключ запису, і його зміна перебудувала б
    /// <c>EntryKey</c> у кожного запису мовчки. Потрібне інше поле — заводять
    /// інше поле.
    ///
    /// ⚠ Обов'язковість змінити МОЖНА, і саме тому вона тут: вона нічого не
    /// перетлумачує, а лише вимагає значення від НАСТУПНИХ записів.
    /// </remarks>
    public void Update(LocalizedText name, int ordinal, bool isRequired)
    {
        ArgumentNullException.ThrowIfNull(name);

        NameL10n = name;
        Ordinal = ordinal;

        // A retired field is never required: new entries don't have it.
        IsRequired = isRequired && !IsRetired;
    }

    /// <summary>Позначає поле ключовим при створенні опису.</summary>
    /// <param name="isKey">Чи входить у бізнес-ключ.</param>
    /// <remarks>
    /// ⚠ Викликається лише під час створення поля — див. <see cref="Update"/>
    /// про те, чому ключовість наявного поля не змінюється.
    /// </remarks>
    public void MarkKey(bool isKey) => IsKey = isKey;

    /// <summary>Вказує довідник-джерело для поля-посилання.</summary>
    /// <param name="refRegistryDefId">Довідник; <c>null</c> — поле не є посиланням.</param>
    /// <remarks>
    /// ⚠ Змінюється після створення лише якщо жодне значення не вказує на запис (ФВ-8.12;
    /// перевіряє <c>SaveRegistryDefinitionHandler</c>): комірки <c>dic.RegistryValue</c>
    /// зберігають <c>ValueRefEntryId</c>, і зміна цілі перетворила б їх на
    /// посилання в чужий довідник.
    /// </remarks>
    public void PointTo(int? refRegistryDefId) => RefRegistryDefId = refRegistryDefId;

    /// <summary>
    /// Робить поле-посилання композицією: запис є частиною запису-цілі
    /// (<c>D-155</c>, FEATURE-REGISTRY-TABLES §4.8).
    /// </summary>
    /// <param name="onParentDelete">Що робити з записом, коли видаляють батька.</param>
    /// <exception cref="InvalidOperationException">Поле не <see cref="CellDataType.Lookup"/>.</exception>
    /// <remarks>
    /// ⚠ Лише під час створення, як <see cref="PointTo"/>: зміна відношення
    /// перетлумачила б наявні записи — вони раптом стали б частинами батька,
    /// невидимими без нього й видалюваними разом із ним.
    ///
    /// ⚠ Тут — лише інваріант типу, його ж тримає <c>CK_RegField_Composition</c>
    /// у базі (масовий імпорт іде повз домен). Правила опису (одна композиція на
    /// довідник, обов'язковість, ціль — інший довідник, без циклів) перевіряє
    /// публікація опису з повідомленнями для користувача (RT-12); виклик сюди з
    /// недопустимим типом — помилка коду, а не введення.
    /// </remarks>
    public void ComposeInto(ParentDeletePolicy onParentDelete)
    {
        if (DataType != CellDataType.Lookup)
        {
            throw new InvalidOperationException(
                $"Поле «{Code}» типу {DataType} не може бути композицією: лише {CellDataType.Lookup}.");
        }

        RelationKind = RegistryRelationKind.Composition;
        OnParentDelete = onParentDelete;
    }

    /// <summary>
    /// Рівень ієрархічного довідника, якому належить поле (типи вузлів НАЕ, людина 03.11): поле показується й
    /// вимагається лише у вузлів цього рівня. <c>null</c> — поле всіх рівнів (і єдиний стан у плоскому довіднику).
    /// </summary>
    public int? LevelId { get; private set; }

    /// <summary>Прив'язує поле до рівня або знімає прив'язку.</summary>
    /// <param name="levelId">Рівень того самого довідника; <c>null</c> — усі рівні.</param>
    /// <remarks>
    /// ⚠ Що рівень належить ТОМУ САМОМУ довіднику, перевіряє обробник збереження опису (рівні він читає сам); база
    /// тримає лише існування рівня (<c>FK_RegField_Level</c>).
    /// </remarks>
    public void BindToLevel(int? levelId) => LevelId = levelId;

    /// <summary>Чи стосується поле запису рівня <paramref name="entryLevelId"/>.</summary>
    /// <param name="entryLevelId">Рівень запису; <c>null</c> — рівня ще немає (плоский довідник, запис пакета до розміщення).</param>
    /// <returns><c>true</c>, коли поле всіх рівнів, рівень запису невідомий або збігається з рівнем поля.</returns>
    public bool AppliesToLevel(int? entryLevelId) => LevelId is null || entryLevelId is null || LevelId == entryLevelId;

    /// <summary>Чи вимагає поле значення від запису рівня <paramref name="entryLevelId"/>.</summary>
    /// <param name="entryLevelId">Рівень запису; <c>null</c> — ще не розміщений (пакет створює запис до рівня).</param>
    /// <returns>
    /// Обов'язкове поле всіх рівнів — завжди; прив'язане — лише для запису ЙОГО рівня. Запис без рівня прив'язаних полів
    /// не вимагає: рівень йому дає той, хто розміщує (завантаження НАЕ, ручний upsert — уже з рівнем).
    /// </returns>
    public bool IsRequiredFor(int? entryLevelId) => IsRequired && (LevelId is null || LevelId == entryLevelId);

    /// <summary>
    /// integ-permit-field-roles (no hard-coded codes): system role of the field (<c>permit.number</c>...); the application
    /// finds by it a field whose code the data set. <c>null</c> - an ordinary field. The role is unique within a registry.
    /// </summary>
    public string? SystemRole { get; private set; }

    /// <summary>Sets the system role (<c>null</c> - remove).</summary>
    /// <param name="role">Role.</param>
    /// <exception cref="ArgumentOutOfRangeException">Empty or longer than 64 characters.</exception>
    public void AssignSystemRole(string? role)
    {
        if (role is not null && (string.IsNullOrWhiteSpace(role) || role.Length > 64))
        {
            throw new ArgumentOutOfRangeException(nameof(role), role, "The system role of a field has 1..64 characters.");
        }

        SystemRole = role;
    }

    /// <summary>
    /// When the field was retired (UTC); <c>null</c> - it is in use. A retired field stays in the definition with all its values:
    /// new entries don't have it, new choices don't offer it, old entries show it read only.
    /// </summary>
    public DateTime? RetiredAt { get; private set; }

    /// <summary>Who retired the field; <c>null</c> as <see cref="RetiredAt"/>.</summary>
    public int? RetiredByUserId { get; private set; }

    /// <summary>Whether the field is retired.</summary>
    public bool IsRetired => RetiredAt is not null;

    /// <summary>Retires the field. A required field stops being required. No value is changed.</summary>
    /// <param name="userId">Who retires.</param>
    /// <param name="utcNow">Moment (UTC).</param>
    /// <remarks>What refuses a retirement (mapping, role, key, composition, readers) is checked by the handler.</remarks>
    public void Retire(int userId, DateTime utcNow)
    {
        RetiredAt = utcNow;
        RetiredByUserId = userId;
        IsRequired = false;
    }

    /// <summary>Brings a retired field back. It returns as optional: entries made meanwhile have it empty.</summary>
    public void BringBack()
    {
        RetiredAt = null;
        RetiredByUserId = null;
    }

    /// <summary>Вказує одиницю значення поля.</summary>
    /// <param name="unitId">Одиниця; <c>null</c> — безрозмірне.</param>
    public void MeasureIn(int? unitId) => UnitId = unitId;
}

