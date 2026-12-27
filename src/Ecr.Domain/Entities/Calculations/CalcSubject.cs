using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Calculations;

/// <summary>
/// Суб'єкт розрахунку — розрахунок без документа (DESIGN-pi-composition-methodology §4, людина 09.12 Q4: «окремі сутності:
/// отримали дані з джерела, порахували, записали результати»). Приклад — тип факельного розрахунку FLERT_INT_SG.
/// </summary>
/// <remarks>
/// Прогін (<c>RunCalcSubjectHandler</c>) читає рядки джерела <see cref="DataSourceId"/> запитом <see cref="SourceQuery"/> за
/// межі періоду (<c>@PeriodStart</c>, <c>@PeriodEnd</c>), рахує кожен рядок версією методології <see cref="MethodologyId"/>,
/// чинною на дату рядка (<see cref="DateColumn"/>), і пише <c>calc.CalculationResult</c> з <c>CalcSubjectId</c> і без
/// <c>DocumentId</c>.
/// </remarks>
public sealed class CalcSubject : Entity<int>
{
    /// <summary>Найдовший код.</summary>
    public const int MaxCodeLength = 64;

    /// <summary>Найдовша назва.</summary>
    public const int MaxNameLength = 200;

    /// <summary>Найдовший перелік колонок ключа рядка.</summary>
    public const int MaxRowKeyColumnsLength = 400;

    /// <summary>Найдовше ім'я колонки дати.</summary>
    public const int MaxColumnLength = 128;

    private CalcSubject() { }

    /// <summary>Створює суб'єкт.</summary>
    /// <param name="code">Код (FLERT_INT_SG…), унікальний.</param>
    /// <param name="name">Назва для екрана.</param>
    /// <param name="dataSourceId">Джерело (<c>ext.DataSource</c>).</param>
    /// <param name="sourceQuery">Запит рядків періоду; параметри <c>@PeriodStart</c> (включно) і <c>@PeriodEnd</c> (виключно).</param>
    /// <param name="rowKeyColumns">Колонки ключа рядка через <c>;</c> (EFID; EFID;DataForJoin…).</param>
    /// <param name="dateColumn">Колонка дати рядка для вибору версії; <c>null</c> — кінець періоду.</param>
    /// <param name="methodologyId">Методологія.</param>
    /// <param name="grain">Зернистість рядка.</param>
    /// <param name="sourceProjectId">Проєкт для <c>DOCVALUE</c> (HSE400); <c>null</c> — немає.</param>
    /// <param name="stream">✎ integ-calc-pi-1: налаштування потоку; <c>null</c> — суб'єкт із запитом на кожен прогін.</param>
    public CalcSubject(
        string code,
        string name,
        int dataSourceId,
        string sourceQuery,
        string rowKeyColumns,
        string? dateColumn,
        int? methodologyId,
        CalcSubjectGrain grain,
        int? sourceProjectId = null,
        CalcSubjectStreamSettings? stream = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(sourceQuery);
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKeyColumns);
        if (!Enum.IsDefined(grain))
        {
            throw new ArgumentOutOfRangeException(nameof(grain), grain, "Невідома зернистість.");
        }

        Code = code.Trim();
        Name = name.Trim();
        DataSourceId = dataSourceId;
        SourceQuery = sourceQuery;
        RowKeyColumns = rowKeyColumns.Trim();
        DateColumn = string.IsNullOrWhiteSpace(dateColumn) ? null : dateColumn.Trim();
        MethodologyId = methodologyId;
        Grain = grain;
        SourceProjectId = sourceProjectId;
        IsActive = true;
        SetStream(stream);
    }

    /// <summary>
    /// F198: the calculation this stream repeats only to compare the numbers; <c>null</c> - an ordinary calculation. A shadow is calculated, but
    /// it is not in the reports, the exports and the sources of datasets, and its months are not approved. Nothing else says it: the code says
    /// nothing.
    /// </summary>
    public int? ShadowOfId { get; private set; }

    /// <summary>Код (FLERT_INT_SG…).</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Назва для екрана.</summary>
    public string Name { get; private set; } = null!;

    /// <summary>Джерело рядків (<c>ext.DataSource</c>).</summary>
    public int DataSourceId { get; private set; }

    /// <summary>Запит рядків періоду (параметри <c>@PeriodStart</c>, <c>@PeriodEnd</c>).</summary>
    public string SourceQuery { get; private set; } = null!;

    /// <summary>Колонки ключа рядка через <c>;</c>; ключ — їхні значення через <c>;</c>.</summary>
    public string RowKeyColumns { get; private set; } = null!;

    /// <summary>Колонка дати рядка (версія методології, <c>registry as of</c>); <c>null</c> — кінець періоду.</summary>
    public string? DateColumn { get; private set; }

    /// <summary>
    /// Методологія, версія якої рахує рядок. ✎ calc-pi-2b (AC-L): <c>null</c> — лише в потоку: довідковий потік (рядки без
    /// розрахунку, напр. ліміти дозволу), який методології читають функцією <c>STREAMVALUE</c>.
    /// </summary>
    public int? MethodologyId { get; private set; }

    /// <summary>✎ calc-pi-2b (AC-L): довідковий потік — рядки синхронізуються, але не рахуються (немає методології).</summary>
    public bool IsReference => SourceEntityId is not null && MethodologyId is null;

    /// <summary>Зернистість рядка.</summary>
    public CalcSubjectGrain Grain { get; private set; }

    /// <summary>Проєкт документів-джерел для <c>DOCVALUE</c>; <c>null</c> — немає.</summary>
    public int? SourceProjectId { get; private set; }

    /// <summary>Вимкнений суб'єкт не рахується й не показується в переліку для запуску.</summary>
    public bool IsActive { get; private set; }

    /// <summary>
    /// ✎ integ-source-delete-cascade: коли об'єкт видалено м'яко (кошик, <c>ext.SourceDeletion</c>); <c>null</c> — не видалено.
    /// Видалений зникає з переліків і не збирається; у межах утримання його повертає «Відновити», після — фонове стирання.
    /// Пишеться лише сховищем видалення (SQL, одна транзакція з вимкненням збору).
    /// </summary>
    public DateTime? DeletedAt { get; private set; }

    /// <summary>Колонки ключа рядка.</summary>
    /// <returns>Імена колонок у порядку ключа.</returns>
    public IReadOnlyList<string> KeyColumns()
        => RowKeyColumns.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // ─── ✎ integ-calc-pi-1 (DESIGN calc-universal-pi §0–3): потік — уся конфігурація як дані ───────────────────────────

    /// <summary>Найдовший cron.</summary>
    public const int MaxCronLength = 64;

    /// <summary>
    /// Потік: сутність джерела (<c>ext.SourceEntity</c>, вʼюха) — рядки синхронізуються в <c>calc.CalcSubjectSourceRow</c>
    /// і прогін читає збережені рядки; <c>null</c> — суб'єкт читає джерело запитом <see cref="SourceQuery"/> на кожен прогін.
    /// </summary>
    public int? SourceEntityId { get; private set; }

    /// <summary>Колонка ID події (ключ ID-звірки).</summary>
    public string? EventIdColumn { get; private set; }

    /// <summary>Колонка часу зміни (водяний знак); <c>null</c> — щоразу весь діапазон (хеш відсіює незмінні).</summary>
    public string? ModifiedColumn { get; private set; }

    /// <summary>Колонка часу, за якою вʼюха фільтрується діапазоном; <c>null</c> — типова колонка адаптера.</summary>
    public string? RangeColumn { get; private set; }

    /// <summary>Розклад синку (Quartz cron); <c>null</c> — лише вручну.</summary>
    public string? ScheduleCron { get; private set; }

    /// <summary>Колонка рядка, значення якої правила дозволу зіставляють із полем-прапорцем.</summary>
    public string? PermitFormColumn { get; private set; }

    /// <summary>Тип дозволу (<c>cfg.PermitTypeDef.Code</c>), шапки якого зіставляються.</summary>
    public string? PermitTypeCode { get; private set; }

    /// <summary>Розпакування рядка.</summary>
    public CalcSubjectUnpackKind UnpackKind { get; private set; }

    /// <summary>Які колонки розпаковуються: шаблон із <c>*</c> або перелік через <c>;</c>.</summary>
    public string? UnpackColumnPattern { get; private set; }

    /// <summary>Роздільник слотів.</summary>
    public string? UnpackSeparator { get; private set; }

    /// <summary>Значення без роздільника відкидається (лічильник <c>DroppedSlots</c>).</summary>
    public bool UnpackDropWithoutSeparator { get; private set; }

    /// <summary>Слоти, що входять у ключ розпакованого рядка, через <c>;</c>; порожньо — ім'я колонки.</summary>
    public string? UnpackKeySlots { get; private set; }

    /// <summary>Потік (рядки синхронізуються), а не суб'єкт із запитом на кожен прогін.</summary>
    public bool IsStream => SourceEntityId is not null;

    /// <summary>Змінює основні налаштування.</summary>
    /// <param name="name">Назва.</param>
    /// <param name="dataSourceId">Джерело.</param>
    /// <param name="sourceQuery">Запит; для потоку може бути порожнім (типовий запит вʼюхи).</param>
    /// <param name="rowKeyColumns">Колонки ключа.</param>
    /// <param name="dateColumn">Колонка дати.</param>
    /// <param name="methodologyId">Методологія за замовчуванням.</param>
    /// <param name="grain">Зернистість.</param>
    /// <param name="sourceProjectId">Проєкт <c>DOCVALUE</c>.</param>
    /// <param name="isActive">Активний.</param>
    public void Update(
        string name, int dataSourceId, string? sourceQuery, string rowKeyColumns, string? dateColumn, int? methodologyId,
        CalcSubjectGrain grain, int? sourceProjectId, bool isActive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKeyColumns);
        if (!Enum.IsDefined(grain))
        {
            throw new ArgumentOutOfRangeException(nameof(grain), grain, "Невідома зернистість.");
        }

        Name = name.Trim();
        DataSourceId = dataSourceId;
        SourceQuery = sourceQuery ?? string.Empty;
        RowKeyColumns = rowKeyColumns.Trim();
        DateColumn = string.IsNullOrWhiteSpace(dateColumn) ? null : dateColumn.Trim();
        MethodologyId = methodologyId;
        Grain = grain;
        SourceProjectId = sourceProjectId;
        IsActive = isActive;
        EnsureQuery();
    }

    /// <summary>Marks the stream as a shadow of another calculation; <c>null</c> - an ordinary stream.</summary>
    /// <param name="calcSubjectId">The calculation it is compared with.</param>
    /// <exception cref="ArgumentException">The stream itself.</exception>
    public void SetShadowOf(int? calcSubjectId)
    {
        if (calcSubjectId is { } id && id == Id)
        {
            throw new ArgumentException("A stream is not its own shadow.", nameof(calcSubjectId));
        }

        ShadowOfId = calcSubjectId;
    }

    /// <summary>Налаштовує потік; <c>null</c> — суб'єкт знову читає джерело запитом.</summary>
    /// <param name="stream">Налаштування потоку.</param>
    /// <exception cref="ArgumentException">Налаштування суперечливі.</exception>
    public void SetStream(CalcSubjectStreamSettings? stream)
    {
        if (stream is null)
        {
            SourceEntityId = null;
            EventIdColumn = ModifiedColumn = RangeColumn = ScheduleCron = PermitFormColumn = PermitTypeCode = null;
            UnpackKind = CalcSubjectUnpackKind.None;
            UnpackColumnPattern = UnpackSeparator = UnpackKeySlots = null;
            UnpackDropWithoutSeparator = false;
            EnsureQuery();
            return;
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(stream.EventIdColumn, nameof(stream));
        if (!Enum.IsDefined(stream.UnpackKind))
        {
            throw new ArgumentOutOfRangeException(nameof(stream), stream.UnpackKind, "Невідомий вид розпакування.");
        }

        if (stream.UnpackKind == CalcSubjectUnpackKind.SplitSlots
            && (string.IsNullOrWhiteSpace(stream.UnpackColumnPattern) || string.IsNullOrEmpty(stream.UnpackSeparator)))
        {
            throw new ArgumentException("Розпакування слотів потребує шаблону колонок і роздільника.", nameof(stream));
        }

        if (stream.ScheduleCron is { Length: > MaxCronLength })
        {
            throw new ArgumentException($"Cron довший за {MaxCronLength} символів.", nameof(stream));
        }

        SourceEntityId = stream.SourceEntityId;
        EventIdColumn = stream.EventIdColumn.Trim();
        ModifiedColumn = Clean(stream.ModifiedColumn);
        RangeColumn = Clean(stream.RangeColumn);
        ScheduleCron = Clean(stream.ScheduleCron);
        PermitFormColumn = Clean(stream.PermitFormColumn);
        PermitTypeCode = Clean(stream.PermitTypeCode);
        UnpackKind = stream.UnpackKind;
        var split = stream.UnpackKind == CalcSubjectUnpackKind.SplitSlots;
        UnpackColumnPattern = split ? Clean(stream.UnpackColumnPattern) : null;
        UnpackSeparator = split ? stream.UnpackSeparator : null;
        UnpackDropWithoutSeparator = split && stream.UnpackDropWithoutSeparator;
        UnpackKeySlots = split ? Clean(stream.UnpackKeySlots) : null;
    }

    /// <summary>Поточні налаштування потоку; <c>null</c> — не потік.</summary>
    public CalcSubjectStreamSettings? Stream()
        => SourceEntityId is { } entity
            ? new CalcSubjectStreamSettings(
                entity, EventIdColumn ?? string.Empty, ModifiedColumn, RangeColumn, ScheduleCron, PermitFormColumn, PermitTypeCode, UnpackKind, UnpackColumnPattern,
                UnpackSeparator, UnpackDropWithoutSeparator, UnpackKeySlots)
            : null;

    private void EnsureQuery()
    {
        if (SourceEntityId is null && MethodologyId is null)
        {
            throw new ArgumentException("Суб'єкт без сутності джерела потребує методології.", nameof(MethodologyId));
        }

        if (SourceEntityId is null && string.IsNullOrWhiteSpace(SourceQuery))
        {
            throw new ArgumentException("Суб'єкт без сутності джерела потребує запиту рядків.", nameof(SourceQuery));
        }
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>✎ integ-calc-pi-1: налаштування потоку (DESIGN calc-universal-pi §2).</summary>
/// <param name="SourceEntityId">Сутність джерела (вʼюха).</param>
/// <param name="EventIdColumn">Колонка ID події.</param>
/// <param name="ModifiedColumn">Колонка водяного знаку.</param>
/// <param name="RangeColumn">Колонка фільтра діапазону; <c>null</c> — типова адаптера.</param>
/// <param name="ScheduleCron">Розклад синку; <c>null</c> — вручну.</param>
/// <param name="PermitFormColumn">Колонка форми дозволу.</param>
/// <param name="PermitTypeCode">Тип дозволу.</param>
/// <param name="UnpackKind">Розпакування.</param>
/// <param name="UnpackColumnPattern">Шаблон колонок розпакування.</param>
/// <param name="UnpackSeparator">Роздільник.</param>
/// <param name="UnpackDropWithoutSeparator">Відкидати значення без роздільника.</param>
/// <param name="UnpackKeySlots">Ключові слоти.</param>
public sealed record CalcSubjectStreamSettings(
    int SourceEntityId,
    string EventIdColumn,
    string? ModifiedColumn,
    string? RangeColumn,
    string? ScheduleCron,
    string? PermitFormColumn,
    string? PermitTypeCode,
    CalcSubjectUnpackKind UnpackKind,
    string? UnpackColumnPattern,
    string? UnpackSeparator,
    bool UnpackDropWithoutSeparator,
    string? UnpackKeySlots);

/// <summary>Розпакування рядка потоку.</summary>
public enum CalcSubjectUnpackKind : byte
{
    /// <summary>Рядок як є.</summary>
    None = 0,

    /// <summary>Кожна колонка за шаблоном — «упакований» рядок слотів через роздільник → окремий рядок.</summary>
    SplitSlots = 1,
}

/// <summary>Операція правила потоку.</summary>
public enum CalcSubjectRuleOp : byte
{
    /// <summary>Дорівнює (без регістру).</summary>
    Equals = 1,

    /// <summary>Починається з.</summary>
    StartsWith = 2,

    /// <summary>Містить.</summary>
    Contains = 3,

    /// <summary>Порожнє.</summary>
    IsEmpty = 4,

    /// <summary>Будь-яке значення.</summary>
    Any = 5,
}

/// <summary>Вид колонки широкого вигляду потоку.</summary>
public enum CalcSubjectViewColumnKind : byte
{
    /// <summary>Вхід (колонка рядка).</summary>
    Input = 1,

    /// <summary>Вихід методології.</summary>
    Output = 2,

    /// <summary>Поле дозволу.</summary>
    Permit = 3,

    /// <summary>Службова.</summary>
    Service = 4,
}

/// <summary>Зернистість рядка суб'єкта розрахунку.</summary>
public enum CalcSubjectGrain : byte
{
    /// <summary>Подія (EFID).</summary>
    Event = 1,

    /// <summary>Доба.</summary>
    Day = 2,

    /// <summary>Місяць.</summary>
    Month = 3,
}
