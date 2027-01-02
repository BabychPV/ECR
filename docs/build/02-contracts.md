# 02 — Контракти. Єдине джерело правди

> **Це найважливіший файл пакета.** Усе, що тут написано, реалізується
> **дослівно**. Змінювати контракт заборонено (`08-workflow.md` §5): потрібна
> зміна → `questions.md` і зупинка.
>
> Контракт складається з чотирьох файлів:
>
> | Файл | Що містить |
> |---|---|
> | **`02-contracts.md`** (цей) | enum'и, доменні сутності, порти, DTO, доступ, помилки, конвенції API, спостережуваність |
> | [`02a-db-schema.md`](02a-db-schema.md) | повний DDL усіх схем БД |
> | [`02b-expressions.md`](02b-expressions.md) | граматика виразів, каталог функцій, семантика |
> | [`02c-fixtures.md`](02c-fixtures.md) | тестові фікстури з очікуваними результатами |

## Зміст

| Якір | Розділ |
|---|---|
| [`#conventions`](#conventions) | Наскрізні конвенції коду |
| [`#enums`](#enums) | Усі перелічення |
| [`#value-objects`](#value-objects) | Значеннєві типи |
| [`#ports`](#ports) | Порти застосунку (інтерфейси) |
| [`#access-contract`](#access-contract) | `IAccessDecisionService`, `AccessProfile` |
| [`#dto`](#dto) | DTO запитів і відповідей |
| [`#api-conventions`](#api-conventions) | REST, пагінація, версійність |
| [`#api-endpoints`](#api-endpoints) | Перелік ендпоінтів |
| [`#error-model`](#error-model) | Формат помилки |
| [`#error-codes`](#error-codes) | Каталог кодів помилок |
| [`#observability`](#observability) | Логи, метрики, трасування |
| [`#health`](#health) | Health-ендпоінти |
| [`#migrations`](#migrations) | Міграції і SQL поза EF |
| [`#seed-data`](#seed-data) | Обов'язковий seed |

---

<a id="conventions"></a>
## 1. Наскрізні конвенції коду

```
C# 13 / net10.0
<Nullable>enable</Nullable>
<TreatWarningsAsErrors>true</TreatWarningsAsErrors>
<ImplicitUsings>enable</ImplicitUsings>
file-scoped namespaces
```

**Правила, обов'язкові в кожному файлі:**

1. Ідентифікатори — англійською; XML-doc і коментарі — **українською**.
2. **Жодного `DateTime.Now` / `DateTime.UtcNow`** у доменному й прикладному коді —
   лише `IClock`. Це вимога тестованості: інакше поведінка періодів невідтворювана.
3. **Жодного `.Result` / `.Wait()` / `async void`.**
4. У `Ecr.Application` **немає `.ToList()` без `Take()`** — перевіряється
   архітектурним тестом.
5. Усі публічні асинхронні методи приймають `CancellationToken ct` **останнім**
   параметром і мають суфікс `Async`.
6. Доменні сутності — з приватними сеттерами; зміна стану лише через методи.
7. Ідентифікатори типів: `int` для метаданих і довідників, `long` для рядків і
   аудиту, `Guid` не використовується як PK ніде.
8. Гроші/емісії — `decimal`; `float`/`double` **заборонені** в результатних
   структурах (`D-30`).

```csharp
// src/Ecr.Domain/Abstractions/IClock.cs
namespace Ecr.Domain.Abstractions;

/// <summary>
/// Єдине джерело поточного часу. Прямі звернення до <see cref="DateTime"/>
/// у доменному і прикладному шарі заборонені — інакше поведінка періодів,
/// offsets і <c>IsLateEdit</c> стає невідтворюваною в тестах.
/// </summary>
public interface IClock
{
    /// <summary>Поточний момент у UTC. Завжди <see cref="DateTimeKind.Utc"/>.</summary>
    public DateTime UtcNow { get; }
}
```

---

<a id="enums"></a>
## 2. Перелічення

```csharp
// src/Ecr.Domain/Enums/Enums.cs
namespace Ecr.Domain.Enums;

/// <summary>Стан версії шаблону.</summary>
public enum TemplateVersionStatus : byte
{
    Draft = 0,
    Published = 1,
    Deprecated = 2
}

/// <summary>Розкладка таблиці: як періоди лягають на структуру.</summary>
public enum TableLayoutKind : byte
{
    /// <summary>Місяці в колонках (сумісність із чинним Excel).</summary>
    MonthsInColumns = 0,
    /// <summary>Місяці в рядках (сумісність із чинним Excel).</summary>
    MonthsInRows = 1,
    /// <summary>Статична таблиця, не залежить від періоду.</summary>
    Static = 2,
    /// <summary>Окремий екземпляр таблиці на кожен період. Рекомендований для нових шаблонів.</summary>
    PerPeriodInstance = 3
}

/// <summary>Спосіб формування рядків таблиці.</summary>
public enum TableRowMode : byte
{
    /// <summary>Рядки визначені в шаблоні (<c>cfg.RowDef</c>).</summary>
    Fixed = 0,
    /// <summary>Рядки додає користувач.</summary>
    Dynamic = 1,
    /// <summary>Фіксовані рядки плюс можливість додавати свої.</summary>
    Mixed = 2
}

/// <summary>Роль рядка у звіті.</summary>
public enum RowKind : byte
{
    Group = 0,
    Item = 1,
    Balance = 2,
    Note = 3,
    Header = 4
}

/// <summary>
/// Тип даних колонки. Розширюваний: нові значення додаються без міграції схеми
/// (ФВ-2.4). Зберігається як <c>tinyint</c>.
/// </summary>
public enum CellDataType : byte
{
    String = 0,
    Int = 1,
    Decimal = 2,
    Bool = 3,
    Date = 4,
    /// <summary>Значення з реєстру; у комірці — <c>ValueRegistryEntryId</c>.</summary>
    Lookup = 5,
    /// <summary>Обчислюється формулою шаблону; матеріалізується з <c>IsCalculated = 1</c>.</summary>
    Formula = 6,
    /// <summary>Одиниця вимірювання на рядок; у комірці — <c>ValueUnitId</c> (R-A4).</summary>
    Unit = 7,
    /// <summary>Результат методології; у комірку не пишеться, читається через <c>cfg.CalculationBinding</c>.</summary>
    Calculated = 8
}

/// <summary>Область дії формули.</summary>
public enum FormulaScope : byte
{
    Column = 0,
    Row = 1,
    Cell = 2
}

/// <summary>Діалект виразу. Визначає набір дозволених функцій і посилань.</summary>
public enum ExpressionDialect : byte
{
    /// <summary>Формули шаблону: 11 Excel-сумісних функцій, посилання на аркуші й рядки.</summary>
    Template = 0,
    /// <summary>Формули методології: NCalc-діалект, аргументи <c>@Arg</c>, константи <c>CST.</c>.</summary>
    Methodology = 1,
    /// <summary>Правила звіту (<c>D-52a</c>): колонки рядка зрізу <c>[Code]</c>, параметри <c>@Name</c> (<c>02b</c> §8a).</summary>
    Report = 2
}

/// <summary>Рівень результату валідації.</summary>
public enum ValidationSeverity : byte
{
    Info = 0,
    Warning = 1,
    Error = 2
}

/// <summary>Клас структурної зміни (документ 10 «Еволюція схеми»).</summary>
public enum ChangeClass : byte
{
    /// <summary>Підписи, стилі, <c>Ordinal</c>, формати — дозволено в опублікованій версії.</summary>
    Presentation = 0,
    /// <summary>Додавання, що не зачіпає наявні дані.</summary>
    Safe = 1,
    /// <summary>Потребує стратегії міграції і звіту про вплив.</summary>
    Guarded = 2,
    /// <summary>Ламає наявні дані. У версії з документами — відмова операції.</summary>
    Breaking = 3
}

/// <summary>Гранулярність періоду проєкту.</summary>
public enum PeriodKind : byte
{
    Monthly = 0,
    Quarterly = 1,
    Yearly = 2,
    Custom = 3
}

/// <summary>Стан звітного періоду. Обчислює <c>PeriodStateJob</c>, а не запит.</summary>
public enum PeriodState : byte
{
    Scheduled = 0,
    Open = 1,
    Grace = 2,
    Closed = 3
}

/// <summary>Режим визначення поточного періоду проєкту (D-77).</summary>
public enum CurrentPeriodMode : byte
{
    /// <summary>Веде <c>PeriodStateJob</c>: найраніший <c>Open</c>, інакше найпізніший <c>Grace</c>.</summary>
    Auto = 0,
    /// <summary>Зафіксовано адміністратором з обов'язковою причиною.</summary>
    Pinned = 1
}

/// <summary>Стан проєкту.</summary>
public enum ProjectStatus : byte
{
    Draft = 0,
    Active = 1,
    // Grace = 2 і Closed = 3 прибрані (D-123): вони мають сенс лише для
    // ПЕРІОДУ. Значення 4 збережено, щоб не переписувати збережені рядки.
    Archived = 4
}

/// <summary>Стан документа у робочому процесі.</summary>
public enum DocumentStatus : byte
{
    Draft = 0,
    Submitted = 1,
    Approved = 2,
    Rejected = 3
}

/// <summary>Рівень ресурсного гранта. Порядок значень значущий: більше = ширше.</summary>
public enum GrantLevel : byte
{
    None = 0,
    Read = 1,
    Write = 2,
    Submit = 3,
    Approve = 4,
    Manage = 5
}

/// <summary>Тип ресурсу, на який видається грант.</summary>
public enum ResourceKind : byte
{
    Project = 0,
    Sheet = 1,
    Table = 2,
    Column = 3
}

/// <summary>Провайдер автентифікації. Нижче рівня входу не використовується.</summary>
public enum AuthProvider : byte
{
    Windows = 0,
    Local = 1
}

/// <summary>Причина відмови в доступі. Повертається замість <c>bool</c> (ФВ-6.8).</summary>
public enum EditDenyReason : byte
{
    None = 0,
    NoGrant = 1,
    PeriodNotOpenYet = 2,
    PeriodClosed = 3,
    OutOfAccessWindow = 4,
    DocumentSubmitted = 5,
    DocumentApproved = 6,
    ColumnReadOnly = 7,
    RowReadOnly = 8,
    CalculatedCell = 9,
    ProjectArchived = 10,
    ArchivingInProgress = 11,
    BusinessRule = 12,
    /// <summary>
    /// Сеанс симуляції «очима користувача» — лише читання (D-96).
    /// Дія відхиляється незалежно від прав того, кого симулюють.
    /// </summary>
    SimulationReadOnly = 13,

    /// <summary>
    /// Місяць поза вікном дії запису довідника, на який посилається рядок
    /// (<c>ФВ-5.20</c>, правило <c>SourceWindow</c>).
    /// </summary>
    /// <remarks>
    /// ⛔ Дозвіл на викид виданий на строк. Число за місяць, у якому він не
    /// діяв, — не «зайві дані», а заявлений викид без дозволу: рівно те, за
    /// що штрафує регулятор. Чинне рішення блокувало такі місяці процедурою
    /// <c>ApplyPermitMonthLocks</c>; тут це рішення про доступ, як і решта.
    ///
    /// ⚠ Причину я вже додавав був раніше і ВІДКОТИВ: механізму, здатного
    /// її поставити, не існувало, а причина відмови, яку ніщо не повертає,
    /// — це той самий дефект, що весь <c>A7</c>. Тепер механізм є
    /// (<c>PeriodAccessRuleKind.SourceWindow</c>).
    /// </remarks>
    OutsidePermitWindow = 14
}

/// <summary>
/// Вид правила доступу до періоду (<c>ФВ-2.15</c>).
/// </summary>
/// <remarks>
/// ⛔ Шість типів, а не «потрібні зараз». Перелік, половина якого кидає
/// <c>NotSupported</c>, — це та сама мертва гілка, з якою боровся весь
/// <c>A7</c>: механізм оголошений і недосяжний.
///
/// ⚠ Кожен тип заміняє конкретний шматок VBA чинного рішення. Це не
/// абстракція «на майбутнє»: без них кнопка <c>Protect</c> не переноситься.
/// </remarks>
public enum PeriodAccessRuleKind : byte
{
    /// <summary>Завжди лише читання. Заміняє <c>Range(...).Locked = True</c>.</summary>
    AlwaysReadOnly = 0,

    /// <summary>Рядки-заголовки заблоковані. Заміняє масиви номерів у <c>Protection.bas</c>.</summary>
    HeaderRows = 1,

    /// <summary>
    /// Редагується лише період у стані <c>Open</c> або <c>Grace</c>.
    /// Основна логіка <c>ToggleProtection</c>; поведінка за замовчуванням.
    /// </summary>
    EditablePeriodOnly = 2,

    /// <summary>Вікно «поточний період ± N». Заміняє «попередній місяць за cutoff day».</summary>
    RelativeWindow = 3,

    /// <summary>
    /// Вікно береться з довідника: дати дії запису, на який посилається рядок.
    /// </summary>
    /// <remarks>
    /// Заміняє <c>ApplyPermitMonthLocks</c> і є механізмом <c>ФВ-5.20</c>:
    /// дозвіл із вікном дії блокує місяці поза цим вікном.
    /// </remarks>
    SourceWindow = 4,

    /// <summary>Довільна умова над значеннями рядка; діалект шаблонів.</summary>
    Expression = 5
}

/// <summary>Поведінка поза вікном доступу до періоду (ФВ-2.16).</summary>
/// <remarks>
/// ⚠ <c>ФВ-2.16</c> називає три поведінки: заборонити, дозволити з
/// позначкою, дозволити після явного підтвердження. Перші дві були тут із
/// самого початку під іменами <c>ReadOnly</c> і <c>Warn</c>; третьої
/// бракувало, і саме її вимагає перенос <c>LockAndClear</c> чинного
/// рішення — там користувач підтверджував очищення місяця.
///
/// ⛔ Числа НЕ переставлені: вони лежать у <c>tinyint</c> у базі, і зсув
/// значень перетворив би «заборонити» на «попередити» в кожному наявному
/// правилі мовчки.
/// </remarks>
public enum OutOfWindowBehavior : byte
{
    /// <summary>Сховати аркуш або таблицю цілком.</summary>
    Hide = 0,

    /// <summary>Заборонити ввід — «заборонити» з <c>ФВ-2.16</c>.</summary>
    ReadOnly = 1,

    /// <summary>Дозволити з позначкою — правка лишається, але помічена.</summary>
    Warn = 2,

    /// <summary>Дозволити після ЯВНОГО підтвердження користувача.</summary>
    AllowWithConfirmation = 3
}

/// <summary>Вид зв'язку між таблицями (ФВ-2.12).</summary>
public enum TableRelationKind : byte
{
    Mirror = 0,
    Rollup = 1,
    Reference = 2,
    Cascade = 3,
    Check = 4,
    Copy = 5
}

/// <summary>Хто є master для реєстру (ФВ-8.9).</summary>
public enum RegistrySourceKind : byte
{
    External = 0,
    Hybrid = 1,
    Local = 2
}

/// <summary>Рівень драбини виразності для методології (ФВ-9.2).</summary>
public enum CalculationLevel : byte
{
    Configuration = 1,
    Script = 2,
    Module = 3
}

/// <summary>
/// Арифметичний режим версії методології (ФВ-9.9). <c>Legacy</c> рахує в
/// <c>double</c> із семантикою NCalc 1.3.8 і банківським округленням —
/// заради сумісності чисел, а не заради побітової рівності (E-6).
/// </summary>
public enum NumericMode : byte
{
    Legacy = 0,
    Strict = 1
}

/// <summary>
/// Джерело календарних величин періоду (D-78). Різниця конвенцій змінює всі
/// числа при перерахунку в г/с і т/рік.
/// </summary>
public enum CalendarMode : byte
{
    /// <summary>Фактичний календар періоду.</summary>
    Actual = 0,
    /// <summary>Рік = 365 днів незалежно від фактичного.</summary>
    Fixed365 = 1,
    /// <summary>Місяць = 30 днів, рік = 360.</summary>
    Fixed360 = 2
}

/// <summary>Рівень деталізації трейсу розрахунку (ЗБР-3).</summary>
public enum TraceLevel : byte
{
    Off = 0,
    ErrorsOnly = 1,
    Full = 2
}

/// <summary>Статус зрізу звітності (D-65).</summary>
public enum SnapshotStatus : byte
{
    Draft = 0,
    Approved = 1,
    Submitted = 2
}

/// <summary>Транспорт до зовнішнього джерела (ФВ-11.2).</summary>
public enum ExternalTransport : byte
{
    PiWebApi = 0,
    PiSqlClient = 1
}

/// <summary>Режим роботи з редакцією SQL Server (АРХ-7).</summary>
public enum SqlEditionMode : byte
{
    Auto = 0,
    Standard = 1,
    Enterprise = 2
}

/// <summary>Фізична модель зберігання комірок таблиці (D-21).</summary>
public enum CellStorageMode : byte
{
    Normalized = 0,
    Hybrid = 1
}
```

---

<a id="value-objects"></a>
## 3. Значеннєві типи

```csharp
// src/Ecr.Domain/ValueObjects/PeriodKey.cs

using System.Globalization;
using Ecr.Domain.Enums;

namespace Ecr.Domain.ValueObjects;

/// <summary>
/// Ключ партиціонування: <c>Year * 100 + Sequence</c> (R-A6).
/// Для місячних періодів збігається з <c>YYYYMM</c>, для решти — ні,
/// тому виводити місяць арифметикою заборонено.
/// </summary>
public readonly record struct PeriodKey(int Value)
{
    /// <summary>Рік періоду.</summary>
    public int Year => Value / 100;

    /// <summary>Порядковий номер періоду в році (1-based).</summary>
    public int Sequence => Value % 100;

    /// <summary>Створює ключ із року і порядкового номера.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Рік поза 1900..9999 або номер поза 1..99.</exception>
    public static PeriodKey Create(int year, int sequence)
    {
        if (year is < 1900 or > 9999)
        {
                throw new ArgumentOutOfRangeException(nameof(year), year, "Рік має бути в межах 1900..9999.");
        }
        if (sequence is < 1 or > 99)
        {
                throw new ArgumentOutOfRangeException(nameof(sequence), sequence, "Номер періоду має бути в межах 1..99.");
        }
        return new PeriodKey(year * 100 + sequence);
    }

    /// <summary>Перший і останній ключ року — межі діапазону партицій для архівації.</summary>
    public static (PeriodKey From, PeriodKey To) YearRange(int year, PeriodKind kind) => kind switch
    {
        PeriodKind.Monthly => (Create(year, 1), Create(year, 12)),
        PeriodKind.Quarterly => (Create(year, 1), Create(year, 4)),
        PeriodKind.Yearly => (Create(year, 1), Create(year, 1)),
        // Custom: верхню межу знає лише календар проєкту — повертаємо максимум,
        // виклик зобов'язаний звузити його фактичною кількістю періодів.
        _ => (Create(year, 1), Create(year, 99))
    };

    /// <remarks>
    /// ⚠ <see cref="CultureInfo.InvariantCulture"/> обов'язково: ключ їде в
    /// SQL, у ключі кешу <c>v{id}:r{rev}</c> і в URL. Локаль сервера не має
    /// права на нього впливати (`docs/tz/08-nfr.md` §90, `Q-040`).
    /// </remarks>
    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}
```

```csharp
// src/Ecr.Domain/ValueObjects/CellAddress.cs
namespace Ecr.Domain.ValueObjects;

/// <summary>
/// Адреса комірки: період, рядок, колонка. Позиційних координат не існує —
/// це і є головна відмінність від чинного рішення.
/// </summary>
/// <param name="PeriodKey">Ключ періоду.</param>
/// <param name="TableRowId">Ідентифікатор рядка (<c>doc.TableRow.Id</c>).</param>
/// <param name="ColumnDefId">Ідентифікатор колонки (<c>cfg.ColumnDef.Id</c>).</param>
public readonly record struct CellAddress(PeriodKey PeriodKey, long TableRowId, int ColumnDefId);
```

```csharp
// src/Ecr.Domain/ValueObjects/CellValueData.cs

using Ecr.Domain.Enums;

namespace Ecr.Domain.ValueObjects;

/// <summary>
/// Типізоване значення комірки. Рівно одне з полів <c>Value*</c> заповнене,
/// або жодне — тоді <c>IsEmpty = true</c> (явна порожнеча, R-B4).
/// </summary>
public sealed record CellValueData
{
    public string? ValueString { get; init; }
    public decimal? ValueNumeric { get; init; }
    public DateTime? ValueDate { get; init; }
    public bool? ValueBool { get; init; }
    public int? ValueRegistryEntryId { get; init; }

    /// <summary>Одиниця вимірювання; лише для <see cref="CellDataType.Unit"/> (R-A4).</summary>
    public int? ValueUnitId { get; init; }

    /// <summary>Значення обчислене формулою шаблону, а не введене користувачем.</summary>
    public bool IsCalculated { get; init; }

    /// <summary>Явна порожнеча: користувач свідомо лишив комірку порожньою.</summary>
    public bool IsEmpty { get; init; }

    /// <summary>Порожня комірка як явний стан.</summary>
    public static CellValueData Empty { get; } = new() { IsEmpty = true };

    /// <summary>Перевіряє, що заповнене рівно одне поле значення (або жодного при <c>IsEmpty</c>).</summary>
    public bool IsWellFormed()
    {
        var filled = 0;
        if (ValueString is not null)
        {
            filled++;
        }
        if (ValueNumeric is not null)
        {
            filled++;
        }
        if (ValueDate is not null)
        {
            filled++;
        }
        if (ValueBool is not null)
        {
            filled++;
        }
        if (ValueRegistryEntryId is not null)
        {
            filled++;
        }
        if (ValueUnitId is not null)
        {
            filled++;
        }
        return IsEmpty ? filled == 0 : filled == 1;
    }
}
```

```csharp
// src/Ecr.Domain/ValueObjects/LocalizedText.cs

using System.Text.Json;
using System.Text.Json.Serialization;

namespace Ecr.Domain.ValueObjects;

/// <summary>
/// Локалізований текст. Зберігається однією колонкою <c>…L10n</c> у форматі JSON
/// <c>{"en":"…","ru":"…","kz":"…"}</c>. Додати мову = додати запис у
/// <c>sys.Language</c>, а не колонку в двадцяти таблицях (ФВ-2.2).
/// </summary>
public sealed class LocalizedText
{
    private readonly Dictionary<string, string> _values;

    [JsonConstructor]
    public LocalizedText(Dictionary<string, string>? values = null)
        => _values = values is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(values, StringComparer.OrdinalIgnoreCase);

    /// <summary>Значення для мови; якщо немає — для <paramref name="fallback"/>; якщо і його немає — перше наявне.</summary>
    public string? Get(string language, string fallback = "en")
    {
        if (_values.TryGetValue(language, out var v))
        {
            return v;
        }
        if (_values.TryGetValue(fallback, out var f))
        {
            return f;
        }
        return _values.Count > 0 ? _values.Values.First() : null;
    }

    public IReadOnlyDictionary<string, string> Values => _values;

    /// <summary>Серіалізація у формат зберігання.</summary>
    public string ToJson() => JsonSerializer.Serialize(_values);

    /// <summary>Десеріалізація зі стовпця <c>…L10n</c>.</summary>
    public static LocalizedText FromJson(string? json)
        => string.IsNullOrWhiteSpace(json)
            ? new LocalizedText()
            : new LocalizedText(JsonSerializer.Deserialize<Dictionary<string, string>>(json));
}
```

```csharp
// src/Ecr.Domain/ValueObjects/EcrCode.cs

using System.Text.RegularExpressions;

namespace Ecr.Domain.ValueObjects;

/// <summary>
/// Код сутності конфігурації. Обмеження продиктоване лексером виразів:
/// код вживається всередині <c>[...]</c> без екранування (R-B6).
/// </summary>
public readonly partial record struct EcrCode
{
    /// <summary>Регулярний вираз допустимого коду.</summary>
    public const string Pattern = "^[A-Za-z][A-Za-z0-9_]{0,63}$";

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex Validator();

    public string Value { get; }

    private EcrCode(string value) => Value = value;

    /// <summary>Створює код або кидає виняток.</summary>
    /// <exception cref="ArgumentException">Код не відповідає <see cref="Pattern"/>.</exception>
    public static EcrCode Create(string value)
        => TryCreate(value, out var code)
            ? code
            : throw new ArgumentException($"Код '{value}' не відповідає шаблону {Pattern}.", nameof(value));

    public static bool TryCreate(string? value, out EcrCode code)
    {
        if (!string.IsNullOrEmpty(value) && Validator().IsMatch(value))
        {
            code = new EcrCode(value);
            return true;
        }
        code = default;
        return false;
    }

    public override string ToString() => Value;
    public static implicit operator string(EcrCode c) => c.Value;
}
```

```csharp
// src/Ecr.Domain/ValueObjects/RowKey.cs

using System.Text.RegularExpressions;

namespace Ecr.Domain.ValueObjects;

/// <summary>
/// Стабільна бізнес-ідентичність рядка. Для <c>RowMode = Fixed</c> береться з
/// <c>cfg.RowDef.RowKey</c>, для <c>Dynamic</c> — GUID у форматі "N" (ФВ-2.5).
/// На відміну від <see cref="EcrCode"/> допускає цифрові ключі («7001001»).
/// </summary>
public readonly partial record struct RowKey
{
    public const string Pattern = @"^[A-Za-z0-9_.\-]{1,100}$";

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex Validator();

    public string Value { get; }

    private RowKey(string value) => Value = value;

    public static RowKey Create(string value)
        => TryCreate(value, out var key)
            ? key
            : throw new ArgumentException($"RowKey '{value}' не відповідає шаблону {Pattern}.", nameof(value));

    public static bool TryCreate(string? value, out RowKey key)
    {
        if (!string.IsNullOrEmpty(value) && Validator().IsMatch(value))
        {
            key = new RowKey(value);
            return true;
        }
        key = default;
        return false;
    }

    /// <summary>Новий ключ для динамічного рядка.</summary>
    public static RowKey NewDynamic() => new(Guid.NewGuid().ToString("N"));

    public override string ToString() => Value;
    public static implicit operator string(RowKey k) => k.Value;
}
```

---

<a id="access-contract"></a>
## 4. Контракт доступу

> Це **єдина** точка прийняття рішень про доступ. Прямі перевірки ролей поза
> нею заборонені й перевіряються архітектурним тестом (ФВ-6.8).

```csharp
// src/Ecr.Application/Security/EditDecision.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>
/// Рішення про доступ. Повертає <b>причину</b>, а не <c>bool</c>: користувач має
/// розуміти, чому комірка сіра, інакше він піде до адміністратора, а той —
/// до розробника.
/// </summary>
/// <param name="IsAllowed">Чи дозволена дія.</param>
/// <param name="Reason">Причина відмови; <see cref="EditDenyReason.None"/> при дозволі.</param>
/// <param name="Detail">Уточнення для UI (напр. дата закриття періоду). Не для логіки.</param>
public readonly record struct EditDecision(bool IsAllowed, EditDenyReason Reason, string? Detail = null)
{
    public static EditDecision Allow() => new(true, EditDenyReason.None);
    public static EditDecision Deny(EditDenyReason reason, string? detail = null) => new(false, reason, detail);
}
```

```csharp
// src/Ecr.Application/Security/AccessProfile.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Security;

/// <summary>
/// Ефективні права користувача, обчислені <b>раз на сесію</b> (ФВ-6.10).
/// Резолвити права на кожну комірку — гарантована смерть продуктивності:
/// бюджет відкриття таблиці 500×60 дає на права 50 мс на весь запит.
/// </summary>
public sealed class AccessProfile
{
    /// <summary>Ключ кешу: змінюється при зміні ролей або пароля.</summary>
    public required string CacheKey { get; init; }

    public required int UserId { get; init; }
    public required string SecurityStamp { get; init; }

    /// <summary>Функціональні права (<c>sec.Permission.Code</c>).</summary>
    public required IReadOnlySet<string> Permissions { get; init; }

    /// <summary>
    /// Ресурсні гранти: ключ — <c>"{ResourceKind}:{ResourceId}"</c>.
    /// Успадкування <c>Project → Sheet → Table → Column</c> уже розгорнуте.
    /// </summary>
    public required IReadOnlyDictionary<string, GrantLevel> Grants { get; init; }

    /// <summary>Явні заборони. <c>IsDeny</c> виграє завжди, на будь-якому рівні (ФВ-6.6).</summary>
    public required IReadOnlySet<string> Denies { get; init; }

    /// <summary>
    /// Профіль побудований у сеансі симуляції «очима користувача» (D-96).
    /// Права беруться повністю від <see cref="SimulatedForUserId"/>, але
    /// <b>будь-яка</b> дія запису відхиляється з
    /// <see cref="EditDenyReason.SimulationReadOnly"/>. Клієнт зобов'язаний
    /// показувати банер увесь час, поки прапорець стоїть.
    /// </summary>
    public bool IsSimulation { get; init; }

    /// <summary>Чиїми очима; <c>null</c> поза симуляцією.</summary>
    public int? SimulatedForUserId { get; init; }

    /// <summary>Хто симулює. Автор в аудиті — саме він, не суб'єкт.</summary>
    public int? SimulationActorUserId { get; init; }

    /// <summary>Чи має користувач функціональне право.</summary>
    public bool Has(string permissionCode) => Permissions.Contains(permissionCode);

    /// <summary>Ефективний рівень гранта на ресурс з урахуванням заборон.</summary>
    public GrantLevel LevelFor(ResourceKind kind, int resourceId)
    {
        var key = $"{kind}:{resourceId}";
        if (Denies.Contains(key))
        {
            return GrantLevel.None;
        }
        return Grants.TryGetValue(key, out var level) ? level : GrantLevel.None;
    }
}
```

```csharp
// src/Ecr.Application/Security/IAccessDecisionService.cs

using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Security;

/// <summary>
/// Єдина точка рішень про доступ. Поєднує RBAC, стан періоду, правила періодів
/// шаблону, статус документа, структурні і бізнес-обмеження (ФВ-6.8).
/// </summary>
public interface IAccessDecisionService
{
    /// <summary>Будує профіль прав користувача. Викликається раз на сесію.</summary>
    public Task<AccessProfile> BuildProfileAsync(int userId, CancellationToken ct);

    /// <summary>Чи може користувач читати документ.</summary>
    public Task<EditDecision> CanReadDocumentAsync(AccessProfile profile, long documentId, CancellationToken ct);

    /// <summary>Чи може користувач редагувати конкретну комірку.</summary>
    public Task<EditDecision> CanEditCellAsync(
        AccessProfile profile, long documentId, CellAddress address, CancellationToken ct);

    /// <summary>
    /// Пакетна перевірка для відкриття таблиці: повертає рішення на кожну
    /// комірку зрізу одним проходом. Поштучний виклик <see cref="CanEditCellAsync"/>
    /// у циклі — антипатерн і не вкладається в бюджет.
    /// </summary>
    public Task<IReadOnlyDictionary<CellAddress, EditDecision>> CanEditSliceAsync(
        AccessProfile profile, long tableInstanceId, CancellationToken ct);

    /// <summary>Чи може користувач подати аркуш за період на затвердження.</summary>
    public Task<EditDecision> CanSubmitAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);

    /// <summary>Чи може користувач затвердити аркуш за період.</summary>
    public Task<EditDecision> CanApproveAsync(
        AccessProfile profile, long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);
}
```

---

<a id="ports"></a>
## 5. Порти застосунку

> Контракти фіксуються **до** реалізацій. Порт — це межа, за якою починається
> технологія; use-case не знає, що саме за нею.

```csharp
// src/Ecr.Application/Ports/ICellStore.cs

using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Доступ до комірок. Ховає фізичну модель зберігання: нормалізовану або
/// гібридну (D-21). Use-case про різницю не знає.
/// </summary>
public interface ICellStore
{
    /// <summary>
    /// Зріз таблиці за період. Порожні комірки <b>не повертаються</b> — клієнт
    /// бере <c>ColumnDef.DefaultValue</c> (ФВ-3.8).
    /// Бюджет: p95 &lt; 600 мс на 500×60 (tz/08 §8.2).
    /// </summary>
    public Task<IReadOnlyList<CellRecord>> ReadSliceAsync(long tableInstanceId, CancellationToken ct);

    /// <summary>Значення конкретних комірок.</summary>
    public Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(
        IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);

    /// <summary>
    /// Застосовує набір змін однією транзакцією. Часткове застосування
    /// заборонене: або весь батч, або нічого (B04 §2.3).
    /// Бюджет: p95 &lt; 150 мс на 100 комірок.
    /// </summary>
    public Task ApplyAsync(CellChangeSet changes, CancellationToken ct);

    /// <summary>Масове завантаження через <c>SqlBulkCopy</c>: імпорт, генератор, міграція.</summary>
    public Task BulkInsertAsync(IReadOnlyList<CellRecord> records, CancellationToken ct);
}

/// <summary>Комірка з адресою і значенням.</summary>
public sealed record CellRecord(CellAddress Address, int TableDefId, CellValueData Value);

/// <summary>
/// Набір змін комірок в одній транзакції.
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="Upserts">Комірки для запису або оновлення.</param>
/// <param name="Deletes">Комірки для видалення (<c>"value": null</c>, R-B4).</param>
/// <param name="TouchedRowIds">Рядки, яким треба підняти <c>ModifiedAt</c> — інакше
/// <c>RowVersion</c> не зміниться і оптимістичне блокування тихо не працює (B04 §2.4).</param>
/// <param name="ChangedByUserId">Автор зміни (R-A2).</param>
/// <param name="IsLateEdit">Зміна в стані <c>Grace</c> або після <c>Reopen</c> (D-70).</param>
public sealed record CellChangeSet(
    long TableInstanceId,
    IReadOnlyList<CellRecord> Upserts,
    IReadOnlyList<CellAddress> Deletes,
    IReadOnlyList<long> TouchedRowIds,
    int ChangedByUserId,
    bool IsLateEdit);
```

```csharp
// src/Ecr.Application/Ports/IProjectVersionTimeline.cs (RPT-STABLE Part B)

namespace Ecr.Application.Ports;

/// <summary>
/// Часова шкала версій шаблону проєкту: ЄДИНА відповідь «яка версія діє за період».
/// Рядок шкали — <c>doc.ProjectTemplateVersion(ProjectId, TemplateId, FromPeriodKey, TemplateVersionId)</c>
/// (✎ B74 PT01: шкала на пару проєкт × шаблон, PK (ProjectId, TemplateId, FromPeriodKey));
/// версія періоду = найбільший <c>FromPeriodKey ≤ periodKey</c> (SQL-відповідник — <c>doc.fn_VersionOf</c> для основного
/// шаблону проєкту, <c>doc.fn_TemplateVersionOf(project, template, period)</c> — для явного шаблону).
/// <c>Project.TemplateVersionId</c> — «чинна/остання» версія для НОВИХ періодів.
/// </summary>
public interface IProjectVersionTimeline
{
    Task<int> VersionOfAsync(int projectId, int periodKey, CancellationToken ct);
    Task<int> VersionOfFreshAsync(int projectId, int periodKey, CancellationToken ct);
    Task<IReadOnlyList<TimelineEntry>> GetAsync(int projectId, CancellationToken ct);
    Task<int?> CurrentVersionAsync(int projectId, CancellationToken ct);
    void Invalidate(int projectId);
}
```

```csharp
// src/Ecr.Application/Ports/IYearEditWindowFacts.cs (✎ b14 document-move, D-579)

namespace Ecr.Application.Ports;

/// <summary>
/// Стан «вікна редагування = рік проєкту + зміщення» (cfg.Template.YearEditWindow) для річних даних документа — одне
/// рішення для правки (AccessDecisionService) і перерахунку якоря (RecalculationJob, RecalculateDocumentHandler).
/// null — шаблон без вікна, проєкт не місячний або не активний (діє агрегат місяців).
/// </summary>
public interface IYearEditWindowFacts
{
    Task<Domain.Enums.PeriodState?> StateAsync(long documentId, int year, CancellationToken ct);
}
```
```csharp
// src/Ecr.Application/Ports/IProjectTemplateStore.cs (✎ B74 P3, D-576)

namespace Ecr.Application.Ports;

/// <summary>
/// Шаблони проєкту (<c>doc.ProjectTemplate</c>): перелік із чинною версією й кількістю документів, блок рядка проєкту
/// (той самий, що в створенні документа й переносі версії), приєднання й від'єднання (разом зі шкалою пари).
/// Основний шаблон — шаблон <c>doc.fn_VersionOf(проєкт, 0)</c> до P6.
/// </summary>
public interface IProjectTemplateStore
{
    Task<IReadOnlyList<ProjectTemplateRow>> ListAsync(int projectId, CancellationToken ct);
    Task<ProjectTemplateRow?> FindAsync(int projectId, int templateId, CancellationToken ct);
    Task<ProjectTemplateLockFacts?> LockProjectAsync(int projectId, CancellationToken ct);
    Task<int> CountDocumentsAsync(int projectId, int templateId, bool isPrimary, CancellationToken ct);
    Task<bool> HasOwnRouteAsync(int projectId, int templateId, CancellationToken ct);
    Task<int> CountAsync(int projectId, CancellationToken ct);
    void Attach(int projectId, int templateId, int currentTemplateVersionId);
    Task DetachAsync(int projectId, int templateId, CancellationToken ct);
}```

```csharp
// src/Ecr.Application/Ports/IColumnRenameMap.cs (RPT-STABLE Part B)

namespace Ecr.Application.Ports;

/// <summary>
/// Збережена мапа перейменування колонок між версіями шаблону (<c>cfg.ColumnRename</c>): псевдонім для вʼюх SSRS
/// і міжперіодних формул на межі версій. Пишеться переносом версії з <c>tableRenames</c>: пари колонок, що змінили
/// код, і пари всіх колонок таблиці, чий код змінено мапою (R-2).
/// </summary>
public interface IColumnRenameMap
{
    Task<(IReadOnlyDictionary<int, int> Forward, IReadOnlyDictionary<int, int> Backward)> GetAsync(CancellationToken ct);
}
```

```csharp
// src/Ecr.Application/Ports/IMetadataCache.cs

using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

/// <summary>
/// Кеш метаданих шаблону. Опублікована версія структурно незмінна, тому ключ
/// <c>v{id}:r{rev}</c> робить інвалідацію непотрібною: презентаційна правка
/// створює новий ключ, а не псує старий (D-16). Це прибирає когерентність кешу
/// між інстансами як клас проблеми.
/// </summary>
public interface IMetadataCache
{
    /// <summary>Повна структура версії шаблону.</summary>
    public Task<TemplateVersionSnapshot> GetAsync(int templateVersionId, CancellationToken ct);

    /// <summary>Скидає запис. Потрібно лише після <c>Publish</c> або міграції.</summary>
    public Task InvalidateAsync(int templateVersionId, CancellationToken ct);
}
```

```csharp
// src/Ecr.Application/Ports/IFormulaEngine.cs

using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Evaluation;
using Ecr.Expressions.Graph;
using Ecr.Expressions.Parsing;

namespace Ecr.Application.Ports;

/// <summary>
/// Рушій виразів. Один парсер на обидва діалекти; NCalc використовується як
/// обчислювач, а не як парсер нашої мови (D-19, D-20).
/// Граматика — <see href="02b-expressions.md">02b-expressions.md</see>.
/// </summary>
public interface IFormulaEngine
{
    /// <summary>Розбирає вираз. Помилка синтаксису — результат, а не виняток.</summary>
    public ParseResult Parse(string expression, ExpressionDialect dialect);

    /// <summary>
    /// Витягує залежності виразу. Діапазони рядків розкриваються в явний список
    /// <c>RowKey</c> на момент <c>Publish</c> — у рантаймі діапазонів не існує (B03 §4).
    /// </summary>
    /// <remarks>
    /// ⛔ Знімок приходить ПАРАМЕТРОМ, а не з кешу метаданих (<c>H-3</c>,
    /// директива №06 §1): і редактор виразів, і публікація працюють над
    /// чернеткою, якої в кеші немає за побудовою, — тому доти методом порту не
    /// міг скористатися ніхто. <c>null</c> означає «структури немає»: у
    /// діалекті методологій посилань на комірки не буває.
    /// </remarks>
    public DependencyExtraction ExtractDependencies(
        ParsedExpression expression, TemplateVersionSnapshot? snapshot, DependencyContext context);

    /// <summary>Обчислює вираз.</summary>
    public EvaluationResult Evaluate(ParsedExpression expression, IEvaluationContext context);

    /// <summary>
    /// Топологічний порядок обчислення. Цикл повертається як помилка публікації,
    /// а не як тихо неправильне число (ФВ-9.4).
    /// </summary>
    public OrderingResult BuildEvaluationOrder(IReadOnlyList<FormulaNode> nodes);
}

// ─────────────────────────────────────────────────────────────────────────────
// Типи, яких у пакеті не було (Q-014). Чернетка на затвердження.
// Оголошені поруч із портом — за конвенцією самого пакета (пор. IBackgroundJobScheduler.cs,
// де в тому самому файлі живуть IBackgroundJob, IJobProgress і JobStatus).
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Розкрита залежність формули — контрактна проєкція <c>cfg.FormulaDependency</c>.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — тверде.</b> Поля дослівно повторюють колонки
/// <c>cfg.FormulaDependency</c> (`02a-db-schema.md` рядок 401) і тип
/// <c>Ecr.Expressions.Binding.ExtractedDependency</c> з `05d`, а
/// <c>FormulaEngine.ExtractDependencies</c> у своєму <c>TODO</c> прямо каже
/// «делегувати dependencyExtractor і <b>спроєктувати в контрактний тип</b>».
/// Колонки <c>Id</c>, <c>SourceKind</c>, <c>FormulaDefId</c>, <c>BindingId</c>
/// сюди не входять: їх проставляє той, хто зберігає залежність, а не той, хто
/// її витягує з виразу.
/// </remarks>
/// <param name="DependsOnKind">0 Cell, 1 Header, 2 Registry, 3 CrossPeriod, 4 CrossProject.</param>
/// <param name="TableDefId">Таблиця, на яку вказує залежність.</param>
/// <param name="RowKey"><b>Конкретний</b> рядок; <c>null</c> для предиката (B03 §4).</param>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="FilterJson">Предикат для <c>RowMode = Dynamic</c>.</param>
/// <param name="PeriodOffset"><c>[Period:-1]</c> → −1.</param>
/// <param name="SortOrder">Позиція в розкритому діапазоні.</param>
public sealed record FormulaDependencyRef(
    byte DependsOnKind,
    int? TableDefId,
    string? RowKey,
    int? ColumnDefId,
    string? FilterJson,
    short? PeriodOffset,
    int SortOrder);

/// <summary>
/// Результат витягування: залежності і зауваження, здобуті одним обходом.
/// </summary>
/// <remarks>
/// ⛔ Зауваження повертаються РАЗОМ із залежностями: резолвінг посилань і є той
/// самий обхід — він або дає залежність, або пояснює, чому не дав. Два обходи
/// дали б два переліки зауважень, які розходяться, а на їхній тотожності
/// тримається <c>ФВ-9.15a</c>.
/// </remarks>
/// <param name="Dependencies">Розкриті залежності виразу.</param>
/// <param name="Diagnostics">Що не резолвилося; порожньо — усе резолвилося.</param>
public sealed record DependencyExtraction(
    IReadOnlyList<FormulaDependencyRef> Dependencies,
    IReadOnlyList<ExpressionDiagnostic> Diagnostics);

/// <summary>
/// Контекст витягування залежностей: те, чого немає в самому виразі, але без
/// чого скорочені форми посилань не резолвляться (02b §3.1).
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — тверде.</b> Поля дослівно повторюють параметри
/// <c>DependencyExtractor.Extract(AstNode, int currentTableDefId,
/// string? currentRowKey, …, int? currentColumnDefId)</c> і
/// <c>ReferenceResolver.Resolve(...)</c> з `05d`.
///
/// ⚠ Поля <c>TemplateVersionId</c> тут БІЛЬШЕ НЕМАЄ (<c>H-3</c>): воно існувало
/// заради того, щоб порт сам дістав знімок із кешу, а знімок тепер приходить
/// параметром і сам несе свою версію.
/// </remarks>
/// <param name="CurrentTableDefId">Таблиця, в якій живе формула — для скорочених форм.</param>
/// <param name="CurrentRowKey">Рядок формули; <c>null</c> для формул рівня колонки.</param>
/// <param name="CurrentColumnDefId">
/// Колонка, яку підставляє плейсхолдер <c>{Month}</c>; <c>null</c> — формула не
/// прив'язана до місячної колонки.
/// </param>
public sealed record DependencyContext(
    int CurrentTableDefId,
    string? CurrentRowKey,
    int? CurrentColumnDefId);

/// <summary>
/// Вузол графа обчислення для <see cref="IFormulaEngine.BuildEvaluationOrder"/> —
/// контрактна проєкція <c>cfg.FormulaDef</c>.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — тверде</b> (спершу було «слабке»; уточнено за
/// схемою після рев'ю Етапу 0). Поля відповідають колонкам
/// <c>cfg.FormulaDef</c> (<c>02a</c> рядок 374): формула ідентифікується
/// <c>Id</c>, прив'язана до <c>TableDefId</c>, а її <c>Scope</c> визначає,
/// котре з <c>ColumnDefId</c>/<c>RowDefId</c> заповнене — це закріплено
/// перевіркою <c>CK_Formula_Scope</c>. Саме тому вузол оперує
/// <c>RowDefId</c>, а не <c>RowKey</c>: формула належить <b>визначенню</b>
/// рядка, а не його ключу.
/// Результат сортування лягає в <c>cfg.FormulaDef.EvaluationOrder</c> — воно
/// «обчислюється при <c>Publish</c>, не в рантаймі» (ФВ-9.4).
/// </remarks>
/// <param name="FormulaDefId">Ідентифікатор формули — він же вузол графа.</param>
/// <param name="TableDefId">Таблиця, якій належить формула.</param>
/// <param name="Scope">Рівень: колонка, рядок або комірка.</param>
/// <param name="ColumnDefId">Колонка; заповнена для <c>Column</c> і <c>Cell</c>.</param>
/// <param name="RowDefId">Рядок; заповнений для <c>Row</c> і <c>Cell</c>.</param>
/// <param name="DependsOnFormulaDefIds">Формули, від яких залежить ця.</param>
public sealed record FormulaNode(
    int FormulaDefId,
    int TableDefId,
    FormulaScope Scope,
    int? ColumnDefId,
    int? RowDefId,
    IReadOnlyList<int> DependsOnFormulaDefIds);
```

```csharp
// src/Ecr.Application/Ports/ICalculationModule.cs

using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Ports;

/// <summary>
/// Модуль розрахунку емісій. <b>Окрема точка розширення від</b>
/// <see cref="IFormulaEngine"/>: не всі обчислення є формулами (ФВ-9.2).
/// </summary>
public interface ICalculationModule
{
    /// <summary>Код модуля, унікальний у системі.</summary>
    public string Code { get; }

    /// <summary>Рівень драбини виразності, який реалізує модуль.</summary>
    public CalculationLevel Level { get; }

    /// <summary>Чи здатний модуль обробити цю методологію.</summary>
    public bool CanHandle(MethodologyDescriptor methodology);

    /// <summary>Виконує розрахунок. Не пише в БД — повертає результат.</summary>
    public Task<CalculationOutput> ExecuteAsync(CalculationInput input, CancellationToken ct);
}

// ─────────────────────────────────────────────────────────────────────────────
// Типи, яких у пакеті не було (Q-014). Чернетка на затвердження.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Опис версії методології — те, за чим модуль вирішує, чи здатний він її
/// обробити, і за чим рушій знає, як саме рахувати.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Склад полів визначений двома
/// джерелами. По-перше, <c>GenericCalculationModule.CanHandle</c> у своєму
/// <c>TODO</c> вимагає <c>methodology.Level == Configuration</c> — отже
/// <see cref="Level"/> обов'язковий. По-друге, <c>MethodologyVersion</c>
/// (`05b`) називає три режими, кожен з яких <b>визначає числа</b>:
/// <c>NumericMode</c> (момент округлення, ФВ-9.9), <c>CalendarMode</c>
/// (тривалість періоду, ФВ-16.11) і <c>TraceLevel</c> (обсяг журналу, ФВ-9.13).
/// Модуль не може рахувати, не знаючи їх, і читати сутність сам він не має
/// права — тому вони тут.
/// Опис <b>не</b> містить формул, констант і речовин: їх модуль бере через
/// власні залежності, а descriptor лишається легким — його передають на
/// кожен рядок.
/// </remarks>
/// <param name="MethodologyId">Методологія.</param>
/// <param name="MethodologyVersionId">Версія — те, що реально рахує.</param>
/// <param name="Code">Код методології.</param>
/// <param name="VersionNumber">Номер версії.</param>
/// <param name="Level">Рівень драбини виразності.</param>
/// <param name="NumericMode">Арифметика; <c>Legacy</c> відтворює числа чинної системи.</param>
/// <param name="CalendarMode">Джерело тривалості періоду.</param>
/// <param name="TraceLevel">Скільки писати в <c>calc.CalculationStep</c>.</param>
public sealed record MethodologyDescriptor(
    int MethodologyId,
    int MethodologyVersionId,
    string Code,
    string VersionNumber,
    CalculationLevel Level,
    NumericMode NumericMode,
    CalendarMode CalendarMode,
    TraceLevel TraceLevel);

/// <summary>
/// Вхід розрахунку — <b>один рядок документа</b> з усіма аргументами.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Гранульованість «один рядок»
/// задана <c>CalculationInputBuilder.BuildAsync</c>: «для кожного рядка зібрати
/// CalculationInput» — і тим, що метод повертає
/// <c>IReadOnlyList&lt;CalculationInput&gt;</c> на набір <c>rowKeys</c>.
/// Склад <see cref="CalculationArgument"/> дослівно повторює колонки
/// <c>calc.CalculationInput</c> (`02a-db-schema.md` рядок 1158):
/// <c>ArgumentCode</c>, <c>Value</c>, <c>ValueString</c>, <c>UnitId</c>.
/// <c>DocumentId</c> і <c>SourceRowKey</c> — теж колонки тієї таблиці.
/// <see cref="TableInstanceId"/> і <see cref="PeriodKey"/> додано мною:
/// без них модуль не має календарного контексту, а <c>CalendarMode</c> без
/// періоду не працює (D-78).
/// </remarks>
/// <param name="Methodology">Версія методології, яку виконують.</param>
/// <param name="DocumentId">Документ.</param>
/// <param name="TableInstanceId">Таблиця документа, з якої взято рядок.</param>
/// <param name="PeriodKey">Період — потрібен для календарного контексту.</param>
/// <param name="SourceRowKey">Рядок документа; <c>null</c> для розрахунку рівня таблиці.</param>
/// <param name="Arguments">Аргументи в одиницях джерела.</param>
public sealed record CalculationInput(
    MethodologyDescriptor Methodology,
    long DocumentId,
    long TableInstanceId,
    PeriodKey PeriodKey,
    string? SourceRowKey,
    IReadOnlyList<CalculationArgument> Arguments);

/// <summary>Один аргумент розрахунку — рядок <c>calc.CalculationInput</c>.</summary>
/// <remarks>
/// Значення зберігається <b>в одиниці джерела</b>: конверсія на межі, а не в
/// сховищі, інакше повторний перерахунок з архіву дасть інший результат (ФВ-16.9).
/// </remarks>
/// <param name="ArgumentCode">Ім'я аргументу — те, на що посилається <c>@Arg</c>.</param>
/// <param name="Value">Числове значення; <c>null</c> — порожньо.</param>
/// <param name="ValueString">Текстове значення для нечислових аргументів.</param>
/// <param name="UnitId">Одиниця значення; <c>null</c> — безрозмірне.</param>
public sealed record CalculationArgument(
    string ArgumentCode,
    decimal? Value,
    string? ValueString,
    int? UnitId);

/// <summary>
/// Результат розрахунку одного рядка: <b>усі</b> виходи методології плюс трейс.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Контейнер, а не один рядок, бо
/// <c>GenericCalculationModule.ExecuteAsync</c> повертає <b>один</b>
/// <c>CalculationOutput</c> на вхід, а рахувати має «для КОЖНОЇ речовини
/// методології … виходи (tons, gsec)» — тобто кілька значень.
/// <see cref="CalculationOutputValue"/> лягає 1:1 на <c>calc.CalculationResult</c>
/// (`02a` рядок 1131), <see cref="CalculationTraceStep"/> — на
/// <c>calc.CalculationStep</c> (`02a` рядок 1179).
/// Модуль у БД не пише (D-69) — запис робить реалізація
/// <c>ICalculationResultStore</c>.
/// </remarks>
/// <param name="DocumentId">Документ.</param>
/// <param name="SourceRowKey">Рядок документа.</param>
/// <param name="Values">Обчислені виходи.</param>
/// <param name="Trace">Кроки трейсу; порожній список, якщо <c>TraceLevel = Off</c>.</param>
public sealed record CalculationOutput(
    long DocumentId,
    string? SourceRowKey,
    IReadOnlyList<CalculationOutputValue> Values,
    IReadOnlyList<CalculationTraceStep> Trace);

/// <summary>Один обчислений вихід — рядок <c>calc.CalculationResult</c>.</summary>
/// <param name="MethodologyVersionId">Версія, що дала число.</param>
/// <param name="SubstanceEntryId">Речовина; <c>null</c> для виходів без речовини.</param>
/// <param name="OutputCode">Код виходу з <c>calc.MethodologyOutput</c>.</param>
/// <param name="Value">Значення. <c>float</c> заборонений (D-30).</param>
/// <param name="UnitId">Одиниця результату — обов'язкова (ФВ-16.6).</param>
public sealed record CalculationOutputValue(
    int MethodologyVersionId,
    int? SubstanceEntryId,
    string OutputCode,
    decimal Value,
    int UnitId);

/// <summary>Крок трейсу — рядок <c>calc.CalculationStep</c>.</summary>
/// <remarks>
/// Обсяг трейсу керується <c>TraceLevel</c> версії: керуємо тим, <b>що</b>
/// пишемо, а не скільки зберігаємо (ЗБР-3).
/// </remarks>
/// <param name="StepOrder">Порядок кроку.</param>
/// <param name="StepCode">Код кроку — зазвичай код формули або виходу.</param>
/// <param name="Expression">Вираз як його бачив рушій.</param>
/// <param name="Value">Значення кроку.</param>
/// <param name="TraceJson">Довільна деталізація: підставлені аргументи, константи.</param>
public sealed record CalculationTraceStep(
    int StepOrder,
    string StepCode,
    string? Expression,
    decimal? Value,
    string? TraceJson);
```

```csharp
// src/Ecr.Application/Ports/IExternalDataSource.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання із зовнішнього джерела. PI AF — <b>виключно джерело</b>: система в
/// нього нічого не пише (D-44), тому парного <c>IExternalDataSink</c> не існує.
/// </summary>
public interface IExternalDataSource
{
    /// <summary>Транспорт, який реалізує адаптер.</summary>
    public ExternalTransport Transport { get; }

    /// <summary>Каталог сутностей джерела — для конфігуратора, щоб не вводити імена руками.</summary>
    public Task<IReadOnlyList<SourceEntityDescriptor>> DiscoverAsync(int dataSourceId, CancellationToken ct);

    /// <summary>
    /// Читає діапазон. Ідемпотентно: повторний запуск того самого діапазону не
    /// дублює даних (ФВ-11.3).
    /// </summary>
    public Task<CollectionResult> ReadAsync(CollectionRequest request, CancellationToken ct);

    /// <summary>
    /// Згортає одне вікно (HSE301 §4.3, D-172). Типова реалізація — ЛОКАЛЬНА:
    /// сирі точки з запасом на межах і WindowFold (тобто PeriodFold). Адаптер
    /// перевизначає її лише для налаштованого summary на сервері.
    /// </summary>
    public Task<WindowResult> ReadWindowAsync(WindowRequest request, CancellationToken ct)
        => WindowFold.FromRawAsync(this, request, ct);

    /// <summary>
    /// Поточні значення атрибутів (FEATURE-REGISTRY-SYNC S1, ФВ-8.11): значення,
    /// якість, мітка часу на шлях. Атрибута немає — запис у Failures зі шляхом
    /// (ECR-INT-0404 .sourcePathNotFound), не «нуль»; відмова джерела — виняток.
    /// Типова реалізація — відмова ECR-INT-0422 (.currentValueNotSupported).
    /// PiWebApi: attributes?path= → streams/{webId}/value. PiSqlClient: лише з
    /// ключем PiSqlClient:CurrentValueQuery (типового тексту немає), без нього —
    /// ECR-INT-0422 (.queryKindNotConfigured). Sql: типова відмова (master — ECR).
    /// </summary>
    public Task<CurrentValuesResult> ReadCurrentAsync(
        int dataSourceId, IReadOnlyCollection<string> paths, CancellationToken ct);
}

// S1 (адитивно): CurrentValuesResult(Values: SourceDataPoint[], Failures:
// CurrentValueFailure(SourcePath, ErrorCode, MessageKey)[]);
// SourceEntityDescriptor(..., DataType, ExternalId? = null) — GUID елемента AF
// (PiWebApi: Id; PiSqlClient: e.ID AS ElementId), для dic.RegistryExternalKey.
// PiWebApi і Sql: CollectionRequest.Kind = Interpolated → ECR-INT-0422
// (.queryKindNotSupported {transport, queryKind}: налаштування, яке ввімкнуло б
// тип, немає — тому не .queryKindNotConfigured з {configKey}) до звернення до джерела.

// HSE301 F4 (адитивно): SourceQueryKind { Raw, Interpolated }, SourceSummaryKind
// { Total, Average, Minimum, Maximum, Count }, WindowComputedBy { Local, Server },
// WindowRequest(DataSourceId, SourceEntityId, SourcePath, FromUtc, ToUtc, Summary,
// IsStep, MaxGap?), WindowResult(Value, SourceUnitSymbol, PointCount, PercentGood,
// ComputedBy, Gaps, ErrorCode). Інтерпольований запит без налаштованого тексту —
// ECR-INT-0422 (.queryKindNotConfigured), а не сирі точки.

// ─────────────────────────────────────────────────────────────────────────────
// Типи, яких у пакеті не було (Q-014). Чернетка на затвердження.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>
/// Елемент каталогу джерела — те, що конфігуратор бачить у списку і з чого
/// створює <c>ext.SourceEntity</c>.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове</b> (спершу «слабке»; уточнено після
/// рев'ю Етапу 0). Поля дослівно відповідають колонкам <c>ext.SourceEntity</c>
/// (<c>02a</c> рядок 1342): <c>Code</c>, <c>DisplayName</c>, <c>EntityPath</c> —
/// саме їх заповнює «каталог сутностей джерела — для конфігуратора, щоб не
/// вводити імена руками». Адаптер при цьому <b>не створює артефактів у базі
/// джерела</b> (ФВ-11.2): <c>Discover</c> лише читає.
/// <see cref="SourceUnitSymbol"/> додано мною, бо обидві реалізації
/// <c>DiscoverAsync</c> у своїх <c>TODO</c> пишуть «збирати атрибути
/// <b>з їхнім UOM</b>»: одиниця джерела — «найчастіше джерело мовчазних
/// розбіжностей у числах» (ФВ-16.9), і побачити її треба вже в каталозі.
/// <c>Id</c>, <c>DataSourceId</c>, <c>RegistryDefId</c>, <c>IsActive</c> сюди
/// не входять: це наші поля, а не поля джерела.
/// </remarks>
/// <param name="Code">Унікальний у межах джерела код.</param>
/// <param name="DisplayName">Людська назва.</param>
/// <param name="EntityPath">Шлях в ієрархії AF.</param>
/// <param name="SourceUnitSymbol">UOM атрибута в термінах джерела; <c>null</c> — безрозмірний.</param>
/// <param name="DataType">Тип значення в термінах джерела.</param>
public sealed record SourceEntityDescriptor(
    string Code,
    string? DisplayName,
    string? EntityPath,
    string? SourceUnitSymbol,
    string? DataType);

/// <summary>Запит на читання діапазону з джерела.</summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — слабке (здогадка).</b> Форма виведена з
/// <c>CollectionRunner.RunAsync(int sourceEntityId, DateTime from, DateTime to, …)</c>
/// і з таблиці <c>itg.CollectionRun</c> (<c>SourceEntityId</c>,
/// <c>RangeFrom</c>, <c>RangeTo</c>). <see cref="SourcePath"/> потрібен, бо
/// природний ключ <c>ext.RawDataPoint</c> — це
/// <c>(SourceEntityId, SourcePath, Timestamp)</c>, а одна сутність джерела може
/// мати кілька атрибутів. <see cref="MaxPoints"/> додано мною: обидві
/// реалізації <c>ReadAsync</c> у <c>TODO</c> вимагають «батчі обмеженого розміру».
/// </remarks>
/// <param name="DataSourceId">Джерело — визначає транспорт і облікові дані.</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourcePath">Шлях атрибута; частина природного ключа точки.</param>
/// <param name="FromUtc">Початок діапазону, включно.</param>
/// <param name="ToUtc">Кінець діапазону, виключно.</param>
/// <param name="MaxPoints">Обмеження розміру батча.</param>
/// <param name="Kind">Тип запиту (HSE301 §4.3); типове — сирі точки.</param>
/// <param name="Step">Крок; обов'язковий для Interpolated.</param>
public sealed record CollectionRequest(
    int DataSourceId,
    int SourceEntityId,
    string SourcePath,
    DateTime FromUtc,
    DateTime ToUtc,
    int MaxPoints,
    SourceQueryKind Kind = SourceQueryKind.Raw,
    TimeSpan? Step = null);

/// <summary>Прочитане з джерела плюс те, що прочитати не вдалося.</summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — часткове.</b> Наявність
/// <see cref="FailedIntervals"/> — не прикраса, а пряма вимога <c>TODO</c>
/// обох реалізацій: «часткова відмова батча — це НЕ загальний провал: успішні
/// точки зберегти, невдалі повернути в catch-up». Без цього поля адаптер може
/// повідомити лише «все добре» або «все погано», і журнал покриття
/// (<c>itg.CollectionCoverage</c>) стане неправдивим.
/// </remarks>
/// <param name="Points">Точки в <b>одиниці джерела</b> (ФВ-16.9).</param>
/// <param name="FailedIntervals">Інтервали, які треба дозібрати.</param>
/// <param name="ErrorCode">Код помилки джерела (<c>ECR-INT-0503</c>); <c>null</c> — відмов не було.</param>
public sealed record CollectionResult(
    IReadOnlyList<SourceDataPoint> Points,
    IReadOnlyList<TimeInterval> FailedIntervals,
    string? ErrorCode);

/// <summary>Одна прочитана точка — рядок <c>ext.RawDataPoint</c> до збереження.</summary>
/// <param name="SourcePath">Шлях атрибута.</param>
/// <param name="Timestamp">Мітка часу точки.</param>
/// <param name="ValueNumeric">Числове значення в одиниці джерела.</param>
/// <param name="ValueString">Текстове значення для нечислових тегів.</param>
/// <param name="SourceUnitSymbol">UOM джерела; конверсія — на межі, із записом у журнал.</param>
/// <param name="Quality">Якість у термінах джерела.</param>
public sealed record SourceDataPoint(
    string SourcePath,
    DateTime Timestamp,
    decimal? ValueNumeric,
    string? ValueString,
    string? SourceUnitSymbol,
    string? Quality);

/// <summary>Часовий інтервал; кінець виключно.</summary>
public sealed record TimeInterval(DateTime FromUtc, DateTime ToUtc);
```

✎ 2026-11-11 (`D-476`, FLERT F2): знімок таблиці-довідника SQL-джерела цілком — лише читання (адаптер виконує
налаштований запит у транзакції, яку завжди відкочує; типового тексту запиту немає).

```csharp
// src/Ecr.Application/Ports/IExternalTableSource.cs
public interface IExternalTableSource
{
    public ExternalTransport Transport { get; }

    public Task<ExternalTable> ReadTableAsync(int dataSourceId, string queryKey, int maxRows, CancellationToken ct);
}

public sealed record ExternalTable(
    IReadOnlyList<string> Columns,
    IReadOnlyList<IReadOnlyList<object?>> Rows,
    bool Truncated);
```

✎ 2026-12-09 (integ-calc-subject, L1; DESIGN-pi-composition-methodology): перевантаження `ReadTableAsync` з параметрами
запиту — `@PeriodStart` (перший день місяця, включно) і `@PeriodEnd` (перший день наступного, виключно); ключ запиту
`Sql:CalcSubject:{Code}`, запасний текст — `calc.CalcSubject.SourceQuery`. Метод за замовчуванням у порту (без параметрів —
старий шлях; з параметрами — лише SQL-адаптер).

✎ 2026-12-10 (integ-calc-pi-1, DESIGN calc-universal-pi §2–3): потоки розрахунку з PI (RTQP-вʼюхи). Порти:
`IExternalEventIdSource` (ID подій вікна для звірки + `ViewQuery`; адаптер `PiSqlClientDataSource`, лише SELECT,
`@PeriodStart/@PeriodEnd/@Modified` → позиційні `?`), `ICalcSubjectSyncStore` (конфігурація потоку, привʼязки до
проєктів, збережені рядки, коміт синку однією транзакцією з водяним знаком), `ICalcSubjectRowSource` (збережені рядки
і правила методології для `RunCalcSubjectHandler`), `ICalcSubjectStreamAdminStore` (CRUD конфігурації, перевірки
існування, лічильники ланцюга). Дані потоку зберігаються один раз (`calc.CalcSubjectSourceRow`, ключ — ID події);
`calc.CalcSubjectProject` + `calc.CalcSubjectProjectFilter` приєднують потік до проєктів; діапазон синку — обʼєднання
періодів привʼязаних проєктів (+ `YearGraceOffsetDays` і зміщення звʼязку). Зміна рядка в погодженому періоді — лише
issue `SourceChangedAfterApproval` (B69). Ендпоінти — у таблиці «Етап 5» (`…/stream`, `…/streams`, `…/sync`,
`…/sync-state`, `…/pipeline`, `GET /api/v1/sources/{id}/views/{name}/preview`). Ключі:
`err.ECR-INT-0422.querySelectOnly`, `err.ECR-INT-0422.queryParameterMissing`.

✎ 2026-12-13 (integ-pi-sync-own-query, D-32): порт `ICalcSubjectSourceLock` — лок синку потоків одного джерела між інстансами (applock `ecr.calc-subject-sync:source:{Id}`, спроба без очікування; зайнято — задача синку відкладається).

✎ 2026-12-11 (calc-pi-2b): довідкові потоки в скрипті методології — `STREAMVALUE(потік, колонка, asOf [, ключ, значення …])`
(до 8 пар; найпізніший збережений рядок потоку з часом `RowDate ?? SourceTime` ≤ asOf за ключами; немає рядка — `#N/A`;
потік не літералом — `#REF`; без підготовлених потоків — `null`). Порт `ICalcSubjectReferenceRows` (рядки потоків за кодами
з часом < межі; адаптер `CalcSubjectReferenceRowStore`, EF без відстеження) — модуль скрипта читає його раз на прив'язку
для кодів `CompiledScript.ReferenceStreams` до кінця періоду (останній день включно).

✎ 2026-12-11 (calc-pi-2b, AC-3/AC-4): рядки потоків для SSRS — `rpt.v_CalcSubjectRow` (рядок + період + дозвіл за першим
правилом `calc.CalcSubjectPermitRule` → `rpt.fn_PermitWindows`; без збігу — `Unknown permit`) і `rpt.cs_<Code>` строго за
`calc.CalcSubjectViewColumn`. Порт `ICalcSubjectViewGenerator` (адаптер `CalcSubjectViewGenerator`: `EXEC
rpt.usp_GenerateCalcSubjectViews`, наявність вʼюхи, лічильники кроку «Дозвіл» ланцюга) — викликає
`CalcSubjectViewRefresh` після створення/зміни потоку (`POST /api/v1/calc-subjects/streams`, `PUT
/api/v1/calc-subjects/{id}/stream`) і `ReportViewsJob` на старті; `GET /api/v1/calc-subjects/{id}/pipeline` додає кроки
`permitMatched`, `permitUnknown`, `reportView`.

✎ project-window (етап 4d): під новими правилами потоків (хоч один проєкт потоку має `StreamEnforcement = 1`) той самий
`pipeline` додає кроки `withoutProject` (рядків у місяцях без проєкту-власника чи з власником-чернеткою), `frozenPeriods`
(місяців із рядками, заморожених погодженням або закритим вікном/архівом проєкту) і `deferredChanges` (відкритих записів
`calc.CalcSubjectIssue`); під старими правилами цих кроків немає. Місяць без проєкту не рахується й не погоджується:
`POST {id}/periods/{periodKey}/run` і `…/approve` → `409 ECR-CALC-0409`
(`err.ECR-CALC-0409.calcSubjectPeriodWithoutProject`). Схема відповіді не змінилась (новий лише опис поля `step`).

Розрахунок без документа (`calc.CalcSubject` × `calc.CalcSubjectPeriod`): прогін — `calc.CalculationRun` з
`ProjectId = NULL` і `CalcSubjectId`; результати — `calc.CalculationResult` з `DocumentId = NULL` і `CalcSubjectId` (CHECK
«рівно один власник» на обох таблицях); новий прогін перемикає актуальний (Current → Superseded) у тій самій транзакції;
погоджений період (`Status = Approved`) не перераховується — `409 ECR-CALC-0409`
(`err.ECR-CALC-0409.calcSubjectPeriodApproved`). API `api/v1/calc-subjects`: `GET` (перелік, `Calculation.View`),
`GET {id}/periods`, `GET {id}/periods/{periodKey}/results`, `POST {id}/periods/{periodKey}/run` → `202 JobAcceptedResponse`
(`Calculation.Recalculate`, злита задача `ICalcSubjectRunJob`, ціль `calc-subject:{id}:{periodKey}`),
`POST {id}/periods/{periodKey}/approve` (`Document.ApproveAny`). Нових кодів помилок немає.

```csharp
// src/Ecr.Application/Ports/ICalcSubjectStore.cs
public interface ICalcSubjectStore
{
    public Task<IReadOnlyList<CalcSubjectInfo>> ListAsync(CancellationToken ct);
    public Task<CalcSubjectInfo?> FindAsync(int id, CancellationToken ct);
    public Task<IReadOnlyList<CalcSubjectPeriodInfo>> ListPeriodsAsync(int subjectId, CancellationToken ct);
    public Task<CalcSubjectPeriodInfo?> FindPeriodAsync(int subjectId, int periodKey, CancellationToken ct);
    public Task<long> StartRunAsync(int subjectId, int periodKey, int? userId, DateTime utcNow, CancellationToken ct);
    public Task<bool> CompleteRunAsync(long runId, int subjectId, int periodKey,
        IReadOnlyList<CalculationOutput> outputs, int sourceRows, DateTime utcNow, CancellationToken ct);
    public Task FailRunAsync(long runId, string error, DateTime utcNow, CancellationToken ct);
    public Task<CalcSubjectApproveOutcome> ApproveAsync(int subjectId, int periodKey, int userId, DateTime utcNow, CancellationToken ct);
    public Task<IReadOnlyList<CalcSubjectResultRow>> ReadResultsAsync(int subjectId, int periodKey, int maxRows, CancellationToken ct);
}

public interface ICalcSubjectEvaluator
{
    public Task<CalcSubjectEvaluation> EvaluateAsync(CalcSubjectEvaluationRequest request, CancellationToken ct);
}
```

✎ 2026-11-25 (b14 source-test-flert, AC-2/AC-3): перевірка самого з'єднання для джерела без запиту каталогу (FLERT —
склад газу). Проба `POST /api/v1/data-sources/{id}/test` іде каталогом, а при `SourceNotConfiguredException.CatalogOnly`
— цим портом (відкриття + `SELECT 1`) і відповідає `{ ok: true, entities: 0, messageKey:
"integration.test.connectedNoCatalog" }`. Категорії відмови проби доповнено `notConfigured`
(`SourceNotConfiguredException`) і `query` (`SourceQueryFailedException`, ключ `err.ECR-INT-0422.catalogQueryFailed`);
коди помилок ті самі (`ECR-INT-0503`, `ECR-INT-0422`), нових немає.
✎ 2026-12-27: plus `signInDropped` (`ECR-INT-0503`, `details.reason`, key `err.ECR-INT-0503.signInDropped`): SQL error 233, the server closed the connection during the sign-in.

```csharp
// src/Ecr.Application/Ports/IExternalConnectionCheck.cs
public interface IExternalConnectionCheck
{
    public Task CheckConnectionAsync(int dataSourceId, CancellationToken ct);
}
```

✎ 2026-11-12 (`D-476`, FLERT F3) → ✎ 2026-11-24 (D-610): склад газу — власник ECR. Щоденного синку й «Синхронізувати
зараз» немає; `POST /api/v1/gas-composition/import` (`GasComposition.Edit` + `Integration.Manage`) → `202 JobAcceptedResponse`
(злита постановка `IFlertCompositionSyncJob`, лише в порожню базу); стан останнього прогону — у відповіді
`GET /api/v1/gas-composition/streams` (`import.lastRun`, той самий `FlertSyncRunDto`).

Порти сторінки «Склад газу» (`src/Ecr.Application/Ports/IGasCompositionStore.cs`): `IGasCompositionStore` — читання
потоків, версій кейсів із рядками складу, компонентів, замкнених періодів (закритий період або затверджений аркуш оригіналу,
що читав склад) і років залежних документів; `IGasCompositionProvisioning` — заведення довідників складу (`Local`) і
перехід колишнього дзеркала `External` у власність ECR.
E05: потоки, варіанти, версії й частки зберігаються у власних таблицях `gas.*` з історією; пише їх `IGasCompositionWriter` (кожен виклик – у транзакції сторінки).
Потік і версія мають запис-якір у своєму довіднику (той самий Id; код, назва, дні, без значень), щоб на них могли посилатися інші довідники й документи.
Розрахунок читає `gas.*` через `RegistrySnapshotLoader` у тій самій формі; момент до перенесення – історію довідників.

The sum of the components (F146, decision of the owner 25.12): a sum that is not 100 %, and a version without components, are findings and never a
refusal. `POST …/versions` and `PUT …/versions/{id}` have no `acceptSumDeviation` any more, and `gasCompositionSumDeviation` is gone. The allowed
deviation is the parameter `tolerance` of the active rule "sum of the children" (`childSum`, target 100, field `MOL_PCT`) on the registry of cases,
found by what it adds up and not by its code; of several the strictest counts. `GET /api/v1/gas-composition/streams` returns it as
`sumCheck: { registryCode, ruleCode, tolerance, lowSumBelow }`; `tolerance = null` - no active rule (`ruleCode = null`) or its tolerance is not a number, the sum is not compared and only versions without components
count in `deviatingVersions`. `IGasCompositionStore.FindRegistriesWithSumCheckAsync` reads the registries and the rule in one command. A changed
tolerance changes marks only: it writes nothing and recalculates nothing, an approved month stays as it is.
`lowSumBelow` is the optional parameter `incompleteBelow` of the same rule, 90 without it: a sum outside the tolerance and below it counts in `lowSumVersions`,
"probably incomplete". A save refuses one that is not above 0 and below `target`. `GET /api/v1/registries/{code}/definition` says of which sum the
limit is read, in `incompleteSum: { child, field, target }` (`null` - of none): the form of a rule offers it only there.

A month calculated with such a composition (F166): the run notes which of them a methodology really read and stores them as `calc.CalculationIssue` of
the kind `CompositionSum` (`StepCode` - the entry of the registry of cases, `*` - the ones above 20 of a table; `ErrorCode` - the sum; `AffectedCount` -
how many the entry stands for). `GET /api/v1/documents/{id}/calculation-issues` returns them apart from `items`, once per month and composition:
`compositions: [{ periodKey, caseEntryId, sum, count, streamName, caseName, validFrom }]`; the names only with `GasComposition.View`
(`IGasCompositionStore.ListCaseNamesAsync`, one command). A warning, it refuses nothing.

A number that was given although the registry entry that owns the rows is not in force, or none is chosen (F400): the run stores one
`calc.CalculationIssue` of the kind `RegistryNote` for each table and note (`StepCode` - the note, `AffectedCount` - the rows). The same endpoint
returns them apart: `notes: [{ periodKey, note, tableCode, sheetCopyId, rows }]`, only of tables the reader sees, and counts them nowhere. All this only
while the switch `Calculation:HiddenGivesReason` is on: off, a run stores none, and those stored before are not returned. The preview of a script returns the same names in `rows[].notes`.

```csharp
// src/Ecr.Application/Ports/IFlertSyncStatusReader.cs
public interface IFlertCompositionSyncJob : IBackgroundJob;

public interface IFlertSyncStatusReader
{
    public Task<FlertSyncStatusDto> ReadAsync(CancellationToken ct);
}
```

```csharp
// src/Ecr.Application/Ports/IBackgroundJobScheduler.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Планувальник фонових задач. Порт існує, щоб заміна реалізації
/// (Quartz ↔ Hangfire) коштувала день, а не рефакторинг (D-09): допустимість
/// LGPL — відкрите питання до ІБ.
/// </summary>
public interface IBackgroundJobScheduler
{
    /// <summary>Ставить задачу в чергу негайно.</summary>
    public Task<string> EnqueueAsync<TJob>(object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>Планує задачу за cron-виразом.</summary>
    public Task ScheduleAsync<TJob>(string cronExpression, object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>
    /// Знімає періодичну задачу за тим самим ключем (тип + payload), яким її
    /// поставив ScheduleAsync; false — такої не було. Cron у ключ не входить,
    /// тож повторний ScheduleAsync з новим cron розклад ЗАМІНЮЄ (ФВ-14.3).
    /// </summary>
    public Task<bool> UnscheduleAsync<TJob>(object? payload, CancellationToken ct) where TJob : IBackgroundJob;

    /// <summary>
    /// Перевіряє cron Quartz: 6 полів (секунди хвилини години день місяць
    /// день-тижня) + необов'язковий рік, напр. «0 15 2 * * ?». Unix-cron із
    /// 5 полів не приймається. ScheduleAsync з невалідним виразом кидає
    /// ArgumentException до звернення до планувальника.
    /// </summary>
    public bool IsValidCron(string expression, out string? error);

    /// <summary>Скасовує задачу.</summary>
    public Task CancelAsync(string jobId, CancellationToken ct);

    /// <summary>Стан виконання для UI прогресу.</summary>
    public Task<JobStatus> GetStatusAsync(string jobId, CancellationToken ct);

    /// <summary>
    /// «Виконати ПІСЛЯ» на ціль без витіснення (HSE301 A4): ключ цілі той самий, що в
    /// EnqueueExclusiveAsync, але Running не переривається. Database — Queued позаду
    /// Running, наявна Queued поглинає постановку; Quartz — наявна задача на ціль у
    /// цьому планувальнику (у черзі чи виконується) повертається, нова не ставиться;
    /// злиття з виконуваною — після її завершення одна перепостановка з останнім payload.
    /// Повертає JobId задачі, що виконає роботу.
    /// </summary>
    public Task<string> EnqueueCoalescedAsync<TJob>(
        string targetKey, object? payload, CancellationToken ct, int? createdByUserId = null)
        where TJob : IBackgroundJob;
}

/// <summary>Фонова задача.</summary>
public interface IBackgroundJob
{
    /// <summary>Виконує задачу. Має бути ідемпотентною і відновлюваною.</summary>
    public Task ExecuteAsync(object? payload, IJobProgress progress, CancellationToken ct);
}

/// <summary>Канал прогресу для довгих операцій (усе довше ~5 с — у фон).</summary>
public interface IJobProgress
{
    public Task ReportAsync(int percent, string? message, CancellationToken ct);
}

/// <summary>Стан фонової задачі. Поля після Error — BE-08.</summary>
public sealed record JobStatus(
    string JobId, string State, int Percent, string? Message, string? Error,
    int? Attempt = null, string? CorrelationId = null, int? MaxAttempts = null,
    DateTime? CreatedAt = null, string? ErrorCode = null, long? DocumentId = null);

/// <summary>
/// Маркер задачі перерахунку.
/// </summary>
/// <remarks>
/// ⚠ Потрібен тому, що <see cref="IBackgroundJobScheduler.EnqueueAsync{TJob}"/>
/// обмежений <c>where TJob : IBackgroundJob</c>, а конкретні задачі живуть в
/// <c>Ecr.Infrastructure</c>, якого <c>Ecr.Application</c> не бачить і бачити
/// не має. Маркер дає use-case назвати задачу, не знаючи її реалізації.
/// </remarks>
public interface IRecalculationJob : IBackgroundJob;
```

```csharp
// src/Ecr.Application/Ports/ISqlCapabilities.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Можливості СУБД, визначені при старті (АРХ-7). Редакція впливає <b>лише</b>
/// на операційні стратегії — ніколи на модель даних, семантику чи числа.
/// Тому в бізнес-коді звертатися сюди заборонено: тільки обслуговування
/// індексів, планувальник і <c>ArchiveJob</c>.
/// </summary>
public interface ISqlCapabilities
{
    public SqlEditionMode EffectiveMode { get; }
    public string EditionName { get; }
    public int ProductMajorVersion { get; }
    public bool IsReadCommittedSnapshotOn { get; }

    /// <summary>Перебудова індексів без блокування (<c>ONLINE = ON</c>).</summary>
    public bool SupportsOnlineIndexRebuild { get; }

    /// <summary>Resource Governor для ізоляції фонових задач від інтерактивного піку.</summary>
    public bool SupportsResourceGovernor { get; }

    /// <summary>Розмір батча архівації, підібраний під редакцію.</summary>
    public int ArchiveBatchSize { get; }
}
```

```csharp
// src/Ecr.Application/Ports/IUnitOfWork.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Транзакційна межа. Довгі транзакції заборонені (D-29): архівація, міграція
/// документа і масовий імпорт виконуються батчами з окремим commit — інакше
/// version store під RCSI росте необмежено.
/// </summary>
public interface IUnitOfWork
{
    public Task<int> SaveChangesAsync(CancellationToken ct);
    public Task<IAsyncDisposable> BeginTransactionAsync(CancellationToken ct);
}
```

```csharp
// src/Ecr.Application/Ports/IRecalcCommandTimeout.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Піднімає таймаут SQL-команд поточного scope до стелі перерахунку
/// (<c>Database:RecalcCommandTimeoutSeconds</c>, 180 с). Викликається задачею
/// перерахунку й кожною гілкою оркестратора у власному scope.
/// </summary>
public interface IRecalcCommandTimeout
{
    public void Apply();
}
```

```csharp
// src/Ecr.Application/Ports/IUiStringCatalog.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Каталог рядків інтерфейсу (<c>ФВ-14.9</c>, <c>D-95</c>). Тут живуть і підписи
/// UI, і тексти помилок під ключами <c>err.&lt;код&gt;</c> (<c>ФВ-14.9a</c>,
/// <c>D-111</c>) — механізм локалізації один, не два.
/// </summary>
public interface IUiStringCatalog
{
    /// <summary>
    /// Весь каталог мови плюс версія для <c>ETag</c>. Відсутній ключ у мові
    /// підмінюється мовою за замовчуванням; ключа немає ніде — повертається
    /// сам ключ. Одна забута локалізація не має ламати екран.
    /// </summary>
    public Task<UiStringCatalog> GetAsync(string languageCode, CancellationToken ct);

    /// <summary>Поточна версія каталогу. Змінюється будь-яким записом.</summary>
    public Task<int> GetRevisionAsync(CancellationToken ct);
}

/// <param name="LanguageCode">Мова зрізу.</param>
/// <param name="Revision">Версія каталогу; слугує <c>ETag</c>.</param>
/// <param name="Strings">Ключ → текст, уже з розгорнутим fallback.</param>
public sealed record UiStringCatalog(
    string LanguageCode,
    int Revision,
    IReadOnlyDictionary<string, string> Strings);
```

```csharp
// src/Ecr.Application/Ports/ISimulationService.cs

using Ecr.Application.Security;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Симуляція «очима користувача» (<c>ФВ-6.16a</c>, <c>D-96</c>).
/// **Лише читання**: будь-який запис під нею відхиляється з
/// <see cref="EditDenyReason.SimulationReadOnly"/> незалежно від прав суб'єкта.
/// </summary>
public interface ISimulationService
{
    /// <summary>
    /// Починає сеанс і **одразу** пише <c>aud.SimulationSession</c>. Без
    /// запису «подивитися очима» стало б способом безслідно переглянути чужі
    /// дані, тому запис не відкладається і не батчиться.
    /// </summary>
    public Task<long> StartAsync(int actorUserId, int subjectUserId, string reason, CancellationToken ct);

    public Task EndAsync(long sessionId, CancellationToken ct);

    /// <summary>
    /// Профіль суб'єкта для активного сеансу. **Не кешується** (`ФВ-6.16a` п. 4):
    /// покладений під ключ суб'єкта, він дістався б справжньому користувачеві
    /// з прапорцем <c>IsSimulation</c>. Симуляція рідкісна — перебудова дешева.
    /// </summary>
    public Task<AccessProfile> BuildProfileAsync(long sessionId, CancellationToken ct);
}
```

```csharp
// src/Ecr.Application/Ports/IOrphanScanner.cs
namespace Ecr.Application.Ports;

/// <summary>
/// Обчислення ознаки <c>doc.TableRow.IsOrphaned</c> (<c>ФВ-8.13a</c>,
/// <c>D-98</c>). Викликається з нічної перевірки інваріантів (<c>ФВ-7.7</c>)
/// і при зміні вікна дії запису реєстру — **ніколи при читанні зрізу**:
/// перевірка чинності на кожен рядок зруйнувала б бюджет 400 мс.
/// </summary>
public interface IOrphanScanner
{
    /// <summary>Повний прохід. Повертає кількість змінених рядків.</summary>
    public Task<int> ScanAllAsync(CancellationToken ct);

    /// <summary>
    /// Точковий перерахунок після зміни вікна дії запису. **Знімає** ознаку
    /// так само, як ставить: інакше виправлення довідника не розблокувало б
    /// <c>Submit</c>.
    /// </summary>
    public Task<int> RescanForEntryAsync(long registryEntryId, CancellationToken ct);
}
```

---



> Тип живе в `Ecr.Expressions`, а не в `Ecr.Application`: він належить рушієві виразів, а порт лише його повертає.

```csharp
// src/Ecr.Expressions/Evaluation/EvaluationResult.cs
using Ecr.Expressions.Parsing;

namespace Ecr.Expressions.Evaluation;

/// <summary>
/// Результат обчислення виразу: значення плюс діагностики.
/// </summary>
/// <remarks>
/// ⚠ <b>Q-014, обґрунтування — тверде.</b> Файл оголошений у дереві
/// `05-skeleton.md` §1, але секції з вмістом у `05d` немає (Q-015). Форма
/// виведена з <c>FormulaEngine.Evaluate</c>, чий <c>TODO</c> каже дослівно:
/// «делегувати evaluator; <b>загорнути результат і діагностики</b>».
/// <c>Evaluator.Evaluate</c> повертає <see cref="ExpressionValue"/>, а
/// діагностики в пакеті мають рівно один тип —
/// <see cref="ExpressionDiagnostic"/> (02b §11).
///
/// Помилка обчислення — це <b>значення</b> всередині
/// <see cref="ExpressionValue"/> (<c>#DIV/0</c>, <c>#REF</c>, <c>#VALUE</c>,
/// <c>#UNIT</c>, <c>#CYCLE</c>), а не запис у <see cref="Diagnostics"/>:
/// одна зіпсована комірка не валить перерахунок таблиці (02b §6.4).
/// У <see cref="Diagnostics"/> потрапляє те, що стосується <b>виразу</b>, а не
/// його значення — нерезолвлене посилання, невідома функція.
/// </remarks>
/// <param name="Value">Обчислене значення; може бути <c>null</c>-значенням або помилкою.</param>
/// <param name="Diagnostics">Діагностики виразу; порожній список — усе гаразд.</param>
public sealed record EvaluationResult(
    ExpressionValue Value,
    IReadOnlyList<ExpressionDiagnostic> Diagnostics);
```

> Уведений за `Q-018` (варіант B) — щоб `Ecr.Calculations` не залежав від EF Core.

```csharp
// src/Ecr.Application/Ports/IMethodologyStore.cs

using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання конфігурації методологій зі сховища.
/// </summary>
/// <remarks>
/// ⚠ <b>Порт уведений за рішенням Q-018 (варіант B).</b> До цього
/// <c>Ecr.Calculations.MethodologyResolver</c> був типізований напряму на
/// <c>Ecr.Infrastructure.Persistence.EcrDbContext</c>, чого не передбачає
/// <c>05-skeleton.md</c> §4. Порт лишає <b>логіку</b> підбору версії і
/// зіставлення рядків у <c>Ecr.Calculations</c>, а сховище — в
/// <c>Ecr.Infrastructure</c>: інакше проєкт, у якому живуть числа викидів,
/// неможливо було б протестувати без бази.
/// </remarks>
public interface IMethodologyStore
{
    /// <summary>
    /// Опубліковані версії методології. Вибір чинної на дату робить викликач:
    /// правило «максимальний <c>EffectiveFrom</c> ≤ дата» — це домен, не сховище.
    /// </summary>
    public Task<IReadOnlyList<MethodologyVersion>> GetPublishedVersionsAsync(int methodologyId, CancellationToken ct);

    /// <summary>Активні правила прив'язки версії, впорядковані за <c>Priority</c>.</summary>
    public Task<IReadOnlyList<MethodologyRule>> GetRulesAsync(int methodologyVersionId, CancellationToken ct);

    /// <summary>Формули версії в порядку обчислення.</summary>
    public Task<IReadOnlyList<MethodologyFormula>> GetFormulasAsync(int methodologyVersionId, CancellationToken ct);

    /// <summary>Речовини версії: для кожної рахуються власні виходи.</summary>
    public Task<IReadOnlyList<MethodologySubstance>> GetSubstancesAsync(int methodologyVersionId, CancellationToken ct);

    /// <summary>Оголошені виходи версії — з обов'язковими одиницями (ФВ-16.6).</summary>
    public Task<IReadOnlyList<MethodologyOutput>> GetOutputsAsync(int methodologyVersionId, CancellationToken ct);
}
```

> Уведений за `Q-018`. Віддає **кандидатів**, а не значення: вибір за категорією, речовиною і датою — правило предметної області (`ФВ-16.5`), і воно лишається в `Ecr.Calculations`.

```csharp
// src/Ecr.Application/Ports/IConstantStore.cs

using Ecr.Domain.Entities.Calculations;

namespace Ecr.Application.Ports;

/// <summary>
/// Читання констант методології зі сховища.
/// </summary>
/// <remarks>
/// ⚠ <b>Порт уведений за рішенням Q-018 (варіант B).</b>
/// Порт віддає <b>кандидатів</b>, а не готове значення: звуження за категорією
/// і речовиною та вибір темпорального інтервалу — це правила предметної
/// області (ФВ-16.5), і живуть вони в
/// <c>Ecr.Calculations.ConstantResolver</c>. Зокрема правило «кілька кандидатів
/// на одну дату — помилка конфігурації, а не привід узяти перший» неможливо
/// перевірити, якщо сховище вже вибрало один запис.
/// </remarks>
public interface IConstantStore
{
    /// <summary>
    /// Усі константи версії з цим кодом — разом із темпоральними варіантами
    /// та варіантами за категорією і речовиною.
    /// </summary>
    public Task<IReadOnlyList<MethodologyConstant>> GetCandidatesAsync(
        int methodologyVersionId, string code, CancellationToken ct);
}
```

> Уведений за `Q-018`. Пише лише в `calc.CalculationResult` і `calc.CalculationStep`; у `doc.CellValue` результати методологій не потрапляють ніколи (`D-69`).

```csharp
// src/Ecr.Application/Ports/ICalculationResultStore.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// Запис результатів прогону розрахунку.
/// </summary>
/// <remarks>
/// ⚠ <b>Порт уведений за рішенням Q-018 (варіант B).</b> До цього
/// <c>Ecr.Calculations.CalculationOutputWriter</c> був типізований напряму на
/// <c>EcrDbContext</c> і <c>BulkCellLoader</c>.
///
/// Пише <b>тільки</b> в <c>calc.CalculationResult</c> і <c>calc.CalculationStep</c>.
/// У <c>doc.CellValue</c> результати методологій не потрапляють ніколи (D-69):
/// інакше нічний перерахунок писав би десятки мільйонів рядків у партиції
/// документів і роздував <c>aud.CellChange</c>.
/// </remarks>
public interface ICalculationResultStore
{
    /// <summary>
    /// Резервує діапазон ідентифікаторів із <c>calc.CalculationResultSeq</c>
    /// одним викликом <c>sp_sequence_get_range</c>.
    /// </summary>
    public Task<long> ReserveResultIdRangeAsync(int count, CancellationToken ct);

    /// <summary>
    /// Пише результати пакетно (<c>SqlBulkCopy</c>). <c>SaveChanges</c> у циклі
    /// заборонений: бюджет річного перерахунку — 10 хвилин (ПРД-13).
    /// </summary>
    public Task WriteResultsAsync(long calculationRunId, IReadOnlyList<CalculationOutput> outputs, CancellationToken ct);

    /// <summary>
    /// Пише трейс — лише те, що передбачає <paramref name="traceLevel"/>.
    /// Керуємо тим, <b>що</b> пишемо, а не скільки зберігаємо (ЗБР-3).
    /// </summary>
    public Task WriteTraceAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs,
        TraceLevel traceLevel, CancellationToken ct);

    /// <summary>Інвалідує залежні зрізи <c>rpt.*</c> після завершення прогону.</summary>
    public Task InvalidateReportSnapshotsAsync(long calculationRunId, CancellationToken ct);

    /// <summary>Числа <b>актуального</b> прогону для документа й періоду (`W6`).</summary>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentAsync(
        long documentId, int periodKey, CancellationToken ct);
}
```

> Уведений за директивою №09, `W6`. Прив'язку результату методології до колонки
> документа (`cfg.CalculationBinding`, `D-69`) доти не створювало **ніщо** — ні
> обробник, ні контролер, ні тест, — і наслідок був повністю мовчазний:
> `RecalculationJob.BindingsAsync` віддавав порожній перелік, оркестратор
> одразу повертав порожній профіль, задача завершувалася `Succeeded` і не
> рахувала нічого. Порожній набір прив'язок помилкою не є, тож ані стан задачі,
> ані журнал про це не казали.
>
> ⛔ Порт окремий від `IMethodologyDraftStore`, і межа тут за ВЛАСНИКОМ, а не за
> зручністю: усе, що вміє той порт, належить ВЕРСІЇ методології і живе в схемі
> `calc`, а прив'язка належить ШАБЛОНУ — вона посилається на `cfg.ColumnDef`,
> переживає всі версії методології одразу (ключ `MethodologyId`, не
> `MethodologyVersionId`) і клонуванням версії не копіюється взагалі.

```csharp
// src/Ecr.Application/Ports/ICurrentResultFilterReader.cs  (Q-17, наборове читання зрізу API)
public interface ICurrentResultFilterReader
{
    /// <summary>Те саме, що ReadCurrentAsync, звужене до кодів виходів, версій методологій і екземплярів таблиць зрізу.</summary>
    public Task<IReadOnlyList<CalculationResultRow>> ReadCurrentMatchingAsync(
        long documentId, int periodKey, CurrentResultFilter filter, CancellationToken ct);
}

public sealed record CurrentResultFilter(
    IReadOnlyCollection<long> TableInstanceIds,
    IReadOnlyCollection<string> OutputCodes,
    IReadOnlyCollection<int> MethodologyVersionIds);
```

> Q-17 (2026-10-28): `CalculationResultStore` реалізує обидва порти. `CalculatedCellOverlay` бере звужене
> читання, якщо порт його вміє; тест-подвійник лише `ICalculationResultStore` читається повністю, як і раніше.
> Фільтр - надмножина того, що вибирає накладення (воно повторює точну умову), тож значення комірок не змінюються;
> стеля 50 000 тепер діє на відфільтрований набір (документ з багатьма чужими числами більше не дає 422 на зрізі).

```csharp
// src/Ecr.Application/Ports/IScriptRuntimeStore.cs  (MS, METHODOLOGY-SCRIPT-PLAN §13.1, §13.9)
public interface IScriptRuntimeStore
{
    // коди шаблонів за версіями шаблонів (для rows from Шаблон.Таблиця)
    public Task<IReadOnlyDictionary<int, string>> GetTemplateCodesAsync(IReadOnlyCollection<int> templateVersionIds, CancellationToken ct);

    // коди таблиць, які читають опубліковані версії-скрипти методологій (calc.MethodologyReadTable)
    public Task<IReadOnlyList<string>> GetReadTableCodesAsync(IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    // транзитивні замикання за calc.MethodologyDependency: до джерел результатів і до читачів результатів
    public Task<IReadOnlyList<int>> GetSourceClosureAsync(IReadOnlyCollection<int> methodologyIds, CancellationToken ct);
    public Task<IReadOnlyList<int>> GetReaderClosureAsync(IReadOnlyCollection<int> methodologyIds, CancellationToken ct);

    // читачі таблиць (код таблиці + методологія) і всі ребра залежностей — для перерахунку (RecalculationJob.BindingsAsync)
    public Task<IReadOnlyList<ReadTableReader>> GetReadersOfTablesAsync(IReadOnlyCollection<string> tableCodes, CancellationToken ct);
    public Task<IReadOnlyList<MethodologyEdge>> GetDependencyEdgesAsync(CancellationToken ct);

    // таблиці, до яких активно прив'язані виходи методологій
    public Task<IReadOnlyList<int>> GetBoundTableDefIdsAsync(IReadOnlyCollection<int> methodologyIds, CancellationToken ct);
}
```

> MS: порт для рушія скриптів і застарілості (нова таблиця `calc.MethodologyReadTable`, ребра `calc.MethodologyDependency`).
> `ICalculationResultStore.ReadRunAsync` читає результати КОНКРЕТНОГО прогону (методологія-читач бачить результат
> джерела з того самого прогону); реалізація за замовчуванням порожня.

```csharp
// src/Ecr.Application/Ports/ICalculationResultStore.cs  (H20: a recalculation that gives the same numbers writes none)
// Default implementations compare nothing: every run then writes its rows, as before.
public Task CompareWithPresentAsync(long calculationRunId, long presentRunId, CancellationToken ct);
public Task<bool> KeepUnchangedAsync(long calculationRunId, IReadOnlyList<CalculationOutput> outputs, TraceLevel traceLevel, CancellationToken ct);
public Task<bool> SettleUnchangedAsync(long calculationRunId, Func<CancellationToken, Task<bool>> mayStay, CancellationToken ct);
public Task<long?> PresentRunOfAsync(long calculationRunId, CancellationToken ct);
```

> H20: all rows the same - the present run stays with the moments, the author and the profile of the new one, and the row of the new run is
> removed. The profile then names the last calculation (`confirmedRun`); months are compared with each other by
> `ModuleProfile.LastCalculationOf`, never by the number of the run alone. The present run is left as it is, and everything is written as before,
> when a sheet of the month is submitted or approved, a decision was made since its last calculation, another run of the month was made since, the
> state of the sources differs, or the month has more rows than are compared.

```csharp
// src/Ecr.Application/Ports/ICalculationYearReader.cs  (CALC-RESULTS: «Calculation results» — усі місяці року)
public interface ICalculationYearReader
{
    /// <summary>Числа актуальних прогонів і розраховані комірки формул шаблону за періоди року одним набором запитів.</summary>
    public Task<CalculationYearFacts> ReadYearAsync(CalculationYearReadRequest request, CancellationToken ct);

    /// <summary>Рядки екземплярів (господарі чисел до D-401 у режимі однієї таблиці чи зведення).</summary>
    public Task<IReadOnlyList<YearRow>> ReadRowsAsync(
        IReadOnlyList<int> periodKeys, IReadOnlyCollection<long> tableInstanceIds, CancellationToken ct);
}

// CalculationYearReadRequest(DocumentId, PeriodKeys, TableInstanceIds, LabelColumnIds, IncludeRows, SliceResults, Aggregate)
```

> CALC-RESULTS (2026-11-11): `CalculationResultStore` реалізує й цей порт — правило актуального прогону (власний
> документний прогін періоду перед проєктним) одне на обидва читання (`EffectiveRuns`). Стеля — 50 000 × кількість
> періодів, понад неї — `ECR-CALC-0422` `resultsTooLarge`, як і для одного періоду. Архівні періоди (P6): рядки, підписи, формули — з `arc.*`, числа — зі знімка.
>
> ✎ 2026-11-11, сторінковий огляд (перф, CalculationYearPerfTests): факти читаються в одному з трьох обсягів —
> **увесь документ зі значеннями** (експорт), **зведення** (`Aggregate`: SQL групує числа й комірки формул до виходу з
> маскою місяців `MAX(CASE …)`, без значень, рядків і підписів; підписи — лише для пошуку) і **одна таблиця**
> (`SliceResults`: числа лише її екземплярів і без екземпляра, рядки/підписи/формули — лише її). Ключі чисел усього
> документа (`ResultKeys`, агрегат) читаються завжди: з них — прогін місяця, стеля і стан місяця для вузького читача,
> однакові для зведення й будь-якої сторінки. Рядки, підписи й комірки формул — `FORCESEEK` по `UQ_TableRow_Key`
> (PeriodKey, TableInstanceId), `PK_CellValue` (PeriodKey, TableRowId), `UQ_TableInstance` (PeriodKey, DocumentId) +
> `LOOP JOIN`: ціна від розміру документа/таблиці, а не партиції (без підказки оптимізатор переглядав усі рядки
> партиції). Ведуча таблиця кожного запиту несе `PeriodKey IN (…)`, вкладені пошуки — рівність PeriodKey.
> ~~Індексів не змінено. ⚠ Відкрите: `IsCalculated` не в ключі жодного індексу комірок — рядок читає всі свої комірки;
> `IX_CalculationResult_DocRun` не має `Kind` і `TableInstanceId` у ключі — сторінка таблиці читає всі числа документа
> (агрегат ~40 мс, значення ~250 мс на 240 тис. чисел). Обидва — кандидати на індекс за окремим рішенням (міграція).~~
> ✎ 2026-11-12, CRY01 (індекси дозволені рішенням людини 28.10 «перф — індекси дозволені»): ключ
> `IX_CalculationResult_DocRun` — `(DocumentId, PeriodKey, CalculationRunId, Kind, TableInstanceId)` (✎ 2026-12-28: до того першим був `PeriodKey`)
> (`07-partition-tables.sql`); числа сторінки — LOOP-пошук від пар (період, прогін) до екземплярів сторінки (синтетика:
> 3 671 → 768 читань). Ключі й числа — сирим SQL з переліками-літералами: параметризовані `IN (@p…)` EF давали пошук
> лише за `PeriodKey` по всіх партиціях із `DocumentId` залишковим фільтром. Рядки комірок формул і підписів —
> `IX_TableRow_Live` (без key lookup за `IsDeleted`: читання `doc.TableRow` в агрегаті 498 тис. → 2.7 тис.).
> ⚠ Відкрите: `IsCalculated` у ключі комірок — фільтрований `IX_CellValue_Calc (PeriodKey, TableDefId, TableRowId,
> ColumnDefId) INCLUDE (ValueNumeric, IsEmpty) WHERE IsCalculated = 1` дає агрегату 1.01 млн → 5.1 тис. читань, але
> запис розрахованих комірок дорожчає на 21–25 % (заміри CRY01) — чекає рішення координатора.
> ✎ 2026-11-12, CRY03 (рішення координатора, «варіант 1»): числова частина зведення — ключі чисел, агрегат виходів
> із маскою місяців, числа без екземпляра — береться з кешу процесу `CalculationYearResultsCache` (власний
> `MemoryCache`, стеля 500 тис. рядків фактів, ковзний строк 10 хв). Ключ — документ, періоди, актуальні прогони
> КОЖНОГО періоду і SHA-256 відбитка екземплярів документа (PeriodKey, Id, TableDefId, SheetCopyId; один пошук
> `UQ_TableInstance`): числа актуального прогону не змінюються (нові — новий прогін, новий Id), а з'єднання з
> екземплярами міняє лише перенесення версії чи склад аркушів — обидва міняють ключ, тож інвалідації немає, ціна
> запису 0. У кеші — сирі факти ДО звуження: права перевіряє обробник до читання, звужує будівник після, для кожного
> читача окремо. Комірки формул, сторінки й експорт — наживо (CRY02 «острови» відкинуто: без виграшу в часі, грант пам'яті 198 МБ проти 43 МБ). Тести: `CalculationYearSummaryCacheTests`.
>
> **API (замість одного `GET …/calculation-results/year`, що на документі Land важив 9.17 МБ):**
> `GET …/year/summary?year=&q=&sheet=&methodology=&substance=&problems=` — місяці, таблиці (`key`, аркуш, `rows`,
> `matched`, `problems`), варіанти фільтрів (`methodologies`, `substances`, `hasFormulas`), `totalRows`/`matchedRows`/
> `problemRows`, `freshnessHidden`; жодного числа. `GET …/year/rows?year=&table=<key>&cursor=&limit=` (+ ті самі
> фільтри) — сторінка виходів однієї таблиці (типово 200, найбільше 1000): 12 значень масивом, стани рядком із 12
> літер, сума за рік; обладнання, методології, речовини, одиниці й колонки — лише ті, на які посилаються рядки
> сторінки; `nextCursor` — курсор наступної сторінки (`null` — остання). Ключ таблиці — `TableDefId`,
> `TableDefId~SheetCopyId` або `0` (числа без таблиці); інша форма, `limit` поза 1…1000, `q` довший за 200 —
> `ECR-REQ-0422`. **Курсор** (`CalculationYearCursor`, непрозорий base64url) — позиція плюс відбиток (SHA-256)
> ідентифікаторів УСІХ уже виданих рядків: рядки впорядковуються в пам'яті за порядковим номером рядка документа,
> якого в ідентифікаторі немає, тож keyset неможливий, а голий зсув на змінному наборі пропускав би чи повторював
> рядки. Зіпсований курсор — 422 (`reason = cursorInvalid`); курсор, виданий до перерахунку, з іншою таблицею чи
> іншими фільтрами (набір перед позицією інший) — 422 (`reason = cursorStale`), і клієнт читає таблицю з першої
> сторінки. Зміни ПІСЛЯ позиції курсор не ламають. Фільтри — одне правило (`CalculationYearFilter`) для зведення,
> сторінок і експорту; пошук — назва обладнання будь-якою мовою, IDCode, ключ рядка, без регістру. ⛔ Таблиця, якої
> читач не бачить (Deny), у зведенні відсутня, а її сторінка — 200 із `total = 0` (як таблиця без виходів, без оракула
> існування). Ідентифікатор виходу будується з ключа таблиці (не індексу), тож однаковий у зведенні, на сторінці й в
> експорті. Значення — без хвостових нулів масштабу (`"2.5"`, не `"2.5000000000000000"`). Експорт «як відфільтровано»
> передає фільтри (`filtered`, `query`, `sheet`, `methodology`, `substance`, `problemsOnly`), а не перелік
> ідентифікаторів: екран тримає лише завантажені сторінки. Сума за рік рахується на сервері з тих самих значень, ПІСЛЯ
> звуження доступу по місяцях (SQL-`SUM` додав би місяці, сховані від вузького читача).

```csharp
// src/Ecr.Application/Ports/ICalculationBindingStore.cs

using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Ports;

public interface ICalculationBindingStore
{
    /// <summary>Прив'язка за трійкою <c>UQ_CalculationBinding</c>; відстежувана.</summary>
    public Task<CalculationBinding?> FindAsync(
        int columnDefId, int methodologyId, string outputCode, CancellationToken ct);

    /// <summary>Усі прив'язки методології, включно з вимкненими.</summary>
    public Task<IReadOnlyList<CalculationBinding>> ListAsync(
        int methodologyId, CancellationToken ct);

    /// <summary>Таблиця колонки; <c>TableDefId</c> прив'язки виводиться, а не приймається.</summary>
    public Task<int?> FindTableOfColumnAsync(int columnDefId, CancellationToken ct);

    /// <summary>Every lookup column of the tables with its registry, and whether it has a default value (fx-registry-use-complete).</summary>
    public Task<IReadOnlyList<LookupColumn>> ListLookupColumnsAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    /// <summary>Ставить прив'язку в чергу на вставку; зберігає <c>IUnitOfWork</c>.</summary>
    public void Add(CalculationBinding binding);
}
```

> Уведений за `Q-018` — щоб `Ecr.Adapters.PiAf` не залежав від EF Core. Джерело істини про покриття — `itg.CollectionCoverage`, а не `Watermark` (`ER-I-03`).

```csharp
// src/Ecr.Application/Ports/ICollectionStore.cs

using Ecr.Domain.Entities.External;

namespace Ecr.Application.Ports;

/// <summary>
/// Стан і результати збору із зовнішніх джерел.
/// </summary>
/// <remarks>
/// ⚠ <b>Порт уведений за рішенням Q-018 (варіант B).</b> До цього
/// <c>Ecr.Adapters.PiAf.CollectionRunner</c> і <c>CatchUpPlanner</c> були
/// типізовані напряму на <c>EcrDbContext</c>, хоча <c>05-skeleton.md</c> §4
/// дозволяє адаптерам знати лише <c>Domain</c> і <c>Application</c>.
///
/// Джерело істини щодо того, за які інтервали дані вже є, — це
/// <c>itg.CollectionCoverage</c>, а не <c>Watermark</c> у розкладі:
/// watermark — оптимізація, а не стан, і його втрата не має коштувати даних
/// (ER-I-03).
/// </remarks>
public interface ICollectionStore
{
    /// <summary>Сутність джерела; <c>null</c>, якщо її немає або вона вимкнена.</summary>
    public Task<SourceEntity?> FindSourceEntityAsync(int sourceEntityId, CancellationToken ct);

    /// <summary>Джерело — воно визначає транспорт. Вибір транспорту це налаштування, не гілка коду (ФВ-11.2).</summary>
    public Task<DataSource?> FindDataSourceAsync(int dataSourceId, CancellationToken ct);

    /// <summary>Створює <c>itg.CollectionRun</c> і повертає його ідентифікатор.</summary>
    public Task<long> StartRunAsync(
        int sourceEntityId, DateTime fromUtc, DateTime toUtc,
        bool isCatchUp, int? triggeredByUserId, CancellationToken ct);

    /// <summary>Завершує прогін. Відмова джерела — теж завершення, зі статусом і кодом.</summary>
    public Task FinishRunAsync(
        long collectionRunId, string status, int pointsRetrieved,
        string? errorMessage, CancellationToken ct);

    /// <summary>
    /// Upsert точок за природним ключем <c>(SourceEntityId, SourcePath, Timestamp)</c> —
    /// повторний запуск того самого діапазону не дублює даних (ФВ-11.3).
    /// Значення зберігаються <b>в одиниці джерела</b> (ФВ-16.9).
    /// </summary>
    /// <returns>Скільки точок фактично записано.</returns>
    public Task<int> UpsertRawPointsAsync(
        long collectionRunId, int sourceEntityId,
        IReadOnlyList<SourceDataPoint> points, CancellationToken ct);

    /// <summary>Записує покриті інтервали в <c>itg.CollectionCoverage</c>.</summary>
    public Task WriteCoverageAsync(
        long collectionRunId, int sourceEntityId,
        IReadOnlyList<TimeInterval> covered, CancellationToken ct);

    /// <summary>
    /// Покриті інтервали від <paramref name="notBefore"/> — основа для пошуку
    /// прогалин. Ознака здоров'я інтеграції — саме журнал покриття, а не тиша (ІНТ-3.3).
    /// </summary>
    public Task<IReadOnlyList<TimeInterval>> GetCoverageAsync(
        int sourceEntityId, DateTime notBefore, CancellationToken ct);
}
```

> ✎ огляд L #1312 MED-2: `ISourceElementKeyStore` (`src/Ecr.Application/Ports/ISourceElementKeyStore.cs`) — пам'ять власників адрес збору `ext.SourceElementKey` (адреса → ID елемента AF): `GetElementKeysAsync(sourceEntityId)`, `AddElementKeysAsync(sourceEntityId, keys)` (запис ідемпотентний, наявний не перезаписується). Реалізує `CollectionStore`; збирач бере його через `store is ISourceElementKeyStore` і передає власників у `ITemplateElementExpansionSource.ExpandTemplateAttributeElementsAsync(…, keyOwners, …)` — природний ключ сирої точки не переїжджає, коли в AF зʼявляється однойменний елемент.

---



> Уведений за `Q-032`: `R-B7` вимагає атомарного інкременту `PresentationRevision` одним statement із `OUTPUT`, а через `IRepository` це не виразити.

```csharp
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
    /// Чи існують документи, прив'язані до цієї версії.
    /// </summary>
    /// <remarks>
    /// Від відповіді залежить класифікація структурної зміни (ФВ-7.4):
    /// та сама зміна коду колонки без документів <c>Safe</c>, з документами —
    /// <c>Breaking</c> і відмова операції.
    /// </remarks>
    public Task<bool> HasDocumentsAsync(int templateVersionId, CancellationToken ct);
}
```

> Уведений за `Q-032`: `ICellStore` віддає **значення** комірок, а для звірки `baseVersion` потрібні **версії рядків** (`B04` §2.3). Розширювати `ICellStore` означало б змінити контракт.

```csharp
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
    /// Поточні версії рядків таблиці: <c>RowKey</c> → hex <c>rowversion</c>.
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
    /// Піднімає <c>ModifiedAt</c> зачеплених рядків.
    /// </summary>
    /// <remarks>
    /// ⚠ Саме це змінює <c>RowVersion</c>. Забути — означає зламати
    /// оптимістичне блокування <b>тихо</b>: наступний запис зі застарілою
    /// <c>baseVersion</c> пройде як коректний, і чужа правка зникне без сліду
    /// (B04 §2.4).
    /// </remarks>
    public Task TouchRowsAsync(IReadOnlyList<long> rowIds, DateTime utcNow, CancellationToken ct);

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
}

/// <summary>Ідентичність екземпляра таблиці.</summary>
/// <param name="TableInstanceId">Екземпляр.</param>
/// <param name="DocumentId">Документ, якому він належить.</param>
/// <param name="TableDefId">Опис таблиці.</param>
/// <param name="TemplateVersionId">Версія шаблону — ключ знімка метаданих.</param>
/// <param name="PeriodKey">Період екземпляра; він же ключ партиції.</param>
public sealed record TableInstanceRef(
    long TableInstanceId, long DocumentId, int TableDefId, int TemplateVersionId, int PeriodKey);
```

---

<a id="error-model"></a>

### Порти, додані етапами 1–5

> ⚠ Розділ не «дельта», а продовження переліку вище: ці порти з'явилися
> разом з етапами, і без них контракт описує систему, якої вже немає.
> Форма стисліша — оголошення без коментарів реалізації: повний текст із
> обґрунтуванням кожного рішення живе у файлі порту, і дублювати його
> дослівно означало б завести два джерела, які розійдуться.
>
> ⛔ Що перелік не відстане знову, стежить архітектурний тест
> `Кожен_порт_застосунку_названий_у_контракті`.

#### `IAuditReader`

Зміна комірки в журналі, як її бачить читач аудиту. Момент зміни в UTC. Звітний період. Документ. Ключ рядка — щоб журнал читався без join. Колонка. Старе значення. Нове значення. Автор — UserId, не SID (R-A2, D-86). Звідки зміна: правка, імпорт, перерахунок, міграція. Зміна в Grace або після Reopen (D-70). public sealed record CellChangeView( DateTime ChangedAt, int PeriodKey, long DocumentId, string RowKey, int ColumnDefId, string? OldValue, string? NewValue, int ChangedByUserId, string Origin, bool IsLateEdit); Читання аудиту. Журнал **тільки читається**: методів зміни тут немає і не буде — журнал, який можна відредагувати, не є доказом.

```csharp
public interface IAuditReader
{
    public interface IAuditReader
    public Task<PagedResult<CellChangeView>> ReadCellChangesAsync(
        CellChangeFilter filter, CursorRequest page, CancellationToken ct);
}
```

⚠ **`BE-03`.** Звуження журналу передається ЗАПИСОМ `CellChangeFilter`
(`From`, `To`, `DocumentId?`, `RowKey?`, `ColumnDefId?`, `ChangedByUserId?`,
`Origin?`, `LateOnly`), а не списком позиційних параметрів: чотири підряд
необов'язкові ідентифікатори, два з яких `int`, переставляються місцями мовчки
і дають журнал ЧУЖОЇ комірки.

⛔ Вікно `From`…`To` лишається **обов'язковим** — це поля запису, а не
необов'язкові параметри. `aud.CellChange` партиційована за `ChangedAt`, і
запит без меж іде по ВСІХ партиціях. Замір на 600 000 рядків у 24 місячних
партиціях (2026-09-19): вікно 92 дні — 4 партиції й 1 304 логічних читання;
той самий запит без вікна — 25 партицій і 10 346 читань. Фільтри `author`,
`origin`, `lateOnly` **не додають жодного читання** понад вікно (ті самі
4 партиції / 1 304 читання): вони звужують уже відсічений вікном набір.

⚠ **Два рівні доступу на `GET /api/v1/audit/cells`** (`D15-16`). Таблиця §9
називає `Security.ViewAudit` — це поріг ЗАГАЛЬНОГО журналу, і він не
змінився. Але коли фільтр задає ПОВНУ адресу однієї комірки
(`documentId` + `rowKey` + `columnDefId`), достатньо `Document.View` плюс
той самий грант на проєкт, що й для читання зрізу: питання «що було з ЦИМ
числом» — це питання про документ, який людина й так бачить. Роздавати
комплаєнс-право `Security.ViewAudit` заради вкладки History в інспекторі
комірки означало б віддати разом із нею наскрізний журнал по всіх проєктах.
Стеля вікна для однієї комірки — 13 місяців (396 днів) замість 92 днів;
для журналу стеля не послаблена.

The answer is `CellChangePage` (`items`, `nextCursor`, `totalCount`, `mayMissEntries`). `mayMissEntries = true`: some entries may be missing, because the
moves of the project to other template versions leave it open to which column they belong. `items[].periodKind` is the kind of period of the project
(`Monthly`, `Quarterly`, `Yearly`, `Custom`; `null` - not known): the reader names a quarter as a quarter by it.

#### `IAuditWriter`

Запис аудиту. Пакетний **навмисно**: окремий INSERT на кожну комірку не вкладається в бюджет збереження діапазону (300 мс на 100 комірок).

```csharp
public interface IAuditWriter
{
    public interface IAuditWriter
    public Task WriteCellChangesAsync(IReadOnlyList<CellChangeRecord> changes, CancellationToken ct);
    public Task WriteStructureChangeAsync(StructureChangeRecord change, CancellationToken ct);
    public Task WriteSecurityEventAsync(SecurityEventRecord evt, CancellationToken ct);
    public Task WritePublicationEventAsync(PublicationEventRecord evt, CancellationToken ct);
}
```

#### `IChangedCellMarkStore`

The cells of a submitted sheet that aren't the submitted ones any more, for the frame in the table (fx-source-changed-cells-in-grid):
stored cells from the journal, results of methodologies against the run of the submission, which the cleaning of runs keeps until the
decision. Every submitted month of a year sheet at once, each against its own submission. Two commands: a cheap mark, and the read itself
only when something has come since anybody asked. A binding with a rule adds the read of its rows as the grid sees them,
one per month for all tables. Of several who ask at the same moment one reads for all. A submitted number that isn't known for certain
(no results of that run, or a binding or a value its rule asks for changed since) is counted as not compared, never stated.

```csharp
public interface IChangedCellMarkStore
{
    Task<ChangedCells> ReadChangedCellsAsync(
        long documentId, long? sheetCopyId, IReadOnlyList<SubmittedMonthColumns> months, int window, CancellationToken ct);
}
```

#### `ISubmittedSheetChangeStore`

What changed in a submitted sheet since its submission (fx-submitted-sheet-source-data): the numbers the person who approves reads
before the decision. Every method is one command; the token of the list goes back with the approval (`ApproveSheetRequest.SeenChanges`),
and `409 err.ECR-DOC-0409.changedSinceSeen` with `count` refuses numbers not seen: cells of the sheet and results of methodologies.
A page looks at a limited number of records (`window`), so it has the same price whatever has changed; the count is exact when all
the records fit, otherwise the screen says «at least». A call from a cursor counts only the cells it returns: the total is of the first page.

```csharp
public interface ISubmittedSheetChangeStore
{
    Task<SubmittedSheetMark> ReadMarkAsync(SubmittedSheetScope scope, long knownResultNote, CancellationToken ct);
    Task<long> CountRecordsAsync(SubmittedSheetScope scope, CancellationToken ct);
    Task<SubmittedSheetCells> ReadCellsAsync(SubmittedSheetScope scope, int take, int window, JournalPosition? after, CancellationToken ct);
}
```

#### `IRowChangeAudit`

Журнал додавання й видалення рядків таблиць документа (`aud.RowChange`, `11-audit-tables.sql`): запис — у ТІЙ САМІЙ транзакції, що й зміна рядка (POST row, DELETE row, нові рядки PATCH і книги Excel); читання — третє джерело журналу аркуша (`SheetActivityQuery`, тег 2) з межами читання за видимими таблицями до `TOP`. Окремий порт, а не метод `IAuditWriter`, щоб обгортки того порту в тестах не мусили знати про новий журнал. `Action` 3 (`Restored`) зарезервовано — шляху відновлення рядка ще немає.

```csharp
public interface IRowChangeAudit
{
    public Task WriteRowChangesAsync(IReadOnlyList<RowChangeRecord> changes, CancellationToken ct);
    public Task<IReadOnlyList<RowChangeView>> ReadRowChangesAsync(
        RowChangeFilter filter, int take, (DateTime At, long Id)? after, CancellationToken ct);
}
```

#### `ICalculationRunner`

Виконавець прогону розрахунку.

```csharp
public interface ICalculationRunner
{
    public interface ICalculationRunner
    public Task<ModuleProfile> RunAsync(
}
```

#### `ICalculationTrigger`

Автоперерахунок документа за період після запису без людини (HSE301 A4, V-5 → `D-174`). Ставить `IRecalculationJob` з ціллю `doc{id}-p{period}` через `EnqueueCoalescedAsync` (без витіснення); закритий період і поданий аркуш — нуль задач. Викликати один раз на прогін, не в циклі.

```csharp
public interface ICalculationTrigger
{
    public Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct);
}
```

✎ P-1204-ISSUES-ONE-SOURCE (AC-3): `RequestAfterEditInPeriodAsync(documentId, periodKey, editedSheetDefIds, approverSheetDefIds, ct)` — автоперерахунок після правки в період, у який людина ЗАПИСАЛА: правку дозволено ⇒ перерахунок аркушів правки дозволено (`RecalculationWritePolicy.PermitsAfterEdit`). Відкритий період — звичайна ціль `doc{id}-p{period}-auto`; закритий — по задачі на аркуш правки (`doc{id}-p{period}-auto-s{sheet}`, payload `SheetDefId` + `AdminClosedPeriods`); інші закриті місяці не ставляться.

#### `IRecalculationRevalidation`

✎ P-1204-ISSUES-ONE-SOURCE (C2): після УСПІШНОГО `IRecalculationJob` документа — постановка тихої повторної перевірки перерахованих місяців, що вже мають збережену перевірку (`wf.ValidationResult`): задача `IRevalidateDocumentJob` (payload `RevalidateDocumentRequest`), ціль `doc{id}-p{місяць}-revalidate` зі злиттям — одна на документ і місяць, поза орендою перерахунку; під системним актором, даних не змінює.

```csharp
public interface IRecalculationRevalidation
{
    public Task<int> RevalidateAsync(IReadOnlyDictionary<long, int[]> periodsByDocument, CancellationToken ct);
}
```

#### `ICellPatcher`

Запис комірок від імені інтеграції (D-118).

```csharp
public interface ICellPatcher
{
    public interface ICellPatcher
    public Task<IntegrationWriteResult> ApplyIntegrationAsync(
    public interface ICoverageJournal
    public Task RecordAsync(
}
```

#### `ICollectionRunner`

Виконавець збору із зовнішнього джерела.

```csharp
public interface ICollectionRunner
{
    public interface ICollectionRunner
    public Task<CollectionRunSummary> RunAsync(
}

public sealed record CollectionRunSummary(DateTime ReadFromUtc, int PointsWritten);
```

#### `ISourceEventSyncJob`

Маркер задачі синхронізації подій джерела (PI Event Frames) у рядки динамічних таблиць (HSE301 A5b, FEATURE-HSE301-VIEW §4.7.4). Ставить її `CollectionJob` для сутності-шаблону з активним `SourceEventMap` — `EnqueueCoalescedAsync` на ціль `SourceEventSyncTarget.Of(sourceEntityId)` (`source-events-e{id}`): сплеск постановок зливається, виконувана не переривається. Читає `ReadEventsAsync`, пише рядки `EF-…` через `ICellPatcher.ApplyIntegrationRowsAsync`, веде `ext.SourceEventLink`.

```csharp
public interface ISourceEventSyncJob : IBackgroundJob;

public sealed record SourceEventSyncRequest(int SourceEntityId, DateTime? FromUtc = null, DateTime? ToUtc = null);
```

#### `IRowWindowFetchJob`, `IRowWindowTrigger`

Підтягування значень PI за вікном рядка (HSE301 A1, FEATURE-HSE301-VIEW §4.4). Хук `IRowWindowTrigger` — одна точка виклику в `PatchCellsHandler` після запису: коли правка зачепила колонку Початку/Кінця/селектора активної прив'язки (`ext.RowWindowMap`), ставить `IRowWindowFetchJob` — `EnqueueCoalescedAsync` (не `EnqueueExclusiveAsync`) на ціль `RowWindowFetchTarget.Of(tableInstanceId)` (`row-windows-i{id}`). Задача працює на весь екземпляр таблиці й сама відбирає рядки, вікно яких змінилося чи ще не дочитане (тому payload не несе ключів рядків — злиття постановок нічого не губить). Вікно береться з комірок у часі проєкту й переводиться в UTC лише для запиту; запис — через `ICellPatcher.ApplyIntegrationAsync` (ручна правка → `KeptManual`); провенанс — `ext.RowWindowValue`; після запису — один `ICalculationTrigger`. Щогодинний `RowWindowRefetchJob` (конкретний клас, як `PeriodStateJob`) ставить ту саму задачу на екземпляри з неповними чи недочитаними значеннями. `IRowWindowColumnIndex` — знімок колонок вікна (TTL 60 с), щоб хук не додавав звернень до бази на кожен запис.

```csharp
public interface IRowWindowFetchJob : IBackgroundJob;

public sealed record RowWindowFetchRequest(long TableInstanceId, int PeriodKey);

public interface IRowWindowTrigger
{
    public Task RowsChangedAsync(RowWindowChange change, CancellationToken ct);
}
```

#### `IMaterializationScheduler`

Постановка матеріалізації PI (D-118) з місця переходу періоду, для якого `PeriodMaterializationTrigger.Requires(before, after)`: `Scheduled → Open/Grace` (відкриття), `Scheduled → … → Closed` за один прогін (задача лишає `SkippedPeriodClosed` у журналі покриття — пропуск не мовчазний), `Closed → Grace` (перевідкриття підхоплює пропущені точки). Викликати лише ПІСЛЯ коміту переходу (`PeriodStateJob`, `ActivateProjectHandler`, `ReopenPeriodHandler`).

```csharp
public interface IMaterializationScheduler
{
    public Task EnqueueAfterTransitionAsync(int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);
    public Task EnqueueAfterBindingChangeAsync(IReadOnlyCollection<int> bindingIds, CancellationToken ct); // C10: a new binding, a changed fold or window: its open months
    public Task EnqueueAfterUnitDeclaredAsync(int fieldMapId, bool collectedInItOnly, CancellationToken ct); // the same after a person declared another unit of the source; a unit the collection noticed: only months whose points are in it
}

public static class PeriodMaterializationTrigger
{
    public static bool Requires(PeriodState before, PeriodState after);
}
```

#### `IOpenedPeriodRecalculation`

✎ D-575: формули не відкритого періоду (`Scheduled` активного проєкту) не обчислюються, тож перехід `Scheduled → Open/Grace` (`PeriodOpenedRecalculationTrigger.Requires`) ставить перерахунок (`ICalculationTrigger.RequestAsync`, ціль `-auto`) кожного документа проєкту з таблицями в періоді. Викликати лише ПІСЛЯ коміту переходу (`PeriodStateJob`, `UpdatePeriodPolicyHandler`); збій постановки — у журнал, не викликачу. Активація чернетки не викликає: у чернетці D-575 не діє.

```csharp
public interface IOpenedPeriodRecalculation
{
    public Task RequestAsync(int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);
}

public static class PeriodOpenedRecalculationTrigger
{
    public static bool Requires(PeriodState before, PeriodState after);
}
```

#### `IRowMonthAnchors`

A year table with its months in rows is kept and calculated in the first month of the year. Of the months whose every sheet is approved, the port
names those that still have something to calculate: the first month of a year that keeps rows of a month whose sheet is not approved. The trigger of
the calculations and the job ask the same rule.

```csharp
public interface IRowMonthAnchors
{
    Task<IReadOnlySet<CalculationTarget>> WithOpenRowsAsync(
        IReadOnlyCollection<CalculationTarget> approved, int? sheetDefId, CancellationToken ct);
}
```

#### `IMonthlyEventTables`

Source events are written into the month they happened in, while a year document keeps a table filled in by hand in its first month only. The port
names the tables of the version on screen that an event map writes into (a paused map too, and the map of an earlier or later version of the same
table) and their instances in the months of the year. The list of tables of a document, the export of its data and the months of a sheet to submit
(`GetSubmissionTargetHandler`) ask it. Only a project of months with the year layout has such tables; a sheet copy has none. The caller leaves out
the tables and months the reader may not see. A month may stand on another version of the template, and the limits belong to one version, so a caller
that gives out a month asks about the table of its instance (`InstanceTableDefId`) as well as about the table of the version on screen.

```csharp
public interface IMonthlyEventTables
{
    public Task<MonthlyEventTables> ReadAsync(long documentId, TemplateVersionSnapshot snapshot, int year, CancellationToken ct);
}
```

#### `IUnlockedMonthRecalculation`

fx-reopen-after-version-migration: a month that becomes recalculable again (a sheet returned to work, a project window that was over and is open again, a project returned from the archive, an activated draft) and whose last calculation of the whole document (`ModuleProfile.InputsScope` = `doc`; a run of one sheet or without a recorded scope does not count) is older than its last template version migration is marked out of date and queued. `MarkAsync` runs in the transaction that opens the months: it marks every migrated sheet of a month that has a result, whatever the migration changed, and every table that got rows since (one `aud.RowChange` entry without a row per document, table and month: `TableRowId = 0`, empty `RowKey`); the added rows get entries of their own only where the rules of an approved year ask for them by id (a month of the year is approved; the first month of the year, for a sheet copy its own month), one per row and with the time of the row (`ModifiedAt`), so that an approval made after the row was added still protects it, and, when the queue is in the database (`ICalculationTrigger.EnlistsInCallerTransaction`), queues the jobs there and returns nothing. For another queue it stores the months as an intent (`IRecalcOutbox`, `DocumentPeriods`) in the same transaction; `EnqueueAsync` dispatches it first after the commit, and a failure is retried by the outbox. `MarkMigratedAsync` writes the same mark, by the same statement, in the transaction of a migration for the months it is about to queue (`null` - every migrated month, for the project job after a formula change); it queues nothing. The rule: a result is calculated from today's rows and formulas, or it is marked as out of date. Months that may not be recalculated stay as they were accepted.

```csharp
public interface IUnlockedMonthRecalculation
{
    public Task<RecalcIntentRef?> MarkAsync(UnlockedMonths scope, CancellationToken ct);

    public Task MarkMigratedAsync(int projectId, IReadOnlyCollection<CalculationTarget>? changed, CancellationToken ct);

    public Task EnqueueAsync(RecalcIntentRef? stored, CancellationToken ct);
}

public sealed record UnlockedMonths(
    int ProjectId, long? DocumentId = null, IReadOnlyCollection<int>? PeriodKeys = null, ReturnedSheet? Returned = null);

public sealed record ReturnedSheet(int SheetDefId, DateTime ApprovedAt);
```

#### `IProjectMonthsRecalculationJob`

fx-reopen-after-version-migration: marker of the job that asks for the recalculation of the named months of many documents of one project. The transaction that opens the months of a project writes this one job (`MigrationRecalculation.EnqueueProjectMonthsAsync`; more only above 1000 documents); after the commit the job asks for each document (`ICalculationTrigger`), one job per document and year. While it is `Queued` or `Running`, `ISourceCascadePendingGate` holds the documents it names and their consumers. Documents that failed go to a new job with the next `Attempt` (30, 60, 120 s), then the job is `Failed`. Only for the queue in the database.

```csharp
public interface IProjectMonthsRecalculationJob : IBackgroundJob;

public sealed record DocumentMonths(long Document, IReadOnlyList<int> Months);

public sealed record ProjectMonthsRecalculationRequest(int ProjectId, IReadOnlyList<DocumentMonths> Documents, int Attempt = 0,
    IReadOnlyList<int>? SourceMonths = null);
```

`SourceMonths` (F217): the months of the pages a number was taken from; empty - none; `null` (left out of the payload) - not known, then the whole year is taken.

#### `IUnarchiveProjectJob`

H14: marker of the job that opens an archived project whose year is hot, but whose return has not marked the numbers people typed (`IArchiveRestoreQueue.IsReturnUnfinishedAsync`). `POST …/unarchive` checks everything as before and answers `202` with `state = Returning` and `jobId`; a second press gets the job that is running (one gate in the process, the target `project{id}-unarchive` between processes in the queue in the database). The job works in the name of the person, asks the rights and the window again and does the whole return in one transaction (`UnarchiveProjectHandler.RunQueuedAsync`), so a failure or a stop leaves the project in the archive without a mark. The marks are set month by month: twelve calls for any number of documents. The progress is written outside of the transaction. `GET …/unarchive` gives it to everybody who manages the project: `return` (`UnarchiveReturnView`: `jobId`, `state` `Queued`/`Running`/`Failed`/`Cancelled`, `percent`, `message`, `error`, `updatedAtUtc`, `mayStop`), also the last failed or stopped return since the project was archived, until the next press; a return that runs is shown before one that ended later. `mayStop`: the reader started it or has `System.RunJob`, so the page offers `POST /jobs/{jobId}/cancel`. A refusal of the rights in the job speaks of the person who started the return (`err.ECR-AUTH-0403.unarchiveStarterLostRight`). Two servers can queue a return each in one instant: under the lock of the project the later one looks at the ten newest returns, does nothing when an earlier one was stopped or failed after it was queued (`err.ECR-JOB-0409.unarchiveStoppedBefore`, not repeated) and waits for the next try while an earlier one has not ended (`err.ECR-PRD-0409.unarchiveRunning`). All other returns are as before: at once, or at night.

```csharp
public interface IUnarchiveProjectJob : IBackgroundJob;

public sealed record UnarchiveProjectTask(int ProjectId, string Reason, int? WindowOffsetDays, JobActor? Actor);
```

#### `IRecalcOutbox`

integ-recalc-self-heal (E1): транзакційний outbox намірів перерахунку (`itg.RecalcOutbox`). Місця, що раніше ставили перерахунок лише ПІСЛЯ коміту (A1 міграція версії, A2 відкритий період, A3 публікація методології, A4 затвердження/повернення джерела), пишуть намір `AddAsync` У СВОЇЙ транзакції (поза транзакцією — `InvalidOperationException`) і одразу після коміту викликають `DispatchNowAsync`. Збій постановки лишає намір у черзі: цикл диспетчера (`RecalcOutboxService`, кожні 5 с) повторює його з відступом. Кожен намір — у власному scope; черга в базі — заявка, постановка й позначка в одній транзакції на намір; Quartz — постановка, потім позначка (coalesced-постановка робить повтор безпечним). `IRecalcIntentHandler` — по одному на вид наміру, резолвиться колекцією. The recalculation of given documents × months (`RecalcOutboxSteps.AddDocumentsAsync`, kind `DocumentPeriods`, one intent per project, one command) is written in the transaction of a change of the gas composition (`IGasCompositionStore.ListDependentDocumentsAsync`: readers by a methodology or by a template formula, open and grace months) and of the deletion of a source document of state `Any`; these queue nothing for the documents after the commit. A write by the integration (`ICellPatcher`) and the rows and limits of a permit (`IPermitBindingService.MaterializeAsync`) still queue their recalculation right after the commit, as fast as ever; their intent (`AddForCallerAsync`) only holds submit and approval until then and is closed by `DoneByCallerAsync`. The dispatcher takes it after one minute, when the enqueue failed or the process ended. Той самий вид і ключ — та сама робота: намір, що не вдався, коли на його ключ уже чекає новіший, закривається як заміщений. Ціль видалено чи в архіві — намір закривається з причиною (`ClosedReason` → `LastError`), без перерахунку й повторів.

```csharp
public sealed record RecalcIntent(string Kind, string DedupKey, string PayloadJson);
public readonly record struct RecalcIntentRef(long Id);
public sealed record RecalcIntentTicket(long Id, string PayloadJson);
public sealed record RecalcIntentOutcome(bool Done, object? Detail = null, string? ClosedReason = null);

public interface IRecalcIntentHandler
{
    public string Kind { get; }
    public Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct);
}

public interface IRecalcOutbox
{
    public Task<RecalcIntentRef> AddAsync(RecalcIntent intent, CancellationToken ct);
    public Task<IReadOnlyList<RecalcIntentTicket>> AddForCallerAsync(
        string kind, IReadOnlyList<RecalcIntent> parts, IReadOnlyCollection<RecalcIntentTicket> held, CancellationToken ct);
    public Task DoneByCallerAsync(IReadOnlyCollection<RecalcIntentTicket> tickets, CancellationToken ct);
    public Task<RecalcIntentOutcome?> DispatchNowAsync(RecalcIntentRef intent, CancellationToken ct);
}
```

#### `IProjectRecalculationFailures`

integ-recalc-self-heal-2: documents of a project that a job of the project could not queue for a recalculation. One statement over the queue, asked only by `GET /projects/{id}/periods?withRecalculationFailure=true`. `null` - no failure, or every document it names has been queued since. The number is counted when it is read; the text of the error comes from the catalog by its code.

```csharp
public interface IProjectRecalculationFailures
{
    public Task<ProjectRecalculationFailure?> LastAsync(int projectId, CancellationToken ct);
}

public sealed record ProjectRecalculationFailure(DateTime FailedAt, int Documents, string? ErrorCode);
```

#### `ICollectionScheduleStore`

Розклади збору (`ext.CollectionSchedule`) для редагування з інтерфейсу (`BE-21b`, ФВ-14.3). Окремо від `ICollectionStore`: той обслуговує ПРОГІН збору і живе в адаптерах джерела, а цей — конфігурацію, яку править людина. Розклад завжди віддається разом із кодом і підписом сутності джерела (`ScheduledSourceEntity`): сам по собі він має лише `SourceEntityId`, і перелік із голими числами не каже, ЩО збирається за цим cron.

```csharp
public interface ICollectionScheduleStore
{
    public Task<IReadOnlyList<ScheduledSourceEntity>> ListAsync(CancellationToken ct);
    public Task<ScheduledSourceEntity?> FindAsync(int collectionScheduleId, CancellationToken ct);
    public void Remove(CollectionSchedule schedule);
}
```

#### `IConsistencyIssueReader`

Знахідка перевірки узгодженості, як її бачить читач. Ідентифікатор рядка
журналу. Момент виявлення в UTC. Вага: 1 інформація, 2 попередження,
3 помилка. Код правила — з переліку нижче.
Тип і ідентифікатор зачепленої сутності. Текст знахідки, як його записала
задача, — український і НЕ локалізований: каталог рядків існує для відмов
API (`err.*`), не для цього журналу. Момент і автор закриття; `null` —
знахідка ще актуальна. Журнал **тільки читається**: знахідку закриває той,
хто усунув причину, а не той, хто на неї дивиться. Окремий порт від
`IAuditReader`, хоч таблиця й у схемі `aud`: аудит відповідає на «хто змінив
це число», а тут — «що в даних зламано».

Коди правил (пише `ConsistencyCheckJob`, крім позначеного):

| Код | Що означає | Сутність | Вага |
|---|---|---|---|
| `ORPHANED_CELL` | Комірка посилається на запис довідника, якого не існує | `doc.CellValue` | 2 |
| `BROKEN_FK` | Рядок таблиці посилається на екземпляр таблиці, якого не існує (гібридний режим) | `doc.TableRow` | 3 |
| `ARCHIVE_CHECKSUM` | Контрольні суми прогону архівації не збіглися з джерелом. Також пише сама процедура архівації (`03-archive-proc.sql`) — із сутністю `Period` і вагою 2. B70: із сутністю `arc.Period` (`EntityId` = `PeriodKey`) — архів заархівованого періоду не збігається з еталоном, записаним `usp_ArchiveYear` у `itg.ArchiveRun.ChecksumSourceJson/TargetJson` (в'юха `arc.ArchiveRowHash`): пряма правка архіву в SQL; текст — ключ `consistency.finding.ARCHIVE_TAMPER` | `itg.ArchiveRun` | 3 |
| `UNBOUND_CALCULATED_COLUMN` | Колонка `Calculated` у версії не заархівованого проєкту, до якої не веде жодна активна прив'язка виходу методології (`cfg.CalculationBinding`) | `cfg.ColumnDef` | 2 |
| `PERMIT_HISTORY_STALE_VERSION` | D-7 (аудит 2026-11): рядок історії дозволів лишився на таблиці/колонці/полі шапки іншої версії шаблону, ніж версія проєкту (для частин місяця — версія їхнього періоду, і екземпляра старої таблиці за період немає), і відповідника за кодом немає. Пише НЕ `ConsistencyCheckJob`, а одноразове виправлення сіду `MIGR:permit-history-repair` (`seed/99-epilogue.sql`) на кожному старті, лише якщо відкритої знахідки на цей рядок ще немає; рядок не змінюється й не видаляється. `DetailsJson` — документ, стара таблиця/колонка/поле, версії; для частини — `PeriodKey` | `doc.PermitSegment`, `doc.CellPermitPart` | 2 |
| `UNSOURCED_FORMULA_COLUMN` | Колонка `Formula` у версії `Published`/`Deprecated` без джерела: ні не видаленої формули шаблону на колонці, ні активної прив'язки методології (те саме визначення, що `ECR-TMPL-4226` на публікації; друга лінія після `D-215`) | `cfg.ColumnDef` | 2 |

```csharp
public interface IConsistencyIssueReader
{
    public interface IConsistencyIssueReader
    public Task<PagedResult<ConsistencyIssueView>> ReadIssuesAsync(
        string? ruleCode, bool openOnly, CursorRequest page, CancellationToken ct);
}
```

#### `IDirectoryEmailLookup`

Пошта користувача з Active Directory (integ-ad-email, 16.12): атрибут `mail` за SID при Windows-вході.
Реалізація — `Ecr.Api/Auth/ActiveDirectoryEmailLookup` (LDAP до домену машини під службою, без
облікових даних; межа 2 с; кеш на SID: знайдена — 8 год, «немає»/«недоступно» — 5 хв; вимикач `Auth:Windows:SyncEmailFromDirectory`). Ніколи не
кидає: поза доменом / тайм-аут / збій → `Unavailable`, і вхід іде без змін. Записує пошту умовним UPDATE
`IUserStore.TryApplyDirectoryEmailAsync` за правилом `User.AcceptsDirectoryEmail` — лише порожню (не стерту адміном) або
раніше взяту з AD; ручну адміна не чіпає, навіть збережену під час запиту до AD.

```csharp
public enum DirectoryEmailOutcome { Found, NotFound, Disabled, Unavailable }
public sealed record DirectoryEmailResult(DirectoryEmailOutcome Outcome, string? Email = null);

public interface IDirectoryEmailLookup
{
    public Task<DirectoryEmailResult> FindEmailAsync(string sid, CancellationToken ct);
}
```

#### `IDocumentStore`

Документ у переліку. ⛔ Статусу тут немає (D-93). Зведений стан рахується запитом до wf.ApprovalState і віддається окремим полем : скалярний статус був би другим джерелом істини і рано чи пізно показав би Approved на документі, половина аркушів якого ще в Draft. Ідентифікатор. Проєкт. Бізнес-ключ, унікальний у межах проєкту. Момент створення. Скільки аркушів у складі. Стан робочого процесу: аркуш → статус. public sealed record DocumentSummary( long Id, int ProjectId, string BusinessKey, DateTime CreatedAt, int SheetCount, IReadOnlyDictionary SheetStates); Порушення правила складу документа. Група аркушів. Вид правила: 0 RequiresAll, 1 RequiresOne, 2 Optional. Що саме не так. public sealed record CompositionViolation(string SheetGroup, byte RuleKind, string Detail); Читання і створення документів. public interface IDocumentStore { Додає документ разом зі складом аркушів. public Task AddAsync(Document document, CancellationToken ct); Документ за ідентифікатором; null — не існує. public Task FindAsync(long documentId, PeriodKeyFilter period, CancellationToken ct); Сторінка документів проєкту. public Task> ListAsync( int? projectId, PeriodKeyFilter period, CursorRequest page, CancellationToken ct); Перевіряє склад за SheetGroupRule (ФВ-3.2).

```csharp
public interface IDocumentStore
{
    public interface IDocumentStore
    public Task AddAsync(Document document, CancellationToken ct);
    public Task<DocumentSummary?> FindAsync(long documentId, PeriodKeyFilter period, CancellationToken ct);
    public Task<PagedResult<DocumentSummary>> ListAsync(
    public Task<IReadOnlyList<CompositionViolation>> ValidateCompositionAsync(
    public Task<string> NextBusinessKeyAsync(int projectId, int templateVersionId, CancellationToken ct);
    public Task<IReadOnlyList<SheetGroupRuleSummary>> GetGroupRulesAsync(int templateVersionId, CancellationToken ct);
}
```

⚠ Дозапис (директиви "людське ім'я документа" і "live-попередження про
порушення SheetGroupRule"): `DocumentSummary` тепер несе опційний
`NameL10n` (людське ім'я документа ПОРУЧ із `BusinessKey`, який лишається
технічним ключем), а `CreateDocumentRequest` — опційний `Name` тієї самої
форми, що `CreateProjectRequest.NameL10n`. `GetGroupRulesAsync` віддає сирі
правила складу (`SheetGroupRuleSummary`) для `GET
.../template-versions/{id}/structure` (нове поле `TemplateStructureDto.GroupRules`,
`SheetGroupRuleDto`) — клієнт (`CreateDocumentModal.tsx`) рахує порушення
складу локально при кожній зміні вибору аркушів, тим самим правилом, що й
`ValidateCompositionAsync` (лише `RequiresAll`/`RequiresOne` — `Excludes`
сервер сьогодні не перевіряє, і клієнт навмисно цього не вигадує).

✎ 2026-11-10 (`D-474`): `TemplateColumnDto` у `GET .../template-versions/{id}/structure`
несе ще `IsMonthColumn` (bool, `false` за замовчуванням) і `MonthNumber` (1..12 або `null`) —
лише читання, додано без зміни решти полів. Причина: `tools/land/Add-LandMonthGroups.ps1`
читав прив'язку місяця запитом `GET …/tables/{tableId}/columns/{code}` на КОЖНУ колонку
(~6 080 для Land 1.0.14.0, кожен вантажить усю версію) — понад година на прогін; тепер
один запит на версію. Сервер без цих полів скрипт розпізнає за відсутністю властивості й
читає по колонці, як раніше.

✎ 2026-11-11 (`D-474`, розкладка версії): `TemplateStructureDto.Layout` і рядок переліку версій
несуть `PerMonthCopies` | `YearWithMonthColumns`; `PUT .../template-versions/{id}/layout`
(тіло `{ "layout": "…" }`, право `Template.Edit`) змінює її лише в чернетці без документів
(`ECR-SCHM-0409`, `messageKey = err.ECR-SCHM-0409.templateLayoutBreaking` інакше). Клон успадковує
розкладку джерела. `DocumentSummary.TemplateLayout` (рядок або `null`) — розкладка типової версії
проєкту: за `YearWithMonthColumns` клієнт не показує вибір місяця. Річний проєкт
(`PeriodKind = Yearly`) з версією `PerMonthCopies` відхиляється при створенні проєкту й міграції
документа: `ECR-TMPL-0422`, `messageKey = err.ECR-TMPL-0422.yearlyProjectNeedsYearLayout`.
Публікація версії `YearWithMonthColumns` відхиляється (`ECR-TMPL-0422`, діагностика на таблицю
`MonthsInColumns`), коли формула немісячної колонки читає `[Period]` (усе, крім `.Year`) —
`messageKey = err.ECR-TMPL-0422.yearLayoutPeriodFormula`, або методологію прив'язано до немісячної
колонки — `err.ECR-TMPL-0422.yearLayoutNonMonthBinding` (аргументи `tableCode`, `count`, `columns`).
✎ LAND-YEAR L0a: псевдоніми місячних входів методологій (`cfg.MonthInputAlias`) перевіряються при публікації —
ціль є місячною колонкою тієї самої таблиці з `MonthNumber` псевдоніма, ім'я не збігається з кодом живої колонки,
версія `YearWithMonthColumns`, таблиця `MonthsInColumns`; інакше `ECR-TMPL-0422`,
`messageKey = err.ECR-TMPL-0422.monthInputAliasInvalid` (аргументи `tableCode`, `count`, `aliases`). Клон версії
копіює псевдоніми на таблиці й колонки клону за кодами.
✎ LAND-YEAR L0b: `GET /api/v1/template-versions/{id}/month-input-aliases` (`Template.View`) →
`MonthInputAliasesDto { templateVersionId, items[{ sheetCode, tableCode, tableDefId, alias, monthNumber, columnCode,
columnDefId }] }`; `PUT` того самого шляху (`Template.Edit`, тіло `{ items[{ sheetCode, tableCode, alias, monthNumber,
columnCode }] }`) ЗАМІНЮЄ весь набір чернетки (порожній перелік — прибрати всі). Опублікована/застаріла версія —
`409 ECR-TMPL-0409`; невідома адреса, дублікат (таблиця, ім'я без регістру, місяць), ім'я > 64 знаків, місяць поза
1..12 або правила публікації вище — `422 ECR-TMPL-0422` `monthInputAliasInvalid`, нічого не записано.

#### `IDocumentDeletionStore`

Видалення документа-чернетки (`DELETE /api/v1/documents/{id}`, право
`Document.Delete`, рішення людини 2026-09-21 «лише чернетки»). Усі методи —
в одній транзакції: спершу `LockFreezeFactsAsync` (стан проєкту й періоди, у яких
документ має комірки чи значення PI, — під `UPDLOCK`), потім стани аркушів під
`UPDLOCK, HOLDLOCK`, домен (`DraftDocumentDeletion`) вирішує, чи це чернетка, і лише
тоді дані видаляються явно від листя до кореня (каскадів на `doc.Document` немає).
R9-F3 / F3-01: архівований проєкт або архівація — `409 ECR-DOC-0409`
(`deleteProjectArchived`, `reason = ProjectArchived`); дані в ефективно закритому
періоді — `409 ECR-DOC-0409` (`deleteClosedPeriod`, `reason = PeriodClosed`, `periodKey`; `deleteClosedPeriodHidden` without `periodKey` when the person has no access to the period; `deleteHasAssigneeData`: `lostData` lists what the person sees, `hiddenEdits` counts the rest): «закритий період блокує
всіх» діє й на видалення. `aud.CellChange` не чіпається; видалення лягає в
`aud.SecurityEvent` (`DocumentDeleted`).

```csharp
public interface IDocumentDeletionStore
{
    public Task<DocumentWorkflowFacts> LockWorkflowFactsAsync(long documentId, CancellationToken ct);
    public Task<DocumentFreezeFacts> LockFreezeFactsAsync(long documentId, CancellationToken ct);
    public Task<int> DeleteAsync(long documentId, CancellationToken ct);
}
```

#### `IRegistryDeletionStore`

✎ 29.11 (P-1129-REGDEL, людина: «функція видалення довідника, але безпечна»). Два кроки, право `Registry.Delete`
(глобальне, з вбудованих ролей лише `SystemAdministrator`), обробник `RegistryDeletionHandler`, контролер
`RegistryDeletionController`: `GET /api/v1/registries/{code}/deletion-preview` (власні рядки, блокери, ключ причини для
кожного кроку), `POST …/archive` і `…/restore` з `{ reason }` (архів = `cfg.RegistryDef.IsActive = 0`: немає в переліку й
пікерах, нова Lookup-прив'язка — 422, ручна правка записів — `409 ECR-REG-0409 registryArchived`; опис, записи, історія
читаються), `POST …/purge` з `{ code, reason }` — лише архівований і невикористаний, блокери ЗНОВУ в транзакції
(`sp_getapplock` + `UPDLOCK, HOLDLOCK` на рядок довідника + `HOLDLOCK` на таблиці cfg/calc/ext/sec), `GET …/archived`.
Блокери: кожен зовнішній ключ на `cfg.RegistryDef`/поля/ключі/рівні/`dic.RegistryEntry` і кожен стовпець
`*RegistryDefId`/`*RegistryEntryId` без ключа (з каталогу бази; власні рядки довідника — перелік `Owned`), скрипти
методологій усіх версій за `CompiledScript.RegistryCodes` (не підрядком), вирази/JSON налаштувань — код цілим словом або
`registryDefId: N`, системні коди (склад газу, факели, HSE400, NAE, повітряні ліміти, `LAND_GENERIC_EQUIPSTATUS`) і
`SourceKind ≠ Local`. Видаляються записи, значення, ключі, зв'язки, поля, ключі опису, правила, рівні, профілі імпорту,
чернетка, ребра `cfg.RegistryUse` власних правил, гранти `sec.ResourceGrant` на довідник; історія темпоральних таблиць і
`aud.*` лишаються. Відмови: `422 ECR-REG-0422` — `purgeCodeMismatch`, `deletionReasonRequired`; `409 ECR-REG-0409` —
`registryInUse`, `registrySystem`, `registryAlreadyArchived`, `registryNotArchived`, `registryChangedDuringPurge` (FK 547).
Події безпеки `RegistryArchived`, `RegistryRestored`, `RegistryDeleted` (причина, кількості) + `aud.StructureChange`
(`cfg.RegistryDef`, `Archive`/`Restore`/`Purge`). Нових об'єктів БД для служби немає (гранти не змінюються).
Прив'язка Lookup (колонка, пачка колонок, поле шапки) у транзакції запису бере той самий замок `Shared`
(`IRegistryBindingLock`) і перечитує «довідник є й активний» — прив'язка, що прочитала довідник до архіву, не дописує
колонку на видалений (422 `lookupRegistryUnknown`). Вбудована роль `RegistryDeleter` («Registry deletion»): рівно
`Registry.Delete` + `Registry.View` (без `EditDefinition`), сід у `00-prelude.sql` (секція `REG:delete-role`).

#### `IProjectPurgeStore`

✎ 25.11 (людина: видалити АКТИВНІ проєкти через інтерфейс). Видалення проєкту будь-якого стану з усіма даними
(`GET /api/v1/projects/{id}/deletion-preview`, `POST /api/v1/projects/{id}/purge` з `{ code, reason }`, право
`Project.DeleteWithData` — глобальне, з вбудованих ролей лише `SystemAdministrator`). Обробник `PurgeProjectHandler`, одна
транзакція: рядок проєкту під `UPDLOCK`, структура кожного документа виключно (`ISheetEditGate`); далі історія погодження
(`wf.ApprovalEvent`, `calc.SubmissionSnapshot`) + `IDocumentDeletionStore.DeleteAsync` на кожен документ, прогони проєкту,
`calc.RecalculationApproval`, `itg.ArchiveRun`, `cfg.ColumnRenameProject`, `rpt.ViewProjectScope`, наприкінці
`IProjectStore.DeleteAsync`; `aud.SecurityEvent` `ProjectDeletedWithData` (причина, кількості, документи) і журнал змін.
Відмови: `422 ECR-PRD-0422` — `purgeCodeMismatch`, `purgeReasonRequired`; `409 ECR-PRD-0409` — `purgeArchived` (Archived,
архівація або дані в `arc.*`, B69), `purgeHasDependants` (документ проєкту — обране джерело зв'язки B80 за рік і за той рік
є документи-споживачі інших проєктів), `purgeHasEventMap` (✎ R3: мапи подій джерела на ВЛАСНИХ документах — прибрати в
Sources), `purgeConcurrentChange` (FK 547 — у проєкті з'явився рядок, якого немає у фактах; відкат). Задачі документів
проєкту в `itg.JobProgress` скасовуються (Queued → Cancelled, Running → `CancelRequestedAt`); у журнал — затверджені місяці,
видалені без повернення, і кількість скасованих задач; `warnings` (`keptForTools` для проєкту з `ExcludeFromSources`, хоч би який шаблон) не блокують. `aud.*` не
чіпається.

✎ project-window (етап 4, §7.8; рішення 16-B). Разом із проєктом видаляються дані НЕдовідкових потоків розрахунку за
місяці цього проєкту (перший день місяця — у датах проєкту й не в датах іншого проєкту того самого потоку, як
`StreamOwner`): `calc.CalcSubjectSourceRow`, запуски потоку з результатами, `calc.CalcSubjectIssue`,
`calc.CalcSubjectPeriod`; а також записи `calc.CalcSubjectSourceProject` на проєкт (стара колонка
`calc.CalcSubject.SourceProjectId`, що на нього вказувала, знімається). Довідкові потоки, місяці інших проєктів і `arc.*`
не чіпаються. Кількості — у `deletion-preview` і в журналі: `calcSubjectStreamData { sourceRows, runs, results, issues,
periods, sourceProjectYears, approvedPeriods }` (`null` — не рахувалось); `approvedPeriods` — скільки з `periods` погоджені:
не блокують (рішення 14.12), діалог видалення показує кількості й окремий рядок про погоджені місяці потоків.

```csharp
public interface IProjectPurgeStore
{
    public Task LockProjectAsync(int projectId, CancellationToken ct); // first lock of a portion, before the structure of its documents
    public Task<ProjectPurgeFacts?> ReadFactsAsync(int projectId, bool lockForDelete, CancellationToken ct);
    public Task<long> PurgeAsync(int projectId, IReadOnlyList<long> documentIds, CancellationToken ct);
}
```

#### `IDocumentPurgeStore`

✎ 29.11 (картка document-purge). Видалення ОДНОГО документа будь-якого стану з усіма даними — дзеркало
`IProjectPurgeStore` (`GET /api/v1/documents/{id}/deletion-preview`, `POST /api/v1/documents/{id}/purge` з `{ code, reason }`,
`code` — ключ документа, точний збіг; право те саме `Project.DeleteWithData`). Обробник `PurgeDocumentHandler`, одна
транзакція: рядок проєкту під `UPDLOCK`, структура документа виключно (`ISheetEditGate`), рядок документа під `UPDLOCK`; далі
задачі документа в `itg.JobProgress` скасовуються, історія погодження (`wf.ApprovalEvent`, `calc.SubmissionSnapshot`) +
`IDocumentDeletionStore.DeleteAsync`; `aud.SecurityEvent` `DocumentDeletedWithData` (причина, кількості, місяці, затверджені
місяці). Проєкт, його періоди, прогони рівня проєкту й сусідні документи лишаються. Відмови: `422 ECR-DOC-0422` —
`purgeCodeMismatch`, `purgeReasonRequired`; `409 ECR-DOC-0409` — `purgeArchived` (проєкт Archived/архівація або дані
документа в `arc.*`, B69), `purgeHasEventMap`, `purgeHasDependants` (документ — обране джерело зв'язки B80 за рік і є
документ-споживач будь-якого проєкту, ЗОКРЕМА того самого), `purgeConcurrentChange` (FK 547; відкат). Невидимий — `404`.

```csharp
public interface IDocumentPurgeStore
{
    public Task LockProjectOfAsync(long documentId, CancellationToken ct); // first lock of the deletion, before the structure
    public Task<DocumentPurgeFacts?> ReadFactsAsync(long documentId, bool lockForDelete, CancellationToken ct);
    public Task<ProjectPurgeResult> PurgeAsync(long documentId, CancellationToken ct);
}
```

#### `IDocumentSheetCopyStore`

Копії аркушів документа (RS, рішення людини 03.11; обробник `DocumentSheetCopyHandler`, право `Document.Create` +
грант запису в проєкт). Усі методи — в одній транзакції під ВИНЯТКОВИМ блокуванням структури документа
(`ISheetEditGate.EnterStructureAsync(exclusive: true)`): додати порожню копію оригіналу (наступний номер 2…),
перейменувати групу (назва — на оригіналі; показується «<Назва> N»), видалити копію. Видалення — явне й по періодах
(екземпляри, рядки, комірки), потім стани й журнал подій копії, рядок складу, перенумерація решти (3→2); зрізи подань
лишаються. Відмови: `409 ECR-DOC-0409` — `sheetCopyIsOriginal` (це оригінал), `sheetCopyHasWorkflow` (копія подана/затверджена
хоч в одному періоді; `periodKey`, `status`; `sheetCopyHasWorkflowHidden` without them when the person has no access to the period), `sheetCopyProjectArchived`; `422 ECR-DOC-0422` — `sheetNotCopyable`,
`sheetNameInvalid`; `404 ECR-DOC-0404` — `sheetCopy`. Операції лягають в `aud.SecurityEvent` (`DocumentSheetCopyAdded`,
`DocumentSheetGroupRenamed`, `DocumentSheetCopyDeleted`).

```csharp
public interface IDocumentSheetCopyStore
{
    public Task<IReadOnlyList<SheetCopyGroupInfo>> ListGroupsAsync(long documentId, CancellationToken ct);
    public Task<SheetCopyGroup?> FindGroupAsync(long documentId, int sheetDefId, CancellationToken ct);
    public Task<SheetCopyRef?> FindAsync(long documentId, long sheetCopyId, CancellationToken ct);
    public Task<(long SheetCopyId, short Ordinal)> AddCopyAsync(long documentId, int sheetDefId, CancellationToken ct);
    public Task RenameGroupAsync(long documentId, int sheetDefId, LocalizedText name, CancellationToken ct);
    public Task<SheetCopyWorkflowBlock?> FindBlockingStateAsync(long documentId, long sheetCopyId, CancellationToken ct);
    public Task<int> DeleteCopyAsync(long documentId, long sheetCopyId, CancellationToken ct);
}
```

#### `IDocumentKeyStore`

Зміна бізнес-ключа документа (ФВ-3.9, `POST /api/v1/documents/{id}/business-key`,
право `Document.ChangeKey`). В одній транзакції: документ під `UPDLOCK`, стани
аркушів — через `IDocumentDeletionStore.LockWorkflowFactsAsync`, зайнятість ключа —
під `UPDLOCK, HOLDLOCK`. Поданий/погоджений аркуш, зайнятий ключ чи застарілий
`expectedBusinessKey` — `409 ECR-DOC-0409`; без причини — `422 ECR-DOC-0422`.
Старий і новий ключ із причиною — в `aud.SecurityEvent` (`DocumentKeyChanged`).

```csharp
public interface IDocumentKeyStore
{
    public Task<Document?> FindForUpdateAsync(long documentId, CancellationToken ct);
    public Task<bool> IsKeyTakenAsync(int projectId, string businessKey, long exceptDocumentId, CancellationToken ct);
}
```

#### `IDocumentHeaderStore`

Значення шапки документа (`doc.DocumentHeaderValue`) — рівень усього
документа, не рядка чи таблиці (foundation, `GET`/`PATCH
/api/v1/documents/{id}/header`). `GetExpressionValuesAsync` — ключовані
кодом поля значення виразів, ready для `IEvaluationContext.GetHeader`
(`HDR.Code`) у `RecalculationService`, `ValidationEvaluationContext` і
(навмисно НЕ) `MethodologyEvaluationContext`. `SaveValuesAsync` не пише
аудит сам — той самий поділ відповідальності, що `ICellStore.ApplyAsync`.

```csharp
public interface IDocumentHeaderStore
{
    public Task<IReadOnlyDictionary<int, DocumentHeaderValueData>> GetValuesAsync(long documentId, CancellationToken ct);
    public Task<IReadOnlyDictionary<string, ExpressionValue>> GetExpressionValuesAsync(long documentId, CancellationToken ct);
    public Task SaveValuesAsync(long documentId, IReadOnlyDictionary<int, DocumentHeaderValueData> values, CancellationToken ct);
}
```

#### `IMethodologyVersionDeletionStore`

Видалення версії-чернетки методології (`DELETE /api/v1/methodologies/{id}/versions/{vid}`,
право `Calculation.EditFormula`, `BE-25`). Обидва методи — в одній транзакції: версія
читається під `UPDLOCK, HOLDLOCK` разом із фактом, що нею вже рахували
(`calc.CalculationResult` або `arc.CalculationResult`); домен
(`MethodologyVersion.EnsureDeletable`) вирішує, і лише тоді вміст видаляється явно
(усі FK на `calc.MethodologyVersion` — `Restrict`). Слід — `aud.SecurityEvent`
(`MethodologyVersionDeleted`).

```csharp
public interface IMethodologyVersionDeletionStore
{
    public Task<(MethodologyVersion Version, bool UsedInCalculations)?> LockAsync(int methodologyVersionId, CancellationToken ct);
    public Task<int> DeleteAsync(int methodologyVersionId, CancellationToken ct);
}
```

#### `IMethodologyRuleTexts`

The category rule and the formulas of many methodology versions and dates together, for a reader that explains the open issues of a year. The
number of commands does not depend on how many versions and dates are asked for. The store behind `IMethodologyStore` implements it; a store
without it is asked version by version.

#### `ITemplateConnectionStore`

What the publication of a template version needs to connect its result columns to the published methodologies: the columns nobody fills,
their tables, the methodology versions, the bindings of earlier versions of the template, and the years of documents with a month that runs
on the version (by the version of the period, not by the one the project uses now). `TemplateOutputConnector` decides; every read costs the
same number of commands for one and for many columns or documents.

#### `IPublicationOrder`

A template version and a methodology published at the same moment: one common lock of the transaction (`ecr.publication-order`), so that the
second one reads what the first one has committed. A template publication takes the row of its version first and this lock right before it
reads the methodologies; a methodology publication takes only this lock, after its golden set, and then reads the live tables again. After
15 s of waiting - `409 ECR-DOC-4091`, `messageKey = err.ECR-DOC-4091.publicationBusy`, nothing is saved.

```csharp
public interface IPublicationOrder
{
    public Task EnterTemplateAsync(CancellationToken ct);
    public Task EnterMethodologyAsync(CancellationToken ct);
}
```

#### `ITemplateVersionDiscardStore`

Відкидання чернетки версії шаблону (`DELETE /api/v1/template-versions/{id}`, право
`Template.Publish`). Усі три методи — в одній транзакції: версія під `UPDLOCK, HOLDLOCK`;
домен (`TemplateVersion.EnsureDiscardable`) пропускає лише `Draft`; будь-яке посилання поза
конфігурацією версії (проєкт, документ, маршрут погодження, зріз, мапінг `ext.*`, вхід
методики, клон від неї) — відмова `409 err.ECR-TMPL-0409.discardUsedBy.<вид>` (`projects`, `documents`, `clone`, `mappings`, `structure`; ✎ integ-pi-binding-next — перелік таблиць лише в подробиці `usages`); лише
тоді структура `cfg.*` і ресурсні гранти аркушів/таблиць/колонок видаляються одним пакетом (FK —
`NO ACTION`). Слід — `aud.SecurityEvent` (`TemplateVersionDiscarded`). Повноту переліків проти
живого графа FK тримає `TemplateVersionDiscardStoreTests`.

```csharp
public interface ITemplateVersionDiscardStore
{
    public Task<TemplateVersion?> LockAsync(int templateVersionId, CancellationToken ct);
    public Task<IReadOnlyDictionary<string, int>> FindUsagesAsync(int templateVersionId, CancellationToken ct);
    public Task<IReadOnlyDictionary<string, int>> DeleteAsync(int templateVersionId, CancellationToken ct);
}
```

#### `IColumnDefSearchStore`

Пошук колонок за назвою чи кодом, поза межами однієї таблиці (директива
"пошук колонки за назвою замість голого ColumnDefId"). `MethodologyRequiredInputsPanel`
і `MethodologyBindingsPanel` (`src/Ecr.Web/src/features/methodologies/MethodologyContentPanels.tsx`)
приймали `ColumnDefId` голим числом у `NumberInput`; тепер це вибір зі
списку, наповненого `GET /api/v1/column-defs/search?q=...`. Пошук
наскрізний по всіх версіях шаблонів одразу: прив'язка методології не
обмежена ОДНІЄЮ таблицею — `TableDefId` виводиться із самої колонки
(`SaveCalculationBindingHandler`).

```csharp
public interface IColumnDefSearchStore
{
    public Task<IReadOnlyList<ColumnDefSearchResult>> SearchAsync(
        string? query, int limit, CancellationToken ct);
}
```

#### `IExcelExporter`

Експорт документа у .xlsx. public interface IExcelExporter { Формує книгу. Довга операція — виконується у фоні з прогресом (бюджет 10 с p95, tz/08 §8.2).

```csharp
public interface IExcelExporter
{
    public interface IExcelExporter
    public Task<Stream> ExportAsync(long documentId, ExcelExportOptions options, CancellationToken ct);
}
```

#### `IExcelImporter`

Імпорт із .xlsx — завжди через попередній перегляд diff (ФВ-4.3). public interface IExcelImporter { Розбирає файл і будує diff **без застосування**. Показує, що зміниться, що конфліктує і що буде відхилено правами або станом періоду.

```csharp
public interface IExcelImporter
{
    public interface IExcelImporter
    public Task<ImportPreview> PreviewAsync(long documentId, Stream file, CancellationToken ct);
    public Task<PatchCellsResponse> ApplyAsync(long documentId, string previewToken, CancellationToken ct);
}
```

#### `IExportStore`

Готові книги .xlsx, побудовані фоновою задачею.

```csharp
public interface IExportStore
{
    public interface IExportStore
    public Task SaveAsync(string exportId, byte[] content, TimeSpan lifetime, CancellationToken ct);
    public Task<byte[]?> FindAsync(string exportId, CancellationToken ct);
}
```

#### `IImportPreviewStore`

Тимчасове сховище побудованих diff-ів імпорту.

```csharp
public interface IImportPreviewStore
{
    public interface IImportPreviewStore
    public Task SaveAsync(string token, string payloadJson, TimeSpan lifetime, CancellationToken ct);
    public Task<string?> FindAsync(string token, CancellationToken ct);
    public Task RemoveAsync(string token, CancellationToken ct);
}
```

#### `IJobProgressStore`

Сховище прогресу фонових задач (itg.JobProgress).

```csharp
public interface IJobProgressStore
{
    public interface IJobProgressStore
    public Task QueueAsync(string jobId, string jobCode, DateTime utcNow, CancellationToken ct);
    public Task StartAsync(string jobId, string jobCode, DateTime utcNow, CancellationToken ct);
    public Task ReportAsync(string jobId, int percent, string? message, DateTime utcNow, CancellationToken ct);
    public Task FinishAsync(
    public Task<JobStatus?> FindAsync(string jobId, CancellationToken ct);
    public Task<(string? Details, string? TargetKey)?> GetErrorDetailsAsync(string jobId, CancellationToken ct);
}
```

#### `ISystemHealthStore`

Агрегати екрана «Здоров'я системи» (`GET /api/v1/health/facts`, право
`System.ViewHealth`): лічильники черги задач і джерел збору, вільне місце диска
даних (ГБ), остання копія БД, момент останньої помилки. ⛔ Лише числа й мітки
часу: жодних шляхів, імен серверів/баз, рядків підключення. Зонди до `msdb` і
`sys.dm_os_volume_stats` не кидають — відмова (немає права) дає `null`.
✎ B105: знімок несе ще `Hse400DocumentInCurrentYear` (є опублікована версія
шаблону HSE400 і документ HSE400 поточного року, крім золотого проєкту); відповідь
має блок `calculations` — `hse400CompositionFromDocument` (дієве значення
біта зв'язки `ReadFromDocument`), `hse400CompositionSource` (мітка
джерела без шляху: `Default`, `Environment`, `ProgramData`, `AppSettings`,
`CommandLine`, `Other`), `hse400CompositionWarning` (прапор вимкнено, а документ є).
✎ P-0118-31/33: ключ виведено й не читається — `hse400CompositionFromDocument` — біт зв'язки
`ReadFromDocument` з міткою `Binding`; зв'язки немає — `false` з міткою `Default`. Поля контракту ті самі.

```csharp
public interface ISystemHealthStore
{
    public Task<SystemHealthSnapshot> ReadAsync(DateTime utcNow, CancellationToken ct);
}
```

#### `IJobQueuePosition`

✎ PERF-10 (`D-564c`): місце задачі в черзі лейна `recalc` (порядок claim: спершу ручні — «черга людей», далі FIFO) і
ОРІЄНТОВНИЙ старт (медіана кроку за добу × хвилі над глобальною стелею `Jobs:Recalculation:MaxConcurrent`). Лише черга в
базі (`DbJobQueuePosition`); у Quartz не реєструється — `JobStatus.QueuePosition`/`EstimatedStartAt` порожні.

```csharp
public interface IJobQueuePosition
{
    public Task<JobQueuePosition?> GetAsync(string jobId, CancellationToken ct);
}
```

#### `IJobQueue`

Черга фонових задач у базі (`MI-02`, `D-208`): рядки `itg.JobProgress` з
`Lane IS NOT NULL`; `Lane IS NULL` — дзеркало Quartz, черга його не чіпає.
Лейни — лише константи `JobLanes` (`interactive`, `default`, `excel`, `recalc`; порядок — пріоритет claim, `interactive` має власні місця у воркері Api, P1-06; `excel` бере лише окремий цикл з `Jobs:Excel:MaxConcurrency` місцями, AN-116; сторож
`JobLaneTests`). Моменти (`AvailableAt`, `LeaseUntil`) — годинник СУБД.
Постановка — у поточній транзакції `EcrDbContext`; наявна `Queued` на той
самий `TargetKey` поглинає постановку. Claim: прострочені `Running` першими,
`Queued` — лише без `Running` на ціль; 2601/2627 = «нічого не взяв».
Оренда — `JobClaimToken` (fencing), переклейми рахує `ReclaimCount`
(межа `JobQueueLimits.MaxReclaims`). `IJobLeaseContext.Current` — оренда
задачі поточного scope. Реалізації — F1b (`DbJobQueue`), F1c (воркер).

```csharp
public interface IJobQueue
{
    public Task<JobEnqueueResult> EnqueueAsync(JobEnqueueRequest request, CancellationToken ct);
    public Task<ClaimedJob?> ClaimAsync(IReadOnlyCollection<string> lanes, string owner, TimeSpan lease, CancellationToken ct);
    public Task<LeaseState> RenewAsync(JobClaimToken claim, TimeSpan lease, CancellationToken ct);
    public Task<bool> FenceAsync(JobClaimToken claim, CancellationToken ct);
    public Task<bool> CompleteAsync(JobClaimToken claim, CancellationToken ct);
    public Task<bool> FailAsync(JobClaimToken claim, string reason, string? errorCode, CancellationToken ct, string? details = null);
    public Task<bool> RequeueAsync(JobClaimToken claim, TimeSpan delay, CancellationToken ct);
    public Task<bool> AcknowledgeCancelAsync(JobClaimToken claim, CancellationToken ct);
    public Task<CancelOutcome> RequestCancelAsync(string jobId, CancellationToken ct);
    public Task<bool> IsCancelRequestedAsync(string jobId, CancellationToken ct);
    public Task<bool> RestartAsync(string jobId, CancellationToken ct);
    public Task<int> ExpireAsync(int maxReclaims, CancellationToken ct);
}

public interface IJobLeaseContext
{
    public JobClaimToken? Current { get; }
}
```

#### `ICorrelationIdAccessor`

Кореляція поточного HTTP-запиту (`X-Correlation-Id`, та сама, що в лозі) для
планувальника: задача, поставлена запитом, несе її в `itg.JobProgress` і в
рядки власного логу (BE-08). Поза запитом — `null`, і планувальник генерує
нову. Реалізація — `Ecr.Api` (`HttpCorrelationIdAccessor`).

```csharp
public interface ICorrelationIdAccessor
{
    public string? CorrelationId { get; }
}
```

#### `IConsistencyMetrics`

Видимість знахідок `ConsistencyCheckJob` у метриках (директива №11, T10 #41).
Порт, а не прямий виклик `EcrMetrics`: та живе в `Ecr.Api`, а
`ConsistencyCheckJob` — в `Ecr.Infrastructure`, яка на `Ecr.Api` не
посилається.

```csharp
public interface IConsistencyMetrics
{
    public void RecordIssues(int count, string kind);
}
```

#### `IJobStartMetrics`

Затримка «поставили задачу в чергу → задача ПОЧАЛА виконуватись» (`ФВ-12.2`,
`tz/08` §8.3). Той самий прийом, що `IConsistencyMetrics`: місток задач живе в
`Ecr.Infrastructure`, метрики — в `Ecr.Api`.

⛔ Це **не** `ecr.job.duration`. Та міряє, скільки задача працювала; ця —
скільки вона чекала, поки її візьмуть. Величини незалежні: перерахунок може
йти 200 мс, а починатися через хвилину.

⚠ Мітку постановки несе `JobDataMap` самої задачі, а не база. Момент
постановки в базі **є** — `QueueAsync` створює рядок `itg.JobProgress` зі
станом `Queued` ще до старту, — але він **не переживає старту**:
`JobProgress.Begin` перезаписує `UpdatedAt`, а `StartedAt` ставить на мить
запуску. Читати з бази довелося б рівно в мить переходу; мітка в `JobDataMap`
не додає походу до СУБД на шлях, який сам і міряється, і не залежить від
сховища прогресу, яке для адаптера необов'язкове.

```csharp
public interface IJobStartMetrics
{
    public void RecordStartLatency(double milliseconds, string jobCode);
}
```

#### `IMethodologyDraftStore`

Сховище **редагованої** частини методології (`ФВ-9.15`): усі версії, включно з чернетками, і формули, які в чернетці правлять. Порт окремий від `IMethodologyStore` навмисно — той обслуговує розрахунок і показує лише опубліковане, бо рахувати чернеткою не можна ніколи. Клон версії переносить **весь** вміст джерела; за повнотою переліку стежить архітектурний сторож.

```csharp
public interface IMethodologyDraftStore
{
    public Task<Methodology?> FindAsync(int methodologyId, CancellationToken ct);
    public Task<IReadOnlyList<MethodologyVersion>> GetAllVersionsAsync(int methodologyId, CancellationToken ct);
    public Task<MethodologyVersion?> FindVersionAsync(int methodologyVersionId, CancellationToken ct);
    public Task<MethodologyFormula?> FindFormulaAsync(int methodologyVersionId, string code, CancellationToken ct);
    public void Add(MethodologyFormula formula);
    public void Remove(MethodologyFormula formula);
    public Task<int> SaveDraftAsync(MethodologyVersion draft, int? copyFromVersionId, CancellationToken ct);
}
```

#### `INotificationOutbox`

Черга сповіщень (itg.NotificationOutbox).

```csharp
public interface INotificationOutbox
{
    public interface INotificationOutbox
    public Task EnqueueAsync(
}
```

#### `INotificationSender`

Доставка сповіщення.

```csharp
public interface INotificationSender
{
    public interface INotificationSender
    public bool IsConfigured { get; }
    public Task SendAsync(
}
```

#### `INotificationDispatchStore`

Дані РОЗСИЛКИ каналами (`BE-34`): знімок конфігурації «подія × канал» і журнал доставок `itg.NotificationDelivery`. Окремо від `INotificationStore` навмисно — той обслуговує екран керування каналами, а цей фонову задачу без користувача. У тому ж файлі — `NotificationEvent`, `NotificationMessage`, `NotificationDispatchPlan`, `NotificationDispatchResult` і порт `INotificationChannelSender` (доставка в конкретний канал із бази, на відміну від `INotificationSender` — транспорту процесу).

```csharp
public interface INotificationDispatchStore
{
    public Task<NotificationDispatchPlan> GetPlanAsync(CancellationToken ct);
    public Task<bool> WasSentSinceAsync(int channelId, string eventKey, DateTime since, CancellationToken ct);
    public Task AppendDeliveryAsync(NotificationDelivery delivery, CancellationToken ct);
}

public interface INotificationChannelSender
{
    public NotificationChannelKind Kind { get; }
    public Task SendAsync(NotificationChannel channel, NotificationMessage message, CancellationToken ct);
}
```

#### `ISheetWorkflowMailStore`

✎ D-451: дані адресних листів «Аркуш подано» / «Аркуш повернуто» (`SheetWorkflowNotifier`): факти листа (документ, аркуш, період, власник, ім'я того, хто діяв), адресати — тримачі ролі кроку маршруту, погоджувачі без маршруту, учасники документа з потрібним рівнем надання, — їхні скриньки й мова та посилання на аркуш (`PublicBaseUrl`). Видимість аркуша адресатові порт НЕ вирішує — це робить нотифікатор через `IAccessDecisionService` (схований аркуш — без листа). У тому ж файлі — `SheetMailFacts`, `SheetMailbox`.

```csharp
public interface ISheetWorkflowMailStore
{
    public Task<SheetMailFacts?> GetFactsAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, int actorUserId, CancellationToken ct);
    public Task<IReadOnlyList<int>> RoleHoldersAsync(int roleId, CancellationToken ct);
    public Task<IReadOnlyList<int>> ApproverRoleHoldersAsync(CancellationToken ct);
    public Task<IReadOnlyList<int>> ParticipantsAsync(
        long documentId, string sheetCode, PeriodKey periodKey, IReadOnlyCollection<GrantLevel> levels,
        CancellationToken ct);
    public Task<IReadOnlyList<SheetMailbox>> MailboxesAsync(IReadOnlyCollection<int> userIds, CancellationToken ct);
    public string SheetLink(long documentId, PeriodKey periodKey, string sheetCode);
}
```

#### `IOutboxFlushJob`

✎ D-451: маркер разової фонової задачі «відправити зараз» листи аркуша з `itg.NotificationOutbox` (реалізація — `OutboxFlushJob`, `Ecr.Infrastructure`), як `IRecalculationJob`. Нотифікатор ставить її ПІСЛЯ `SaveChangesAsync` через `EnqueueCoalescedAsync` на одну ціль `OutboxFlushTarget.SheetMail` (`outbox-sheet-mail`): сплеск подань — одна задача, що чекає. Шле лише коди `sheet.submitted`/`sheet.returned`, не всю чергу; повторювального тригера немає.

```csharp
public interface IOutboxFlushJob : IBackgroundJob;

public static class OutboxFlushTarget
{
    public const string SheetMail = "outbox-sheet-mail";
}
```

#### `IPeriodStore`

Доступ до проєктів і їхніх періодів для календаря і адміністративних операцій над періодами.

```csharp
public interface IPeriodStore
{
    public interface IPeriodStore
    public Task<Project?> FindProjectAsync(int projectId, CancellationToken ct);
    public Task<PeriodPolicy> GetPolicyAsync(int periodPolicyId, CancellationToken ct);
    public Task<Period?> LockAsync(int periodId, CancellationToken ct);
    public void AddRange(IEnumerable<Period> periods);
    public Task AddProjectAsync(Project project, CancellationToken ct);
    public Task<IReadOnlyList<PeriodStateRef>> GetPeriodStatesAsync(
    public Task<PeriodBounds?> FindPeriodBoundsAsync(
    public Task<PeriodKind?> FindPeriodKindAsync(long documentId, CancellationToken ct); // for the names of periods in a refusal (PeriodNames)
    public Task<IReadOnlyDictionary<long, PeriodKind>> FindPeriodKindsAsync(
        IReadOnlyCollection<long> documentIds, CancellationToken ct); // the same for a page of jobs (JobPeriodKinds)
}
```

#### `IDocumentPeriodReopenStore`

✎ 2026-11-08, приймальна 08.11 (i): закритий місяць, відкритий для ОДНОГО документа (`doc.DocumentPeriodReopen`,
міграція `DPR01_DocumentPeriodReopen`). Період лишається `Closed`; діючий виняток (`ClosedAt IS NULL AND OpenUntil > now`)
піднімає стан місяця ДЛЯ ЦЬОГО документа до `Grace` (`DocumentPeriodReopenRule`) у рішенні про запис, у стані для пізньої
правки й автоперерахунку (`PeriodStore.FindPeriodStateAsync`), у гейті перерахунку (`RecalculationJob`) і в поверненні
аркуша (`ClosedPeriodGuard`). Прострочені закриває `PeriodStateJob` (відмітка + `Close` у журналі).

```csharp
public interface IDocumentPeriodReopenStore
{
    public Task<DocumentPeriodFacts?> GetFactsAsync(long documentId, int periodKey, DateTime utcNow, CancellationToken ct);
    public Task<DocumentPeriodReopen?> FindOpenAsync(long documentId, int periodKey, CancellationToken ct);
    public Task<DocumentPeriodReopenView?> FindActiveViewAsync(long documentId, int periodKey, DateTime utcNow, CancellationToken ct);
    public void Add(DocumentPeriodReopen reopen);
}
```

#### `IPermitHistoryStore`

✎ 2026-11-09, фіча (j) («дозвіл змінився посеред місяця — користувач ділить місяць»), міграція `J01_PermitHistory`:
`doc.PermitSegment` — пізніші дозволи «з дати» комірки дозволу рядка (логічна адреса: таблиця, копія аркуша, ключ рядка,
колонка) або поля шапки; базовий дозвіл — значення комірки/шапки, сегмент діє до дня перед наступним. `doc.CellPermitPart`
— частини місячного значення між дозволами (`ps_ByPeriodKey`, архівуються з періодом у `arc.CellPermitPart`); місячна
комірка тримає суму частин. ✎ 2026-12-27 (F200, міграція `PP01CellPermitPartResult`): частина числа методики називає результат,
який ділить (`MethodologyId`, `OutputCode`, `SubstanceEntryId`; у частин введених чисел і формул - `NULL`). Частина рахується, лише поки
результат комірки той самий і частини дають його точно; звіт - `rpt.v_CalculationResultByPermit`. `Down` тримає такі частини в `doc.KeptResultPart`, наступний `Up` повертає їх.
✎ 2026-12-28 (F308): `PeriodKey` частини - місяць її колонки (або місяць рядка, F05), а не завжди період проєкту. Період, рядок якого тримає число, дає
`rpt.fn_PeriodOfParts`: перенос версії, видалення частин разом із числом і «Де використано» питають лише її. Частини заархівованого числа - `rpt.fn_ArchivedParts`
(перенос року бере періоди проєктів, тож частини пізніших місяців кварталу чи року лишаються в `doc.CellPermitPart`).

```csharp
public interface IPermitHistoryStore
{
    public Task<IReadOnlyList<PermitSegmentRecord>> ListAsync(long documentId, CancellationToken ct);
    public Task<IReadOnlyList<PermitSegment>> RowSegmentsAsync(long documentId, int tableDefId, long? sheetCopyId, string rowKey, int columnDefId, CancellationToken ct);
    public Task<IReadOnlyList<PermitSegment>> HeaderSegmentsAsync(long documentId, int headerFieldDefId, CancellationToken ct);
    public Task<IReadOnlyList<CellPermitPart>> PartsAsync(long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);
    public Task<bool> RowHasPartsOfAsync(long documentId, int tableDefId, long? sheetCopyId, string rowKey, long registryEntryId, CancellationToken ct);
    public Task<IReadOnlyList<CellPermitPart>> LockCellPartsAsync(long documentId, int tableDefId, long? sheetCopyId, IReadOnlyCollection<int> periodKeys, IReadOnlyCollection<string> rowKeys, IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
    public void AddPart(CellPermitPart part);
    public void RemovePart(CellPermitPart part);
    public void Add(PermitSegment segment);
    public void Remove(PermitSegment segment);
}
```

#### `IPrincipalNameResolver`

Переклад між іменем групи каталогу (`ДОМЕН\Група`, `BUILTIN\…`) і її SID. Обидва методи відповідають `null`, коли каталог недоступний або ОС — не Windows: зберігається завжди SID.

```csharp
public interface IPrincipalNameResolver
{
    public interface IPrincipalNameResolver
    public string? ResolveSid(string accountName);
    public string? ResolveName(string sid);
}
```

#### `INotificationStore`

Канали сповіщень (`sys_ecr.NotificationChannel`, `BE-33`). У тому ж файлі — `INotificationSecretProtector`: захист секрету каналу перед записом; зворотної дії в порту немає навмисно — API секрету не читає.

```csharp
public interface INotificationStore
{
    public Task<IReadOnlyList<NotificationChannel>> ListChannelsAsync(CancellationToken ct);
    public Task<NotificationChannel?> FindChannelAsync(int id, CancellationToken ct);
    public Task<bool> IsChannelNameTakenAsync(string name, int? exceptChannelId, CancellationToken ct);
    public void AddChannel(NotificationChannel channel);
    public Task<int> RemoveChannelWithRulesAsync(NotificationChannel channel, CancellationToken ct);
    // D-263: ролі-адресати каналу (sys_ecr.NotificationChannelRole)
    public Task<IReadOnlyDictionary<int, IReadOnlyList<int>>> ListChannelRolesAsync(CancellationToken ct);
    public Task<IReadOnlyList<int>> ChannelRoleIdsAsync(int channelId, CancellationToken ct);
    public Task<int> CountExistingRolesAsync(IReadOnlyCollection<int> roleIds, CancellationToken ct);
    public Task ReplaceChannelRolesAsync(int channelId, IReadOnlyCollection<int> roleIds, CancellationToken ct);
}
```

#### `ISmtpSettingsStore`

Налаштування SMTP, задані адміністратором (`sys_ecr.SmtpSettings`, єдиний рядок, `D-263`). У тому ж файлі — `ISmtpPasswordProtector` (шифрує пароль перед записом; розшифровує лише транспорт, API пароль не віддає) і `ISmtpSettingsCache` (скидання кешу ефективних налаштувань транспорту після PUT; без скидання — не пізніше ніж за 30 с).

```csharp
public interface ISmtpSettingsStore
{
    public Task<SmtpSettings?> FindAsync(CancellationToken ct);
    public void Add(SmtpSettings settings);
}
```

#### `IProjectStore`

```csharp
public interface IProjectStore
{
    public interface IProjectStore
    public Task<PagedResult<ProjectSummary>> ListAsync(CursorRequest page, CancellationToken ct);
}
```

#### `IRegistryEntryCache`

Кеш резолвлених списків довідника. Ключ несе DataRevision, тому інвалідація не потрібна — так само, як із метаданими (D-16).

```csharp
public interface IRegistryEntryCache
{
    public interface IRegistryEntryCache
    public Task<IReadOnlyList<RegistryEntry>> GetOrAddAsync(
}
```

#### `IRegistryStore`

Доступ до довідників: визначення, записи, зв'язки і — окремо — перевірка посилань на запис.

```csharp
public interface IRegistryStore
{
    public interface IRegistryStore
    public Task<RegistryDef?> FindDefinitionAsync(string code, CancellationToken ct);
    public Task<RegistryDef?> FindDefinitionByIdAsync(int registryDefId, CancellationToken ct);
    public Task<IReadOnlyList<RegistryDef>> ListDefinitionsAsync(CancellationToken ct);
    public Task<IReadOnlyList<RegistryEntry>> ListEntriesAsync(int registryDefId, CancellationToken ct);
    public Task<RegistryEntry?> FindEntryAsync(long registryEntryId, CancellationToken ct);
    public Task<RegistryEntry?> FindEntryByCodeAsync(int registryDefId, string code, CancellationToken ct);
    public Task<IReadOnlyList<RegistryEntryLink>> ListInboundLinksAsync(
    public Task<RegistryEntryReferences> CountReferencesAsync(long registryEntryId, CancellationToken ct);
    public Task<RegistryEntryReferences> CountReferencesFromOutsideAsync(IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);
    public Task<IReadOnlyDictionary<long, RegistryEntryReferences>> CountReferencesByEntryAsync(IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);
    public Task<bool> HasOpenPeriodAsync(CancellationToken ct);
    public Task<IReadOnlyList<RegistryValue>> ListValuesAsync(long registryEntryId, CancellationToken ct);
    public void Add(RegistryEntry entry);
    public void AddValue(RegistryValue value);
}
```

#### `IRegistryDraftStore`

Чернетки опису довідників `cfg.RegistryDefinitionDraft` (BE-24 крок 2): одна
на довідник, публікація застосовує її і видаляє.

```csharp
public interface IRegistryDraftStore
{
    public Task<RegistryDefinitionDraft?> FindAsync(int registryDefId, CancellationToken ct);
    public void Add(RegistryDefinitionDraft draft);
    public void Remove(RegistryDefinitionDraft draft);
}
```

#### `IRegistryHierarchyStore`

Рівні ієрархічних довідників `cfg.RegistryLevelDef` і читання дерева (NAE plan N1). Правила розміщення
(порядок рівнів, пропуск лише необов'язкових, цикли) живуть в `RegistryHierarchyRules`, не в сховищі.

```csharp
public interface IRegistryHierarchyStore
{
    public Task<IReadOnlyList<RegistryLevelDef>> ListLevelsAsync(int registryDefId, CancellationToken ct);
    public void AddLevel(RegistryLevelDef level);
    public void RemoveLevel(RegistryLevelDef level);
    public Task<IReadOnlyDictionary<int, int>> CountEntriesByLevelAsync(int registryDefId, CancellationToken ct);
    public Task<IReadOnlyList<RegistryEntry>> ListLiveEntriesAsync(int registryDefId, CancellationToken ct);
    public Task<IReadOnlyList<RegistryEntry>> ListChildrenTrackedAsync(int registryDefId, long? parentEntryId, CancellationToken ct);
    public Task LockTreeAsync(int registryDefId, CancellationToken ct); // N2: UPDLOCK на рядок опису до кінця транзакції
}
```

#### `ISystemRegistryCodeReader`

✎ no-hardcode-templates PR9a: коди системних довідників за роллю (`cfg.RegistryDef.SystemRole`; без довідника з роллю —
код із налаштувань `SystemRegistries`, під яким його створить провізія). Споживач — `GET /api/v1/registries/system-codes`.

```csharp
public interface ISystemRegistryCodeReader
{
    public Task<IReadOnlyList<SystemRegistryCodeDto>> ListAsync(CancellationToken ct);
}
```

#### `INaeAfReader`

Читання дерева обладнання AF для разового завантаження дерева НАЕ (NAE plan N2). Лише читання (D-44);
у тестах — підміна. Реалізація — `PiAfNaeReader` (`DiscoverElementsAsync` + `ReadCurrentAsync`).

```csharp
public interface INaeAfReader
{
    public Task<NaeAfSnapshot> ReadAsync(int dataSourceId, string rootPath, CancellationToken ct);
}
```

#### `IRegistryEntryReferenceReader`

«Де використано» запису довідника (дозволи, тип, чинність, кількість речовин). До N3 повертає порожній
список — таблиць дозволів, що посилаються на вузол НАЕ, ще немає.

```csharp
public interface IRegistryEntryReferenceReader
{
    public Task<IReadOnlyList<RegistryEntryReferenceDto>> ListAsync(int registryDefId, long entryId, CancellationToken ct);
}
```

#### `IRegistryKeyStore`

Складені ключі довідника при записі (RT-10a, FEATURE-REGISTRY-TABLES §4.3, D-151…D-153).
Рядки `dic.RegistryEntryKey` пише лише `RegistryKeyService` через цей порт. Пошук тримачів
ключа — під `UPDLOCK, HOLDLOCK` і лише всередині `IUnitOfWork.ExecuteInTransactionAsync`.

```csharp
public interface IRegistryKeyStore
{
    public Task<IReadOnlyList<RegistryKeyDef>> ListActiveKeysAsync(int registryDefId, CancellationToken ct);
    public Task<IReadOnlyList<RegistryValue>> ListCurrentValuesAsync(RegistryEntry entry, CancellationToken ct);
    public Task<IReadOnlyList<RegistryEntryKey>> ListEntryKeysAsync(long registryEntryId, CancellationToken ct);
    public Task<IReadOnlyList<RegistryKeyHolder>> FindLiveHoldersForUpdateAsync(
        int registryKeyDefId, byte[] keyHash, long exceptEntryId, CancellationToken ct);
    public Task<IReadOnlyDictionary<long, string>> FindEntryCodesAsync(IReadOnlyCollection<long> registryEntryIds, CancellationToken ct);
    public Task<IReadOnlyDictionary<int, string>> FindUnitCodesAsync(IReadOnlyCollection<int> unitIds, CancellationToken ct);
    public void Add(RegistryEntryKey key);
}
```

#### `IPermitTypeStore`

Типи дозволів (Permits, PM-03; FEATURE-PERMITS.md): тип, його таблиці, надбудова полів реєстрів
(`PermitFieldMeta`), перелік прихованих реєстрів (шапки, таблиці, списки «лише для типу»), лічильник
екземплярів і видалення чернеткового типу. Ядро реєстрів про дозволи не знає; через цей порт їх
виключає з переліку «Довідники» `ListRegistriesHandler`.

```csharp
public interface IPermitTypeStore
{
    public Task<PermitTypeDef?> FindByCodeAsync(string code, CancellationToken ct);
    public Task<byte[]?> LockRowVersionAsync(int id, CancellationToken ct);
    public Task<IReadOnlyList<PermitTypeDef>> ListAsync(CancellationToken ct);
    public Task<IReadOnlyList<PermitTypeTable>> ListTablesAsync(int permitTypeDefId, CancellationToken ct);
    public Task<IReadOnlyList<PermitFieldMeta>> ListFieldMetasAsync(int permitTypeDefId, CancellationToken ct);
    public Task<IReadOnlySet<int>> ListHiddenRegistryIdsAsync(CancellationToken ct);
    public Task<IReadOnlyDictionary<int, int>> CountPermitsAsync(IReadOnlyCollection<int> headerRegistryDefIds, CancellationToken ct);
    public Task RemoveDraftTypeAsync(PermitTypeDef type, CancellationToken ct);
}
```

#### `IPermitListStore`

Списки вибору дозволів (Permits, PM-08e; `GET/PUT permit-lists`): стовпці ОПУБЛІКОВАНИХ типів зі списком (область
`SharedRegistry`/`TypeOnly`/`SamePermitTable`) одним запитом проєкції надбудови полів — без `DraftJson` і без читання
визначень типів по одному (раніше екран «Lists» робив 1 + N запитів) — та кількість чинних значень у реєстрах списків
одним запитом. Ключ списку: `shared:{registryCode}`, `type:{type}:{table}:{field}`, `permit:{type}:{table}:{field}`;
значення «лише для типу» лежать у прихованому реєстрі `PRM_…` і дублюються в чернетці типу, якщо вона відкрита.

```csharp
public interface IPermitListStore
{
    public Task<IReadOnlyList<PermitListUsage>> ListUsagesAsync(CancellationToken ct);
    public Task<IReadOnlyDictionary<int, int>> CountActiveEntriesAsync(IReadOnlyCollection<int> registryDefIds, CancellationToken ct);
}
```

#### `IPermitGroupStore`

Групи типів дозволів і їхній склад (Permits, PRMG; `permit-groups`): група = рядок `cfg.PermitGroup` + склад `cfg.PermitGroupMember`
(тип у кількох групах дозволено) + прихований реєстр-«ідентичність» `PRMG_<код>`. `LoadSnapshotAsync` і `GetSnapshotRevisionAsync` живлять
`IPermitGroupResolver` (знімок у памʼяті; ревізія = хеш пар (Id групи, `DataRevision` прихованого реєстру) в порядку Id, тож створення, видалення і зміна
складу її змінюють).

```csharp
public interface IPermitGroupStore
{
    public Task<IReadOnlyList<PermitGroup>> ListAsync(CancellationToken ct);
    public Task<PermitGroup?> FindByCodeAsync(string code, CancellationToken ct);
    public void Add(PermitGroup group);
    public Task RemoveAsync(PermitGroup group, CancellationToken ct);
    public Task<PermitGroupSnapshot> LoadSnapshotAsync(CancellationToken ct);
    public Task<long> GetSnapshotRevisionAsync(CancellationToken ct);
}
```

#### `IPermitStore`

Екземпляри дозволів (Permits, PM-04): дозвіл — запис реєстру шапки типу, тож власного сховища немає; порт дає лише
підсумки рядків таблиці дозволу (кількість і Σ головного числового стовпця) одним запитом на таблицю.

```csharp
public interface IPermitStore
{
    public Task<IReadOnlyDictionary<long, PermitRowStat>> RowStatsAsync(
        int permitFieldDefId, int? totalFieldDefId, IReadOnlyCollection<long>? permitIds, CancellationToken ct);
}
```

#### `IPermitDataMonthsReader`

Правило (h), рішення людини 08.11 (вкладка Contract): у яких місяцях документ має дані — дозвіл, обраний у полі
шапки, мусить покривати їх усі (`err.ECR-HDR-4223.permitNotCoveringMonths`; Issues — `validation.permit.headerMonthsNotCovered`).
Місяць має дані, коли ВВЕДЕНЕ чи ІМПОРТОВАНЕ (не обчислене формулою чи методологією) числове значення має рядок оригінального екземпляра таблиці документа:
місячні стовпці таблиці «місяці в колонках» дають свій місяць року екземпляра (лише вони — описові стовпці таких таблиць
не рахуються), таблиця без місячних стовпців — усі місяці періоду екземпляра. Таблиці з власною колонкою дозволу виключає
викликач. ✎ 2026-12-25: таблиці, колонки й місяці, закриті для автора, перевіряються так само — рахуються всі дані; відмова називає лише
місяці, дані яких автор бачить (за межами самого місяця), решта — «…» із текстом, кого спитати
(`err.ECR-HDR-4223.permitNotCoveringMonthsHidden`). Закриті для автора таблиці й колонки передають у читач лише на шляху відмови: відповідь — місяці, які можна назвати.

```csharp
public interface IPermitDataMonthsReader
{
    public Task<IReadOnlyList<DateOnly>> DocumentMonthsWithDataAsync(
        long documentId, IReadOnlyCollection<int> excludedTableDefIds, CancellationToken ct,
        IReadOnlyCollection<int>? excludedColumnDefIds = null);
}
```

#### `IPermitRegistryIndex`

Правило (h): які реєстри є ціллю Lookup «типу дозвіл» — шапки опублікованих типів (`PRM_<TYPE>`) і групи (`PRMG_*`).
Питається на гарячому шляху кожного `PATCH` таблиці з Lookup, тому відповідь — з пам'яті: singleton, оновлення не
частіше ніж раз на `RefreshInterval` (30 с), теплий запит — нуль звернень до БД і жодного виклику резолвера груп
(храповик `PatchCellsQueryCountTests`).

```csharp
public interface IPermitRegistryIndex
{
    public static TimeSpan RefreshInterval { get; }
    public ValueTask<IReadOnlySet<int>> PermitTargetIdsAsync(CancellationToken ct);
}
```

#### `IPermitBindingStore`

Прив'язки таблиць аркуша версії шаблону до таблиць типів дозволів (Permits, PM-09; `cfg.PermitSheetBinding` +
`cfg.PermitSheetBindingColumn`): перелік і читання з кодами таблиць та колонок, відстежувані вибірки для
зміни/видалення, перевірки унікальності (код — по всій системі, таблиця аркуша — у версії), найбільша кількість
рядків таблиці в одному дозволі. Каскаду схема не має: колонки видаляє явно той, хто видаляє прив'язку.

```csharp
public interface IPermitBindingStore
{
    public Task<IReadOnlyList<PermitBindingView>> ListAsync(int templateVersionId, CancellationToken ct);
    public Task<PermitBindingView?> GetAsync(int templateVersionId, string code, CancellationToken ct);
    public Task<PermitSheetBinding?> FindForUpdateAsync(int templateVersionId, string code, CancellationToken ct);
    public Task<IReadOnlyList<PermitSheetBindingColumn>> ListColumnsForUpdateAsync(int bindingId, CancellationToken ct);
    public Task<string?> FindCodeBySheetTableAsync(int templateVersionId, int sheetTableDefId, CancellationToken ct);
    public Task<bool> CodeExistsAsync(string code, CancellationToken ct);
    public Task<int?> MaxPermitRowsAsync(int tableRegistryDefId, int compositionFieldDefId, CancellationToken ct);
    public void Add(PermitSheetBinding binding);
    public void Remove(PermitSheetBinding binding);
    public void RemoveColumns(IEnumerable<PermitSheetBindingColumn> columns);
}
```

#### `IRegistryRowsQuery`

Рядки довідника для редактора даних (RT-13, FEATURE-REGISTRY-TABLES §7.1): записи, значення полів,
версії й цілі `Lookup` — поточні або `FOR SYSTEM_TIME AS OF` моменту (`null` — поточні). Відбір
видимих робить обробник правилом `RegistryResolver`; порт лише читає.

```csharp
public interface IRegistryRowsQuery
{
    public Task<IReadOnlyList<RegistryEntry>> ListEntriesAsync(int registryDefId, DateTime? asOfUtc, CancellationToken ct);
    public Task<IReadOnlyList<RegistryRowValue>> ListFieldValuesAsync(
        IReadOnlyCollection<int> registryFieldDefIds, DateTime? asOfUtc, CancellationToken ct);
    public Task<RegistryRowsSlice> ReadRowsAsync(
        IReadOnlyCollection<long> registryEntryIds, DateTime? asOfUtc, CancellationToken ct);
    public Task<RegistryEntryHistorySlice> ReadEntryHistoryAsync(long registryEntryId, CancellationToken ct);
}
```

✎ 2026-09-30 (RT-15): `ReadEntryHistoryAsync` — усі системні версії запису та значень
(`FOR SYSTEM_TIME ALL`) без версій нульової тривалості, імена авторів і поточні цілі `Lookup`;
порівняння версій робить обробник.

#### `IRegistryWorkbookWriter`

Книга експорту довідника (RT-16): один плаский аркуш, заголовок — коди колонок. Число — числом лише
тоді, коли `double` тримає його без втрат (D-30), інакше текстом; дата — датою `yyyy-mm-dd`. Потік —
тимчасовий файл, закриває викликач.

```csharp
public interface IRegistryWorkbookWriter
{
    public Task<Stream> WriteAsync(RegistryWorkbook workbook, CancellationToken ct);
}
```

#### `IRegistrySnapshotLoader`

Знімок довідників для обчислення (RT-22, FEATURE-REGISTRY-TABLES §5.7, D-158, D-162):
бізнес-дата — останній день періоду, системний момент — `CalculationRun.RegistryAsOfUtc`
(`FOR SYSTEM_TIME AS OF`; `null` — поточні дані). Видимість уже застосована: не видалений,
вікно чинності містить дату, батько композиції видимий (рекурсивно). Перелік замикається
цілями `Lookup`-полів. Кількість запитів стала — не залежить ні від довідників, ні від записів.

```csharp
public interface IRegistrySnapshotLoader
{
    public Task<IRegistrySnapshot> LoadAsync(
        IReadOnlyCollection<int> registryDefIds, DateOnly businessDate,
        DateTime? registryAsOfUtc, CancellationToken ct);
}
```

`LoadAsync` ≡ `(await LoadSourceAsync(ids, asOf)).Build(date)` (L5-12): `LoadSourceAsync` читає БД один раз і
повертає `IRegistrySnapshotSource`, який будує знімок на будь-яку дату в пам'яті — так правила довідника на пакет
записів із різними датами вікна чинності не перечитують БД на кожну дату.

```csharp
public interface IRegistrySnapshotSource
{
    public IRegistrySnapshot Build(DateOnly businessDate);
}
```

#### `IRegistryUseStore`

Ребра `cfg.RegistryUse` формул версії методології (`SourceKind = 1`, RT-23b,
FEATURE-REGISTRY-TABLES §5.8): публікація версії переписує їх цілком — прибирає всі ребра
версії й ставить у чергу нові; зберігає `IUnitOfWork` публікації тим самим `SaveChanges`.
Правила довідника (`SourceKind = 2`) — `IRegistryStore.ReplaceRuleUsesAsync`.

Versions published before the rule was complete get their uses at the start of the application (`RegistryUseCompletionBackfill`, once per
revision of the rule). Its progress is the row `Registry.UseCompletion` of `sys_ecr.SystemSetting` (JSON: revision, last version id and
failed ids per kind); deleting the row makes the next start read all published versions again.

```csharp
public interface IRegistryUseStore
{
    public Task ReplaceMethodologyUsesAsync(
        int methodologyVersionId, IReadOnlyCollection<RegistryUse> uses, CancellationToken ct);

    // The row activity filter belongs to the methodology and changes without a publication: its uses are replaced in all published versions.
    public Task ReplaceRowFilterUsesAsync(int methodologyId, string? registryCode, CancellationToken ct);

    // fx-registry-use-complete: a new library version is used by the published versions that import it; only adds the missing uses.
    public Task AddImporterUsesAsync(
        int libraryMethodologyId, IReadOnlyCollection<int> registryDefIds, bool readsCallerEntries, CancellationToken ct);

    // fx-registry-use-complete: uses of the formulas of a template version (SourceKind = 0); its publication replaces them.
    public Task ReplaceTemplateUsesAsync(int templateVersionId, IReadOnlyCollection<RegistryUse> uses, CancellationToken ct);
}
```

#### `IRegistryFieldReaderStore`

What reads a registry field now (retiring a published field): texts of current template formulas and rules, published
methodology versions, recorded paths, rules of registries that call `REGFIELD`, the earliest open month and the number of
entries with a value. Read only; the number of commands does not grow with entries or templates.

```csharp
public interface IRegistryFieldReaderStore
{
    public Task<IReadOnlyList<TemplateReaderText>> ListTemplateReadersAsync(CancellationToken ct);
    public Task<ILookup<int, LookupColumn>> ListLookupColumnsAsync(IReadOnlyCollection<int> templateVersionIds, CancellationToken ct);
    public Task<IReadOnlyList<MethodologyReaderVersion>> ListMethodologyVersionsAsync(IReadOnlyCollection<int> registryDefIds, CancellationToken ct);
    public Task<IReadOnlyList<RegistryPathUse>> ListRecordedPathUsesAsync(IReadOnlyCollection<int> methodologyVersionIds, CancellationToken ct);
    public Task<IReadOnlyList<UsageItemDto>> ListRecordedWholeUsesAsync(int registryDefId, IReadOnlyDictionary<int, string> methodologyVersions, CancellationToken ct);
    public Task<IReadOnlyList<(string OwnerCode, RegistryRuleDef Rule)>> ListFieldRulesAsync(CancellationToken ct);
    public Task<DateOnly?> EarliestOpenMonthAsync(DateTime utcNow, CancellationToken ct);
    public Task<int> CountEntriesWithValueAsync(int registryFieldDefId, CancellationToken ct);
}
```

#### `IMethodologySourceReadStore`

✎ no-hardcode PR3: ребра `DOCVALUE` версії методології в `cfg.FormulaDependency` (`SourceKind = 2`,
`DependsOnKind = 6`): шаблон-джерело, таблиця (`SourceTableDefId`) або довідник R і поле F
(`SourceRegistryDefId`/`SourceRegistryField`), вид — `SourceTableKind` (0 усі таблиці, 1 літерал,
2 довідник). Публікація переписує ребра версії; зберігає `IUnitOfWork` публікації.

```csharp
public interface IMethodologySourceReadStore
{
    public Task<int> ReplaceAsync(int methodologyVersionId, IReadOnlyList<SourceTableRead> reads, CancellationToken ct);
}
```

#### `IRegistryImpactStore`

«Які документи зачепила правка довідника» (RT-25, FEATURE-REGISTRY-TABLES §5.10): документи
ВІДКРИТИХ періодів (`Open`/`Grace`), чий актуальний прогін дав числа за версією методології, що
читає довідник (`cfg.RegistryUse`, `SourceKind = 1`), and documents with a table whose template formula reads it (`SourceKind = 0`, `RegistryImpactRow.FormulaTable`) until a run that began after the change is current. ✎ 2026-12-23: закритий для вводу місяць повертається, доки його можна перерахувати (вікно проєкту відкрите або місяць відкрито для документа); інші закриті — ні (`D-39`).

```csharp
public interface IRegistryImpactStore
{
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedAsync(
        int registryDefId, IReadOnlyCollection<int>? projectIds, int take, CancellationToken ct);

    // D2-04: для задачі в черзі — лише названі документи, без стелі MaxRows.
    public Task<IReadOnlyList<RegistryImpactRow>> ListImpactedForDocumentsAsync(
        int registryDefId, IReadOnlyCollection<long> documentIds, CancellationToken ct);
}
```

#### `IRegistryImpactRecalculationJob`

Маркер батьківської задачі «перерахувати документи, зачеплені правкою довідника» (RT-25, FEATURE-REGISTRY-TABLES §5.10).
Ставить її `POST /registries/{code}/recalculate-impacted` — `EnqueueCoalescedAsync` на ціль
`RegistryImpactRecalculationTarget.Of(registryDefId, documentIds)` (`registry-impact-r{id}-{відбиток набору}`):
однакові набори зливаються, різні — ні. Задача звіряє набір з поточним `IRegistryImpactStore` (закритий період випадає) і
ставить `ICalculationTrigger.RequestAsync` на кожен документ × період — тож «готово» означає «поставлено в чергу».
`EnqueueExclusive` заборонено: воно витісняє виконуваний перерахунок гарячого документа.

```csharp
public interface IRegistryImpactRecalculationJob : IBackgroundJob;

public sealed record RegistryImpactRecalculationRequest(int RegistryDefId, IReadOnlyList<long> DocumentIds, string Reason);
```
#### `IReportDefinitionStore`

Описи звітів (rpt.ReportDef) та їхні версії.

```csharp
public interface IReportDefinitionStore
{
    public interface IReportDefinitionStore
    public Task<ReportVersionRef?> FindCurrentVersionAsync(string code, CancellationToken ct);
}
```

#### `IReportSnapshotBuilder`

Побудова зрізу звітності. rpt.* — **зріз без логіки**: агрегації робить сервіс тут, вʼюха лише проєктує (ФВ-0.3).

```csharp
public interface IReportSnapshotBuilder
{
    public interface IReportSnapshotBuilder
    public Task<long> BuildAsync(int reportVersionId, int projectId, PeriodKey? periodKey,
    public Task MarkSubmittedAsync(long snapshotId, int userId, CancellationToken ct);
    public Task<SnapshotStatus> RefreshStatusAsync(long snapshotId, CancellationToken ct);
    public Task LockSlotAsync(int projectId, int? periodKey, CancellationToken ct);
    public Task<IReadOnlyList<ReportSnapshotSummary>> ListAsync(
    public Task<int> CountRowsAsync(long snapshotId, int atMost, CancellationToken ct);
}
```

AN-120: побудова відмовляє `ECR-RPT-0422` (`err.ECR-RPT-0422.snapshotTooLarge`), якщо рядків зрізу ПІСЛЯ правил відбору (`R5`) більше за стелю, — а не обрізає джерело мовчки; попередній зріз лишається чинним. X1-01: `LockSlotAsync` — транзакційний `sp_getapplock` на проєкт × період; побудова рахує статус і перемикає `IsCurrent` під ним, робочий процес бере його до пошуку поточних зрізів (`ReportSnapshotSync`). `CountRowsAsync` — підрахунок рядків зі стелею: вивантаження книги відмовляє 422 до читання вмісту.

#### `IReportViewGenerator`

Шар сирих даних документів для SSRS (ФВ-10.2, ФВ-10.4; рішення людини
2026-09-30: SSRS отримує сирі дані й будує звіти сам). Дві частини в
`05-rpt-views.sql`: статична «довга» `rpt.v_DocumentCells` (комірка = рядок) і
«широкі» `rpt.v_<Шаблон>_<Аркуш>_<Таблиця>_v<Версія>` — по одній на таблицю
опублікованої версії шаблону, колонка = код колонки шаблону, службові
колонки з `_`. Широкі створює процедура `rpt.usp_GenerateTemplateViews` від
імені власника; застосунок її лише викликає (D-14, D-66) — при публікації
версії шаблону (ПІСЛЯ коміту публікації, «найкращим зусиллям»: збій публікацію
не відкочує, а лягає в журнал і в `IReportViewStatus`) і на старті після seed.
Ідемпотентна: незмінну вʼюху не чіпає; нова версія = нові вʼюхи, старі
лишаються (D-53). Читання — роль бази `rpt_reader` (SELECT на схему `rpt`).

RS (копії аркушів, рішення людини 03.11): копія аркуша — окремі екземпляри таблиць зі СВОЇМ станом подання, тож вʼюхи
віддають її рядки окремо від оригінала. Стан (`Status`/`_Status`) з'єднується за копією екземпляра
(`a.SheetCopyId = ti.SheetCopyId OR (обидва NULL)`); у кінці списку колонок — `SheetCopyOrdinal`/`SheetDisplayName` у
довгій вʼюсі та `_SheetCopyOrdinal`/`_SheetDisplayName` у широких (номер у групі: 1 — оригінал, 2… — копії; назва
«&lt;Назва&gt; N» — мова `en`, інакше код аркуша; з номером лише коли в групі є копії; група шукається за аркушем версії
вʼюхи). Текст вʼюх змінився, тож наступний запуск генератора їх переписує (`Altered`).

```csharp
public interface IReportViewGenerator
{
    public Task GenerateAsync(int? templateVersionId, CancellationToken ct);
}
```

#### `IReportViewStatus`

Останній стан генерації вʼюх для `/health/ready` (картка `reportviews`,
лише `Degraded`). У памʼяті (singleton): старт перегенеровує вʼюхи по всіх
версіях, тож після рестарту стан відновлюється без таблиці й міграції.
Збій: `50422` (забагато колонок для вʼюхи: SQL Server — не більше 1024 разом зі службовими, для звітних наборів діюча межа ≤ 992, налаштовується `ReportDatasets:MaxColumns`), `50409` (зіткнення імен вʼюх);
повтор — старт застосунку або `EXEC rpt.usp_GenerateTemplateViews`.

✎ P-4b (D-479): після публікації вʼюхи будує фонова задача `IReportViewsJob`; поки вона чекає чи йде, картка
каже «оновлюються» (`Pending`/`PendingTemplates`, Healthy). Позначка має покоління: задача читає його на старті
(`PendingGeneration`) і знімає позначку (`Settled`), лише якщо за прогін не з'явилась новіша (тоді в черзі злитий
повтор). Члени P-4b мають порожню реалізацію за замовчуванням.

```csharp
public interface IReportViewStatus
{
    public void Failed(ReportViewFailure failure);
    public void Succeeded(int? templateVersionId);
    public IReadOnlyList<ReportViewFailure> Snapshot();
    public long Pending(int templateId) => 0;
    public long PendingGeneration(int templateId) => 0;
    public void Settled(int templateId, long generation) { }
    public IReadOnlyList<int> PendingTemplates() => [];
}
```

#### `IReportViewsJob`

✎ P-4b (D-479): перегенерація вʼюх SSRS шаблону у фоні після публікації його версії. Ставиться ЗЛИТТЯМ на шаблон
(`EnqueueCoalescedAsync`, ціль `ReportViewsTarget.Of(templateId)` = `template{id}`, payload `ReportViewsTask(TemplateId)`);
бере всі опубліковані й застарілі версії шаблону (`Status IN (1, 2)`, як процедура) і кличе той самий
`IReportViewGenerator`. Збій однієї версії не зупиняє решту; перший кидається — задача `Failed`, повтор — «Restart».
Лейн Default (процес Api, спільний `IReportViewStatus`). Підпис у переліку задач — `jobs.kind.reportViews`.

```csharp
public interface IReportViewsJob : IBackgroundJob;
public sealed record ReportViewsTask(int TemplateId);
```

#### `IRegistryUseCompletionJob`

fx-registry-use-complete: одна фонова задача після старту дописує, які довідники читають версії, опубліковані до цього правила
(`cfg.RegistryUse`). Старт ставить її, лише поки щось лишилось (`Registry.UseCompletion` у `sys_ecr.SystemSetting`); перервана - продовжує
з того самого місця після наступного старту. Чисел не змінює й нічого не ставить у чергу. Доки вона не завершилась, зміна довідника може не
позначити всі місяці.

```csharp
public interface IRegistryUseCompletionJob : IBackgroundJob; // Target = "registry-uses"
public sealed record RegistryUseTask(int TemplateVersionId); // публікація версії чи прив'язка в опублікованій версії: прочитати її методології знову
```

#### `IResourceNameResolver`

Код ресурсу гранта (`Sheet`/`Table`/`Column`/`Project`) за видом і числовим
`Id`, без підказки версії шаблону — однозначно, бо ці `Id` суцільні
(IDENTITY власних таблиць), не складові з `TemplateVersionId` (`Q-299`).
Пара, якої не знайдено (ресурс видалено чи посилання «осиротіло»), — просто
відсутня в результаті, а не помилка.

```csharp
public interface IResourceNameResolver
{
    public Task<IReadOnlyDictionary<(ResourceKind Kind, int Id), string>> ResolveAsync(
        IReadOnlyCollection<(ResourceKind Kind, int Id)> resources, CancellationToken ct);
}
```

#### `IRuleCoverageReader`

Матриця покриття «рядки × правила» (ФВ-13.9): живі рядки примірників таблиць
прив'язок методології за вікно періодів, згруповані в SQL за значеннями колонок,
які згадують правила, з лічильниками рядків і різних документів. Класифікацію
робить застосунок (`MethodologyRuleMatcher.Classify`), не порт.

```csharp
public interface IRuleCoverageReader
{
    public Task<IReadOnlyList<RuleCoverageCombination>> ReadAsync(
        IReadOnlyList<int> tableDefIds, IReadOnlyList<int> columnDefIds,
        int periodFrom, int periodTo, int limit, CancellationToken ct);

    // ✎ R3 F2 (AC-10): колонки від storedFrom несуть «запис є», рядки з ключами rowKeys (власні дефолти B175) —
    // ще й ключ рядка: дефолт статусу в матриці покриття підставляється так само, як у зрізі розрахунку.
    public Task<IReadOnlyList<RuleCoverageCombination>> ReadAsync(
        IReadOnlyList<int> tableDefIds, IReadOnlyList<int> columnDefIds, IReadOnlyCollection<int> projectIds,
        int periodFrom, int periodTo, int limit, int storedFrom, IReadOnlyCollection<string> rowKeys, CancellationToken ct);
}
```

#### `ICalculationTraceReader`

✎ D-565 (PERF-03): читання записаного трейсу для діагностики проблеми `StepError` — кроки одного рядка в прогоні
(`calc.CalculationStep` за прогоном, документом, екземпляром таблиці й ключем рядка, з розпакованим `TraceJson`) і профілі
прогонів (`ModulesProfileJson`, факт `traceSteps`: чиї кроки прогін записав). Споживачі: `GetCalculationIssuesHandler`
(стан `traceSteps` проблеми), `GetCalculationStepsHandler` (`GET /api/v1/documents/{id}/calculation-steps`).

```csharp
public interface ICalculationTraceReader
{
    public Task<IReadOnlyList<CalculationStepRecord>> ReadRowStepsAsync(
        long calculationRunId, int periodKey, long documentId, long tableInstanceId, string rowKey, int max,
        CancellationToken ct);

    public Task<IReadOnlyDictionary<long, string?>> ReadRunProfilesAsync(
        IReadOnlyCollection<long> calculationRunIds, CancellationToken ct);
}
```

#### `IBindingMonthStore`

✎ fx-binding-change-marks-months: which months a change of a calculation binding reaches, and in which of them the numbers are
approved. A month saved with the archive (`arc.CalcSnapshotPeriod`) is never returned.

```csharp
public interface IBindingMonthStore
{
    public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedAsync(IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    public Task<IReadOnlyList<ApprovedSheetNumbers>> ListApprovedWithNumbersAsync(BindingNumbersQuestion change, CancellationToken ct);

    public Task<int> MarkAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct);

    public Task<int> MarkPublishedAsync(IReadOnlyCollection<int> tableDefIds, IReadOnlyList<CalculatedTableMonth> months, CancellationToken ct);

    public Task<IReadOnlyList<SubmittedSheetNumbers>> NoteSubmittedAsync(BindingNumbersQuestion change, DateTime now, CancellationToken ct);

    public Task<bool> RunOverlapsAsync(IReadOnlyCollection<int> tableDefIds, DateTime since, bool alsoRunning, CancellationToken ct);

    public Task<IReadOnlyList<CalculatedTableMonth>> ListCalculatedDuringAsync(
        IReadOnlyCollection<int> tableDefIds, DateTime since, DateTime until, CancellationToken ct);
}
```

#### `IDocumentMonthMarks`

A change of the header, or of the name of a sheet whose formulas show it, makes the results of the open months out of date. The mark is written in the transaction of the change; only a
calculation of the month that starts later takes it away, whatever becomes of the job of the change (failed, cancelled, lost).

```csharp
public interface IDocumentMonthMarks
{
    public Task OnHeaderChangedAsync(long documentId, int projectId, IReadOnlyCollection<int> periodKeys, CancellationToken ct);

    public Task OnSheetNameChangedAsync(
        long documentId, int projectId, IReadOnlyCollection<(int PeriodKey, int SheetDefId)> sheets, CancellationToken ct);
}
```

#### `ICalculationRowStatusStore`

✎ R3 row-active-condition F2 (AC-8, AC-9): що прогін зробив з кожним рядком кожної перерахованої таблиці для кожної методології
(`calc.CalculationRowStatus`: враховано / виключено правилом виключення — статус неактивний / порожній). Пишеться одним
пакетом (SqlBulkCopy) у транзакції перемикання прогону; рядки неперерахованих таблиць (затверджені аркуші B79, перенесені)
переходять із витіснених прогонів; живуть і зникають разом із прогоном (`CalculationIssueRunCleanup`). Одне джерело для
інспектора рядка (`GetRowCalculationStatusHandler`, `GET /api/v1/documents/{id}/calculation-row-status`), колонки
«Calculation status» експорту огляду року (`ExcelExportJob`) і `rpt.v_CalculationRowStatus`.

```csharp
public interface ICalculationRowStatusStore
{
    public Task<(int Written, int Carried)> WriteAsync(
        long calculationRunId, IReadOnlyCollection<RowStatusInput> rows, IReadOnlyCollection<long> evaluatedTableInstanceIds,
        IReadOnlyCollection<long> supersededRunIds, CancellationToken ct);

    public Task<int> DeleteUnboundAsync(int tableDefId, int methodologyId, CancellationToken ct);

    public Task<IReadOnlyList<RowStatusRow>> ReadCurrentAsync(
        long documentId, int periodKey, long? tableInstanceId, string? rowKey, CancellationToken ct);

    public Task<IReadOnlyList<RowStatusYearLine>> ReadYearAsync(long documentId, int year, CancellationToken ct);
}
```

#### `IRowActivityFilterSource`

Фільтр активності рядків методології (D-425, «лише Running» для Land): прапорець
`calc.Methodology.RowActivityFilter` (`КОД_ДОВІДНИКА:КОД_ЗАПИСУ`), розв'язаний до Id запису й
колонок статусу таблиць. Колонки знаходяться за довідником (`LookupRegistryDefId`), а не за
кодом колонки; нуль колонок або невідомий запис — фільтр не діє. ✎ R3 F1/F2: РІШЕННЯ про рядок
через порт приймає лише провайдер `IRowExclusion` (legacy-версії); поза ним порт реєструє DI і читають
лише шляхи без рішення про рядок — міграція скриптів (`VersionSourceReader`) і перевірка видалення
довідника (`RegistryDeletionStore`) — явним переліком сторожа `RowExclusionSingleSourceGuardTests`.
Поставити прапорець — `PUT /api/v1/methodologies/{id}/row-activity-filter`.

```csharp
public interface IRowActivityFilterSource
{
    public Task<RowActivityFilterResolution?> ResolveForMethodologyAsync(
        int methodologyId, IReadOnlyCollection<int> tableDefIds, CancellationToken ct);

    public Task<RowActivityFilterResolution?> ResolveForVersionAsync(
        int methodologyVersionId, IReadOnlyCollection<int> tableDefIds, CancellationToken ct);
}
```

#### `IRowExclusion`

✎ R3 row-active-condition F1: ЄДИНЕ рішення «рядок не рахується методологією» для всіх споживачів —
прогону (`ScriptRowSelector`, `MethodologyResolver`), обов'язкових входів D-578 (ворота PATCH, перелік
таблиці, «Перевірити», подання 422), матриці покриття й нагляду R4. Джерело: версія-скрипт — речення
`rows from … where … active when …` (відсутній `active when` — усі рядки); legacy-версія — прапорець
`RowActivityFilter` через `IRowActivityFilterSource`. Правило — раз на (версія шаблону, таблиця, версія
методології); рядок → `Included` | `ExcludedInactive` | `ExcludedEmpty` | `NotMatched`. Реалізація —
`RowExclusionProvider` (Application).

```csharp
public interface IRowExclusion
{
    public Task<IReadOnlyDictionary<int, RowExclusionRule>> ForVersionsAsync(
        int templateVersionId, int tableDefId, IReadOnlyCollection<RowExclusionVersion> versions, CancellationToken ct);

    public Task<TableRowExclusionRule?> TableRuleAsync(int templateVersionId, int tableDefId, CancellationToken ct);
}
```

✎ R3 F2: `TableRuleAsync` — правило ТАБЛИЦІ версії шаблону «Rows excluded when» (`cfg.TableDef.RowExclusionJson`:
колонка статусу за кодом, записи довідника, при яких рядок рахується, «порожньо = не рахується», «статус обов'язковий»).
Дефолт для legacy-версій без власного прапорця (перевизначення методології — прапорець/`active when`); версія-скрипт
його не успадковує (N1). Обов'язковий статус (AC-6) читають ворота PATCH (позначка без блоку збереження) і перелік /
«Перевірити» / подання (Error, 422). Змінюється лише в чернетці: `PUT …/tables/{code}/row-exclusion`.

#### `ISecretProvider`

Значення секрету за його іменем.

```csharp
public interface ISecretProvider
{
    public interface ISecretProvider
    public string? Find(string secretName);
}
```

#### `IDataSourceCredentialResolver`

✎ P-1126-SRCCRED: облікові дані джерела (логін і пароль для `PiSqlClient`/`Sql`). Пароль шифрується перед записом у
`ext.DataSource.PasswordProtected` (DataProtection, призначення `Ecr.DataSource.Credential.v1`) і розшифровується
ЛИШЕ в момент з'єднання адаптером чи перевіркою з'єднання — API не розшифровує ніколи. Поряд у тому самому файлі:
`IDataSourceCredentialRejections` (мітка `CredentialsRejectedAt` після відмови входу збереженим паролем, лише для
завантаженої версії рядка), `IConnectionPoolReset` (скидання пулів драйверів після заміни облікових даних; по
реалізації на драйвер) і `IExternalConnectionProbe` (перевірка з'єднання з незбережених значень форми).

```csharp
public sealed record ResolvedCredentials(string UserName, SecretString Password);

public interface IDataSourceCredentialResolver
{
    public byte[] Protect(SecretString password);
    public ResolvedCredentials? Resolve(DataSource source);   // Windows → null; не читається → CredentialsUnreadableException
}

public interface IDataSourceCredentialRejections
{
    public Task ReportRejectedAsync(DataSource source, CancellationToken ct);
}

public interface IConnectionPoolReset { public void Reset(); }

public interface IExternalConnectionProbe
{
    public ExternalTransport Transport { get; }
    public Task ProbeAsync(DataSource spec, ResolvedCredentials? credentials, CancellationToken ct);
}
```

#### `IEndpointNetwork`

Мережеві відомості для політики адреси джерела PI Web API
(`DataSourceEndpointPolicy`, захист від SSRF): allowlist хостів з
`PiWebApi:AllowedHosts` (порожній — без обмеження, діє лише блок-лист
loopback/link-local/metadata/unspecified) і розв'язання імені в A/AAAA.

```csharp
public interface IEndpointNetwork
{
    public IReadOnlyList<string> AllowedHosts { get; }
    public IReadOnlyList<int> SmtpAllowedPorts => [];   // Smtp:AllowedPorts
    public Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct);
}
```

#### `ISmtpEndpointPolicy`

Напрям пошти (ent6 S4): куди SMTP-транспорт має право з'єднуватися — і на пробі, і на
відправленні, і при збереженні налаштувань. Порти: 25/465/587/2525 і додаткові з
`Smtp:AllowedPorts`. Хост: loopback, link-local і хмарний metadata заборонені завжди (за літералом,
за іменем і по кожній розв'язаній адресі); приватні діапазони дозволені (корпоративний relay).

```csharp
public interface ISmtpEndpointPolicy
{
    public bool IsPortAllowed(int port);
    public Task<bool> IsHostAllowedAsync(string host, bool failClosed, CancellationToken ct);
}
```

#### `ISnapshotWorkbookWriter`

Складає книгу `.xlsx` зі зрізу звітності (`R7`, `D-52a`). Окремий порт, а не
метод `IExcelExporter`: той будує книгу ДОКУМЕНТА — аркуші шаблону, стилі,
формули, карту для зворотного імпорту, — а зріз є одним пласким аркушем, який
ніколи не повертається в систему.

```csharp
public interface ISnapshotWorkbookWriter
{
    public Task<Stream> WriteAsync(SnapshotWorkbook workbook, CancellationToken ct);
}
```

#### `IStyleCatalog`

Стилі версії шаблону (cfg.StyleDef) за їхніми ідентифікаторами.

```csharp
public interface IStyleCatalog
{
    public interface IStyleCatalog
    public Task<IReadOnlyDictionary<int, StyleDef>> GetAsync(int templateVersionId, CancellationToken ct);
}
```

#### `IConditionalFormatStore`

Правила умовного форматування версії шаблону (cfg.ConditionalFormatRule, ФВ-2.6/2.7):
читання набору й заміна набору цілком (коміт — спільним `IUnitOfWork`).

```csharp
public interface IConditionalFormatStore
{
    public Task<IReadOnlyList<ConditionalFormatRule>> GetAsync(int templateVersionId, CancellationToken ct);
    public Task ReplaceAsync(int templateVersionId, IReadOnlyList<ConditionalFormatRule> rules, CancellationToken ct);
}
```

#### `ICellStyleStore`

Користувацьке оформлення комірок документа (`doc.CellStyle`, CELL-STYLE L3b, 12.10): заливка,
колір тексту, жирність — розріджена таблиця ПОЗА `doc.CellValue` (не дані: версія рядка, значення
й журнал значень не змінюються). Ключ — `(PeriodKey, TableRowId, ColumnDefId)` без зовнішніх
ключів (архівація звільняє партиції `doc.TableRow` через `TRUNCATE`); цілісність тримають явні дії
видалення документа, переносу версії й синхронізації подій. Зріз віддає оформлення лише видимих
колонок (`TableSliceDto.CellStyles`); Excel-експорт кладе його між стилем колонки й умовним
форматуванням.

```csharp
public interface ICellStyleStore
{
    public Task<IReadOnlyList<CellStyle>> ReadInstanceAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct);
    public Task<IReadOnlyList<CellStyle>> ReadRowsAsync(PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);
    public Task<IReadOnlyDictionary<long, IReadOnlyList<CellStyle>>> ReadInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);
    public Task<IReadOnlyList<CellStyle>> LoadForUpdateAsync(
        PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);
    public void Add(CellStyle style);
    public void Remove(CellStyle style);
}
```

#### `IFormulaOverrideStore`

✎ D-461: «ручне значення замість формули». Прапорець формули `cfg.FormulaDef.AllowManualOverride` (сирий UPDATE лише цього
стовпця — тригер незмінності пропускає його й у Published/Deprecated) і позначки комірок `doc.CellFormulaOverride`
(`PeriodKey, TableRowId, ColumnDefId` → `TableInstanceId, Reason ≤ 1000, SetByUserId, SetAt`; партиція `ps_ByPeriodKey`, без
зовнішніх ключів — як `doc.CellStyle`). Значення лежить у `doc.CellValue` з `IsCalculated = 0`; позначка робить його
однозначним і тримає чинну причину для підказки. Записи — набором (одна команда на батч), у поточній транзакції; правка пише
позначки ПЕРЕД значеннями, перерахунок блокує позначки адрес запису (`LockKeysAsync`, `UPDLOCK, HOLDLOCK`) перед своїм MERGE —
ручне значення не перезаписується паралельним прогоном.

```csharp
public interface IFormulaOverrideStore
{
    public Task<FormulaOverrideTarget?> FindFormulaAsync(int templateVersionId, int formulaId, CancellationToken ct);
    public Task SetAllowManualOverrideAsync(int formulaId, bool allow, CancellationToken ct);
    public Task<FormulaOverrideCounts> CountAsync(FormulaOverrideTarget target, CancellationToken ct);
    public Task<IReadOnlyList<FormulaOverrideMark>> ReadInstanceAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct);
    public Task<IReadOnlyDictionary<CellAddress, CellFormulaOverride>> ReadAsync(IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);
    public Task<IReadOnlySet<CellAddress>> ReadKeysAsync(IReadOnlyCollection<long> tableInstanceIds, PeriodKey periodKey, CancellationToken ct);
    public Task<IReadOnlySet<CellAddress>> LockKeysAsync(IReadOnlyCollection<CellAddress> addresses, CancellationToken ct);
    public Task<IReadOnlyList<ProjectFormulaOverride>> ReadProjectAsync(int projectId, CancellationToken ct);
    public Task ReleaseAsync(IReadOnlyList<CellAddress> addresses, CancellationToken ct);
    public Task ApplyAsync(IReadOnlyList<CellFormulaOverride> upserts, IReadOnlyList<CellAddress> removals, CancellationToken ct);
}
```

✎ D-603 (крок 5): позначка несе `SourceKind` (0 Formula / 1 Pi) і `BindingId`; позначку PI `ApplyAsync` ставить лише під
спільним замком рядка прив'язки `ext.CellSourceBinding` (`HOLDLOCK, ROWLOCK`: знята чи без «Дозволити ручне значення» —
відмова, та сама команда). `FormulaOverrideMark`/`ProjectFormulaOverride` віддають вид (і прив'язку).

#### `IManualMarkProtection`

Позначки ручних значень, які старі версії лишили в іншому місяці, ніж значення (річна розкладка). Доки їх не перенесено, жоден
перерахунок не виконується (`EnsureAsync` на початку обчислення; команди немає, якщо старт переніс усе) і проєкт з архіву не
відкривається (`MoveAsync`). Не вдалося — `409 ECR-DOC-4091`, `messageKey = err.ECR-DOC-4091.manualMarksNotMoved`; задача
відкладається, як за зайнятого документа.

```csharp
public interface IManualMarkProtection
{
    public Task EnsureAsync(CancellationToken ct);
    public Task MoveAsync(CancellationToken ct);
}
```

#### `ICellSourceCatalog`

✎ D-603 (крок 5): прив'язки комірок до PI й останні значення PI для доступу (`CellAccessContext.CellIsSourced`), запису
(`PATCH …/cells`: ручне значення замість PI — журнал `SourceOverride`; видалення — повернення до PI: позначка знімається, у
комірку лягає `ext.CellSourceValue.Value` у тій самій транзакції, журнал `SourceRestored`, без значення — порожньо) і зрізу
(`formulaOverride.manualCells[*].source/piValue/piFoldedAt`, `sourceCells`). Прив'язки версії — кешем похідних версії
(`IMetadataCache.GetDerivedAsync`, «живе» не довше вікна ревізії; обробники прив'язок — створення, зміна, зняття — після
коміту скидають кеш версії таблиці `InvalidateTableAsync`, тож зміна діє одразу); значення — одним запитом на екземпляр × період за
префіксом `PK_CellSourceValue`; повернення перечитує значення під `UPDLOCK, HOLDLOCK` у транзакції запису.

```csharp
public interface ICellSourceCatalog
{
    public Task<CellSourceBindingSet> ForVersionAsync(int templateVersionId, CancellationToken ct);
    public Task<IReadOnlyDictionary<int, CellSourceValueFact>> ReadValuesAsync(long tableInstanceId, int periodKey, CancellationToken ct);
    public Task<IReadOnlyDictionary<int, decimal?>> LockValuesAsync(long tableInstanceId, int periodKey, IReadOnlyCollection<int> bindingIds, CancellationToken ct);
    public Task InvalidateTableAsync(int tableDefId, CancellationToken ct);
}
```

#### `ITableTotalsReader`

doc-server-paging §4: what `GET …/totals` reads besides the slice. Order of use: `MarkAsync`, then the values, then
`StateAsync`; the mark is a true watermark only when no row (deleted ones too) has a version above it and the live row count
is the one that was summed. `GroupsAsync` sums a plain table in one statement; `null` - the period is in the archive.

```csharp
public interface ITableTotalsReader
{
    public Task<ulong> MarkAsync(CancellationToken ct);
    public Task<TableVersionState> StateAsync(long tableInstanceId, PeriodKey periodKey, CancellationToken ct);
    public Task<IReadOnlyList<ColumnCellGroup>?> GroupsAsync(long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
}
```

#### `ITableQueryCellReader`

doc-server-paging (PR 4): cells of the few columns a server filter / sort / distinct needs, one command - the slice's join
(instance → live rows → cells) on the clustered key `(PeriodKey, TableRowId, ColumnDefId)` with `ColumnDefId IN (…)`.
Empty = nobody has filled these columns; `null` = the year is archived (V8-02): only then the caller reads through
`ICellStore`. `OverlayOwnersAsync` (Q-17), only when an asked column belongs to another period: its values come from the
owner's instance by the slice's own overlay, restricted to the asked columns.

```csharp
public interface ITableQueryCellReader
{
    public Task<IReadOnlyList<CellRecord>?> ReadColumnsAsync(long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
    public Task<IReadOnlyList<CellRecord>> OverlayOwnersAsync(long tableInstanceId, PeriodKey periodKey, IReadOnlyList<CellRecord> stored, IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
}
```

#### `ITableRowStateReader`

doc-server-paging (PR 1): version and orphan flag of the rows of ONE page by id, one command, a seek on the clustered key
`(PeriodKey, Id)`. The page order itself comes from `IRowStore.GetRowIdsAsync` (index-only, `IX_TableRow_Live`); an
archived period has no hot rows, and the slice then falls back to `IRowStore.GetRowsAsync`.

```csharp
public interface ITableRowStateReader
{
    public Task<IReadOnlyList<RowState>> ReadAsync(long tableInstanceId, PeriodKey periodKey, IReadOnlyCollection<long> rowIds, CancellationToken ct);
}
```

**Правила `PATCH …/cell-styles` (CELL-STYLE L3b).**

- Поле `null`/відсутнє — не чіпати; `""` — зняти; `#rrggbb` — задати. `isBold: false` означає «не задано» (жирність колонки так не зняти), а не «зняти жирність».
- Колір комірки дозволений у Grace (оформлення, не дані; IsLateEdit лише для значень); закритий період → 403 PeriodClosed.
- Колір зберігається в ВЕРХНЬОМУ регістрі (`#RRGGBB`); база тримає `CHECK … LIKE '#[0-9A-Fa-f]…'` (collation бази не чутлива до регістру, тому дозволені обидва — нормалізація робиться в домені).
- Права = ті самі, що «стерти значення» (`CanClearCellsAsync`): грант `Write`, період, архів, стан аркуша, передача зрізу; ознаки колонки «обчислювана»/«лише читання» не заважають, рядок «лише читання» відмовляє.
- Відповіді: `404 ECR-DOC-0404` (невидимий документ/таблиця), `422 ECR-CELL-4224` (форма; комірки немає в зрізі або колонка схована — однаково `unknownCell`), `403 ECR-ACCS-0403` (права/стан), `409 ECR-DOC-4091` (структуру документа змінено під час запису) і `409 ECR-CELL-0409 concurrentChange` (два паралельні збереження нового оформлення тієї самої комірки: PK_CellStyle; повторити запит).
- Копіювання/вставка колір НЕ переносить (оформлення — не значення комірки); перенесення на наступний період і Undo — поза цим контрактом.

**Оформлення ОБЛАСТЮ — `scope` у тому самому PATCH (CELL-STYLE «область», 12.10).** Те саме `PATCH …/cell-styles`, поряд з `items[]`: фарбування рядка/таблиці одним запитом замість 10–50.

```jsonc
{ "periodKey": 202611,
  "items": [ /* як раніше; необов'язково, якщо є scope */ ],
  "scope": {
    "rowKeys": ["R1","R7"],        // АБО "allRows": true
    "columnCodes": ["Volume"],     // АБО "allColumns": true
    "backgroundHex": "#FFE699", "foregroundHex": null, "isBold": null,
    "reset": false } }             // reset=true — зняти ВСЕ оформлення з області
// 200: { "appliedCells": 840, "resetCells": 0, "deniedCells": 160, "deniedByReason": { "NoGrant": 100, "RowReadOnly": 60 }, "skippedCells": 0 }
```

- Форма: рівно одне з `rowKeys`(непорожній)/`allRows`, рівно одне з `columnCodes`/`allColumns`; поля змін — як у `items` (`null` не чіпати, `""` зняти, `#rrggbb`); `reset` ігнорує поля змін. Порушення — `422 ECR-CELL-4224` (`scopeRows`/`scopeColumns`/`scopeInvalidColor`/`scopeEmptyChange`).
- Розгортання на сервері: живі (не видалені) рядки екземпляра × колонки, які викликач бачить. `allColumns` НЕ включає приховані/заборонені колонки (без розкриття); явний `columnCodes`/`rowKeys` з відсутнім чи схованим кодом — `422 unknownCell` (та сама відповідь, що й для неіснуючого).
- `items` і `scope` взаємодоповнюють: на спільній комірці `items` сильніші (замінюють зміну scope; item з `reset` знімає, навіть якщо scope фарбує).
- Права на кожну комірку — ТІ САМІ, що в `items` (`CanClearCellsAsync`, стан аркуша, період/Grace, передачі зрізу з повторною перевіркою під замком, рядок «лише читання»). Різниця — **часткова відмова**: недозволені комірки `scope` не валять запит — повертаються в `deniedCells` (+ `deniedByReason`, до 10 причин, без назв рядків/колонок), решта застосована. Нуль дозволених і хоч одна відмова — `403 ECR-ACCS-0403` як в `items`. Відмова комірки з `items` у змішаному запиті — повна (`403`, нічого не записано), як і раніше.
- Ліміт: розгорнуто не більше **50 000** комірок (`ScopeMaxCells`) — інакше `422 ECR-CELL-4224 tooManyCells` (до рішень про права; переліки `rowKeys`/`columnCodes` теж не більші за стелю); `items` — як і раніше ≤ 2000. Запис — одна транзакція; проміжне збереження йде по порціях рядків (по 1000 рядків), а не по 1000 змін. На 50 000 комірок аркуш блокується на запис до ~6 с.
- Аудит — ОДНА подія `CellStyleSet`/`CellStyleReset` на запит: кількості (`applied`, `reset`, `denied`), опис області (`allRows` або `rowKeys` — до 100 ключів + `rowKeysTruncated`; `allColumns` або всі `columnCodes`) і задані кольори; без переліку комірок.
- `skippedCells` — дозволені комірки без змін (оформлення вже таке саме); `applied + reset + skipped + denied` = розгорнуто комірок.
- Ідемпотентність: повтор того самого запиту дає `appliedCells = 0` (і `skippedCells` = усе дозволене). Рядки, додані після розгортання, область не охоплює (знімок на момент запиту).
- Архівація: `doc.CellStyle` не копіюється в `arc.*` і не обрізається з партиціями (немає ключів на `doc.TableRow`). Слайс/експорт читають лише живі рядки (join на `doc.TableRow`), тож оформлення архівного періоду не віддається. Варіанти: (а) не архівувати стилі (поточне; сироти — P3, чистка maintenance-job у беклогу); (б) `arc.CellStyle` + копія/відновлення в `arc.usp_ArchiveYear`/`RestoreYear` — потребує міграції, окреме рішення.

#### `ITableFillStore`

Заповненість таблиць документа за період (`BE-10`): скільки рядків
матеріалізовано і скільки комірок у НЕобчислюваних колонках уже має значення —
згрупованими запитами, а не підрахунком у пам'яті над вивантаженим зрізом.
`PeriodKey` стоїть у предикаті кожного запиту: це ключ партиції `doc.CellValue`
і `doc.TableRow` (урок `WR-05`).

```csharp
public interface ITableFillStore
{
    public Task<IReadOnlyList<TableFillCounts>> GetFillCountsAsync(
        long documentId, PeriodKey periodKey,
        IReadOnlyCollection<int> computedColumnDefIds, CancellationToken ct);
    public Task<IReadOnlyList<PeriodAccessRuleDef>> GetPeriodAccessRulesAsync(
        int templateVersionId, CancellationToken ct);
}
```

#### `IMonthColumnRouter`

Q-17 (варіант А): хто володіє введеними комірками таблиць «місяці в колонках»
місячного проєкту. Місячний стовпець `m` — екземпляр періоду `PeriodKey(рік, m)`;
введений не-місячний — «якір року» (найменший період календаря `doc.Period`);
обчислені — екземпляр перегляду. Діє лише за прапора
`Collection:MonthColumnRouting` (за замовчуванням вимкнено — порт нічого не
робить і не ходить до бази). Читання логічного зрізу — декоратор
`MonthRoutedCellStore` над `NormalizedCellStore`; запис — окремим коммітом Q-17.
Рік, перенесений в архів, читається за тим самим правилом: `ResolveInstancesAsync` знаходить
його екземпляр в `arc.*` і позначає `Archived`, а значення власників беруться з архіву.

```csharp
public interface IMonthColumnRouter
{
    public bool Enabled { get; }
    public bool AppliesToTable(TableDef table);
    public Task<MonthRoutingDocument?> GetDocumentAsync(long documentId, CancellationToken ct);
    public Task<IReadOnlyDictionary<long, MonthRoutingInstance>> ResolveInstancesAsync(
        IReadOnlyCollection<long> tableInstanceIds, PeriodKey? periodKey, CancellationToken ct);
    public Task<PeriodKey?> AnchorOfAsync(int projectId, int year, CancellationToken ct);
    public Task<PeriodKey> OwnerPeriodAsync(
        MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct);
    public Task<bool> HasForeignOwnerAsync(
        MonthRoutingDocument document, TableDef table, ColumnDef column, PeriodKey viewPeriod, CancellationToken ct);
    public Task<IReadOnlyList<ForeignColumn>> ForeignColumnsAsync(
        MonthRoutingDocument document, TableDef table, PeriodKey viewPeriod, CancellationToken ct);
    // Те саме за самою таблицею (вона належить рівно одній версії): без читання документа.
    public Task<IReadOnlyList<ForeignColumn>> ForeignColumnsOfTableAsync(
        int projectId, TableDef table, PeriodKey viewPeriod, CancellationToken ct);
}
```

#### `ITemplateLayoutRegistry`

`D-474`: реєстр версій шаблону з розкладкою `YearWithMonthColumns` (`cfg.TemplateVersion.Layout = 1`)
у пам'яті процесу. `IMonthColumnRouter` маршрутизує таблицю, якщо ввімкнено прапор
`Collection:MonthColumnRouting` АБО аркуш таблиці належить версії з реєстру; порожній реєстр і
вимкнений прапор — роутер до бази не ходить. Оновлення: на старті, кожні 10 с (інший процес
дізнається про нову версію з цією затримкою) і негайно після `PUT …/layout` та клонування версії.

```csharp
public interface ITemplateLayoutRegistry
{
    public bool HasAny { get; }
    public bool IsYearVersion(int templateVersionId);
    public bool IsYearSheet(int sheetDefId);
    public Task RefreshAsync(CancellationToken ct);
}
```

#### `IOwnerReadSession`

Q-17.4: сесія читання власників на ОДНУ задачу перерахунку. `RecalculationService`
відкриває її на час прогону (поточний період + зсуви `[Period:-N]`/`[Period:#k]`);
`MonthRoutedCellStore` у сесії читає введені комірки власників раз на ключ
(документ × період-власник × таблиця), а не на кожен період читання. Перерахунок
введених комірок власників НЕ пише; обчислена комірка поверх введеної викидає ключ із кешу; поза сесією кешу немає.
C05: натискання на весь документ відкриває одну сесію на захоплення задачі, а не на кожен місяць. Лок документа між
місяцями вільний, тож правка за цей час у сесії не видна: межа входів захоплення старша за неї, правка має власний
перерахунок (він закінчує захоплення) або позначку. Перерахунок, який це натискання бере на себе (паркує), кличе
`ForgetOwnerReads`. Ціна: до `OwnerPrefetchMaxCells` комірок (100 000) у пам'яті до кінця захоплення, не місяця.
Перерахунок читачів: `CrossPeriodReaders.ReaderSequences` — змінений ВВЕДЕНИЙ
стовпець таблиці «місяці в колонках» робить читачами всі наявні періоди року,
окрім періоду каскаду, де є залежність-комірка зі зсувом 0/null на цю колонку
(`DirtyCell.OwnerInput`); в екземплярі перегляду формула НЕ перезаписує введену
комірку власника (`IsCalculated = false` у логічному зрізі).

```csharp
public interface IOwnerReadSession
{
    public IDisposable BeginOwnerReadSession();
    public IDisposable BeginOwnerReadSession(bool prefetchYear);
    public void ForgetOwnerReads();
}
```

#### `IDocumentListSummaryStore`

Зведення переліку документів за період (`BE-09`): один агрегований запит, з
тією самою межею грантів (`visibleProjectIds`), що й `IDocumentStore.ListAsync`.

```csharp
public interface IDocumentListSummaryStore
{
    public Task<DocumentListSummaryResponse> SummarizeAsync(
        int? projectId, int periodKey,
        IReadOnlyCollection<int>? visibleProjectIds, CancellationToken ct);
}
```

#### `ISearchStore`

Пошук даних для командної палітри (`BE-19`): документи (межа — ті самі
гранти проєкту, що й `IDocumentStore.ListAsync`), шаблони, активні довідники;
підрядок коду чи будь-якого перекладу назви, стеля на тип.

```csharp
public interface ISearchStore
{
    public Task<IReadOnlyList<SearchRow>> SearchAsync(
        string term, SearchScope scope, int perKind, CancellationToken ct);
}
```

#### ~~`IProjectYearsReader`~~ → `IDocumentStore.ListYearsAsync`

✎ b27 (documents-years): варіанти фільтра «Year» переліку документів (`GET /api/v1/documents/years`) — різні роки
(`PeriodKey / 100`) періодів проєктів документів, ВИДИМИХ читачеві, від новішого. Межа — базовий запит переліку
(`ListDocumentsHandler.HandleYearsAsync` → `ReaderBoundsAsync` → `VisibleDocuments`): власні документи режиму власника,
документи-надання, звужена роль. Окремий порт за проєктами з грантом (`IProjectYearsReader`) прибрано: власник документа
без «повного» гранту бачив порожній вибір року.

#### `ICampaignSummaryStore`

Огляд кампанії звітності за період (`BE-22`): проєкти з лічильниками етапів,
за кодом проєкту, зі стелею переліку. **Межі грантів тут немає навмисно** —
рішення людини `Q15-07`: огляд відкриває окреме право `Report.ViewCampaign`,
а не грант на проєкт, і віддає лише лічильники, без значень.

```csharp
public interface ICampaignSummaryStore
{
    public Task<CampaignProjectPage> ListAsync(int periodKey, int limit, CancellationToken ct);
}
```

#### `ICampaignDocumentStore`

✎ campaign-attention (B1/B2): кампанія **по документах** усіх проєктів періоду — проєкти (поля вікна, строк періоду,
власник), правила шаблонів (`doc.ProjectTemplate` + набір зсувів) і лічильники аркушів кожного документа одним агрегатом
(те саме правило станів, що в `ICampaignSummaryStore`, плюс «повернуто» й найдавніше подання); для сторінки — хто має
діяти (B2, передфільтр без рішення на кожного кандидата). Межі грантів немає (`Q15-07`). Звернень — стала кількість.

```csharp
public interface ICampaignDocumentStore
{
    public Task<CampaignPeriodFacts> LoadAsync(int periodKey, CancellationToken ct);
    public Task<IReadOnlyDictionary<long, CampaignResponsible>> ResponsibleAsync(
        int periodKey, IReadOnlyCollection<long> documentIds, CancellationToken ct);
}
```

#### `ICollectionRunReader`

Журнал прогонів збору (`itg.CollectionRun`, ФВ-5.23) — лише читання: сторінка
новіші першими (курсор за `Id` униз) з фільтрами з'єднання, сутності, стану й
проміжку початку, і деталь із текстом помилки та покритими інтервалами.

```csharp
public interface ICollectionRunReader
{
    public Task<PagedResult<CollectionRunView>> ListAsync(
        CollectionRunFilter filter, CursorRequest page, CancellationToken ct);
    public Task<CollectionRunDetail?> FindAsync(long id, CancellationToken ct);
}
```

#### `IRawDataReader` і `ICellSourceStore` (`D-463`)

Читаюча сторона зібраних точок PI (`ext.RawDataPoint`): «Дані з PI» (адміністратор інтеграції) і «Звідки це
значення» (комірка документа). ⛔ Кожен метод над `ext.RawDataPoint` адресує РІВНО ОДИН ряд «сутність + шлях»
у напіввідкритому вікні — префікс `UQ_RawDataPoint`, тобто seek (`WITH (FORCESEEK)`, параметри `nvarchar(400)` /
`datetime2(3)`); результат обмежений стелею або числом кошиків (≤ 2000). `ICellSourceStore` нічого не вирішує
про доступ — його кличе `CellSourceHandler` після перевірки доступу до самої комірки.

```csharp
public interface IRawDataReader
{
    public Task<RawSourceEntity?> FindEntityAsync(int sourceEntityId, CancellationToken ct);
    public Task<IReadOnlyList<RawDataTag>> ListTagsAsync(int sourceEntityId, int max, CancellationToken ct);
    public Task<IReadOnlyList<RawPoint>> PageAsync(RawSeriesKey key, DateTime? before, int take, CancellationToken ct);
    public Task<IReadOnlyList<RawPoint>> PageAscendingAsync(RawSeriesKey key, DateTime? after, int take, CancellationToken ct);
    public Task<long> CountAsync(RawSeriesKey key, CancellationToken ct);
    public Task<IReadOnlyList<RawBucket>> BucketsAsync(RawSeriesKey key, long bucketSeconds, CancellationToken ct);
    public Task<IReadOnlyList<RawInterval>> CoveredAsync(int sourceEntityId, DateTime fromUtc, DateTime toUtc, int take, CancellationToken ct);
    public Task<RawCollectionStatus> LastCollectionAsync(int sourceEntityId, CancellationToken ct);
    public Task<int> CountEventMapsAsync(int sourceEntityId, CancellationToken ct); // D-465: перемикач «Події»
}

public interface ICellSourceStore
{
    public Task<IReadOnlyList<CellSourceMap>> MapsAsync(int columnDefId, string rowKey, int max, CancellationToken ct);
    public Task<CellPeriodWindow?> PeriodAsync(long documentId, int periodKey, CancellationToken ct);
    public Task<IReadOnlyList<CellSourceEvent>> PeriodEventsAsync(int sourceEntityId, int periodKey, int take, CancellationToken ct);
}
```

#### `ISourceEventViewStore` (`D-465`)

Читаюча сторона подій PI (Event Frames), уже синхронізованих у рядки: «Дані з PI → Події» і «Звідки це значення» для
комірки рядка `EF-…`. ⛔ Лише сховище — у PI наживо порт не ходить: значення атрибутів — останнє прочитання синку
(`ext.SourceEventAttributeValue`). Порт нічого не вирішує про доступ (документ/колонку маскує обробник). Звернень на
сторінку — сталий набір: зв'язки — seek `IX_SEL_MapStart`, значення — префікс `PK_SourceEventAttributeValue`, комірки —
ключ рядка + `PK_CellValue` + `IX_CellChange_Cell`, видалення — кластерний ключ `aud.StructureChange` за часом.
«Що записав би синк» рахує `PiEventComparison` тим самим `SourceEventRowBuilder`, що й запис (поля — тим самим
`SourceEventFieldPlans.LoadAsync`).

```csharp
public interface ISourceEventViewStore
{
    public Task<IReadOnlyList<PiEventMap>> MapsAsync(int sourceEntityId, CancellationToken ct);
    public Task<PiEventMap?> MapAsync(int mapId, CancellationToken ct);
    public Task<PiEventMapContext> ContextAsync(PiEventMap map, CancellationToken ct);
    public Task<IReadOnlyList<SourceEventPeriod>> PeriodsAsync(PiEventMap map, CancellationToken ct);
    public Task<IReadOnlyList<PiEventLink>> LinksAsync(int mapId, PiEventFilter filter, PiEventCursor? before, int take, CancellationToken ct);
    public Task<int> CountLinksAsync(int mapId, PiEventFilter filter, CancellationToken ct);
    public Task<IReadOnlyList<PiEventLink>> LinksOfRowAsync(long tableInstanceId, string rowKey, int take, CancellationToken ct);
    public Task<IReadOnlyList<PiObservedValue>> ValuesAsync(IReadOnlyCollection<long> linkIds, CancellationToken ct);
    public Task<IReadOnlyList<PiCellValue>> CellsAsync(IReadOnlyList<PiRowAddress> rows, IReadOnlyCollection<int> columnDefIds, CancellationToken ct);
    public Task<IReadOnlyList<PiEventRemoval>> RemovalsAsync(int sourceEntityId, DateTime fromUtc, DateTime toUtc, int take, CancellationToken ct);
}
```

Порівняння (`comparison`): `Match` | `ManualEdit` (причина `KeptManual`) | `NotWritten` (причини `Open`, `OpenAtPeriodClose`,
`PeriodClosed`, `PeriodNotOpen`, `SheetLocked`, `RowLimit`, `Unmapped`, `PeriodChanged`, `Missing`) | `NotUpdated`
(`Pending` — PI дав нове значення після останнього синку) | `NoSourceValue` | `NotComparable` (текст PI довший за
4 000) | `Hidden` (документ чи колонку читач не бачить).

#### `IDataSourceStore`

Конфігурація підключень (`ext.DataSource`) для екрана джерел (`BE-21`,
ФВ-14.3): перелік разом із лічильниками того, що на джерело спирається, пошук
для правки (**вимкнені джерела теж**), зайнятість коду, додавання і вилучення.

Окремий порт, а не метод у `ICollectionStore`: той обслуговує ЗБІР і бачить
лише чинні джерела (`FindDataSourceAsync` відсіює `IsActive = 0`) — для
збирача правильно, для конфігуратора згубно.

```csharp
public interface IDataSourceStore
{
    public Task<IReadOnlyList<DataSourceRow>> ListAsync(CancellationToken ct);
    public Task<DataSource?> FindAsync(int dataSourceId, CancellationToken ct);
    public Task<bool> IsCodeTakenAsync(string code, int? exceptId, CancellationToken ct);
    public Task<DataSourceUsage> CountUsageAsync(int dataSourceId, CancellationToken ct);
    public void Add(DataSource source);
    public void Remove(DataSource source);
}
```

#### `ISourceObjectCatalog`

✎ integ-pi-source-wizard (lane 1): колонки об'єктів RTQP схеми `[Master].[Category]` з метаданих ODBC і попередній перегляд
вʼюхи чи власного запиту (один `SELECT`, `RequireSelectOnly`) — лише читання (D-44); реалізація — `PiSqlClientDataSource`.
Споживач — `GET /api/v1/data-sources/{id}/objects/columns`, `POST /api/v1/data-sources/{id}/objects/preview`.

✎ all1217-pi-data-flow (PI-FLOW v2): `POST …/objects/preview` приймає також `template` + `attributes` (1–20) + необов'язковий `elementId` — поточні значення атрибутів елементів шаблону тим самим запитом за шаблоном, яким читає збір (`PiSqlClient:[код:]TemplateElementValuesQuery`); колонки відповіді — `Element` і імена атрибутів; разом із `view`/`sql` — `422`. Вузол шаблону каталогу (`?template=`) без перевизначеного `CatalogTemplateQuery` читається двома запитами — атрибути шаблону (`[AttributeTemplate]`, ключ `CatalogTemplateAttributesQuery`) і елементи з `ID` (`CatalogTemplateElementListQuery`), без добутку «елементи × атрибути»; однойменні елементи — окремими позиціями за `ID`.

```csharp
public interface ISourceObjectCatalog
{
    public ExternalTransport Transport { get; }
    public Task<IReadOnlyList<SourceObjectColumn>> ColumnsAsync(int dataSourceId, string kind, string name, CancellationToken ct);
    public Task<SourcePreview> PreviewAsync(int dataSourceId, SourcePreviewQuery query, CancellationToken ct);
}
```

#### `ISourceDryRunStore`

✎ integ-pi-source-wizard (lane 4): дані ECR для пробного читання сутності — пояс майданчика (проєкту або першого активного
мапінгу подій сутності) і коди та назви позицій словника для зіставлення колонок ролі Dimension; лише читання, реалізація —
`SourceDryRunStore`. Споживач — `POST /api/v1/sources/{id}/dry-run`.

```csharp
public interface ISourceDryRunStore
{
    public Task<string?> ProjectTimeZoneAsync(int projectId, CancellationToken ct);
    public Task<string?> EntityTimeZoneAsync(int sourceEntityId, CancellationToken ct);
    public Task<IReadOnlyList<string>> RegistryKeysAsync(int registryDefId, CancellationToken ct);
}
```
#### `ISourceCatalogReader`

Каталог імен джерела для мапінгу (ФВ-13.13); реалізація — `PiAfCatalogReader`,
тільки читання (D-44). Споживач — `GET /api/v1/data-sources/{id}/catalog`
(`path`, `search`, `cursor`, `limit` 1–200, типово 50): без `path` — кореневі
елементи, зі шляхом — дочірні елементи й атрибути з UOM. Межа очікування —
`Integration:CatalogTimeoutSeconds` (10 с); не вклалось, джерело лежить або
вимкнене — `503 ECR-INT-0503` (`catalogTimeout` / `catalogUnavailable`),
відмова в автентифікації — `502 ECR-INT-0502`.

```csharp
public interface ISourceCatalogReader
{
    public Task<IReadOnlyList<SourceEntityDescriptor>> BrowseAsync(int dataSourceId, string? parentPath, CancellationToken ct);
    public Task<IReadOnlyList<SourceEntityDescriptor>> AttributesAsync(int dataSourceId, string elementPath, CancellationToken ct);
}
```

> ⚠ **«Перевірити конфігурацію» (ФВ-13.17), `POST /api/v1/data-sources/{id}/probe`,
> тіло `{ path }` (1–500 символів).** До першого збору: пробне читання ОДНОГО
> значення тим самим адаптером, яким потім збиратимуть
> (`IExternalDataSource.ReadAsync`, вікно 30 днів назад, без запису в постійну
> таблицю). Успіх — `{ path, hasValue, valueNumeric, valueString, unitSymbol,
> timestamp, quality }`; `hasValue = false` — шлях є в каталозі, але точки у
> вікні немає. Існування шляху перевіряє КАТАЛОГ (`ISourceCatalogReader`, той
> самий обхід, що для ФВ-13.13, не дубльований) — шлях, якого каталог того
> самого рівня не бачить, дає `404 ECR-INT-0404`
> (`err.ECR-INT-0404.sourcePathNotFound`) з `suggestions`: до 5 найближчих імен
> за відстанню Левенштейна серед елементів і атрибутів того ж рівня; рівень без
> жодного елемента — той самий `404`, `suggestions: []`. Таймаут і недоступність
> — та сама конвенція, що в каталозі: `503 ECR-INT-0503`
> (`probeTimeout`/`probeUnavailable`), відмова автентифікації — `502 ECR-INT-0502`.

#### `ISourceEventMapStore` — API подій джерела (HSE301 A6)

Події джерела (PI Event Frames) → рядки динамічних таблиць
(`FEATURE-HSE301-VIEW` §4.7). Порт обслуговує налаштування мапінгу подій
(`ext.SourceEventMap`/`SourceEventFieldMap`/`SourceEventValueMap`) і читання
таблиці подій (`ext.SourceEventLink`); саму синхронізацію робить
`SourceEventSyncJob` напряму на `EcrDbContext`.

| Маршрут | Право | Що робить |
|---|---|---|
| `GET /data-sources/{id}/event-templates` | `Integration.View`/`Manage` | каталог шаблонів подій і атрибутів (`DiscoverEventTemplatesAsync`); без запиту каталогу — `422 ECR-INT-0422` (`eventQueryNotConfigured`, `queryKindNotConfigured`, `queryKindNotSupported`); `503 ECR-INT-0503` (`catalogTimeout`/`catalogUnavailable`) |
| `POST /data-sources/{id}/probe-events` | `Integration.Manage` | пробне читання подій шаблону, **нічого не пише**; тіло `{ template, fromUtc?, toUtc?, attributes?, maxEvents? }`, типово 30 днів і 20 подій, до 92 днів і 100; `422 err.ECR-REQ-0422.probeEventsInvalid`, `503 probeTimeout/probeUnavailable` |
| `GET /sources/{id}/source-events` | `Read` на документ мапінгу | таблиця подій: стан `Synced`/`Open`/`Missing`/`PeriodClosed`/`PeriodChanged`/`PeriodNotOpen`/`Unmapped`/`RowLimit`, час у поясі проєкту й UTC, ключ рядка `EF-…`, документ і період, `keptManual`, `unmapped`; фільтри `mapId`, `documentId`, `status`(×N), `fromUtc`, `toUtc`, `periodKey`; курсор, `limit` 1–500. Документ, якого користувач не бачить, не існує: його події поза відповіддю й `totalCount`, `mapId` невидимого — `404` |
| `POST /sources/{id}/source-events/sync` | `Integration.Manage` | «Отримати з PI зараз»: `EnqueueCoalescedAsync<ISourceEventSyncJob>`, ціль `source-events-e{id}`, `202 { jobId }`; без активного мапінгу — `422 err.ECR-INT-0422.eventSyncNoMap`. D-464: тіло `{ confirmRemovals: [{ mapId, candidates, rows }] }` (✎ аудит 31.10, G3; порожнє тіло — звичайний синк; `?confirmRemoval=true` прибрано) — підтвердити масове видалення зниклих у PI подій, заблоковане лімітом (`max(10, 20 %)`, ≤ 200 за мапінг; усі рядки вікна мапінгу — завжди), рівно в показаних мапінгах і рівно показані рядки: `rows` — коротка назва їх набору, приходить у блоці разом із `candidates` і повертається незмінною (інша — звичайні межі й новий блок із `changed: true`; бракує — `withoutRows: true`; мапінг не названо в підтвердженні — `notConfirmed: true`): власна ціль `source-events-e{id}-confirm`, запис `aud.StructureChange` (`ext.SourceEntity`, `SourceEventRemovalConfirmed`, `NewJson` з `jobId` і `maps`); невалідне підтвердження — `422 err.ECR-INT-0422.eventRemovalConfirmInvalid`. Підсумок завершеної задачі (`GET /jobs/{id}`) несе `eventRemovalBlocked: { maps, candidates, limit, linked, perMap: [{ mapId, candidates, rows }] \| null, changed?, withoutRows?, notConfirmed? } \| null` (`perMap` коротший за `maps`, коли в підсумку бракує місця: про решту питає наступний прогін) (`SourceEventSyncOutcome`, із сирого конверта `jobs.sourceEventsDone`, параметр `removalMaps`) |
| `GET`/`POST source-event-maps`, `GET`/`PUT`/`DELETE source-event-maps/{id}` | `Integration.View`/`Manage` + грант `Manage` на проєкт документа | CRUD мапінгу; `PUT` — повна заміна (режим об'єму, звуження, поля з відповідностями значень, `isActive` — пауза); слід у `aud.StructureChange` (`ext.SourceEventMap`); `DELETE` зі зв'язками — `409 err.ECR-INT-0409.eventMapHasLinks` |

```csharp
public interface ISourceEventMapStore
{
    public Task<EventMapTableInfo?> FindTargetTableAsync(int tableDefId, CancellationToken ct);
    public Task<EventMapDocumentInfo?> FindDocumentAsync(long documentId, CancellationToken ct);
    public Task<SourceEventMap?> FindMapAsync(int id, CancellationToken ct);
    public Task<IReadOnlyList<SourceEventMap>> ListMapsAsync(int? sourceEntityId, CancellationToken ct);
    public void ReleaseFields(SourceEventMap map);            // до ReplaceFields: усі FK — Restrict
    public Task<SourceEventLinkPage> ReadLinksAsync(SourceEventLinkFilter filter, string? cursor, int limit, CancellationToken ct);
    // … Add/Save/Remove/HasActiveMap/CountLinks — див. src/Ecr.Application/Ports/ISourceEventMapStore.cs
}
```

> ⛔ Усі зовнішні ключі моделі — `Restrict` (без каскаду в базі й у EF), тому заміна
> полів мапінгу спершу позначає старі поля й відповідності до видалення
> (`ReleaseFields`), а вже потім `SourceEventMap.ReplaceFields` очищає колекцію.

#### `IRowWindowMapStore` — прив'язки вікна рядка (HSE301 A1)

Налаштування «атрибут PI → колонка, вікно = рядок» (`FEATURE-HSE301-VIEW` §4.4):
`ext.RowWindowMap` із джерелами `ext.RowWindowSource`. Підтягування значень робить
`RowWindowFetchJob`; порт обслуговує лише CRUD.

| Маршрут | Право | Що робить |
|---|---|---|
| `GET row-window-maps?tableDefId=&sourceEntityId=`, `GET row-window-maps/{id}` | `Integration.View`/`Manage` | перелік (обидва фільтри необов'язкові; `sourceEntityId` — прив'язки, що мають джерело на цій сутності) і одна прив'язка з кодами колонок, джерелами й `rowVersion` |
| `POST row-window-maps` | `Integration.Manage` + грант `Manage` на кожен проєкт, що використовує колонку-ціль | `201`; `404 ECR-INT-0405` (колонки), `ECR-UOM-0404` (одиниці), `ECR-INT-0404` (сутності джерела); `422 ECR-INT-0422` (`windowColumnsNotDate`, `targetNotDecimal`, `selectorNotInTable`, `rowWindowTargetNotInTable`, `rowWindowPolicyOutOfRange`, `rowWindowSelectorWithoutColumn`), `ECR-REQ-0422` (`rowWindowSourceInvalid`, `rowWindowSummaryUnknown`); `409 ECR-INT-0409` (`rowWindowTargetTaken`, `rowWindowSelectorTaken`) |
| `PUT row-window-maps/{id}` | те саме | повна заміна вікна, селектора, згортки, порогів, `isActive` (пауза) і джерел; таблиця й колонка-ціль — ключ і не змінюються; `rowVersion` не збігається — `409 err.ECR-INT-0409.rowWindowConcurrency` |
| `DELETE row-window-maps/{id}` | те саме | `204`; із записами провенансу (`ext.RowWindowValue`) — `409 err.ECR-INT-0409.rowWindowMapHasValues`, вихід — пауза |

#### `IFieldMapConversionStore` — перевід legacy-мапінгів комірки на прив'язки (D-603, крок 10)

Кандидати (мапінги з `TargetRowKey` у межах сутності, таблиці чи версії шаблону, ≤ 2000 + 1) з колонкою, таблицею, ознаками
«комірку ділять кілька мапінгів», «комірка вже має прив'язку», «рядок є в шаблоні»; таблиці з незакритими періодами
старої версії, куди мапінг досягає через `MappingTargetResolver.Correspondences`; підрахунок і позначення людських
значень комірок (лише оригінали, `SheetCopyId IS NULL`; походження — `CellChangeOrigins.HumanOriginsSql`). Запис
позначок — у транзакції обробника, без змін значень.

`KeepHumanCellsOfReturnedMonthsAsync(projectId?, fromPeriodKey, toPeriodKey, at)`: the same marks for months that came back from the archive, where a
connection made meanwhile found no numbers. Submitted and approved months get them too; the mark names the one who made the connection. Called by
`ArchiveRestoreExecutor` for the whole year (`projectId` is `null`) and by `UnarchiveProjectHandler` for the project it opens (in the job
`IUnarchiveProjectJob` once for each month: for a column of a month the journal is read only for that month, for a column of the whole year for the year). The command may run
for an hour, or as long as the caller allows when that is more; `UnarchiveProjectHandler` locks the project first (`IProjectTemplateStore.LockProjectAsync`).
The marks are inserted in portions of 4,000 with row locks, so that other projects do not wait for the whole table; those of `KeepHumanCellsOfProjectAsync`
(the move of a project) too.

#### `IProjectVersionPath` - the kept path of a project through the versions of a template (F187)

Each finished move writes one record `Project.VersionPath` into `aud.StructureChange` in its own transaction (`VersionPathRecord`: ids of versions, tables and
columns, no codes and no numbers; more than 20,000 pairs - the record says `isCut` and keeps none). The page and the file of the journal leave that text out: a
person reads one line in the reason (`audit.reason.versionPath*`). A load reads the beginning of each record, and the pairs only of the moves that ended after
the oldest entry it has; each write of a load looks for new moves. `ReadStartAsync(projectId, versionId)`, right before the
move: since when the path is known and whether all of it is. `CountRenamesAsync(projectId, templateId)`: how many renames the project has kept; another number
later means a move without a record. Readers of the journal (`EntriesUnderCodesOfToday`: the load of a source, the marks on typed numbers, "where this value
comes from") tell by it which column of today an entry belongs to when a project has come back to a version. Records join only without a gap; what lies before a
gap is judged by the kept renames alone, as before.

`KeepHumanCellsOfFoldAsync(cells, projectId, fromPeriodKey, toPeriodKey, at)`: the same for the months a fold is about to write
(`MaterializeCollectedDataJob`), only in the documents of its project. A mark that another fold sets at the same moment is waited for, not set twice.

#### `ICellFillers` - one machine writes a cell

`FindAsync(columnDefIds, rowKey?)`: what fills the cells already (formula or methodology, binding, field mapping, time windows of the rows,
event mapping), one command. Asked by `POST entity-field-maps` (with `targetRowKey`), `POST row-window-maps`, `POST`/`PUT source-event-maps`,
`POST cell-bindings` and by a new formula of a row or a cell. The second one is refused with `409 ECR-INT-0409` (`cellFilledBy*`,
`columnFilledBy*`); pairs set up before go on. A total beside rows with time windows is no conflict.

`HoldAsync(columnDefIds)`: one filler at a time in the table of these columns, until the end of the transaction. Everybody who saves a filler
takes it first and calls `FindAsync` after it, in the same transaction: of two people in the same moment the second one is refused.

`SharedOfSourceAsync(sourceEntityId)`: the cells one source fills together with something else, one command. `CollectionJob` asks it once per
run and writes one warning with the count and the first few cells.

`FindCellsAsync(cells)`: `FindAsync` for many single cells (column and row key), one command however many they are.

#### `ICellBindingCarryStore` - bindings of cells to PI when a project moves (F342)

A binding (`ext.CellSourceBinding`) belongs to one version of the template and acts in every project on it. The move of a project copies it to the
column its owner names; the former one stays for the months on the old version. `ListAsync(source, target)`: the active bindings of the source version and
all of the target. `OthersOnVersionAsync(projectId, versionId)`: does another project stand on the version, now or in any step of its timeline - then nothing is
copied. `CopyAsync(cells)`: copies as they are, only to cells without any binding; no field mapping is made. What does not go along the preview of
`POST documents/{id}/migrate-version` names: `items[].kind` `PiSourceRemoved`, `PiSourceTaken`, `PiSourceNotFitting`, `PiSourceSharedVersion`, and the
warning `piSourcesLost`. The address of the source stands there only for those who may see the sources (`Integration.View`/`Manage`).

#### `ICellSourceBindingStore` — прив'язки комірки місячної колонки до PI (D-603, крок 3)

Налаштування «тег PI → комірка (колонка місяця, рядок) шаблону з власним вікном» (`ext.CellSourceBinding`). Один
тег живить M1..M12 рядка — кожен місяць своєю прив'язкою. Тег збирає наявний `ext.EntityFieldMap` пари
(сутність, поле); немає — заводиться «сирий» (адресат — перша колонка запиту, `TargetRowKey NULL`, одиниці колонки, а без неї — рядка: `FindRowUnitIdAsync`;
`D-118`). Синк значень (`ext.CellSourceValue`) — окремий крок; порт обслуговує лише налаштування. Читання — без
відстеження й одним запитом (`IX_CellSourceBinding_Table`); журнал — `aud.StructureChange` (`ext.CellSourceBinding`,
для «сирого» мапінгу — ще й `ext.EntityFieldMap`) в одній транзакції із записом.

| Маршрут | Право | Що робить |
|---|---|---|
| `GET tables/{tableDefId}/cell-bindings` | `Integration.View`/`Manage` | чинні прив'язки таблиці (колонка, місяць, рядок, мапінг, сутність і поле, згортка, `isStep`, `window`, `allowManualOverride`, `rowVersion`); таблиці немає — `404 err.ECR-INT-0405.table` |
| `GET tables/{tableDefId}/cell-binding-support` | `Integration.View`/`Manage` | ✎ integ-pi-binding-next: `{bindable, reasonKey, table, yearCells}` — чи приймає таблиця прив'язки; pi-binding-year: також таблиці річної розкладки (комірка, позначка й значення PI — у місяці-власнику), тож зараз завжди `bindable = true`; `yearCells` — таблиця річна, тож прив'язати можна й комірку без місячної колонки (число місяця рядка або найновішого місяця з даними); клієнт ховає дію й пояснює ДО форми; таблиці немає — `404 err.ECR-INT-0405.table` |
| `POST cell-bindings` | `Integration.Manage` + грант `Manage` на кожен проєкт таблиці | `{rowKey, columnDefIds[1..12], sourceEntityId, sourceField, aggregation (8 видів), isStep, window (CalendarMonth \| Custom: зсув місяця, день, година початку й кінця), allowManualOverride = true, dryRun}` → `201 {dryRun, fieldMap {id, created, isActive}, bindings[], windowPreview, manualCells}` (пробний — `200`, нічого не пише, `id = 0`; `manualCells` — скільки комірок уже мають число людини: вони лишаються, запис ставить на них позначку ручного значення, також у затверджених і закритих місяцях); `404 ECR-INT-0405` (`column`, `table`), `ECR-INT-0404` (`sourceEntity`); `409 ECR-INT-0409` (`bindingTargetIsFormula`, `bindingTargetHasLegacyMap`, `bindingCellTaken`); `422 ECR-INT-0422` (`bindingNotMonthColumn` — лише не річна таблиця, `bindingTargetNotNumeric`, `bindingColumnsNotOneTable`, `bindingRowNotFound` — фіксована таблиця без такого `cfg.RowDef`, `cellWindow.partOutOfRange`, `cellWindow.daysBeforeEndOutOfRange` — «N днів до кінця місяця» поза 1…28, `{field, days, max}`, `cellWindow.lengthOutOfRange`), `ECR-REQ-0422` (`cellBindingRequestInvalid`) |
| `PUT cell-bindings/{id}` | те саме | `{aggregation, isStep, window, allowManualOverride, rowVersion}`; комірка й тег — ключ і не змінюються; знята чи відсутня — `404 err.ECR-INT-0404.cellBinding`; `rowVersion` не збігається — `409 err.ECR-INT-0409.cellBindingConcurrency` |
| `DELETE cell-bindings/{id}` | те саме | `204`; знімає (`IsActive = 0`), значення PI й позначки ручного значення лишаються |
| `POST cell-bindings/window-preview` | `Integration.View`/`Manage` | `{year (2000..2100), window, tableDefId?}` → межі 12 місяців (`localFrom`/`localTo` без зони, `fromUtc`/`toUtc`) у поясі проєкту таблиці (найменший Id; без таблиці чи її проєкту — пояс майданчика за `RoleValidityCalendar.SiteZoneOf`; немає й його — `SourceDryRunHandler.DefaultTimeZoneId`) тим самим `CellWindowRule.Resolve`, що й синк; `422 err.ECR-REQ-0422.cellWindowPreviewYear` |
| `POST cell-bindings/convert-legacy` | `Integration.Manage`; грант `Manage` на проєкти таблиці — інакше відмова рядка (`err.ECR-AUTH-0403.*`), без назв прихованих проєктів | крок 10, «Перевести на прив'язку»: `{sourceEntityId \| tableDefId \| templateVersionId — рівно одне, fieldMapIds?, dryRun}` → `200 {dryRun, convertible, converted, manualCellsKept, rows[]}` — рядок на legacy-мапінг на одну комірку (`TargetRowKey` задано): `ok` або `errorCode` + `messageKey` + `params` (`legacyMapTargetDeleted`, `legacyAggregationUnsupported`, `bindingNotMonthColumn`, `bindingTargetIsFormula`, `bindingTargetNotNumeric`, `bindingRowNotFound`, `legacyMapCellShared` (рахує і призупинені мапінги: їх можна запустити знову), `bindingCellTaken`, `legacyMapVersionSplit` — є незакриті періоди старої версії, куди мапінг досягає через перенесення «з місяця»). Застосування — одна транзакція: адресат мапінгу знято (мапінг лишається якорем збору, журнал `ConvertFieldMapToCellBinding`), прив'язка тієї самої комірки, згортки й `isStep` календарним місяцем, людські значення комірок (останнє походження в `aud.CellChange` — людське) — позначки PI (`doc.CellFormulaOverride`, `SourceKind = 1`); значення й журнал комірок не змінюються, перерахунку немає; повтор нічого не пише. `422 err.ECR-REQ-0422.legacyConversionScope` / `legacyConversionTooMany` (понад 2000), `404` (`sourceEntity`, `table`, `templateVersion`), `409 err.ECR-INT-0409.legacyMapChanged` (мапінг змінено між плануванням і записом) |

Слід кожної зміни — у `aud.StructureChange` (`ext.RowWindowMap`, `ФВ-12.10`).

```csharp
public interface IRowWindowMapStore
{
    public Task<RowWindowMap?> FindMapAsync(int id, CancellationToken ct);
    public Task<IReadOnlyList<RowWindowMap>> ListMapsAsync(int? tableDefId, int? sourceEntityId, CancellationToken ct);
    public Task<bool> TargetTakenAsync(int tableDefId, int targetColumnDefId, CancellationToken ct);
    public void ReleaseSources(RowWindowMap map);             // до ClearSources: FK_RWS_Map обов'язковий
    public Task<int> CountValuesAsync(int mapId, CancellationToken ct);
    // … FindColumns/Add/Save/Remove — див. src/Ecr.Application/Ports/IRowWindowMapStore.cs
}
```

> ⛔ **Джерела даних — без сховища секретів** (`BE-21`, пряме рішення людини на
> `Q15-06`): «Windows-автентифікація службового облікового запису; секретів у
> застосунку немає». Тому в `SaveDataSourceRequest` поля секрету НЕМАЄ і
> маршруту `PUT …/{id}/secret` не існує — на відміну від каналів сповіщень, де
> секрет (пароль SMTP, URL вебхука) неминучий. У відповіді лишається
> `hasSecret`: ознака того, що середовище все-таки дає секрет під це джерело
> (`ISecretProvider`, ім'я `DataSource.<CODE>`), без самого значення.
>
> ⛔ Наслідок, на який і поставлено перевірку: коли сховища секретів немає,
> єдиний спосіб покласти пароль у базу — вписати його в НЕСЕКРЕТНЕ поле. Для
> транспорту `Sql` адреса і є рядком з'єднання, тож `POST`/`PUT` відмовляють
> (`422 ECR-REQ-0422`, `err.ECR-REQ-0422.dataSourceEndpointCarriesSecret`)
> адресі з `Password=`, `Pwd=`, `sig=`, ключем API або частиною
> `scheme://user:pass@host`. Відмова не повторює введеного, але називає поле:
> `field` = `endpoint` | `secondaryEndpoint`; несуть обидві — `endpoint`
> (перевірка в порядку полів форми, до першої відмови).
>
> ⚠ **Версія рядка.** `DataSourceView.rowVersion` — Base64 від
> `ext.DataSource.RowVersion`. `PUT` і `DELETE /api/v1/data-sources/{id}`
> вимагають `If-Match` із цим значенням (у лапках або голим) — той самий
> контракт, що в розкладах збору: заголовка немає — `422 ECR-REQ-0422`
> (`err.ECR-REQ-0422.dataSourceIfMatch`); версія чужа — `409 ECR-JOB-0409`
> (`err.ECR-JOB-0409.dataSourceChanged`, у деталях — чинна `rowVersion`).
> Перевірка йде після права й пошуку рядка, до перевірки тіла.
>
> ✎ integ-source-delete-cascade (17.12, «Кошик 30 днів + блок»): `DELETE /api/v1/data-sources/{id}` — **кошик, не заборона**.
> Спершу `GET …/delete-impact` (усе, що зачепить: сутності, потоки, документи за статусами, проєкти, методології,
> довідники, розклади, набори звітів; лічильники рядків з плану стирання за моделлю EF). Погоджене, архів або STREAMVALUE
> блокують (`409` з переліком), значення в документах-чернетках лишаються. Видалене ховається й не збирається; стирання —
> задача `ISourceDeletionPurgeJob` порціями `Sources:PurgeBatchSize` після `Sources:DeleteRetentionDays`; до того — `…/restore`.
> Код видаленого об'єкта зайнятий до стирання.
>
> ⚠ `POST /api/v1/data-sources/{id}/test` опитує джерело ТИМ САМИМ адаптером,
> яким потім збиратимуть (`IExternalDataSource.DiscoverAsync`). Причина
> обов'язкова і йде в `aud.SecurityEvent`; друга проба того самого джерела під
> час чинної — `409 ECR-JOB-0409`. Відмова джерела — це `{ ok: false, error }`
> зі статусом `200`, а не помилка запиту.

#### `ITemplateStructure`

Синхронний доступ до вже завантаженого знімка структури версії.

```csharp
public interface ITemplateStructure
{
    public interface ITemplateStructure
}
```

#### `IScriptPreviewRunner`

Прогін скрипта методології на документі «насухо» для редактора (MS, `POST …/script/preview`): що вибрано, що
пораховано, нічого не пишеться. Авторська сторона (право, доступ до документа, компіляція й перевірки) віддає
виконавцю вже перевірений текст; реалізація живе в проєкті розрахунків.

```csharp
public interface IScriptPreviewRunner
{
    public Task<ScriptPreviewResult> RunAsync(ScriptPreviewRequest request, CancellationToken ct);
}
```

#### Скрипт версії методології (MS): ендпоінти редактора

Контролер `MethodologyScriptController`, маршрут `api/v1/methodologies/{id}/versions/{vid}/script`. Кожна дія
спершу перевіряє право, потім що версія `vid` належить методології `id` (чужа чи неіснуюча версія — одна
`404 ECR-CALC-0404`, `messageKey` `err.ECR-CALC-0404.version`). Без права — `403`; без входу — `401`.

| Метод і шлях | Право | Тіло → відповідь | Коди помилок |
|---|---|---|---|
| `GET …/script` | `Calculation.View` | → `MethodologyScriptDto` | `404` |
| `PUT …/script` | `Calculation.EditFormula` | `{ text, expectedHash? }` → `MethodologyScriptDto` | `404`; `409 ECR-CALC-0409` (`scriptNotEditable`, `scriptChanged`); `422 ECR-CALC-0422` (`scriptEmpty`, `scriptTooLarge`) |
| `POST …/script/validate` | `Calculation.View` | `{ text }` → `ScriptValidationDto { diagnostics[], outline }` | `404`; `422 scriptTooLarge` |
| `POST …/script/preview` | `Calculation.View` + доступ до документа; прогін `text`, що відрізняється від збереженого, — ще `Calculation.EditFormula` (AZ-1) | `{ text?, documentId, periodKey, tableInstanceId?, maxRows? }` → `ScriptPreviewDto { tables[], diagnostics[] }` | `403 ECR-AUTH-0403` (`scriptPreviewRestricted`; `permission` — власний текст без `Calculation.EditFormula`; `scriptPreviewRegistryDenied`, `scriptPreviewSourceDocumentDenied`, `scriptPreviewStreamDenied` — текст читає довідник під забороною, недоступний документ-джерело `DOCVALUE` чи довідкові потоки без глобального `Calculation.View`, AZ-1); `404` (версія чи документ); `422 ECR-CALC-0422` (`simulatePeriodInvalid`, `scriptEmpty`, `scriptTooLarge`, `scriptPreviewUnavailable`, `scriptPreviewModuleLevel` — версія рівня Module) |
| `POST …/script/format-const` | `Calculation.View` | `{ text }` (літерал константи) → `FormatConstDto { text?, kind?, diagnostics[] }` | `404`; `422 scriptTooLarge` |

- `MethodologyScriptDto`: `engine` (`Script`/`Formulas`), `text` (порожній, якщо тексту ще немає), `hash` (SHA-256
  тексту в hex малими літерами, переводи рядків нормалізовано до `\n`; порожній рядок — тексту ще немає), `isDraft`,
  `diagnostics[]`, `outline`. Діагностика: `{ code, messageKey (script.<code>), params, line, column, length, message }`
  (рядок і колонка з 1; `message` — англійський запасний текст). `outline`: `{ tables[{ code, templateCode, alias }],
  inputs[{ name, optional }], outputs[{ code, unit, perSubstance }], substances[], imports[], constants[{ name, kind:
  scalar|map, line }], variables[{ name, line }], functions[{ name, parameters[], line }] }`.
- `PUT`: текст зберігається ЗАВЖДИ, навіть із діагностиками; виходи, речовини, імпорти й таблиці читання
  матеріалізуються лише коли діагностик немає. `expectedHash` — хеш, з якого виходив редактор: не збігся —
  `409 scriptChanged` (у `details` — поточний `hash`); порожній чи відсутній — звірки немає. `409 scriptNotEditable` — версія не
  чернетка або не рушія `Script`. Порожній (чи з самих пробілів) текст — `422 scriptEmpty`.
- ⛔ Межа тексту **1 000 000 знаків** (`ScriptAnalyzer.MaxTextLength`): довший — `422 ECR-CALC-0422`, `messageKey`
  `err.ECR-CALC-0422.scriptTooLarge`, `details.limit` = `"1000000"`; діє для `PUT`, `validate`, `preview` (якщо `text`
  передано) і `format-const`. Межа компілятора — 200 000 знаків (діагностика `tooLarge`, не помилка запиту): текст між
  двома межами зберігається, але з діагностикою.
- `preview`: порожній `text` — береться збережений текст версії. Текст з діагностиками не виконується — повертаються
  `tables: []` і діагностики. `maxRows` обмежується до 1…200 (типово 50). `periodKey` — місяць `РРРРММ` (інакше
  `simulatePeriodInvalid`). Нічого не записує. Доступ як до результатів розрахунку документа; профіль з обмеженим
  доступом до колонок — `403 scriptPreviewRestricted`.
- `format-const`: друкує літерал із розібраних значень (коментарі й вихідний запис чисел губить). Редактор таблиць
  коефіцієнтів ним НЕ користується: клієнт друкує сам, зберігаючи коментарі й запис чисел, а ендпоінт лишається для
  сторонніх клієнтів. Нерозібраний літерал — `200` із `text: null` і `diagnostics[]` (позиції — у вхідному тексті).
- У OpenAPI-знімку (`contracts/openapi.snapshot.json`) для `validate` і `format-const` оголошено лише `200`/`404`;
  `422 scriptTooLarge` і `403` повертаються, але атрибутами `ProducesResponseType` не описані.
- Публікація версії зі скриптом — спільний `POST /api/v1/methodologies/{id}/versions/{vid}/publish` (права
  `Calculation.Publish`; автор може публікувати власну версію, `D-440`): помилки скрипта дають `422 ECR-CALC-0422` з
  переліком `problems[]` (`messageKey` кожної — `script.<code>`, підстановки — параметри діагностики плюс `line`/`col`).
  Старі маршрути правки формул, констант, категорій, правил, речовин і виходів для такої версії — `409 ECR-CALC-0409`
  (`scriptManaged`).

#### Перенесення методологій на скрипт (MS 8.5) і допоміжні читання

Порти: `IVersionSourceReader` (`LoadAsync(versionId)` → `LoadedVersion`: старий вміст версії в моделі `VersionSource` — з нього рахується відбиток джерела) і `IScriptMigrationStore` (`GetImporterVersionsAsync(libraryMethodologyId)` — версії, що імпортують бібліотеку, для перевірки групи перемикання).

- `ScriptPreviewRow` має `inputs: [{ name, value, text, unitId }]` — входи вибраного рядка (поля, які читає скрипт,
  місячні — розв'язаними іменами аргументів) для золотого тесту «з рядка»; для решти рядків порожньо.
- `GET /methodologies/script/tables?codes=` → `ScriptTableDto[]`: `{ requested, templateCode, tableCode, columns:
  [{ code, dataType, isMonthColumn, monthNumber, unitCode }], monthAliases[] }` (живі таблиці; код без живої таблиці
  у відповіді відсутній; `422 scriptTablesCodesInvalid` — кодів немає чи понад 50).
- `POST /methodologies/{id}/versions/{vid}/script/parity` — тіло `{ documentId, periodKey }`; право `Calculation.Publish` + доступ до
  документа (як у перегляду; профіль з обмеженим доступом до колонок — `403 scriptPreviewRestricted`). Порт `IScriptParityRunner`
  (реалізація — `ParityComparer` проєкту розрахунків): для кожного оригінального екземпляра таблиці документа за період, до
  якого методологію прив'язано активно, порівнює старий шлях із ЗБЕРЕЖЕНИМ (тіньовим) текстом версії. Відповідь `{ targets,
  rowsCompared, valuesCompared, mismatchCount, truncated, mismatches: [{ tableInstanceId, rowKey, aspect, old, new }] }`
  (до 500 розбіжностей). Нічого не пише. Працює для версій обох рівнів (Configuration — вибір рядків правилами/`rows`; Module/HSE400 — усі рядки таблиці «місяці в колонках», порівнюються ще й кроки-причини `trace.steps`); `422 scriptEmpty` — текст порожній.
- `POST /methodologies/script-migration/apply?dryRun=` — тіло: пакет `pack` `{ format, formatVersion, entries:
  [{ methodologyCode, version, effectiveFrom, text, sourceFingerprint }] }`; відповідь `{ dryRun, applied, refused,
  entries: [{ methodologyCode, version, versionId, status: applied|wouldApply|refused, reason, message, details[] }] }`.
  Відбиток джерела рахується з БАЗИ тим самим `Fingerprint`, що й в інструменті; текст мусить компілюватися без
  діагностик (бібліотеки з тіньовим скриптом із цього ж пакета годяться, порядок не важить). Рушій не змінюється.
- ✎ P-1124-2: `POST /methodologies/script-migration/finalize` — тіло `{ reason, entries: [{ versionId, scriptHash, proof, provenValues, text? }] }`;
  відповідь `{ finalized: [{ versionId, methodologyCode, version, proof }], formulasVersionsLeft }`. ОДНОРАЗОВЕ остаточне перенесення
  НЕ чинних формульних версій (витіснених, виведених, чернеток) на Script тим самим Id: хеш тексту = доведеному, доказ із ≥ 1
  значенням (`reference|synthetic|legacy|stored`) або перевірений `noRules`/`unusedLibrary`, компіляція, склад = наявному; вміст
  формул — у `aud.PublicationEvent` (`scriptMigration.finalize`). Будь-яка проблема — `422 finalizeRefused`, нічого не змінено;
  формульних версій немає — `409 finalizeNothingLeft`.
- `POST /methodologies/script-migration/switch` — тіло `{ versionIds[], engine: Script|Formulas, reason }`; відповідь
  `{ engine, versions: [{ versionId, methodologyCode, version }] }`. Одна транзакція; на `Script` — текст без
  діагностик, склад зі скрипта (виходи/речовини/імпорти) збігається з наявним (`422 switchChecksFailed`, `problems[]`),
  бібліотека й усі опубліковані імпортери в одній групі (`422 switchGroupIncomplete`; Deprecated-версії групи не
  вимагаються — вони на Script не перемикаються, PSS-23); пише таблиці читання й залежності. Версія
  має бути опублікованою чи виведеною з обігу (`409 scriptSwitchNotPublished`). Домен: `MethodologyVersion.SwitchEngineForMigration`.
  Подія журналу публікацій на кожну версію (`ChangeReason` = причина).

#### `IUnitCatalog`

Довідник одиниць uom.* у формі, потрібній перевірці публікації.

```csharp
public interface IUnitCatalog
{
    public interface IUnitCatalog
    public Task<UnitCatalogSnapshot> GetAsync(CancellationToken ct);
}
```

F82, limits of a unit: `UnitRef.MinValue`/`MaxValue` (`uom.Unit`, both may be `null`) are the least and the greatest number the unit can
carry. `GET`/`PUT /units/{id}` have them as `limits { min, max }`; a body without `limits` keeps them. A row of a template may have a unit
(`RowDef.UnitId`, `unitId` in the structure and in the body of the row: `0` removes, `null` keeps); it counts for the columns without a unit.
The check gives a finding `UNIT-LIMIT` (`validation.unit.outside`, `.below`, `.above`) for an entered number outside of them: an error,
which stops the submission, in versions with `TemplateVersion.EnforcesUnitLimits`, else a warning of the check only. Usage kind: `templateRow`.
In a cell nobody can edit in a document (a read-only column or row, a source binding without a number by hand) the keys are
`validation.unit.lockedOutside`, `.lockedBelow`, `.lockedAbove`: they name who can correct it. One check names at most 5,000 of them,
`validation.unit.more` has the number of the rest. The text names the unit by its symbol; a unit whose symbol is its code (the seeded ones) is written
as the pages write it (`UnitSymbolText`, `pct_vol` - `% vol`). A number shared by the year (no month column, no month of the row) is found by the check of every month, as
by its submission; the finding carries `sharedByYear` in its stored parameters. `GET .../validation?year=true` returns it once, with the first month whose sheet
is not submitted, and the document list counts it once in a year (`se`, `sw` of the saved counts).
A number a person put in place of a formula is an entered one; results and column defaults are not compared. Migration UL01 gives the limits
to units in use where they have none and sets `EnforcesUnitLimits` in drafts; published versions keep 0. A copy and an import enforce.
`Down` keeps the limits, the units of rows and the versions that refuse in `cfg.KeptUnitLimit`, `cfg.KeptRowUnit`, `cfg.KeptUnitLimitVersion`; the next `Up`
takes them back.

#### `IUnitStore`

Заведення нової одиниці довідника `uom.Unit` (UI-аудит, lane 4). Окремий від
`IUnitCatalog` навмисно: той — кешований знімок для перевірки публікації,
цей — звичайний репозиторій для адміністративного запису.

```csharp
public interface IUnitStore
{
    public interface IUnitStore
    public Task<Unit?> FindUnitByCodeAsync(string code, CancellationToken ct);
    public Task<bool> DimensionExistsAsync(byte dimensionId, CancellationToken ct);
    public void AddUnit(Unit unit);
}
```

#### `IWhereUsedStore`

«Де використовується» константа методики і колонка шаблону (ФВ-8.14).

```csharp
public interface IWhereUsedStore
{
    public Task<int?> FindConstantMethodologyAsync(int methodologyVersionId, string code, CancellationToken ct);
    public Task<IReadOnlyList<VersionFormulaText>> ListVersionFormulasAsync(int methodologyVersionId, CancellationToken ct);
    public Task<bool> ColumnExistsAsync(int columnDefId, CancellationToken ct);
    public Task<UsageResponse> FindColumnUsageAsync(int columnDefId, int take, CancellationToken ct);
}
```

#### `IUserPreferenceStore`

Налаштування інтерфейсу користувача `sec.UserPreference` (BE-20). Кожен метод
бере `userId` явно: чужих налаштувань порт не бачить.

```csharp
public interface IUserPreferenceStore
{
    public Task<IReadOnlyList<UserPreference>> ListAsync(int userId, CancellationToken ct);
    public Task<UserPreference?> FindAsync(int userId, string key, CancellationToken ct);
    public Task<int> CountAsync(int userId, CancellationToken ct);
    public void Add(UserPreference preference);
    public void Remove(UserPreference preference);
}
```

#### ~~`IRecalculationApprovalStore`~~

✎ 2026-11-07 (`D-468`, квіз людини): порт, сховище, обробники й ендпоінти погоджень перерахунку закритого
періоду прибрано — закритий місяць має один шлях: Reopen (з причиною) → звичайний перерахунок. **[debt]** Таблиця
`calc.RecalculationApproval` (і сутність `RecalculationApproval` у моделі EF) лишається БЕЗ міграції: у неї ніхто не
пише й ніхто не читає; прибрати — окремою міграцією за токеном.

#### `IEffectiveAccessStore`

Джерела доступу до ресурсу (довідник, проєкт, аркуш, таблиця, колонка) для розрізу «ресурс → рівень →
грант ролі» (`ФВ-6.16`, `D-220`): `ResourceExistsAsync`, `ResolveChainAsync` (предки аркуша, таблиці й
колонки в шаблоні проєкту) і `ListSourcesAsync` (призначення людини плюс те, що їхні ролі кажуть про
ресурс). Нічого не вирішує — рівень дає `AccessProfile` (для аркуша/таблиці/колонки — `EditRules.Effective`).

`GET …/effective-access?resource=Sheet:{id}|Table:{id}|Column:{id}&projectId={id}`: `projectId` обов'язковий
(id аркуша, таблиці й колонки — версії шаблону, спільної для проєктів). Відповідь несе `caveat`
(`DocumentStateNotConsidered`) і `projectId`, а внески — `inheritedFrom` (`Project:3`, `Sheet:7`): розріз
не знає стану документа й звужень області періодами.

#### `IUserStore`

Доступ до облікових записів для use-cases безпеки.

```csharp
public interface IUserStore
{
    public interface IUserStore
    public Task<User?> FindBootstrapAdminAsync(CancellationToken ct);
    public Task<User?> FindByUserNameAsync(string userName, CancellationToken ct);
    public Task<User?> FindByIdAsync(int userId, CancellationToken ct);
    public Task<bool> HasActiveDomainAdminAsync(string permissionCode, CancellationToken ct);
    public Task<User?> FindByWindowsSidAsync(string sid, CancellationToken ct);
    public void Add(User user);
    public void RecordAttempt(LoginAttempt attempt);
    public Task GrantRoleAsync(User user, string roleCode, CancellationToken ct);
    public Task<Common.PagedResult<Security.UserView>> ListAsync(
    public Task<IReadOnlyList<Security.RoleView>> ListRolesAsync(CancellationToken ct);
    public Task<int> AddRoleAsync(Role role, IReadOnlyList<string> permissionCodes, CancellationToken ct);
    public Task<IReadOnlyList<Security.ResourceGrantDto>> ListGrantsAsync(int roleId, CancellationToken ct);
    public Task ReplaceGrantsAsync(
    public Task<int> RotateStampsForRoleAsync(int roleId, CancellationToken ct);
    public Task<IReadOnlyList<string>> FilterUnknownAsync(
    public Task<IReadOnlyList<string>> FilterDangerousAsync(
    public Task<PasswordPolicy> GetPolicyAsync(User user, CancellationToken ct);
}
```

#### `IValidationResultStore`

```csharp
public interface IValidationResultStore
{
    public interface IValidationResultStore
    public Task SaveAsync(ValidationSummary summary, CancellationToken ct);
    public Task<ValidationSummary?> GetLatestAsync(long documentId, int periodKey, CancellationToken ct);
}
```

#### `IDocumentVersionStore`

Версії документа для порівняння (ФВ-5.22): зрізи подання `calc.SubmissionSnapshot`, поточні комірки в тій самій формі, підписи рядків (зокрема видалених) і коди колонок. Сигнатури — у `src/Ecr.Application/Ports/IDocumentVersionStore.cs`.

#### `IDocumentVersionMigrationStore`

Перенос документів на нову версію шаблону (ФВ-7.5, `GET`/`POST /api/v1/documents/{id}/migrate-version`,
право `Template.Edit`). Версія шаблону живе на проєкті, тому переносяться всі документи
проєкту документа однією транзакцією: рядок проєкту під `UPDLOCK`, план перераховується
під блоком (`VersionMigrationPlanner`, відповідність лише за кодами), далі один пакет SQL
переносить комірки, рядки, екземпляри таблиць, шапку, індекс пошуку, склад аркушів і
стани погодження й перемикає `Project.TemplateVersionId`. `dryRun = true` лише рахує звіт.
Режим `Safe` відмовляє, якщо зникло б чи змінило тлумачення бодай одне введене значення,
`Presentation` — на будь-яку структурну різницю: `422 ECR-SCHM-0422`. Архівований проєкт —
`409 ECR-DOC-0409`. Подані чи затверджені аркуші (LP-32, «locked-safe»): перенос іде, якщо план їх НЕ зачіпає
(лише додані колонки/таблиці/аркуші, розширення Precision/Scale, презентація) — статус, значення й журнал
погодження лишаються, звіт каже скільки: `lockedSheetsCarried`; якщо зачіпає (втрата/видалення, звуження чи зміна
типу, нові рядки фіксованої таблиці, перейменування) — `409 ECR-DOC-0409` (`migrateSheetsLocked`) з
`lockedSheetsAffected` і переліком `lockedSheetItems` (код аркуша, період, статус; без імен і значень).
✎ V-7 (рішення PO 11.11, `D-497`): ручне значення замість формули (D-461), якого формула цільової версії не дозволяє,
на поданому/затвердженому аркуші — окрема відмова `lockedOverridesLost` → `409 ECR-DOC-0409`
(`migrateLockedOverrides`), звіт `lockedOverridesLost` (кількість позначок) і `lockedOverrideItems` (код аркуша,
період, статус; ≤ 200), без значень; після повернення аркуша в роботу перенос знімає позначку, як для решти D-461.
Числа
затверджених аркушів не перераховуються до повернення в роботу, розрахункові числа поданих - перераховуються після переносу. Ціль не опублікована,
з іншого шаблону чи та сама — `422 ECR-TMPL-0422`. Подія — `aud.SecurityEvent`
(`DocumentVersionMigrated`). Сигнатури — у `src/Ecr.Application/Ports/IDocumentVersionMigrationStore.cs`.

Необов'язкове поле запиту `tableRenames` (`[{fromTableCode, toTableCode, sheetCode?, columns?: [{fromColumnCode, toColumnCode}]}]`) — адитивна мапа «було → стало» кодів таблиць і колонок для структури, перейменованої в цільовій версії (напр. `T9a_03 → T9a_17a`); міграції схеми немає. Діє лише там, де відповідника за кодом немає, і лише для записів, що стосуються пари версій; план бачить перейменовану таблицю як відповідник, тож комірки, права, мапінги збору/подій/вікон і прив'язки переїжджають тим самим шляхом. Звіт називає застосоване елементами `Kind = Renamed`. Мапа веде в таблицю/колонку, що вже має відповідника за кодом, або двоє записів ведуть в одну — відмова `renameConflict` (`422 ECR-SCHM-0422`, `err.ECR-SCHM-0422.migrateRenameConflict`, перелік у `renameConflicts`); зламана форма — `err.ECR-SCHM-0422.migrateRenameMapInvalid`. Без поля поведінка не змінюється; мапа йде й у фонову задачу (`async = true`).

Необов'язкове поле запиту `lookupRemaps` (`[{target:{kind:"header", code}, mappings:[{from, to}]}]`) — явна мапа «запис старого довідника → запис нового» для поля ШАПКИ, чий `LookupRegistryDefId` змінився між версіями (напр. `LAND_PERMIT` → `PRM_AIR`). Без мапи зміна довідника — `Modified/Guarded` (`guardedWithData`). З ПОВНОЮ мапою (кожне вжите непорожнє значення має `to`, що існує, належить довіднику цільового поля, активний, не видалений і чинний бодай один день вікна проєкту — те саме правило, що `ECR-HDR-4223`) пункт замінюється безпечним `Kind = Remapped`, а SQL шапки в тій самій транзакції переписує `ValueRegistryEntryId` разом із `HeaderFieldDefId`; з неповною — відмова `lookupValuesNotMapped` (`422 ECR-SCHM-0422`, `migrateLookupNotMapped`), нічого не записано. Пари з `from`, що ніде не вжито, ігноруються; кілька `from` можуть вести в один `to`. Ціль без пари версій або без зміни довідника — `applied = false`. Колонки Lookup (`kind = column`) не підтримуються (`422 migrateLookupRemapInvalid`). ✎ 2026-10-21 (рішення людини «давай А», незалежний огляд Аудиту, P2-1): шапка документів із поданими/затвердженими аркушами (`locked`) мігрується ЛИШЕ з явною згодою — необов'язковий прапор запиту `allowLockedDocuments` (типово `false`); без нього такі документи — `422 ECR-SCHM-0422` (`migrateLookupLockedDocuments`, `refusals` має `lookupLockedDocuments`), нічого не записано, а сухий прогін несе `lockedDocumentCount` (скільки документів із поданим/затвердженим аркушем мають значення шапки, яке перепише мапа; лише кількість). З прапором — мігруються, аудит фіксує `locked` лише як true/false, як і раніше. Прапор іде і в чергу (`async = true`). ✎ P2-2: запис нових `ValueRegistryEntryId` звіряє кількість зачеплених рядків з `lookupRemapped` плану; розбіжність — `409 ECR-CELL-0409` (`concurrentChange`) і відкат усього переносу. Перерахунок не ставиться. Звіт: `lookupRemapReport[] {target, applied, mappedValues, unmappedValues, mappedEntries, unmappedEntries, unmappedEntryIds (≤ 200), unmappedTruncated, targetNotUsable[{entryId, reason}]}` і `lookupRemapped` — лише id записів і кількості. Аудит у тій самій транзакції: `DocumentHeaderLookupRemapped` на кожен документ (`fields[{code, oldEntryId, newEntryId, locked}]`) і лічильники `lookupRemapped`/`lookupRemapTargets` у `DocumentVersionMigrated`. Міграції схеми немає. Без поля поведінка й текст SQL шапки незмінні.

Необов'язкове поле запиту `acceptGuardedOverwrite` (`bool?`, відсутнє або `null` = `false`; у схемі НЕобов'язкове, `acceptGuardedOverwrite?: boolean | null`; нові скалярні поля звіту теж nullable-необов'язкові: `null` = `0`/`false`; ACC-OW, адитивне, міграції схеми немає) — згода на перезапис ПОХІДНИХ значень. Після WW-02 цільова версія кладе комірочну формулу (`FormulaScope.Cell`) або формулу рядка (`FormulaScope.Row`, V-1) на комірки, де стара система зберігала введені значення (похідні підсумки): звіт бачить `Modified`/Guarded з `field = CellFormula` і відмовляє `guardedWithData`. З `true` саме ці пункти (і лише вони) не відмовляють: значення переїздить як є, а перерахунок проєкту після переносу (LP-41: `formulaTables > 0` — таблиця з новою комірочною формулою завжди в `FormulaChanges`) замінює його результатом формули. Інші класи `guardedWithData` (звуження Precision/Scale, тип, одиниця, довідник, обов'язковість, режим/розкладка таблиці, рядок «лише для читання»), `dataLoss` та інші відмови прапором НЕ знімаються; подані/затверджені аркуші — як і раніше `409 sheetsLocked` (аркуш із новою формулою на комірці зі значенням «зачеплений»), прапор цього не обходить. Без прапора поведінка не змінюється. Звіт (і сухий прогін, ДО згоди): `guardedOverwritable` (скільки з `guardedValues` — значення під новою комірочною формулою), `guardedOverwriteAccepted` (прапор прийнято), `guardedOverwrittenItems[]` — `{sheetCode, tableCode, rowKey, columnCode, values}` за зростанням шляху, до `MaxGuardedOverwriteItems = 200` (`guardedOverwrittenItemsTruncated`); ⛔ значень немає, лише адреса комірки шаблону й кількість введених значень у ній по документах і періодах проєкту. У подію `DocumentVersionMigrated` додано `guardedOverwritten` (кількість значень, перезаписаних прапором; 0 без прапора) і `guardedOverwrittenCells` (кількість комірок шаблону). Прапор іде й у фонову задачу (`async = true`; план задача перераховує сама, з прапором). Порядок: значення переносяться в тій самій транзакції; нове значення з'являється після виконання задачі перерахунку (проєкт → документи), до цього комірка тримає старе введене; закриті й подані періоди перерахунок відсіює.

#### `IColumnPathMapper`

Переклад `ColumnDefId` однієї версії шаблону в Id тієї самої колонки іншої версії за шляхом «код аркуша → код
таблиці → код колонки» (C1). Правила (`MethodologyRule.MatchJson`) й обов'язкові входи
(`MethodologyRequiredInput.ColumnDefId`) опублікованої версії методології ключуються Id колонок версії шаблону, у якій їх
писали, а сама версія незмінна й діє для всіх версій шаблону, тож Id у сховищі лишаються, а при читанні
`MethodologyKeyLocalizer` перекладає їх на колонки версії документа (прогін, gate запису `ECR-CALC-0437`, зріз,
матриця покриття, «де використовується»). Колонка без відповідника не мовчить: правило не збігається, вхід дає
попередження. Міграцій і змін HTTP-контракту немає. Сигнатури — у `src/Ecr.Application/Ports/IColumnPathMapper.cs`.

#### `IAccessProfileInvalidator`

Скидання кешу профілів доступу ПРОЦЕСУ без зміни `SecurityStamp`: `InvalidateUser` видаляє
ВСІ записи користувача (за будь-якого відбитку груп), `InvalidateAll` — весь кеш (fail-closed
при переповненні переліку чи збої; перенос версії шаблону, ent6 A1). Кеш процесний: інші
інстанси скидаються лише за TTL `Cache:AccessProfileSlidingMinutes` (60 хв). Сигнатури — у
`src/Ecr.Application/Ports/IAccessProfileInvalidator.cs`.

#### `IWorkflowStore`

Доступ до стану робочого процесу і періоду для операцій подання, затвердження і повернення в роботу.

```csharp
public interface IWorkflowStore
{
    public interface IWorkflowStore
    public Task<ApprovalState> GetOrCreateAsync(
    public Task<IReadOnlyList<ApprovalState>> GetSheetsAsync(
    public Task AddEventAsync(ApprovalEvent approvalEvent, CancellationToken ct);
    public Task<IReadOnlyList<ApprovalEventRecord>> GetHistoryAsync(
    public Task<Period> LockPeriodAsync(long documentId, PeriodKey periodKey, CancellationToken ct);
    public Task<long> SaveSnapshotAsync(SubmissionSnapshotRecord snapshot, CancellationToken ct);
    public Task<IReadOnlyList<SubmissionSnapshotRecord>> GetSnapshotsAsync(
    public Task<bool> HasSubmittedSheetsAsync(int projectId, PeriodKey periodKey, CancellationToken ct);
}
```

#### `IApprovedContentStore`

R4: з чим затверджено аркуш. `CaptureAsync` зберігає активні прив'язки результатів аркуша (один набір на різний вміст) і межу
рядків; лише в транзакції остаточного затвердження, під винятковим блокуванням аркуша. `CountMissingAsync` — скільки
затверджених аркушів такого запису не мають (картка `approvedcontent`; хто змінює прив'язки сам, чекає нуля). Сигнатури — у
`src/Ecr.Application/Ports/IApprovedContentStore.cs`.

#### `IApprovedResultBindings`

R4: прив'язки результатів місяців документа: для затвердженого аркуша — ті, з якими його затверджено, для решти — теперішні.
Реалізує те саме сховище, що й `IMethodologyStore`; усі читачі результатів ідуть через `ResultBindings.ReadAsync`.
`IMethodologyStore.GetColumnResultBindingsAsync` дає теперішні прив'язки й призначений для роботи з шаблоном чи методологією.
Сигнатури — у `src/Ecr.Application/Ports/IApprovedResultBindings.cs`.

#### `IRegistrySaves`

Збереження довідників, які ще не зафіксовані: момент зміни вже взято, а прочитати її ще ніхто не може. `FreeAtAsync` повертає
момент, коли жоден довідник, що його читають формули шаблонів чи методології (`cfg.RegistryUse`), ніхто не змінював, або `null` —
хтось саме змінює. Зміна або зафіксована до цього моменту (і її прочитає той, хто починає тепер), або має пізніший власний момент.
Нікого не чекає (`LOCK_TIMEOUT 0`): рядки `cfg.RegistryDef` тримаються спільно лише на час одного читання, тому викликати
ПОЗА транзакцією. Користується подання аркуша (`SubmitSheetHandler`). Реалізація — `RegistrySaves`.

```csharp
public interface IRegistrySaves
{
    public Task<DateTime?> FreeAtAsync(CancellationToken ct);
}
```

#### `ISheetEditGate`

Серіалізація подання аркуша і правок його комірок на ключі «документ × аркуш × період» (`sp_getapplock`, власник — транзакція). Правка бере спільне блокування першою дією транзакції запису і перевіряє стан аркуша під ним; подання — виняткове, від перевірки прав до коміту зрізу. Закриває стан «правку прийнято й зажурналізовано, а в `calc.SubmissionSnapshot` її немає» (`SubmitEditRaceTests`). Сигнатури — у `src/Ecr.Application/Ports/ISheetEditGate.cs`.

Перерахунок формул шаблону (`RecalculationService`, обидва входи — `FormulaRecalculationJob` і `RecalculationJob`) бере спільні блокування ВСІХ аркушів, у які пише, першою дією своєї транзакції запису, у порядку ключа «документ × аркуш × період» (у межах прогону — `SheetDefId` за зростанням), і не пише в аркуш, стан якого під блокуванням `Submitted`/`Approved` (ФВ-9.17: подане змінює лише Reopen). Закриває стан «зріз подання каже одне обчислене число, жива комірка поданого аркуша — інше» (`SubmitRecalculationRaceTests`).

✎ 2026-12-01 (D-611, P-1201-SUBMIT-LOCK): правку погоджувача скасовано — подане не править ніхто, тож винятку нижче в нових задачах немає (поле `approverSheetDefId` читається лише зі старих тіл черги). ✎ D-442 (борг AN-129): виняток один — правка погоджувача поточного кроку (`Origin = ApproverEdit`). Її насіння в задачі `FormulaRecalculationJob` несе `approverSheetDefId` (поле `cells[]`, лише для такої правки), і `FormulaRecalculationJob` пише в САМЕ цей аркуш, поки він під блокуванням `Submitted` (не `Approved`): погоджувач бачить свіжі формули до затвердження. Інші подані/затверджені аркуші каскад і далі пропускає; затвердження, як і доти, перераховує аркуш під своїм винятковим блокуванням і знімає новий зріз, якщо комірки змінилися. Excel-імпорт поданий аркуш не пише: перегляд показує погоджувачеві такі комірки відмовою `deny.DocumentSubmitted` — тією самою, що й застосування.

Подання саме перераховує формули шаблону СВОГО аркуша (`ISubmitRecalculation`, той самий `RecalculationService`, звужений до аркуша × періоду) під своїм винятковим блокуванням, до валідації й зрізу: каскадна задача після правки могла ще стояти в черзі, а після подання поданий аркуш вона пропускає. Спільного блокування свого аркуша цей прогін не бере (той самий власник); інші аркуші документа, які читають його формули, читаються в останньому зафіксованому стані без блокувань.

Блокування не взято за `Database:SheetLockTimeoutSeconds` (типово 30 с) або запит став жертвою дедлоку — `409 ECR-DOC-4091` з `messageKey` `err.ECR-DOC-4091.sheetBeingSubmitted` (чекала правка чи перерахунок) або `err.ECR-DOC-4091.sheetBeingEdited` (чекало подання); подання чи затвердження, що марно чекало іншого місяця аркуша, — `err.ECR-DOC-4091.otherMonthBusy` (`month`, `periodKey`), а читачеві, який того місяця не бачить, — `err.ECR-DOC-4091.otherMonthBusyHidden` без них. Стан, який повтором минає, тому 409, а не 423 (`Locked` у цьому API — заблокований обліковий запис) і не 503 (сервіс справний): те саме сімейство, що `ECR-CELL-0409`, — «ваш запит розминувся з чужою дією над тим самим ресурсом» (`SheetEditGateTimeoutTests`).

✎ H06: зміна складу газу бере спільні блокування ПОДАНИХ аркушів зачеплених місяців, які читають довідники складу (`IGasCompositionStore.WaitForApprovalsAsync`), і лише потім питає замкнені місяці: затвердження, що саме триває, інакше не видно, доки воно не зафіксоване. Не дочекалась — `409 ECR-DOC-4091`, `err.ECR-DOC-4091.gasCompositionBeingApproved`.

```csharp
public interface ISheetEditGate
{
    public Task<DocumentStatus> EnterEditAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);
    public Task EnterSubmitAsync(
        long documentId, int sheetDefId, PeriodKey periodKey, CancellationToken ct);
}
```

## 6. Формат помилки

Усі помилки API повертаються як `application/problem+json`
(RFC 9457) з нашими розширеннями.

```csharp
// src/Ecr.Api/Errors/EcrProblemDetails.cs

using Microsoft.AspNetCore.Mvc;

namespace Ecr.Api.Errors;

/// <summary>
/// Помилка API. Розширює стандартний <see cref="ProblemDetails"/> кодом і
/// машинними подробицями: клієнт має розрізняти причини, а не парсити текст.
/// </summary>
public sealed class EcrProblemDetails : ProblemDetails
{
    /// <summary>Код із каталогу <see href="02-contracts.md#error-codes">#error-codes</see>.</summary>
    public required string ErrorCode { get; init; }

    /// <summary>Наскрізний ідентифікатор запиту для звірки з логами.</summary>
    public required string CorrelationId { get; init; }

    /// <summary>Подробиці, специфічні для коду: конфлікти, перелік заборонених комірок тощо.</summary>
    public IReadOnlyDictionary<string, object?>? Extensions2 { get; init; }
}
```

```csharp
// src/Ecr.Application/Errors/EcrException.cs
namespace Ecr.Application.Errors;

/// <summary>
/// Помилка прикладного рівня з кодом. Використовується замість голих
/// <see cref="InvalidOperationException"/>: код потрапляє в API і в логи.
/// </summary>
public class EcrException : Exception
{
    public string ErrorCode { get; }
    public IReadOnlyDictionary<string, object?>? Details { get; }

    public EcrException(string errorCode, string message, IReadOnlyDictionary<string, object?>? details = null)
        : base(message)
    {
        ErrorCode = errorCode;
        Details = details;
    }
}

/// <summary>Порушення бізнес-правила. HTTP 422.</summary>
public sealed class BusinessRuleException(string errorCode, string message, IReadOnlyDictionary<string, object?>? details = null)
    : EcrException(errorCode, message, details);

/// <summary>Відмова в доступі з причиною. HTTP 403.</summary>
public sealed class AccessDeniedException(string errorCode, string message, IReadOnlyDictionary<string, object?>? details = null)
    : EcrException(errorCode, message, details);

/// <summary>Конфлікт паралельного редагування. HTTP 409.</summary>
public sealed class ConcurrencyConflictException(string errorCode, string message, IReadOnlyDictionary<string, object?>? details = null)
    : EcrException(errorCode, message, details);

/// <summary>Сутність не знайдена. HTTP 404.</summary>
public sealed class NotFoundException(string errorCode, string message)
    : EcrException(errorCode, message);
```

---

<a id="error-codes"></a>
## 7. Каталог кодів помилок

Формат: `ECR-<ДОМЕН>-<HTTP><порядковий>`. Код **стабільний**: клієнт і тести
покладаються на нього, тому змінювати текст можна, код — ні.

⛔ **Домен коду — це маршрут на клієнті, а не оздоба.** Клієнт розрізняє
причини за кодом і віддає помилку тому обробникові, чия родина в коді
названа. Родину підбирають за **суб'єктом відмови**: помилка облікового
запису з родиною `ROW` потрапляла в обробку помилок рядка сітки, де для неї
немає ні місця, ні тексту.

⚠ **Кількість кодів — наслідок, а не ціль.** Фрази «каталог закритий на N
кодах» тут немає навмисно: вона тричі розійшлася з кодом і жодного разу цього
не показала. Таблицю звіряє з `src/` сторож
`Каталог_кодів_помилок_збігається_з_контрактом_в_обидва_боки` — і в бік «код
кидається, а рядка немає», і в бік «рядок є, а не кидає ніхто».

| Код | HTTP | Коли |
|---|---|---|
| `ECR-AUTH-0401` | 401 | немає автентифікації |
| `ECR-AUTH-0403` | 403 | немає функціонального права |
| `ECR-AUTH-0423` | 423 | обліковий запис заблоковано. ✎ WEB-1 (аудит 2026-12): на `POST /login/local` — лише коли названо ПРАВИЛЬНИЙ пароль (і в межах стелі звірок під час блокування); на хибний пароль заблокований запис відповідає як невідоме ім'я — `401 ECR-AUTH-0401`. Поріг блокування запису — `MaxFailedAttempts × 3` невдалих спроб (з будь-яких адрес) |
| `ECR-AUTH-0429` | 429 | вичерпано хвилинну межу спроб входу з АДРЕСИ (`S-10`; ✎ WEB-3, аудит 2026-12: «адреса» IPv6 — мережа `/64`, IPv4 — сама адреса) або (✎ WEB-1, аудит 2026-12) 5 невдалих входів пари «ім'я + адреса» за 15 хв — однаково для існуючого й неіснуючого імені, до перевірки пароля; у відповіді `Retry-After`. Обліковка при цьому не заблокована — це `ECR-AUTH-0423`, інший суб'єкт і інша дія користувача |
| `ECR-ACCS-0403` | 403 | відмова `IAccessDecisionService`; у `Extensions2.reason` — `EditDenyReason` |
| `ECR-SEC-0404` | 404 | користувача або ролі не існує (або роль вимкнена) |
| `ECR-SEC-0409` | 409 | конфлікт зі станом безпеки: роль із таким кодом уже існує (`UQ_Role`), роль вбудована чи зайнята; дія над власним записом або над останнім адміністратором (BE-12); виправлення SID доменного запису, який уже входив (`windowsSidConfirmed`, X5-01); гонка двох збережень ролей користувача на `UQ_RoleAssignment_User` (`roleAssignmentConflict`, P1 08.11 — повторне призначення сплилої ролі оновлює наявний рядок, а не вставляє другий); права власної ролі (D-470): вбудована роль (`roleBuiltInPermissions`), набір змінено після перегляду (`permissionsStale`, `If-Match`), додане небезпечне право без `confirmDangerous` (`dangerousPermissionsNeedConfirmation`), зняття `Security.ManageUsers` в останнього носія (`roleKeepsLastAdministrator`); без `If-Match` — `422 ECR-REQ-0422` (`rolePermissionsIfMatch`) |
| `ECR-USR-0422` | 422 | дані облікового запису не проходять перевірку: алерти без пошти, доменний запис без SID або з SID не у формі `S-1-…` (`windowsSidMalformed`, X5-01), локальний без разового пароля |
| `ECR-USR-0409` | 409 | обліковий запис із таким іменем уже існує; SID уже прив'язаний до іншого запису (`windowsSidTaken`); Windows-вхід, чиє ім'я зайняте записом з іншим SID (`windowsSidMismatch`, X5-01: раніше 500 на `UQ_User_Name`) |
| `ECR-TMPL-0404` | 404 | шаблон або версія не знайдені |
| `ECR-TMPL-0409` | 409 | спроба структурної зміни в опублікованій версії (ФВ-7.1), **або** правила умовного форматування версії змінили між читанням і записом — `If-Match` не збігся з `ETag` набору (`condFormatChanged`, актуальна версія в `details.version`; `PUT …/conditional-formats`, ФВ-2.7) |
| `ECR-TMPL-0422` | 422 | публікація не проходить валідацію цілісності |
| `ECR-TMPL-4221` | 422 | цикл у графі формул |
| `ECR-TMPL-4222` | 422 | посилання на неіснуючий аркуш/таблицю/колонку/рядок |
| `ECR-TMPL-4223` | 422 | несумісні одиниці без явного `CONVERT` (ФВ-16.7) |
| `ECR-TMPL-4224` | 422 | правила однієї області дії з різними рівнями (ФВ-5.10) |
| `ECR-TMPL-4225` | 422 | обов'язкова колонка без правила і без формули (ФВ-5.11) |
| `ECR-TMPL-4226` | 422 | обчислювана колонка (`Formula`/`Calculated`) без джерела: ні формули шаблону, ні прив'язки методології |
| `ECR-TMPL-4227` | 422 | обчислення на НЕобчислюваній колонці: формула шаблону або прив'язка методології на колонці ручного вводу |
| `ECR-TMPL-4228` | 422 | фіксована таблиця (`RowMode.Fixed`) без жодного живого `RowDef` — публікується структурно порожньою |
| `ECR-TMPL-4229` | 422 | групи заголовків колонок таблиці некоректні: глибина понад 3, цикл, батько не з тієї ж таблиці, дубль коду, колонка з чужою групою або колонки групи не суміжні за `Ordinal` (`PUT …/tables/{tableId}/header-groups`, `PATCH …/presentation` `ColumnDef.HeaderGroupId`, публікація) |
| `ECR-CFG-0422` | 422 | код або `RowKey` не відповідає шаблону — помилка введення, не збій |
| `ECR-CFG-4221` | 422 | `Project.TimeZoneId` не є відомим ідентифікатором IANA: порожньо, невідомий пояс, Windows-ідентифікатор (`Central Asia Standard Time`) або зсув (`+05:00`) |
| `ECR-REQ-0422` | 422 | параметр самого запиту поза межами: розмір сторінки, ширина або напрям вікна аудиту; **також** (E1-06) помилка читання тіла самим Kestrel (`BadHttpRequestException`): тіло понад межу — статус `413` (`err.ECR-REQ-0422.requestTooLarge`), обірване чи некоректне — `400` (`err.ECR-REQ-0422.malformedRequest`) |
| `ECR-REQ-0429` | 429 | КОРИСТУВАЧ вичерпав межу частоти запитів (пошук `GET /api/v1/search`, типово 30 за 10 с, `Security:RateLimit:SearchPermit`/`SearchWindowSeconds`; перерахунок документа `POST /documents/{id}/recalculate`, дві межі: 6/хв на пару «користувач + документ», `Security:RateLimit:RecalculatePermitPerMinute`, і 30/хв на користувача для всіх документів, `Security:RateLimit:RecalculateUserPermitPerMinute`; `4xx`-відмови межі не витрачають, `5xx` і скасування запиту — витрачають; проби SMTP `POST /notifications/smtp/test` і `/notifications/channels/{id}/test`, політика `smtp-test`: 5/хв на користувача і 30/год на систему, `Security:RateLimit:SmtpTestPermitPerMinute`/`SmtpTestSystemPermitPerHour`; кандидати згадок чату `GET /documents/{id}/tables/{tableCode}/mention-candidates` — той самий кошик, що й пошук (політика `search`); запис у чат `POST /documents/{id}/tables/{tableCode}/messages`, політика `discussion-post`: 20/хв на користувача, `Security:RateLimit:DiscussionPostPermitPerMinute`, ключ `tooManyChatMessages`; постановка вивантаження в чергу — експорт документа `POST /documents/{id}/export`, експорт огляду року `POST /documents/{id}/calculation-results/year/export`, побудова зрізу `POST /reports/{code}/build` і вивантаження `GET /calc-subjects/export` (AZ-7), політика `document-export`: 6/хв на користувача, ОДИН кошик на всі, `Security:RateLimit:ExportPermitPerMinute`, ключ `tooManyExports` (PT-6)); у відповіді `Retry-After` |
| `ECR-SCHM-0409` | 409 | `Breaking`-зміна у версії з документами (ФВ-7.4); у т. ч. видалення прив'язки аркуша до дозволу (PM-09, `messageKey` `permitBindingBreaking`) |
| `ECR-SCHM-0422` | 422 | `Guarded`-зміна без стратегії міграції; режим переносу документа на нову версію (ФВ-7.5) не має стратегії для змін |
| `ECR-DOC-0404` | 404 | документ не знайдено |
| `ECR-DOC-0409` | 409 | документ подано; потрібен `Reopen` (D-67) |
| `ECR-DOC-4091` | 409 | аркуш зайнятий поданням або правкою (блокування аркуша × періоду не взято вчасно); повторити запит за мить |
| `ECR-DOC-0422` | 422 | склад документа порушує `SheetGroupRule` |
| `ECR-ROW-0404` | 404 | рядок не знайдено |
| `ECR-ROW-0409` | 409 | рядок із таким `RowKey` уже існує в цьому екземплярі |
| `ECR-CELL-0409` | 409 | конфлікт `baseVersion`; у `Extensions2.conflicts` — перелік. ✎ 2026-12-22: комірка, що лежить у рядку ІНШОГО місяця (місячна колонка, спільна колонка року), звіряється за значенням, яке бачила людина, — `cells[].expected: { value }` у `PATCH …/cells` і `PUT …/permit-history/splits` (сире значення зрізу, `null` — було порожньо): інше збережене значення — той самий конфлікт; без `expected` така комірка відхиляється (`err.ECR-CELL-0409.reloadPage`, без `conflicts`). Для решти комірок вирішує версія рядка, `expected` необов'язкове. Стосується `UserEdit` та `Import` (імпорт звіряє зі значенням, показаним у перегляді; комірка, змінена після експорту, — у `rejected` і `overwritable` перегляду); інтеграція — без змін |
| `ECR-CELL-0422` | 422 | значення не відповідає типу, обов'язковості або довіднику |
| `ECR-CELL-4221` | 422 | спроба записати в обчислену комірку |
| `ECR-CELL-4222` | 422 | значення поза межами реєстру або дії дозволу |
| `ECR-CELL-4223` | 422 | посилання `Lookup`-комірки на запис довідника, якого не існує |
| `ECR-CELL-4224` | 422 | `PATCH …/tables/{tableInstanceId}/cell-styles`: колір не `#rrggbb`, понад 2000 комірок в `items` або понад 50 000 в `scope` (`tooManyCells`), дубль або порожня зміна, невірна форма `scope`, комірки немає в зрізі; причина — у `messageKey` |
| `ECR-CELL-4225` | 422 | (j) одне значення в місяць, який рядок ділить між двома дозволами (дозвіл змінився посеред місяця): запис сітки (`PATCH …/cells`, j3) чи імпорт Excel; місяць треба поділити (`PUT …/permit-history/splits`); `messageKey` `splitRequired` — рядок, місяць, дозволи; обчислені значення не діляться; ✎ 2026-11-11 (C-10): `month` — `MM.yyyy` або `MM.yyyy–MM.yyyy` (колонка без місяця в квартальному/річному проєкті — весь період комірки цілими місяцями) |
| `ECR-HDR-0404` | 404 | код у `PATCH …/documents/{id}/header` не відповідає жодному полю шапки версії шаблону документа |
| `ECR-HDR-0422` | 422 | значення поля шапки документа не відповідає типу чи обов'язковості |
| `ECR-HDR-4223` | 422 | поле шапки `Lookup` посилається на запис довідника, який не можна обрати: чужий довідник, видалений, вимкнений або нечинний жодного дня звітного вікна проєкту (дозвіл `Permit` із закінченим строком); причина — у `messageKey` (PS-P1D, D-11) |
| `ECR-PRD-0409` | 409 | період закрито; **або** спроба змінити `TimeZoneId` після відкриття першого періоду (ФВ-1.1a) |
| `ECR-PRD-0404` | 404 | періоду з таким ключем у проєкті немає |
| `ECR-PRD-0422` | 422 | період поза межами проєкту (ФВ-1.11); також розбіжність періоду тіла запиту з періодом екземпляра таблиці на `PATCH …/cells` (`err.ECR-PRD-0422.periodMismatch`; раніше `ECR-REQ-0422`) |
| `ECR-PRD-4223` | 422 | `Reopen` документа при закритому періоді |
| `ECR-PRD-4224` | 422 | `Sequence` поза діапазоном `1…12` (ФВ-1.5a, D-108); **або** кількість періодів `Custom` не ділить рік нарівно |
| `ECR-PRD-4225` | 422 | політика періодів: пільговий строк довший за жорстке закриття, або річний пільговий строк від'ємний (T6/#37) |
| `ECR-PRD-4091` | 409 | політика періодів із таким кодом уже існує (`UQ_PeriodPolicy`, T6/#37) |
| `ECR-SUB-4221` | 422 | `Submit` при наявності рядків `IsOrphaned` (ФВ-8.13); також блокувальні помилки валідації, застарілі результати методологій і — `messageKey = err.ECR-SUB-4221.warningsNeedConfirmation` — попередження (`Warning`) без `acknowledgeWarnings = true` у тілі `POST …/submit` (ФВ-5.19; підтвердження пишеться в `aud.SecurityEvent`, `SheetSubmitWarningsAcknowledged`); ✎ C-1: помилка формули комірки аркуша (`FORMULA-ERROR`, `D-475`) — і для `approve` (`formulaErrorsApprove`) |
| `ECR-SIM-0403` | 403 | спроба запису в сеансі симуляції (`SimulationReadOnly`, ФВ-6.16a) |
| `ECR-SIM-0422` | 422 | симуляція самого себе або без причини |
| `ECR-PWD-0428` | 428 | потрібна зміна пароля: доки `MustChangePassword`, доступні лише зміна пароля і вихід (ФВ-6.18) |
| `ECR-PWD-0422` | 422 | новий пароль не відповідає політиці; у `Extensions2` — які саме вимоги |
| `ECR-REG-0404` | 404 | запис реєстру не знайдено |
| `ECR-REG-0409` | 409 | видалення запису, на який посилаються дані (ФВ-8.6) |
| `ECR-REG-0422` | 422 | перемикання `SourceKind` у відкритому періоді (ФВ-8.9) |
| `ECR-REG-4091` | 409 | довідник із таким кодом уже є |
| `ECR-REG-4092` | 409 | конфлікт складеного ключа довідника (ФВ-8.15, D-151): інший живий запис уже має ті самі значення полів ключа; для темпорального довідника — у вікні чинності, що перетинається. Випадок каже `messageKey`: `keyTaken`, `keyWindowOverlap` (RT-10a); подробиці `key`, `keyText`, `entryId`, `entryCode` конфліктного запису. `existingDuplicates` (RT-11) — публікація опису з новим або знову ввімкненим ключем на даних, де кілька живих записів уже мають однакове значення ключа; подробиці `key`, `groups`, `checked`, `sample` (до 20 груп `{keyText, entries:[{id, code}]}`), той самий алгоритм, що `POST /registries/{code}/keys/check` |
| `ECR-REG-4093` | 409 | запис довідника змінено іншим після читання (`D-166`): `baseVersion` рядка не збігся з його `PeriodStart`. У пакеті `POST …/entries/batch` (RT-14) — помилка рядка `entryChanged` з подробицями `entryId`, `entryCode`, а не відповідь 409. ✎ D01: `POST …/entries` з `baseVersion` (= `version` з `GET …/entries/{id}`) — саме 409 `entryFieldsChanged` з `fieldNames`, і лише коли поле цього запису змінив хтось інший після `baseVersion`; зміни інших полів лишаються, запис лягає поверх них; так само `POST …/entries/{id}/validity` (початок і кінець — окремі поля). Без `baseVersion` версія не звіряється |
| `ECR-REG-4221` | 422 | порушено правило довідника рівня `Error` (ФВ-8.18, RT-17a): upsert `POST …/entries`, пакет `POST …/entries/batch` без `dryRun` чи імпорт CSV відкочено цілком. `messageKey` `ruleViolated`, подробиці `rule`, `entryCode`, `message` першого порушення і `violations[]` (`{entryId, entryCode, rule, severity, messageKey, params}`) — усі порушення рівня `Error`, зокрема правила батька композиції, яке зачепила зміна дитини. Рівні `Info`/`Warning` запис не зупиняють і їдуть у `warnings[]`/`rules[]` відповіді |
| `ECR-UOM-0404` | 404 | одиниці з таким кодом немає в довіднику |
| `ECR-UOM-0422` | 422 | конверсія одиниць неможлива. Заголовок нейтральний, випадок каже `messageKey`-подробиця: різні розмірності (ФВ-16.3, `incompatibleDimensions`), нульовий множник одиниці на конверсії (`zeroFactor`), явна конверсія не для цієї пари (`explicitConversionMismatch`), множник ≤ 0 на заведенні чи зміні одиниці (`factorMustBePositive`, BE-15) |
| `ECR-UOM-4221` | 422 | контекстний коефіцієнт у `uom.Conversion` (ФВ-16.5) |
| `ECR-UOM-4091` | 409 | одиниця з таким кодом уже є (`CreateUnitHandler`, UI-аудит lane 4) |
| `ECR-UOM-4041` | 404 | розмірності з таким ідентифікатором немає (`CreateUnitHandler`) |
| `ECR-UOM-0409` | 409 | на одиницю посилаються — не видаляється; перелік у `details.references` (`DeleteUnitHandler`, директива №15 BE-15), **або** не змінюються її множник і зсув (`unitFactorInUse`), **або** одиницю змінили між читанням і записом — `If-Match` не збігся з `rowVersion` (`unitChanged`, `UpdateUnitHandler`) |
| `ECR-CALC-0404` | 404 | версії методології не існує |
| `ECR-CALC-0409` | 409 | стан методології чи версії не дозволяє дію. Заголовок нейтральний, випадок каже `messageKey`-подробиця (як у `ECR-JOB-0409`): ~~публікація автором версії (D-40, `authorCannotPublish`), погодження власного перерахунку закритого періоду (D-40, `ownRecalculationApproval`)~~ — ✎ 2026-10-23: обидві подробиці ВИВЕДЕНО (D-440, AN-127: чотири очі скасовано; ключі — у «Прибрані ключі» `09-seed.sql`, CHECK `CK_MV_FourEyes`/`CK_RecalcApproval_FourEyes` знято міграцією `D440DropFourEyes`; сам код `ECR-CALC-0409` чинний для решти випадків); видалення не-чернетки (`versionNotDraft`) або версії, якою вже рахували (`versionUsedInCalculations`, BE-25); також зміна не-чернетки, чужий дочірній запис, зайнятий номер версії чи дата чинності; ~~погодження перерахунку закритого періоду не чекає підтвердження (аудит S1, `approvalNotPending`)~~ — ✎ 2026-11-07: виведено разом із погодженнями (`D-468`) |
| `ECR-CALC-0422` | 422 | запит до методології невалідний. Заголовок нейтральний («Invalid methodology request»), випадок каже `messageKey`-подробиця: публікація без зеленого тесту (ФВ-9.12, `publishNoGreenTest`), без причини (`publishNoReason`), без дати чинності (`publishNoEffectiveDate`), з проблемами перевірок (`publishChecksFailed`) чи золотого набору (`goldenSetEmpty`, `goldenSetDiverged`); невалідні константа, формула, правило, імпорт чи залежність; порожнє вікно періодів матриці покриття (`coverageWindow`, ФВ-13.9) |
| `ECR-CALC-0431` | 422 | `^` у діалекті методологій — це XOR, а не степінь |
| `ECR-CALC-0432` | 422 | токен `@Arg` у виразі, якого немає в оголошеному списку аргументів формули: збірка його не підставить (директива ПК-1 №05 §7, пастка 2) |
| `ECR-CALC-0433` | 422 | функція ярусу `Extension` у версії з `NumericMode = Legacy`: відтворювати їй нічого (`02b` §8). ✎ D-426 (14.10): крім `REGFIND`/`REGONE`/`REGFIELD`/`REGSUM`/`REGAVG`/`REGMIN`/`REGMAX`/`REGCOUNT`/`CURRENT_SUBSTANCE`/`SUBSTANCE_APPLICABLE` і (✎ 2026-11-11, AN-165) `CONTAINS`, дозволених у `Legacy`; код лишається для `Ln`/`ifs`/`CONVERT`/`SUBSTANCE` |
| `ECR-CALC-0434` | 422 | константа методології не придатна до вжитку у формулі: числова константа з нерозібраним значенням (`constantNotNumber`), нетекстова без тексту (`constantNoText`) або мітка категорії у виразі (`categoryLabelInExpression`). Код несе кожна така проблема в `problems` відмови публікації `ECR-CALC-0422` (`publishChecksFailed`) |
| `ECR-CALC-0435` | 422 | посилання `!Назва` у формулі знайдено у двох чи більше імпортованих бібліотеках методологій: публікація відмовляє, а не бере «перший за списком» (`ambiguousReference`). Код несе проблема в `problems` відмови публікації `ECR-CALC-0422` (`publishChecksFailed`) |
| `ECR-CALC-0436` | 422 | тип результату формули методології не відповідає тому, що вираз повертає, або приймачу результату: числова формула повертає лише текст (`numberReturnsText`), текстова - число (`textReturnsNumber`), текстова формула оголошена виходом (`textOutput`). Код несе проблема в `problems` відмови публікації `ECR-CALC-0422` (`publishChecksFailed`) |
| `ECR-CALC-0437` | 422 | рядок з визначеною методологією має незаповнену обов'язкову вхідну колонку з `Severity = Block` (директива «обов'язкові вхідні колонки методології») |
| `ECR-CALC-0438` | 422 | аргумент, який формула версії вживає, не відповідає жодній колонці таблиці, до якої `CalculationBinding` прив'язує методологію (директива «структурна перевірка аргументів методології при публікації»); ✎ 2026-10-13 (D-400): звіряються лише таблиці останньої опублікованої версії шаблону, а за відсутності прив'язок на ній — усі |
| `ECR-PRJ-0422` | 422 | активація проєкту, який уже не чернетка або не має періодів (`A7-25`) |
| `ECR-PRJ-0404` | 404 | проєкту з таким ідентифікатором не існує |
| `ECR-PRJ-0409` | 409 | проєкт із таким кодом уже існує (`UQ_Project_Code`) |
| `ECR-CALC-4221` | 422 | перерахунок закритого періоду без окремого погодження (ФВ-9.7); погодження є, але непридатне — не підтверджене іншою людиною, використане, прострочене, чуже або на інший проєкт чи період (аудит S1, `approvalNotUsable`) |
| `ECR-IMP-0422` | 422 | імпорт xlsx: структура файлу не відповідає шаблону |
| `ECR-INT-0503` | 503 | зовнішнє джерело недоступне; збір перейде в catch-up |
| `ECR-INT-0422` | 422 | UOM атрибута джерела змінився — збір зупинено (ФВ-16.9); також тип запиту джерела не налаштовано (`.queryKindNotConfigured`, HSE301 §4.3) чи транспорт його не виконує (`.queryKindNotSupported`); транспорт не читає поточних значень (`.currentValueNotSupported`, FEATURE-REGISTRY-SYNC S1) |
| `ECR-INT-0404` | 404 | сутності зовнішнього джерела немає або вона вимкнена; **або** немає самого мапінгу поля (`messageKey` розрізняє: `sourceEntity` / `fieldMap`) |
| `ECR-INT-0405` | 404 | ціль мапінгу поля джерела (колонка або поле реєстру) не існує (`CreateEntityFieldMapHandler`, Прогалина 1 директиви паритету) |
| `ECR-INT-0409` | 409 | дія над мапінгом суперечить його стану (`BE-27`): повторна пауза, відновлення непризупиненого, приймання вже оголошеної одиниці, видалення мапінгу, за яким уже зібрано дані (`details.collectedPoints`); **або** сутність збору з таким кодом у з'єднанні вже є (`POST /sources`, `messageKey` `sourceEntityDuplicate`); **або** довідник уже прив'язаний до іншої сутності цього з'єднання (`PUT /sources/{id}/registry`, `registryAlreadyBound`) |
| `ECR-INT-0502` | 502 | джерело **відмовило в автентифікації**: збір зупинено, у наздоганяння НЕ йде (`H-20`) |
| `ECR-PRM-0405` | 404 | групи типів дозволів з таким кодом немає або заборона S18 на її прихований реєстр (Permits PRMG; `messageKey` `group`) |
| `ECR-PRM-4097` | 409 | група типів дозволів з таким кодом уже є (`code`, `UQ_PermitGroup`) або код прихованого реєстру групи `PRMG_<код>` зайнятий (`registryCode`); префікс `PRMG_` зарезервований за групами: звичайний довідник з таким кодом не створюється (`registryReserved`) |
| `ECR-PRM-4098` | 409 | групу не видаляють, бо її використовують колонки чи поля шаблонів (`inUse`, `columns`, `templates`): використану групу можна лише деактивувати (`PUT permit-groups/{code}`, `isActive=false`) |
| `ECR-PRM-4099` | 409 | групу змінили після читання: `rowVersion` не збігся (`changed`) |
| `ECR-PRM-0404` | 404 | типу дозволу з таким кодом немає (Permits, PM-03; `messageKey` `type`); або дозволу (екземпляра) з таким Id немає, запис не з шапки типу чи заборона на реєстр його шапки (PM-04; `permit`); **або** прив'язки аркуша до дозволу з таким кодом у версії шаблону немає (PM-09; `binding`) |
| `ECR-PRM-0422` | 422 | визначення типу дозволу не складається (PM-03): `messageKey` розрізняє випадок — таблиця без ключового стовпця (`tableWithoutKey`), повторні коди (`tableDuplicate`, `columnDuplicate`, `ruleDuplicate`), недопустимий або зарезервований код (`tableCodeInvalid`, `columnCodeInvalid`, `columnCodeReserved`, `registryCodeInvalid`, `ruleCodeInvalid`), тип і формат (`columnTypeUnknown`, `numericFormat`), суперечливий список (`listInconsistent`, `listForNonLookup`, `typeOnlyNoChoices`, `choicesInvalid`, `siblingUnknown`, `siblingCycle`), перевірки (`ruleExpressionRequired`, `ruleSeverityUnknown`), порожні назви/категорія (`nameRequired`, `categoryUnknown`), зламаний опублікований склад (`tableRemoved`, `columnRemoved`, `columnRetyped`, `keyChanged`), публікація (`noTables`, `reasonTooShort`, `sharedRegistryUnknown`, `groupCodeInvalid`); екземпляр дозволу (PM-04): порожній/задовгий номер (`numberRequired`, `numberTooLong`), задовге розташування (`locationTooLong`), кінець не пізніший за початок (`validityOrder`), тип ще не опублікований (`typeNotPublished`), невідомий фільтр стану / курсор переліку (`statusUnknown`, `cursorInvalid`), коротка причина / дата дострокового завершення (`endReasonTooShort`, `endDateOutOfRange`), рядок не скопіювався при поновленні (`renewRowInvalid`); **або** прив'язка аркуша до дозволу не складається (PM-09, `binding…`; `details.caseKeys` — усі випадки через кому): тип не опубліковано (`bindingTypeNotPublished`), невідомі тип/таблиця/режим (`bindingTypeUnknown`, `bindingPermitTableUnknown`, `bindingEnumUnknown`), таблиці/колонки немає у версії (`bindingSheetNotInVersion`, `bindingColumnNotInSheet`, `bindingPermitFieldUnknown`), ролі (`bindingNoRowKey`, `bindingManyLimits`), повтори (`bindingDuplicateField`, `bindingDuplicateColumn`), сумісність поля й колонки (`bindingTypeMismatch`, `bindingLookupMismatch`, `bindingUnitMismatch`, `bindingPrecisionMismatch`, `bindingNotReadOnly`), режими (`bindingRowsNeedDynamic`, `bindingTooManyRows`, `bindingFormulasHaveColumns`), правило вибору (`bindingHeaderFieldUnknown`, `bindingHeaderFieldNotLookup`, `bindingHeaderFieldUnexpected`, `bindingFacilityFieldMissing`, `bindingFacilityFieldType`), перенацілення (`bindingIdentityChanged`) |
| `ECR-PRM-4092` | 409 | чинний дозвіл того самого типу й номера уже діє в частині вікна (півінтервали `[ValidFrom, ValidTo)` перетинаються) — при активації та зміні чинного дозволу (PM-04; `overlap`); чернетки ключ не тримають |
| `ECR-PRM-4096` | 409 | стан дозволу не дозволяє дію або дозвіл змінили після читання (PM-04): токен не збігся (`changed`), закінчений дозвіл не редагується (`notEditable`), дія лише для чернетки (`notDraft`), лише для чинного (`notActive`), чернетку не поновлюють (`notRenewable`), на дозвіл чи його рядки посилаються (`inUse`) |
| `ECR-PRM-4095` | 409 | дозвіл цього типу з таким номером і початком чинності вже є (PM-04; `number`): номер у поновленнях повторюється, тож дублем вважається збіг номера з ПОЧАТКОМ - версією дозволу |
| `ECR-PRM-4091` | 409 | тип дозволу з таким кодом уже є (`UQ_PermitTypeDef`, `messageKey` `code`) або код реєстру шапки `PRM_<код>` зайнятий (`registryCode`) |
| `ECR-PRM-4093` | 409 | тип дозволу змінили чи опублікували після читання — `rowVersion` не збігся (`changed`); або дія не відповідає стану типу: опублікований тип без відкритої чернетки (`noDraft`, спершу `new-version`), чернетка нової версії вже є (`draftExists`), тип ще не опублікований (`notPublished`) |
| `ECR-PRM-4094` | 409 | тип дозволу не видаляється: він опублікований (`published`) або має екземпляри дозволів (`hasPermits`, `count`); видаляється лише ніколи не опублікований тип без дозволів; також значення списку «лише для типу» вже вибране в дозволах (`valueInUse`, `value`): його англійський підпис не змінюється (`PUT permit-lists/{key}/items`, дія `Update`) |
| `ECR-PRM-4101` | 409 | прив'язка аркуша до дозволу дублює наявну (PM-09): таблицю аркуша цієї версії вже зайняла інша прив'язка (`sheet`, `bindingCode`) або код прив'язки зайнятий — код унікальний по всій системі (`code`) |
| `ECR-PRM-4102` | 409 | правку структури аркуша тримає прив'язка до дозволу (PM-09b): таблицю з чинною прив'язкою «рядки» не можна зробити `Fixed` (`rowMode`), таблицю з прив'язкою (`table`) чи колонку, яку вона зіставляє (`column`), не можна видалити; стелю рядків таблиці з чинною прив'язкою «рядки» не можна знизити (`maxRows`; PM-09b2), аркуш із прив'язаною таблицею не можна видалити (`sheet`); у деталях `bindingCode` і `tableCode`/`columnCode`/`sheetCode` — лише дані тієї самої версії, до якої в автора є право `Template.Edit`. Прив'язку «формули» режим рядків не блокує |
| `ECR-JOB-0404` | 404 | фонової задачі з таким ідентифікатором немає; **або** деталь у планувальнику не пережила перезапуск сервера (сховище черги в пам'яті, D-66) — ручний перезапуск неможливий |
| `ECR-JOB-0409` | 409 | стан задачі не дозволяє дію: ручний перезапуск не-`Failed` задачі (директива №11, T10 #40), скасування задачі, яка вже не `Queued`/`Running` (BE-02), **або** розклад збору, змінений іншим редактором між читанням і записом — `If-Match` не збігся з `rowVersion` (BE-21b), **або** спроба завести другий розклад для сутності джерела, яка вже має свій (BE-21c), **або** прогін перевірки узгодженості, коли попередній ще `Queued`/`Running` (`consistencyCheckRunning`, BE-30), **або** видалення джерела даних, на яке ще спираються сутності чи розклади (`dataSourceInUse`), **або** тест з'єднання джерела, коли попередній ще йде (`dataSourceTestRunning`), **або** з'єднання, змінене іншим редактором — `If-Match` не збігся з `rowVersion` (`dataSourceChanged`). Константа каталогу — `ErrorCodes.JobStateConflict` |
| `ECR-SYS-0500` | 500 | необроблена помилка; у логах — `CorrelationId` |
| `ECR-SYS-0503` | 503 | система в стані архівації (`IsArchiving`); **або** планувальник фонових задач не налаштований (`schedulerNotConfigured`); **або** тимчасовий збій БД — deadlock 1205 після вичерпаних повторів (`RetryLimitExceededException`), тайм-аут команди -2, обрив/недоступність з'єднання (номери SQL Server 2, 40, 53, 121, 10061 та ін.) і вичерпаний пул з'єднань SqlClient (`databaseBusy`, R5-E1/E1-04, E1-05), з заголовком `Retry-After: 5` |
| `ECR-SYS-5031` | 503 | старт зупинено: база чи сервер несумісні зі збіркою — редакція/версія, незастосовані міграції (Validate), база новіша за збірку, немає файлових груп, функцій чи схем партиціонування (ФВ-7.9, `SchemaValidator`). Код журналу старту: до HTTP не доходить |
| `ECR-CALC-4222` | 422 | прив'язка методології має більше комірок входу, ніж бюджет прогону `Calculations:MaxInputCellsPerBinding` (ФВ-9.8, `D-205`, `inputCellsOverBudget`); перевірка до виконання рядків — виходи не пишуться, фонова задача перерахунку стає `Failed` без ретраю |
| `ECR-SIM-4031` | 403 | ціль «View as» (`Security.Simulate`) заборонена політикою (`D-210`): bootstrap-адміністратор (`bootstrapTarget`) або власник хоча б одного небезпечного права `sec.Permission.IsDangerous` з будь-якого чинного чи майбутнього особистого призначення, з областю чи без (`dangerousTarget`; групові призначення чужого запису невідомі — `P-02` — і в профіль сеансу не входять); сеанс не відкривається, спроба пишеться подією `SimulationDenied`. Константа каталогу — `ErrorCodes.SimulationTargetForbidden` |
| `ECR-TMPL-4091` | 409 | відв'язка (`PUT …/bindings/…`, `isActive=false`) забрала б у колонки типу `Formula` опублікованої (`Published`/`Deprecated`) версії шаблону останнє джерело — ні формули шаблону, ні іншої активної прив'язки (HSE301 C5b, `D-215`, `lastSourceOfPublishedColumn`); джерела рахуються ПІСЛЯ зміни під блоком версії, тож заміна «прив'язати нове → відв'язати старе» проходить. Константа — `ErrorCodes.LastSourceOfPublishedColumn` |
| `ECR-EXPR-0422` | 422 | дерево виразу надто глибоке для обходу на стеку потоку (L7-01): сторож стека рекурсивного обходу (`RuntimeHelpers.EnsureSufficientExecutionStack`, `TraversalStackGuard`) кинув `InsufficientExecutionStackException` замість переповнення стека, що валить процес; `messageKey` = `expr.tooComplex` («розбийте на кілька формул»). Фонова задача з цією причиною **не повторюється** (`JobRetryPolicy`) і падає один раз із цим кодом. Константа — `ErrorCodes.ExpressionTooComplex` |
| `ECR-AUTH-0409` | 409 | небезпечний запит (`POST`/`PUT`/`PATCH`/`DELETE`) несе заголовок `X-Ecr-User` (id користувача з `/me`, якого бачила вкладка), а cookie сеансу належить іншому користувачу — у сусідній вкладці увійшов інший (AN-108 / S2-05, `sessionUserChanged`); відмова до обробника (`SessionUserMiddleware`), клієнт покидає сеанс вкладки, як після виходу. Без заголовка (скрипти, служби, старі клієнти) і на вході/виході — не перевіряється. Константа — `ErrorCodes.SessionUserMismatch` |
| `ECR-REG-4094` | 409 | номер НАЕ вже зайнятий у своїй області (типи вузлів НАЕ, людина 03.11, Q3): `NaeCode` вузла SRC унікальний у межах (предок REGION, предок AREA), а де регіон без поділу On/Offshore — у межах REGION. Перевіряє upsert `POST /registries/{code}/entries` під блокуванням дерева; `messageKey` `naeCodeTaken` |
| `ECR-REG-4222` | 422 | запис довідника без назви (D14 / AU-14, рішення координатора 19.10): ручний upsert `POST /registries/{code}/entries` створює запис без жодної непорожньої мови в `display` (немає мов, усі порожні чи з пробілів, або пласка мапа `{мова:текст}` замість `{"values":{…}}`) або правкою стирає всі мови наявної назви. Запис, що вже лежить без назви, правкою значень без назви в запиті не блокується. Константа — `ErrorCodes.RegistryEntryNameRequired`; `messageKey` `entryNameRequired` |
| `ECR-DOC-4092` | 409 | B151/B165: `POST /documents` для шаблону «один документ на проєкт» (HSE400, HSE401), а документ цього шаблону в проєкті вже є. Окремий код, а не `ECR-DOC-0409` («подано, потрібен Reopen»): Reopen тут нічого не змінить, треба відкрити наявний документ (аудит F13). Константа — `ErrorCodes.DocumentExistsForTemplate`; `messageKey` `documentExistsForTemplate` |
| `ECR-PRJ-4091` | 409 | P-1129-ACCESS: `PUT /projects/{id}/document-access-mode` у `OwnerScoped`, поки в проєкті є подані аркуші, надіслані власникові й не погоджені передачі або діючі передачі від не-власника; деталі `submittedCount`, `filledCount`, `foreignCount` і `items` (лише видимі викликачу документи). Константа — `ErrorCodes.ProjectAccessModeBusy`; `messageKey` `accessModeBusy` |
| `ECR-SRC-0409` | 409 | B80 N5 (D-554): дія над джерелом чекає підтвердження наслідків для залежних документів — `Warn` без `confirmedImpact.hash` (`impactConfirmationRequired`) або відбиток застарів, вплив змінився (`impactChanged`); тіло несе `impactHash`, `policy`, `approvedDependents`, `dependents` |
| `ECR-SRC-0422` | 422 | B80 N5 (D-554): політика зв'язки забороняє дію, доки залежні періоди затверджені (`sourceImpactBlocked`, `Block`), або підтвердженню бракує причини (`impactReasonRequired`, `ConfirmWithReason`; `recalculateApprovedReasonRequired` — для «перерахувати також затверджені») |
| `ECR-RDS-0404` | 404 | звітного набору (`/report-datasets/{id}`) чи його редакції немає; суфікси ключа — `dataset`, `draft`, `column` (✎ D-600: колонки немає в наборі) |
| `ECR-RDS-0409` | 409 | конфлікт стану звітного набору: код зайнятий (`codeTaken`), чернетку змінив інший користувач (`draftChanged`), опублікована редакція незмінна (`revisionFrozen`, його ж несе тригер бази, помилка 50433) |
| `ECR-RDS-0422` | 422 | опис звітного набору не проходить перевірку або не збирається у вʼюху `rpt.ds_<Код>`; `details.diagnostics[]` — `{level, messageKey, message, sourceOrdinal, columnCode, messageParams}` з ключами `rds.check.*`; перегляд даних без проєкту — суфікс `projectRequired` |
| `ECR-CALC-4091` | 409 | project-window (етап 4, §7.7): запуск розрахунку (суб'єкта, потоку) за період неможливий через проєкт-джерело документів року періоду (`calc.CalcSubjectSourceProject`): методології читають документи (`DOCVALUE`), а запису на рік немає (`sourceProjectMissing`), або проєкт року в архіві чи архівується (`sourceProjectArchived`). Прогін стає `Failed` (текст — у стані періоду й журналі задачі), чинні результати періоду лишаються; деталі `code`, `periodKey`, `year`, для архіву — `projectCode`. Константа — `ErrorCodes.CalcSubjectSourceProject` |
| `ECR-EXP-0422` | 422 | задача експорту, замовлена в попередній версії застосунку, не каже, що замовник може читати: файл не створюється, експорт треба виконати ще раз. Лише код проваленої задачі, не відповідь запиту |

### 7.1 Суфікси `messageKey` (`err.<код>.<суфікс>`) нових випадків

Код у таблиці вище лишається стабільним; випадок каже суфікс `messageKey`
(ключ каталогу `err.<код>.<суфікс>` у `09-seed.sql`, en/ru/kz). Тут — суфікси,
додані після `c6f6ff44` (enterprise-прохід №2, зауваження 7). Рядок — на суфікс;
колонка першою не починається з `` `ECR-… ` ``, тому сторож §7 (код ↔ `src/`) їх не
рахує як коди.

| `messageKey` | HTTP | Коли |
|---|---|---|
| `err.ECR-ACCS-0403.importDeniedCells` | 403 | `POST /documents/{id}/import/apply` (і постановка у чергу): перегляд побудовано виконавцем із чинною передачею місяця (EA), і в ньому є хоч одна комірка, заборонена йому правами, — ВЕСЬ перегляд відхилено, нічого не записано («все або нічого», рішення людини 12.10). `deniedCount` — усі заборонені комірки (рядок); `cells` — до 20 тих, що виконавець бачить (`tableCode`, `rowKey`, `columnCode`, `excelCell`, `messageKey`), комірки прихованих колонок лише в `deniedCount`. Перегляд (`import/preview`) показує ті самі комірки в `rejected` і далі відповідає 200; для решти користувачів — без змін (заборонені комірки показані, решта застосовується). ⚠ **Лише відмови ПРАВАМИ** (`ECR-ACCS-0403`) вмикають «все або нічого»: не-правові відмови перегляду (`ECR-CELL-4221` обчислювана, тип/межі/довжина/точність, `ECR-ROW-0404`, `ECR-CELL-0409` конфлікт версій, відмови довідників) його НЕ вмикають і застосовуються як раніше (показані в `rejected`, решта пишеться) — прийнятий дефолт, питання про розширення — до людини. Виконавцем вважається користувач, у якого хоч одне рішення доступу дозволене через передачу або відмовлене станом передачі (Заповнено/Валідовано/Строк минув/«не передано вам»); у змішаному випадку (виконавець + власні права через роль у цьому ж документі) відхиляється весь файл |
| `err.ECR-REQ-0422.rawDataRange` | 422 | D-463: вікно «Даних з PI» порожнє або перевернуте (`fromUtc` ≥ `toUtc`); деталі `fromUtc`, `toUtc` |
| `err.ECR-REQ-0422.rawDataRangeTooLong` | 422 | D-463: вікно «Даних з PI» довше за `maxDays` (400) діб |
| `err.ECR-REQ-0422.rawDataPath` | 422 | D-463: шлях тега порожній або довший за `max` (400) символів |
| `err.ECR-REQ-0422.rawDataBuckets` | 422 | D-463: кількість кошиків графіка поза 1..`max` (2000) |
| `err.ECR-REQ-0422.piEventFilter` | 422 | D-465: фільтр назви чи елемента подій довший за `max` (200) символів |
| `err.ECR-INT-0422.eventMapMonthColumn` | 422 | D-465: поле мапінгу подій цілить у колонку місяця (`IsMonthColumn`) — подія EF записується окремим рядком, місячні підсумки рахують формули шаблону; `targetColumn`, `columnDefId` |
| `err.ECR-CALC-0404.category` | 404 | `DELETE …/methodologies/{id}/versions/{vid}/categories/{code}`: категорії з цим кодом (точно, з регістром) у переліку версії немає; деталі `category` |
| `err.ECR-CALC-0409.categoryInUse` | 409 | перелік категорій версії: категорію, під якою є константи, прибирають (`DELETE`) або виводять з ужитку (`isRetired=true`) — код є ключем зіставлення констант; деталі `category`, `count` |
| `err.ECR-CALC-0409.categoryRename` | 409 | `PUT …/categories/{code}`: той самий код уже є в іншому регістрі — коди категорій не перейменовуються; деталі `category`, `existing` |
| `err.ECR-CALC-0422.categoryCodeInvalid` | 422 | `PUT …/categories/{code}`: код порожній, довший за 64 або з пробілами по краях, чи опис довший за 400; деталі `category`, `maxLength` |
| `err.ECR-CALC-0422.methodologyNameTooLong` | 422 | `PUT /methodologies/{id}/name` (ms-rename): назва після обрізки пробілів довша за 200; деталь `maxLength` |
| `err.ECR-CALC-0422.methodologyNameInvalidCharacters` | 422 | `POST /methodologies`, `PUT /methodologies/{id}/name` (AZ-8): назва (будь-якою мовою) містить символи керування `Cc`, форматування `Cf` (U+202E, U+2066…U+2069, нульова ширина) чи роздільник рядка/абзацу |
| `err.ECR-CALC-0422.methodologyGroupInvalidCharacters` | 422 | `POST /methodologies` (AZ-8): те саме правило для групи; у пакеті скриптів — блокери `nameInvalidCharacters` / `groupInvalidCharacters` |
| `err.ECR-CALC-0422.constantCategoryUnknown` | 422 | `PUT …/constants/{code}`: категорії константи немає в переліку версії (порівняння точне, з регістром, як у резолвері); порожня категорія = спільна; деталі `constantCode`, `category` |
| `err.ECR-CALC-0422.constantCategoryRetired` | 422 | `PUT …/constants/{code}`: категорію виведено з ужитку; деталі `constantCode`, `category` |
| `err.ECR-CALC-0422.methodologyImportBlocked` | 422 | пакет методологій має блокери (нерезолвні посилання тощо) — запис не виконується (`POST /methodologies/import`) |
| `err.ECR-CALC-0422.methodologyImportTimeZone` | 422 | пояс дат AF в імпорті пакета невідомий |
| `err.ECR-CALC-0409.methodologyImportConflict` | 409 | пакет змінює вже наявну версію методології без нового номера версії |
| `err.ECR-CALC-0409.effectiveDateTaken` | 409 | публікація: у методології вже є опублікована версія від цієї дати (ФВ-13.3); подробиці `version`, `effectiveFrom` |
| `err.ECR-CALC-0409.effectiveDateTakenNoVersion` | 409 | те саме, але виявлене базою (унікальний індекс `UQ_MV_Effective`, аудит L7-08) під час гонки двох публікацій на одну дату; версію-суперника база не називає, подробиця лише `effectiveFrom` |
| `err.ECR-CELL-0422.importPrecision` | 422 | імпорт `.xlsx`: значення після округлення до `Scale` не вміщується в `Precision` колонки (ФВ-9.16b) |
| `err.ECR-CELL-0422.importValueTooLong` | 422 | імпорт `.xlsx`: текст довший за стовпець сховища (1000 символів) — відмова в перегляді (RC5); у `PATCH` те саме — `validation.column.maxLength` у `cells[].message` |
| `err.ECR-CFG-0422.condFormatColor` | 422 | правило умовного форматування: колір не у форматі `#rrggbb` |
| `err.ECR-CFG-0422.condFormatColumn` | 422 | правило умовного форматування посилається на неіснуючу колонку таблиці |
| `err.ECR-CFG-0422.condFormatLimit` | 422 | правил умовного форматування більше за ліміт (500) |
| `err.ECR-CFG-0422.condFormatOperand` | 422 | операнд правила не відповідає оператору чи типу колонки (нечислове значення, верхня межа менша за нижню) |
| `err.ECR-CFG-0422.condFormatOperator` | 422 | невідомий оператор умовного форматування |
| `err.ECR-REQ-0422.condFormatIfMatch` | 422 | `PUT …/conditional-formats` без `If-Match` (зміну випадку «змінили між читанням і записом» дає `ECR-TMPL-0409 condFormatChanged`) |
| `err.ECR-CALC-0409.sheetsChangedMeanwhile` | 409 | `POST /documents/{id}/submit`, `…/approve`: another sheet or another month of the document was submitted, approved or returned for edits after the numbers of this sheet were calculated (`documentId`, `periodKey`, `sheetDefId` of that sheet). Nothing is saved; the same request can be repeated. A job keeps `err.ECR-CALC-0409.recalcStateChanged` and repeats by itself |
| `err.ECR-DOC-0409.reopenWrongState` | 409 | ✎ b31: `POST /documents/{id}/reopen` для аркуша (або копії), що вже в `Draft`: відмова СТАНУ, не прав (`status = Draft`). Без `Document.Reopen` лишається `403 ECR-ACCS-0403 permission` (права — першими, стан чужому не розкривається); `403 reopenDenied` — лише коли відмова не про стан (грант, роль кроку, архів, симуляція) |
| `err.ECR-DOC-0409.migrateProjectArchived` | 409 | перенос документів на нову версію шаблону: проєкт в архіві (ФВ-7.5) |
| `err.ECR-DOC-0409.migrateSheetsLocked` | 409 | перенос версії зачепив би подані/затверджені аркуші (LP-32; решта поданих переноситься без змін) |
| `err.ECR-DOC-0409.migrateLockedMonths` | 409 | the move to a year template would change a value that a submitted or approved month shows: a shared (non-month) value, a value on a row the first month does not have, or a shared column the recalculation writes anew; in every layout also when the version binds the column to other results of methodologies (`refusals` has `lockedMonthsChange`; `lockedSheetItems` lists sheet, period and status, `items` of kind `LockedMonthValue` the columns with the number of months, `columns` of the refusal the first three, `months` the sheets with their months, `sheetMonths` the same by the names of the sheets; a copy of a sheet has its number: `GAS (2)`). A row that would appear or disappear with a value refuses, also with a default one. Totals of the year don't refuse. `items` report without a refusal: `LockedMonthRowsAppear`, `LockedMonthRowsDisappear` (empty rows, `values` counts them) and `YearTotalFormula`; `newValue` names the months |
| `err.ECR-DOC-0409.migrateLockedOverrides` | 409 | ✎ V-7: перенос версії зняв би ручні значення замість формул (D-461) на поданих/затверджених аркушах (`lockedOverrides`, `lockedOverrideSheets`, `lockedOverrideItems` — `SHEET\|період\|статус`); спершу повернути аркуші в роботу |
| `err.ECR-DOC-0409.migrateSheetsLockedMore`, `…migrateLockedMonthsMore`, `…migrateLockedNewCalculatedMore`, `…migrateLockedOverridesMore` | 409 | the same four refusals for a person who does not see all of the sheets in their months: the numbers are those of the whole move, the lists name what the person sees, the text says that there are more and who can look. The preview then has the warning `moreLockedSheets` |
| `err.ECR-SCHM-0422.migrateDataLoss` | 422 | перенос версії в режимі `Safe` втратив би дані |
| `err.ECR-SCHM-0422.migrateMonthLinkConflict` | 422 | the move to another template version: two columns claim the same month of the same name (`cfg.MonthInputAlias`); `first`, `second`, `name`, `month`, all pairs in `monthLinkConflicts`, refusal `monthLinkConflict` |
| `err.ECR-SCHM-0422.migrateGrantsNotMapped` | 422 | на аркуші/таблиці/колонці, якої в новій версії за кодом нема, стоїть будь-який грант: заборона або звужувальний дозвіл (`refusals` має `grantsNotMapped`); звіт сухого прогону й `details` несуть необов'язкове `blockedGrantCount` — лише кількість таких грантів (без переліку ресурсів/ролей; відсутнє, коли блокування немає) |
| `err.ECR-SCHM-0422.migrateMappingsNotMapped` | 422 | D-1 (RC20): АКТИВНИЙ мапінг збору (`ext.EntityFieldMap`) вказує на колонку вихідної версії, якої немає в цільовій (`refusals` має `mappingsNotMapped`; `details.mappingsUnmapped` — кількість, `details.mappingColumns` — до 10 шляхів `SHEET.TABLE.COLUMN`, без джерела й поля). Мапінги з відповідником за кодами переносяться на колонки цільової версії автоматично в тій самій транзакції (фонова задача — так само); призупинений мапінг без відповідника не блокує й лишається. Звіт переносу і сухого прогону несе `mappingsRemapped`, `mappingsUnmapped`, `mappingsUnmappedKeys`; повідомлення `jobs.migrateDone` — параметри `mappingsRemapped`, `mappingsUnmapped`. D-1b: ті самі правила й ті самі поля звіту для мапінгів подій джерела (`ext.SourceEventMap`/`SourceEventFieldMap`, лише документи цього проєкту; ключ `events SHEET.TABLE`) і прив'язок вікна (`ext.RowWindowMap`; ключ `window SHEET.TABLE.COLUMN`, провенанс `ext.RowWindowValue` проєкту переїжджає на нові колонки); мапінг, чиє цільове місце в цільовій версії вже зайнято (`UQ_SourceEventMap`, `UQ_RowWindowMap_Target`), вважається «без відповідника». Для ВСІХ трьох видів мапінгів «без відповідника» також означає: режим рядків таблиці в цільовій версії інший, ніж у вихідній (збір, події, вікно); для мапінгу збору — `TargetRowKey` вказує на рядок фіксованої таблиці (`RowMode = Fixed`), якого немає в цільовій таблиці. Призупинений мапінг у таких випадках не переноситься (лишається на колонці вихідної версії) і не блокує |
| `err.ECR-SCHM-0422.migrateSheetCopiesNotMapped` | 422 | D-6 (аудит 2026-11): на аркуші, якого в новій версії за кодом нема, є копії (RS1) в документах проєкту — будь-які, і порожні: копія має власні екземпляри таблиць (`FK_TableInstance_SheetCopy`) (`refusals` має `sheetCopiesNotMapped`). Відмова на етапі плану: сухий прогін уже показує причину, застосування — 422 до маркера переносу. Лише для переносу всього проєкту: у режимі «з місяця» склад документа не видаляється. Спершу видалити копії аркуша |
| `err.ECR-SCHM-0422.migrateAssignmentsConflict` | 422 | D-10-b (аудит 2026-11): мапа перейменовує таблицю `X → Y`, а в документі проєкту передача зрізу (`doc.EditAssignment`) з тим самим зрізом під `Y` уже є — перейменування передачі `X` дало б зайнятий ключ зрізу (`UQ_EditAssignment`) (`refusals` має `assignmentsConflict`; `details.assignmentConflicts` — кількість таких передач, без виконавців і зрізів). Відмова на етапі плану: сухий прогін уже показує причину, застосування — 422 до маркера переносу. Обмін кодів `X ↔ Y` рахується так само. Ланцюжок `X → Y`, `Y → Z` в одній мапі теж відмовляє (консервативно): передача під `Y` рахується зайнятою, хоч сама й переїжджає на `Z`. Спершу зняти одну з двох передач |
| `err.ECR-SCHM-0422.migrateLookupRemapInvalid` | 422 | мапа Lookup шапки (`lookupRemaps`) зі зламаною формою або змістом: `kind` не `header` (колонки Lookup не підтримуються), порожній код, неприпустимі id, дубль `from` чи цілі, перевищення ліміту (≤ `maxTargets` цілей, ≤ `maxPairs` пар) або `from` не з довідника вихідної версії поля; форма перевіряється одразу в постановці |
| `err.ECR-SCHM-0422.migrateLookupNotMapped` | 422 | мапа Lookup не покриває всі вжиті значення шапки придатним записом (запису немає в мапі, або `to` відсутній/з чужого довідника/неактивний/видалений/нечинний у вікні проєкту; `refusals` має `lookupValuesNotMapped`); нічого не записано; звіт несе id записів без відповідника (`lookupRemapReport[].unmappedEntryIds`, `targetNotUsable`) |
| `err.ECR-SCHM-0422.migrateLookupLockedDocuments` | 422 | мапа Lookup переписала б шапку документів із поданими/затвердженими аркушами без згоди (`allowLockedDocuments` не `true`; `refusals` має `lookupLockedDocuments`; `details.lockedDocumentCount` — кількість документів); нічого не записано. Рішення людини 21.10 («давай А»); ✎ 23.12: лише для поданих, із затвердженим місяцем — `headerApprovedMonths` |
| `err.ECR-ACCS-0403.headerApprovedMonths` | 403 | the header of a document with approved months: `PATCH …/header`, a header permit added or undone from a date (approved months from that date on), `migrate-version` with `lookupRemaps` also with `allowLockedDocuments` (`refusals` of the preview has `headerEntryApproved`); `sheets` names sheets and months, `reason = DocumentApproved`. Only hidden approved sheets: `headerLocked`. Owner, 23.12 |
| `err.ECR-ACCS-0403.headerApprovedMonthsAndHidden` | 403 | the same, and there are more approved months the person can't see; `sheets` names only those they can |
| `err.ECR-ACCS-0403.rowPermitApprovedMonths` | 403 | a permit of a row added or undone from a date: approved months of the same sheet (or copy) that end on or after that date; `sheets`, `reason = DocumentApproved`. A version without approval has none |
| `err.ECR-ACCS-0403.rowPermitApprovedMonthsAndHidden` | 403 | the same, and there are more approved months the person can't see; `sheets` names only those they can |
| `err.ECR-ACCS-0403.rowPermitHiddenMonths` | 403 | the same, only months the person can't see: no `sheets` |
| `err.ECR-ACCS-0403.rowPermitUndoApprovedMonths` | 403 | like `rowPermitApprovedMonths`, for the undo of the last permit of a row: no other date to choose |
| `err.ECR-ACCS-0403.rowPermitUndoApprovedMonthsAndHidden` | 403 | like `rowPermitApprovedMonthsAndHidden`, for the undo |
| `err.ECR-ACCS-0403.rowPermitUndoHiddenMonths` | 403 | like `rowPermitHiddenMonths`, for the undo |
| `err.ECR-SCHM-0422.migrateBackupRequired` | 422 | великий перенос (від 500 000 значень, `MigrateDocumentVersionHandler.BackupConfirmationThreshold`) без `backupConfirmation` у запиті (шлях і/або час резервної копії, ≤ 500 символів); `details.transferredValues`, `details.threshold`; нічого не записано, маркер не ставиться. Значення пишеться в журнал безпеки (`DocumentVersionMigrationStarted`, `DocumentVersionMigrated`). Рішення людини 21.10 («б») |
| `err.ECR-SCHM-0422.migrateFromMonthDisabled` | 422 | RPT-STABLE Part B: `range = FromMonth`, а прапор `Documents:VersionMigration:FromMonthEnabled` = `false` (типово до B2); стан прапора віддає `GET /documents/{id}/migrate-version` (`fromMonthEnabled`) |
| `err.ECR-SCHM-0422.migrateFromMonthRequired` | 422 | RPT-STABLE Part B: `range = FromMonth` без `fromPeriodKey`; нічого не змінено |
| `err.ECR-SCHM-0422.migrateFromMonthInvalid` | 422 | `fromPeriodKey` не є періодом проєкту (`details.periodKey`); нічого не змінено |
| `err.ECR-SCHM-0422.migrateFromMonthBeforeSegment` | 422 | `fromPeriodKey` раніше початку останнього сегмента шкали версій проєкту (`details.periodKey`, `details.segmentFrom`) |
| `err.ECR-SCHM-0422.migrateWholeProjectMultiVersion` | 422 | `range = WholeProject`, але шкала проєкту має кілька сегментів — використати `FromMonth` |
| `err.ECR-SCHM-0422.migrateTargetNotPublished` | 422 | цільова версія — чернетка (рядок шкали не може вказувати на неопубліковану версію) |
| `err.ECR-SCHM-0422.migrateResumeMismatch` | 422 | перенос проєкту обірвано (маркер `migratingTo` у `doc.Project.ExternalSettingsJson`); повтор іде з ІНШОЮ мапою (колонки, рядки, таблиці, аркуші, шапка, нові рядки, Lookup), ніж збережена (відбиток `planHash`); нічого не змінено. Ручне зняття маркера — лише DBA, SQL у коміті переносу |
| `err.ECR-SCHM-0422.migrateBindingsNotMapped` | 422 | D-13: активна прив'язка виходу методології (`cfg.CalculationBinding`) до колонки вихідної версії не має відповідника в цільовій — колонки там немає або на ній нема активної прив'язки тієї ж методології й виходу (`refusals` має `bindingsNotMapped`); клон версії шаблону тепер копіює прив'язки сам |
| `err.ECR-DOC-0409.migrateBindingsChanged` | 409 | fx-binding-change-marks-months: the bindings of a sheet approved before the update that keeps the bindings of an approval were changed while the data was being moved; the move stays unfinished and goes on when the bindings of both versions are equal again. The same difference found by the plan is the refusal `migrateLockedMonths`; items of the kind `BindingsDiffer` give the bindings before and after |
| `err.ECR-SCHM-0422.migrateMethodologyKeysNotMapped` | 422 | D1: методологія, прив'язана до цільової версії, має опубліковану версію, чиї правила (`MatchJson`) або обов'язкові входи посилаються на колонки ІНШОЇ версії того самого шаблону (`refusals` має `methodologyKeysNotMapped`); 422 несе `details.methodologyKeys` — до 20 підписів «методологія версія правило\|вхід: аркуш.таблиця.колонка»; сухий прогін дає лише `canApply=false`; публікацію шаблону не блокує |
| `err.ECR-SCHM-0422.migrateStructural` | 422 | перенос версії в режимі `Presentation` відхилено через структурну зміну |
| `err.ECR-TMPL-0422.migrateOtherTemplate` | 422 | цільова версія належить іншому шаблону |
| `err.ECR-TMPL-0422.migrateSameVersion` | 422 | цільова версія збігається з поточною |
| `err.ECR-TMPL-0422.migrateTargetNotPublished` | 422 | цільова версія не опублікована |
| `err.ECR-TMPL-0422.ordinalInvalid` | 422 | порядковий номер колонки (перестановка в конструкторі) поза допустимим діапазоном |
| `err.ECR-TMPL-0422.formulaAttributeUnknown` | 422 | F164: a formula of the version reads an attribute that its registry does not have, directly or through a reference; `place` (sheet / table / row / column), `registry`, `field`; to a publisher who may not see the registry `formulaAttributeUnknownHidden`, without `registry`; every such formula is one item of `diagnostics`. F218: active validation rules too (`place` ends with the code of the rule), and `formulaAttributeNoReference` / `…Hidden` for a path that goes on behind an attribute that is no reference. Published versions and drafts are not touched |
| `err.ECR-REG-0422.publishReadsRetiredHidden`, `err.ECR-REG-0422.publishMayReadRetiredHidden`, `err.ECR-REG-0409.definitionChangedHidden` | 422 / 409 | text of the refusal for a retired field without `registryCode`, for a publisher without the right to view the registry; the variant for a computed field name has no `fieldCode` either |
| `err.ECR-REG-0422.compositionCycleHidden`, `err.ECR-REG-0422.streamReadsRetiredHidden`, `expr.registryUnknownHidden`, `expr.registryFieldUnknownHidden`, `expr.registryFieldNotLookupHidden`, `expr.registryKeyArityHidden`, `expr.registryKeyPartTypeHidden`, `expr.entryRefMisuseHidden` | 422 | F228: texts of refusals without the code and the key fields of the registry, for a person without the right to view it; the parameters are those of the key without `Hidden`, less `registry`, `registryCode`, `key` and the field of a key part. The chain of a cycle has dots in place of such a registry. The same in the report of a package import: `registryFieldRefDiffersHidden` (`field`, `package`), `permitRegistryCodeMismatchHidden` (`where`, `actual`) |
| `err.ECR-TMPL-0422.columnTypeFamilyChanged` | 422 | ✎ R-3 (D-478): публікація версії, у якій код колонки (той самий аркуш і таблиця за кодом) має іншу родину типу зберігання, ніж в опублікованих/застарілих версіях шаблону (родини: String; Bool; Date; Lookup; Unit; число = Int/Decimal/Formula/Calculated); `columnPath`, `publishedTypes`, `newType`; іде в `diagnostics` загальної відмови `publishRejected` |
| `expr.ref.methodologyResultColumn` | 422 | F332: a template formula reads a column that a methodology fills (`column`, `table`); code `ECR-TMPL-0422`. The same answer at saving, in the editor, at import and publication. A rule of validation may read it: the editor sends the optional `isRule` of `POST /expressions/validate` |
| `expr.ref.methodologyResultRow` | 422 | F332: the same for a month cell of a calculated row (`row`, `column`, `table`) |
| `err.ECR-TMPL-0422.relationReadsMethodologyResult` | 422 | F332: a relation of the kind `Rollup` sums or matches by such a column (`relationCode`, `column`, `table`) |
| `publish.problem.headerInFormula` | 422 | F333: a formula or the category rule of a methodology reads the document header (`formula`, `field`); code `ECR-CALC-0422`. In a script it is the diagnostic `script.headerNotAvailable` (`field`), in the editor of expressions `expr.headerInMethodology` (`field`). A version published before is not touched |
| `expr.sourceTableResultColumns` | 422 | F332: `DOCVALUE` over a source table whose month columns a methodology fills (`function`, `template`, `table`, `columns`); code `ECR-TMPL-4222` |
| `err.ECR-INT-0404.eventMap` | 404 | мапінг подій PI (`source-event-maps`) не знайдено |
| `err.ECR-INT-0404.rowWindowMap` | 404 | прив'язку вікна рядка (`row-window-maps`) не знайдено |
| `err.ECR-INT-0404.cellBinding` | 404 | прив'язку комірки до PI (`cell-bindings`) не знайдено або знято (D-603) |
| `err.ECR-INT-0405.table` | 404 | таблиці шаблону немає або її видалено (`cell-bindings`) |
| `err.ECR-INT-0409.bindingTargetIsFormula` | 409 | колонка-формула не прив'язується до PI (D-603) |
| `err.ECR-INT-0409.bindingTargetHasLegacyMap` | 409 | комірку вже наповнює мапінг поля (`TargetColumnDefId` + `TargetRowKey`); мапінг із даними не видаляється, а пауза комірки не звільняє — вихід: `convert-legacy`, далі зняти прив'язку |
| `err.ECR-INT-0409.bindingCellTaken` | 409 | комірку вже займає чинна прив'язка (`UQ_CellSourceBinding_Cell`) |
| `err.ECR-INT-0409.cellFilledByFormula` | 409 | комірку вже рахує формула (колонки, рядка чи комірки) або методологія: другий мапінг чи прив'язка відхиляються |
| `err.ECR-INT-0409.columnFilledByFormula` | 409 | те саме для всієї колонки (вікна рядків) |
| `err.ECR-INT-0409.cellFilledByBinding` | 409 | комірку вже наповнює чинна прив'язка: мапінг, вікна рядків чи формула рядка/комірки відхиляються |
| `err.ECR-INT-0409.cellFilledByMapping` | 409 | комірку вже наповнює інший мапінг поля (будь-якого джерела, у будь-якому стані): мапінг, вікна рядків чи формула відхиляються |
| `err.ECR-INT-0409.cellFilledByRowWindow` | 409 | колонку вже наповнюють вікна рядків: мапінг чи прив'язка її комірки відхиляються |
| `err.ECR-INT-0409.columnFilledByRowWindow` | 409 | колонку вже наповнюють вікна рядків: мапінг подій у неї відхиляється (`PUT` - лише для щойно доданих колонок) |
| `err.ECR-INT-0409.columnFilledByEvents` | 409 | колонку вже наповнює мапінг подій: вікна рядків відхиляються |
| `err.ECR-INT-0409.cellBindingConcurrency` | 409 | прив'язку змінили після читання (`rowVersion`) |
| `err.ECR-INT-0422.bindingNotMonthColumn` | 422 | колонка без місяця (M1..M12) у таблиці, що не ведеться раз на рік |
| `err.ECR-INT-0422.bindingTargetNotNumeric` | 422 | колонка не числова |
| `err.ECR-INT-0422.bindingColumnsNotOneTable` | 422 | колонки запиту з різних таблиць |
| `err.ECR-INT-0422.bindingRowNotFound` | 422 | фіксована таблиця: рядка `{rowKey}` немає в шаблоні |
| `err.ECR-INT-0422.bindingDocumentRow` | 422 | a row added in one document cannot be bound: the binding acts in all documents of the template |
| `err.ECR-REQ-0422.cellBindingRequestInvalid` | 422 | форма запиту прив'язки: ключ рядка, поле, згортка, 1..12 різних колонок |
| `err.ECR-REQ-0422.cellWindowPreviewYear` | 422 | рік прев'ю вікна поза 2000..2100 |
| `err.ECR-INT-0405.registryEntry` | 404 | запис довідника, на який вказує ціль мапінгу, не існує |
| `err.ECR-INT-0409.eventMapColumnTaken` | 409 | колонка таблиці вже зайнята іншим мапінгом подій |
| `err.ECR-INT-0409.eventMapExists` | 409 | мапінг подій для цієї пари документ–таблиця вже існує |
| `err.ECR-INT-0409.eventMapHasLinks` | 409 | видалення мапінгу подій, за яким уже синхронізовано рядки (вихід — пауза `isActive=false`) |
| `err.ECR-INT-0409.eventMapSourceValueTaken` | 409 | значення джерела в `ValueMap` повторюється |
| `err.ECR-INT-0409.registryAlreadyBound` | 409 | `PUT /sources/{id}/registry`: довідник уже прив'язаний до іншої сутності збору (активної чи вимкненої) цього з'єднання (AN-34 L4-01, `UQ_SourceEntity_Registry`) |
| `err.ECR-INT-0409.rowWindowConcurrency` | 409 | прив'язку вікна рядка змінено іншим після читання (`rowVersion`) |
| `err.ECR-INT-0409.rowWindowMapHasValues` | 409 | видалення прив'язки вікна рядка, за якою вже накопичено значення (вихід — пауза) |
| `err.ECR-INT-0409.rowWindowTargetTaken` | 409 | колонка-ціль уже має прив'язку вікна рядка |
| `err.ECR-INT-0422.eventLinkTransitionInvalid` | 422 | недопустимий перехід стану зв'язку «подія ↔ рядок» |
| `err.ECR-INT-0422.eventMapColumnNotInTable` | 422 | колонка мапінгу подій не належить таблиці |
| `err.ECR-INT-0422.eventMapFilterIncomplete` | 422 | фільтр звуження мапінгу подій заповнено не повністю |
| `err.ECR-INT-0422.eventMapReservedAttributeInvalid` | 422 | службовий атрибут мапінгу (`$start`/`$end` тощо) вказано неправильно |
| `err.ECR-INT-0422.eventMapStartEndNotDate` | 422 | `$start`/`$end` прив'язані до колонок не типу Date |
| `err.ECR-INT-0422.eventMapStartEndRequired` | 422 | мапінг подій без `$start` і `$end` |
| `err.ECR-INT-0422.eventMapTableNotInDocument` | 422 | таблиця мапінгу подій не входить до документа |
| `err.ECR-INT-0422.eventMapTargetNotDynamic` | 422 | ціль мапінгу подій — не динамічна таблиця |
| `err.ECR-INT-0422.eventMapValueKindMismatch` | 422 | тип значення атрибута не відповідає типу колонки |
| `err.ECR-INT-0422.eventMapValueMapNotAllowed` | 422 | `ValueMap` недопустимий для цього типу колонки |
| `err.ECR-INT-0422.eventRemovalConfirmInvalid` | 422 | ✎ аудит 31.10 (G3): підтвердження видалення без мапінгу чи з кількістю ≤ 0, або понад `{max}` мапінгів |
| `err.ECR-INT-0422.eventSyncNoMap` | 422 | «Отримати з PI зараз» без активного мапінгу подій |
| `err.ECR-INT-0422.rowWindowTargetNotInTable` | 422 | колонка-ціль вікна рядка не належить таблиці |
| `err.ECR-REQ-0422.probeEventsInvalid` | 422 | параметри проби подій (`probe-events`) поза межами |
| `err.ECR-REQ-0422.rowWindowSourceInvalid` | 422 | джерело прив'язки вікна рядка задано невалідно |
| `err.ECR-REQ-0422.rowWindowSummaryUnknown` | 422 | невідомий режим підсумовування прив'язки вікна рядка |
| `err.ECR-REG-0422.impactDocumentNotAffected` | 422 | документ не входить до впливу правки довідника (також документ закритого періоду) |
| `err.ECR-REG-0422.impactNothingToRecalculate` | 422 | перерахунок за впливом довідника: нічого перераховувати |
| `err.ECR-REQ-0422.impactReasonRequired` | 422 | перерахунок за впливом довідника без причини |
| `err.ECR-REQ-0422.impactReasonTooLong` | 422 | причина перерахунку довша за 400 символів |
| `err.ECR-REG-0422.unitCodeUnknown` | 422 | CSV-імпорт записів довідника: невідомий код одиниці |
| `err.ECR-REQ-0422.batchItemNewOnly` | 422 | елемент пакета `POST …/entries/batch` дозволяє лише створення |
| `err.ECR-REQ-0422.registryExportFormatUnknown` | 422 | формат експорту довідника не `csv`/`xlsx` |
| `err.ECR-REQ-0422.registryExportTooLarge` | 422 | експорт довідника більший за `Registries:ExportMaxRows` |
| `err.ECR-REQ-0422.registryRowsIdsTooMany` | 422 | у запиті рядків довідника забагато ідентифікаторів |
| `err.ECR-REQ-0422.effectiveAccessResource` | 422 | розріз ефективного доступу: невідомий тип ресурсу чи ідентифікатор без типу |
| `err.ECR-REQ-0422.effectiveAccessProject` | 422 | розріз для аркуша, таблиці чи колонки без `projectId` |
| `err.ECR-TMPL-0404.effectiveAccessResource` | 404 | розріз: аркуша, таблиці чи колонки немає |
| `err.ECR-TMPL-0404.effectiveAccessNotInProject` | 404 | розріз: ресурс не з версії шаблону проєкту |
| `err.ECR-REQ-0422.reportPublishReason` | 422 | публікація версії звіту без причини |
| `err.ECR-REQ-0422.validationScope` | 422 | область виконання перевірок (validation) задано невалідно |
| `err.ECR-REG-4094.naeCodeTaken` | 409 | типи вузлів НАЕ (людина 03.11, Q3): номер НАЕ вузла SRC уже має інший живий вузол у тій самій області — предок REGION + предок AREA, або лише REGION, де регіон не ділиться на On/Offshore; деталі `naeCode`, `regionCode`, `areaCode` (`-` без району), `entryId`, `entryCode` тримача |
| `err.ECR-REG-0422.naeNameEnRequired` | 422 | вузол дерева НАЕ без англійської назви (Q1: en обов'язкова, ru/kz — ні); деталь `levelCode` |
| `err.ECR-REG-0422.naeMoveChangesScope` | 422 | перенос вузла дерева НАЕ (`POST …/entries/{id}/move` або upsert з іншим батьком) змінив би регіон/район джерела НАЕ в його піддереві; деталі `entryCode`, `sourceCode` |
| `err.ECR-REG-0422.naeAreaNotInList` | 422 | Район вузла дерева НАЕ (діалог «Додати регіон», `AreaCode` вузла AREA) вибирається зі списку «Air permit areas» (`AIR_AREA`): значення — не активний запис цього довідника (людина 04.11); деталі `areaCode`, `registryCode` |
| `err.ECR-REG-0422.fieldLevelMismatch` | 422 | непорожнє значення поля, прив'язаного до іншого рівня, ніж рівень запису (`RegistryFieldDef.LevelId`); деталі `registryCode`, `fields` |
| `err.ECR-REG-0409.levelHasFields` | 409 | збереження рівнів прибирає рівень, до якого прив'язані поля опису; деталі `levelCode`, `fields` |
| `err.ECR-REG-0422.naeSourceLevelChange` | 422 | вузол SRC дерева НАЕ змінює тип на інший (move `levelCode` або upsert): джерело, на яке дивляться дозволи, не стає групою — його закривають і заводять групу; деталі `entryCode`, `levelCode`. Зміна типу В SRC: збережений номер обов'язковий (`requiredFieldsMissing`) і вільний (`ECR-REG-4094`), регіон/район — похідні |
| `err.ECR-REG-4222.entryNameRequired` | 422 | D14: у назві запису довідника немає жодної непорожньої мови (створення або правка, що стирає всі мови); деталі `registryCode`, `code` |
| `err.ECR-TMPL-0409.presentationRevisionConflict` | 409 | `PATCH …/presentation?expectedPresentationRevision=N`: ревізія вигляду версії вже не `N` (правка з іншої вкладки, `PUT …/header-groups`); нічого не змінено; деталі `expectedRevision` (від клієнта), `actualRevision` (поточна). Той самий ключ дає й `TemplateVersion.ApplyPresentationRevision` |
| `err.ECR-TMPL-0409.showTotalWithdrawn` | 409 | `PATCH …/presentation` with `ColumnDef.ShowTotal` on a withdrawn version; nothing is changed; detail `version` |
| `err.ECR-DOC-4092.documentExistsForTemplate` | 409 | B151/B165: документ шаблону «один документ на проєкт» у проєкті вже є; нового не створено; деталі `projectId`, `templateId` і `existingDocumentId` — лише коли наявний документ видно викликачу. До B165 відмова їхала з кодом `ECR-DOC-0409` (той самий суфікс; старий ключ прибрано з сіду) |
| `err.ECR-DOC-4092.documentLimitReached` | 409 | P-1129-ACCESS (AC-7): ліміт документів шаблону на проєкт (> 1) вичерпано; деталі `limit`, `count`, `existingDocumentIds` — лише видимі викликачу |
| `err.ECR-TMPL-0409.documentLimitBelowExisting` | 409 | P-1129-ACCESS (AC-7): `PUT /templates/{id}/document-policy` з лімітом, меншим за наявну кількість документів у якомусь проєкті; деталі `limit`, `count`, `documentIds` (видимі) |
| `err.ECR-TMPL-0422.documentLimitInvalid` | 422 | P-1129-ACCESS (AC-7): ліміт поза 1..10000 |
| `err.ECR-PRJ-4091.accessModeBusy` | 409 | див. `ECR-PRJ-4091` |
| `err.ECR-REQ-0422.discussionSheetRequired` | 422 | P-1129-ACCESS (AC-2): чат таблиці, чий код є в кількох аркушах, без `sheetCode` |
| `err.ECR-CALC-4091.sourceProjectMissing` | 409 | див. `ECR-CALC-4091`: на рік періоду запису проєкту-джерела немає; деталі `code`, `periodKey`, `year` |
| `err.ECR-CALC-4091.sourceProjectArchived` | 409 | див. `ECR-CALC-4091`: проєкт-джерело року в архіві; деталі `code`, `periodKey`, `year`, `projectCode` |
| `err.ECR-CALC-0422.calcSubjectSourceYearInvalid` | 422 | project-window (екран «рік → проєкт-джерело»): рік запису поза 1900…9999; деталі `field` = `year`, `min`, `max` |
| `err.ECR-CALC-0422.calcSubjectSourceYearProjectUnknown` | 422 | проєкту-джерела немає, його не передано або викликач його не бачить (відповідь та сама — існування не розкривається); `field` = `projectId` |
| `err.ECR-CALC-0422.calcSubjectSourceYearMismatch` | 422 | проєкт не відповідає рокові запису (рік не в датах проєкту й не дорівнює `doc.Project.[Year]`); деталі `projectCode`, `year`, `from`, `to` |
| `err.ECR-CALC-0409.calcSubjectSourceYearProjectArchived` | 409 | проєкт в архіві або архівується — джерелом не стає; деталі `projectCode` |
| `err.ECR-CALC-0409.calcSubjectSourceYearApproved` | 409 | рік має погоджені місяці розрахунку: запис не видаляється, проєкт не заміняється; деталі `code`, `year`, `count`, `periods` |
| `err.ECR-CALC-0409.calcSubjectSourceYearConcurrent` | 409 | запис на цей рік щойно створив інший запит (програш гонки двох перших `PUT` на первинному ключі); повтор уже бачить запис; деталі `year` |
| `err.ECR-CALC-0409.calcSubjectRunWindowClosed` | 409 | project-window (рішення власника 14.12): проєкт-власник місяця під суворими правилами потоків (`StreamEnforcement = 1`) поза вікном — розрахунок за місяць не запускається (`POST …/periods/{periodKey}/run` і сам прогін); прогону не створено; деталі `code`, `periodKey`, `projectCode`. Після продовження вікна проєкту — дозволено |
| `err.ECR-CALC-0409.calcSubjectRunProjectArchived` | 409 | project-window (рішення власника 14.12): те саме блокування, що `calcSubjectRunWindowClosed`, коли проєкт-власник закритого місяця в архіві (`Status = Archived` чи `IsArchiving`) — продовження вікна не допоможе, тож текст без обіцянки його продовжити; ті самі деталі `code`, `periodKey`, `projectCode` |
| `err.ECR-CALC-0409.calcSubjectSourceYearWindowClosed` | 409 | project-window (рішення власника 14.12): у році запису хоч один місяць має проєкта-власника під суворими правилами поза вікном — запис «рік → проєкт-джерело» не додається, не заміняється й не видаляється; деталі `code`, `year`, `projectCode` (коди через кому), `count`, `periods` (закриті місяці). Після продовження вікна проєкту — дозволено |
| `err.ECR-CALC-0409.calcSubjectSourceYearOwnerArchived` | 409 | project-window (рішення власника 14.12): те саме блокування, що `calcSubjectSourceYearWindowClosed`, коли всі проєкти-власники закритих місяців року в архіві; без обіцянки продовжити вікно; ті самі деталі `code`, `year`, `projectCode`, `count`, `periods`. Не плутати з `calcSubjectSourceYearProjectArchived` (обраний проєкт-джерело в архіві) |
| `err.ECR-REQ-0422.calcSubjectSourceYearReasonRequired` | 422 | причина зміни запису року порожня або довша за 400 символів (`PUT` і `DELETE …/source-projects/{year}`); деталі `field` = `reason`, `max` |
| `err.ECR-DOC-4091.publicationBusy` | 409 | publish-both-at-once: публікація версії шаблону чи методології 15 с чекала на іншу публікацію, що саме зберігається; нічого не збережено, дію можна повторити |

---

<a id="api-conventions"></a>
## 8. Конвенції API

**База:** `/api/v1`. Версія в шляху; ламкі зміни — нова версія, стара живе до
міграції клієнтів.

**Формати:** `application/json`, UTF-8, camelCase. Дати — ISO 8601 в UTC
(`2026-09-03T10:15:33Z`). `decimal` — рядком, щоб не втратити точність у JS.

**Пагінація** — курсорна для великих наборів, offset для довідкових:

```jsonc
// GET /api/v1/documents?limit=50&cursor=eyJpZCI6MTIzfQ
{
  "items": [ /* ... */ ],
  "nextCursor": "eyJpZCI6MTczfQ",   // null, якщо більше немає
  "totalCount": null                 // null, якщо підрахунок дорогий
}
```

* `limit` — за замовчуванням 50, максимум 500. Поза `1…500` — `422 ECR-REQ-0422`
  (`messageKey` `err.ECR-REQ-0422.pageSizeOutOfRange`, подробиця `max`), а не `400`: межа сторінки —
  правило запиту, як у решті курсорних переліків (`ConsistencyIssuesControllerTests`,
  `RegistryRowsHttpTests`). ✎ 2026-09-29: тут доти стояло «`400`» — код так не поводився ніколи.
* Ендпоінтів, що повертають «усе», не існує — перевіряється архітектурним тестом.

**Фільтрація:** плоскі параметри — `?projectId=5&status=Draft&sheetCode=Water_07`.
Складні фільтри — `POST /search` із тілом.

**Сортування:** `?sort=code,-createdAt` (мінус = спадання). Дозволені поля
перелічені для кожного ендпоінта; інше — `400`.

* `GET /api/v1/documents` (колонка «Version» переліку документів): `sort=templateVersion` (зростання) або
  `sort=-templateVersion` (спадання) і фільтр `templateVersions=2.9.0,2.10.0` (точний збіг, до 20 версій через кому).
  Версія — за `periodKey` (версія періоду або типова версія проєкту, як у `templateVersion` /
  `templateVersionByPeriod` рядка); без періоду — типова. Версії порівнюються «по-людськи» (2.10 після 2.9), документи
  без версії — в кінці в обох напрямках, другий ключ — завжди `id` (сторінкування детерміноване); `nextCursor`
  непрозорий і діє лише з тим самим `sort`. Діють ЗАПИТОМ, поруч з межею видимості (чужих документів не додають).
  Недопустиме значення `sort`, понад 20 версій чи версія довша за 20 символів — `422 ECR-REQ-0422`
  (`messageKey` `err.ECR-REQ-0422.malformedRequest`; нових кодів немає). Невідома версія просто нічого не знаходить.
* ✎ 2026-11-14 (B109) `GET /api/v1/documents?templateCode=HSE400` (необов'язковий): лише документи, чия версія шаблону,
  ЧИННА в періоді, належить шаблону з цим кодом (`cfg.Template.Code`, точний збіг за колацією бази). Період версії —
  `periodKey`; без нього — кінець року `year` (остання версія шкали з `fromPeriodKey` ≤ кінця року, `D-511`); без обох —
  поточна версія. Шкала — шаблону ДОКУМЕНТА (`fn_TemplateVersionOf`), документ без шаблону — основного шаблону проєкту
  (`fn_VersionOf`, `D-502`), тож у спільному проєкті документи різних шаблонів розрізняються. Діє ЗАПИТОМ до сторінки,
  ПІСЛЯ межі видимості (документів невидимих / заборонених проєктів не додає) і без додаткових звернень до бази.
  Порожнє значення — без фільтра; невідомий код — порожній перелік, не помилка; нових кодів помилок немає.
  Клієнт «Відкрити HSE400» (`findHse400Document`) знаходить документ року одним запитом
  `?year=&templateCode=HSE400&limit=500` (наступні сторінки — лише якщо їх більше; правило вибору — `D-511`).
* `GET /api/v1/documents/template-versions?projectId=&periodKey=` (варіанти фільтра «Version»): ВСІ версії шаблону серед
  документів, які читач бачить (та сама межа видимості, що й перелік; версія лише в невидимих документах не називається).
  Відповідь `{ items: [{ version, count }], withoutVersionCount }`: версії в природному порядку (2.9 перед 2.10), `count` —
  видимі документи цієї версії, `withoutVersionCount` — видимі документи без версії; не більше 200 версій. Версія — за
  `periodKey` (без нього — чинна версія проєкту), як у колонці й у фільтрі `templateVersions` переліку.

**Ідемпотентність:** мутації, які можна повторити (імпорт, запуск задачі),
приймають заголовок `Idempotency-Key`.

**Конкурентність:** `If-Match` з `ETag` для структурних змін; `baseVersion`
на рядку для комірок (B04 §2.2).

**Довгі операції:** повертають `202 Accepted` з тілом
`{ "jobId": "...", "statusUrl": "/api/v1/jobs/{jobId}" }`.

**Вихід після бездіяльності (`D-471`):** cookie несе момент останньої дії людини (`ecr:act`). Дія — лише запит,
що змінює стан (`POST`/`PUT`/`PATCH`/`DELETE`) без заголовка `X-Ecr-Background`, або явний
`POST /api/v1/session/activity` (`204`); `GET`/`HEAD` (усі опитування) сеанс не продовжують ніколи. Межа —
`GET`/`PUT /api/v1/security/session-settings` (`{ idleTimeoutMinutes }`, 5–480, за замовчуванням 30; поза межами —
`422 ECR-REQ-0422`, `messageKey` `err.ECR-REQ-0422.idleTimeoutOutOfRange`; право `Security.ManageUsers`; подія
журналу `SessionSettingsUpdated`), діє для чинних сеансів без перезапуску (кеш вузла 30 с). `GET /api/v1/me` віддає
`idleTimeoutMinutes`. Після межі будь-який захищений запит дає `401 ECR-AUTH-0401` з `messageKey`
`err.ECR-AUTH-0401.idleTimeout` і `idleMinutes`; cookie стирається. `POST /api/v1/logout/idle` (`204`) — вихід
таймером вкладки, БЕЗ ротації штампа (інші пристрої не зачіпає). Кожен вихід пише подію `SignedOut`
(`reason`: `user` | `idle`, для `idle` — `by`: `client` | `server` і `idleTimeoutMinutes`), одну на сеанс.
Порти: `IIdleTimeoutPolicy` (чинна межа з кешем вузла, мінімум) і `ISessionSettingsStore` (`sys_ecr.SystemSetting`).

Журнал входів (PSS-24): порт `ILoginAuditJournal` пише в `aud.SecurityEvent` події `LoginSucceeded`, `LoginFailed` (подробиці:
`userName`, `provider`, `outcome`, `reason`, `ip`, `socketIp` (лише коли відрізняється від `ip`), `suppressed`) і `AccountLocked`;
також службові `LoginFailedSuppressed` (підсумок пропущених флудом) і `LoginAuditOverflow`. Автор `LoginSucceeded` — користувач;
автор відмови й блокування — `-1` («Вхід не виконано»), користувач — у `TargetUserId`. Для імені БЕЗ облікового запису
(`reason` `UnknownUser`) `userName` НЕ пишеться: `userNamePrefix` (2 символи), `userNameLength`, `userNameHash` (HMAC-SHA256, ключ
під Data Protection) — сире ім'я лишається лише в `sec.LoginAttempt`. Причини: `BadPassword`, `UnknownUser`, `NotLocal`,
`Disabled`, `ServiceAccount`, `LockedOut`, `LockedOutCorrectPassword`, `SidMismatch`. Запис ніколи не змінює відповідь входу. Строк зберігання оперативної `sec.LoginAttempt` — налаштування
`Retention.TechnicalLogDays` у `sys_ecr.SystemSetting` (400 днів за замовчуванням, межі 30–36500); змінюється
тим самим `PUT /api/v1/security/session-settings` (`technicalLogRetentionDays`, необов'язкове; поза межами — `422 ECR-REQ-0422`,
`messageKey` `err.ECR-REQ-0422.technicalLogRetentionOutOfRange`; право `Security.ManageUsers`; подія `SessionSettingsUpdated` несе
`technicalLogRetentionDays` і `previousTechnicalLogRetentionDays`), `GET` віддає `technicalLogRetentionDays` і межі.
Ключ `Retention.TechnicalLogDays` (30–36500, 400) і `Retention.AuditMonths` (`auditRetentionMonths`, 120–1200, 120; поза межами —
`422`, `messageKey` `err.ECR-REQ-0422.auditRetentionOutOfRange`) — ті самі, що в `RetentionSettings` (лан L6): один рядок
налаштувань, два читачі. Нечисло або нижче мінімуму — типове значення (400 / 120) з попередженням у логу, вище максимуму —
максимум; `GET` показує те значення, що фактично діє.

---

<a id="api-endpoints"></a>
## 9. Ендпоінти

| Метод | Шлях | Право | Етап |
|---|---|---|---|
| `POST` | `/api/v1/login/windows` | — | 1 |
| `POST` | `/api/v1/login/local` | — | 3 |
| `POST` | `/api/v1/logout` | — | 1 |
| `POST` | `/api/v1/logout/idle` | — | 7 |
| `POST` | `/api/v1/session/activity` | — | 7 |
| `GET` | `/api/v1/security/session-settings` | `Security.ManageUsers` | 7 |
| `PUT` | `/api/v1/security/session-settings` | `Security.ManageUsers` | 7 |
| `GET` | `/api/v1/settings/project-window` | глобальне `Project.Manage` (рішення 13.12; ✎ project-window: системне типове зміщення вікна проєктів і перемикач автоповернення) | 8 |
| `POST` | `/api/v1/settings/project-window/preview` | глобальне `Project.Manage` (нічого не змінює) | 8 |
| `PUT` | `/api/v1/settings/project-window` | глобальне `Project.Manage` (причина обов'язкова; шаблон, ширший за нове вікно свого проєкту, — 409) | 8 |
| `GET` | `/api/v1/settings/project-rollover` | глобальне `Project.Manage` (✎ project-window, етап 5b: системні типові переходу року) | 8 |
| `PUT` | `/api/v1/settings/project-rollover` | глобальне `Project.Manage` (перемикач завдання, N і K — від 1 до 366, інакше 422) | 8 |
| `GET` | `/api/v1/settings/project-rollover/recipients` | глобальне `Project.Manage` (✎ project-window, етап 6: системні типові отримувачі сповіщень переходу року) | 8 |
| `PUT` | `/api/v1/settings/project-rollover/recipients` | глобальне `Project.Manage` (перелік замінюється цілком; 422 — рядок не «рівно користувач або роль», без каналу, невідомий, >100) | 8 |
| `GET` | `/api/v1/settings/project-archive` | глобальне `Project.Manage` (✎ project-window, етап 7, порція 2: перемикачі автопозначки й нічного перенесення) | 8 |
| `PUT` | `/api/v1/settings/project-archive` | глобальне `Project.Manage` (`null` — не змінювати; пишеться лише змінений ключ) | 8 |
| `GET` | `/api/v1/settings/project-archive/transfer-preview` | глобальне `Project.Manage` (✎ archive-tails: які роки й проєкти нічне перенесення забрало б найближчої ночі; лише читання) | 8 |
| `GET` | `/api/v1/settings/job-windows` | `System.ViewHealth` (✎ integ-job-windows-screen, 17.12: час нічних фонових задач — перелік від сервера, чинне значення, джерело System/Configuration/Default, наступний запуск, останній прогін, перетин із вікнами викладки) | 8 |
| `POST` | `/api/v1/settings/job-windows/{code}/preview` | `System.ViewHealth` (нічого не змінює; недійсне значення — `valid: false`, не 422) | 8 |
| `PUT` | `/api/v1/settings/job-windows/deployment-windows` | `System.ManageJobSchedules` (✎ огляд #1307: вікна викладки майданчика — дані, не код; тіло `{ value, reason }`, `value` — `HH:mm-HH:mm` через кому, порожньо — вікон немає, ≤ 10; інакше `422 ECR-REQ-0422` `deploymentWindowsInvalid`; причина обов'язкова; рядок `sys_ecr.SystemSetting` `Jobs.DeploymentWindows`, початкове — конфігурація `Jobs:DeploymentWindows`; подія безпеки `JobDeploymentWindowsUpdated`; відповідь — `DeploymentWindowsView`) | 8 |
| `PUT` | `/api/v1/settings/job-windows/{code}` | `System.ManageJobSchedules` (✎ огляд #1307: було `System.RunJob`; причина обов'язкова, ≤ 300; `HH:mm-HH:mm` для вікна (через північ — можна), `HH:mm` для щоденного запуску, інакше `422 ECR-REQ-0422`; невідомий код — `404 ECR-JOB-0404`; перетин із вікнами викладки — попередження у відповіді; подія безпеки `JobWindowUpdated`; діє без перезапуску) | 8 |
| `GET` | `/api/v1/maintenance/window` | — (будь-хто, хто увійшов; ✎ project-window, етап 7, порція 2, P7b: стан вікна обслуговування нічного перенесення для банера) | 8 |
| `POST` | `/api/v1/maintenance/archive-transfer/run-now` | `System.RunJob` (✎ integ-archive-test-trigger, 16.12: ЛИШЕ ТЕСТОВІ СТЕНДИ — ручний запуск нічного диригента перенесення зі стиснутим розкладом; вимкнено типово — `404` без тіла, вмикає лише ключ `Testing:ArchiveTransferManualRun = true`; `202` `{ jobId }`, `409 ECR-JOB-0409` (`archiveTransferRunning`) — вікно обслуговування оголошено/пауза чи диригент у черзі; подія `ArchiveTransferManualRunRequested`) | 8 |
| `GET` | `/api/v1/me` | — | 1 |
| `GET` | `/api/v1/me/preferences` | — | 4 |
| `PUT` | `/api/v1/me/preferences/{key}` | — | 4 |
| `DELETE` | `/api/v1/me/preferences/{key}` | — | 4 |
| `GET` | `/api/v1/templates` | `Template.View` | 1 |
| `POST` | `/api/v1/templates` | `Template.Edit` | 1 |
| `GET` | `/api/v1/templates/{id}` | `Template.View` | 1 |
| `PUT` | `/api/v1/templates/{id}` | `Template.Edit` | 1 |
| `POST` | `/api/v1/templates/{id}/archive` | `Template.Edit` | 1 |
| `POST` | `/api/v1/templates/{id}/restore` | `Template.Edit` | 1 |
| `PUT` | `/api/v1/templates/{id}/document-policy` | `Template.Edit` | 1 |
| `GET` | `/api/v1/templates/{id}/versions` | `Template.View` | 1 |
| `POST` | `/api/v1/templates/{id}/versions` | `Template.Edit` | 1 |
| `GET` | `/api/v1/templates/versions` | `Template.View` | 1 |
| `POST` | `/api/v1/template-versions/{id}/clone` | `Template.Edit` | 1 |
| `POST` | `/api/v1/template-versions/{id}/publish` | `Template.Publish` | 1 |
| `GET` | `/api/v1/template-versions/{id}/publish-connections` | `Template.Publish` | 7 |
| `GET` | `/api/v1/template-versions/{id}/tables/{tableId}/results` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableId}/columns/{code}/result` | `Template.Edit` (a draft; a whole-table binding of the column to another result is removed with the choice, a binding with a row condition or a switched off one refuses it: `422 resultBoundByPerson`) | 7 |
| `POST` | `/api/v1/template-versions/{id}/deprecate` | `Template.Publish` | 1 |
| `DELETE` | `/api/v1/template-versions/{id}` | `Template.Publish` | 7 |
| `GET` | `/api/v1/template-versions/{id}/diff/{otherId}` | `Template.View` | 1 |
| `PATCH` | `/api/v1/template-versions/{id}/presentation` | `Template.Edit` | 1 |
| `PUT` | `/api/v1/template-versions/{id}/layout` | `Template.Edit` | 1 |
| `PUT` | `/api/v1/template-versions/{id}/workflow-mode` | `Template.Edit` | 1 |
| `GET` | `/api/v1/template-versions/{id}/month-input-aliases` | `Template.View` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/month-input-aliases` | `Template.Edit` | 7 |
| `GET` | `/api/v1/template-versions/{id}/structure` | `Template.View` | 1 |
| `GET` | `/api/v1/template-versions/{id}/export` | `Template.View` | 7 |
| `POST` | `/api/v1/templates/import` | `Template.Import` | 7 |
| `GET` | `/api/v1/report-datasets` | `ReportDataset.View` | 7 |
| `POST` | `/api/v1/report-datasets` | `ReportDataset.Edit` | 7 |
| `GET` | `/api/v1/report-datasets/{id}/draft` | `ReportDataset.View` | 7 |
| `PUT` | `/api/v1/report-datasets/{id}/draft` | `ReportDataset.Edit` | 7 |
| `POST` | `/api/v1/report-datasets/{id}/draft/validate` | `ReportDataset.View` | 7 |
| `POST` | `/api/v1/report-datasets/{id}/draft/publish` | `ReportDataset.Publish` | 7 |
| `POST` | `/api/v1/report-datasets/{id}/draft/preview` | `ReportDataset.PreviewData` | 7 |
| `GET` | `/api/v1/report-datasets/{id}/revisions` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/report-datasets/{id}/export` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/report-datasets/source-columns` | `ReportDataset.View` | 7 |
| `POST` | `/api/v1/report-datasets/source-columns/automap` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/report-datasets/coverage` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/report-datasets/{id}/out-of-range-rows` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/report-datasets/{id}/range-check` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/report-datasets/template-version-impact/{templateVersionId}` | `Template.Publish` | 7 |
| `GET` | `/api/v1/report-datasets/join-columns` | `ReportDataset.View` | 7 |
| `POST` | `/api/v1/report-datasets/{id}/draft/check-join` | `ReportDataset.Edit` | 7 |
| `DELETE` | `/api/v1/report-datasets/{id}` | `ReportDataset.Edit` | 7 |
| `POST` | `/api/v1/report-datasets/{id}/archive` | `ReportDataset.Edit` | 7 |
| `GET` | `/api/v1/report-datasets/{id}/column-chain` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/report-datasets/calc-subjects` | `ReportDataset.View` | 7 |
| `GET` | `/api/v1/column-defs/search` | `Template.View` | 7 |
| `GET` | `/api/v1/column-defs/{id}/usage` | `Template.View` | 7 |
| `GET` | `/api/v1/template-versions/{id}/access-matrix` | `Template.View` | 3 |
| `GET` | `/api/v1/template-versions/{id}/relations` | `Template.View` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/relations/{code}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/relations/{code}` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/sheets/{code}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/sheets/{code}` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/sheets/{sheetCode}/tables/{code}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/sheets/{sheetCode}/tables/{code}` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/sheets/{sheetCode}/tables/{code}/row-exclusion` | `Template.Edit` | 7 |
| `GET` | `/api/v1/template-versions/{id}/tables/{tableId}/columns/{code}` | `Template.View` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableId}/columns/{code}` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableId}/columns` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableId}/header-groups` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/tables/{tableId}/columns/{code}` | `Template.Edit` | 7 |
| `GET` | `/api/v1/template-versions/{id}/header-fields` | `Template.View` | 8 |
| `PUT` | `/api/v1/template-versions/{id}/header-fields/{code}` | `Template.Edit` | 8 |
| `GET` | `/api/v1/template-versions/{id}/styles` | `Template.View` | 8 |
| `PUT` | `/api/v1/template-versions/{id}/styles/{code}` | `Template.Edit` | 8 |
| `GET` | `/api/v1/template-versions/{id}/conditional-formats` | `Template.View` | 8 |
| `PUT` | `/api/v1/template-versions/{id}/conditional-formats` | `Template.Edit` | 8 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableId}/rows/{code}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/tables/{tableId}/rows/{code}` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableDefId}/formulas/{scope}/{target}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/tables/{tableDefId}/formulas/{scope}/{target}` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableDefId}/formulas/cell/{rowKey}/{columnDefId}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/tables/{tableDefId}/formulas/cell/{rowKey}/{columnDefId}` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/formulas/{formulaId}/manual-override` | `Template.Edit` | 7 |
| `GET` | `/api/v1/template-versions/{id}/tables/{tableId}/validation-rules` | `Template.View` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/tables/{tableId}/validation-rules/{code}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/tables/{tableId}/validation-rules/{code}` | `Template.Edit` | 7 |
| `POST` | `/api/v1/template-versions/{id}/period-access-rules` | `Template.Edit` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/period-access-rules/{ruleId}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/period-access-rules/{ruleId}` | `Template.Edit` | 7 |
| `GET` | `/api/v1/projects` | `Document.View` | 1 |
| `POST` | `/api/v1/projects` | `Project.Manage` | 1 |
| `GET` | `/api/v1/projects/period-policies` | `Project.Manage` | 1 |
| `POST` | `/api/v1/projects/period-policies` | `Project.Manage` | 8 |
| `PUT` | `/api/v1/projects/period-policies/{id}` | `Project.Manage` | 8 |
| `GET` | `/api/v1/projects/{id}/approval-route` | `Project.Manage` | 3 |
| `PUT` | `/api/v1/projects/{id}/approval-route` | `Project.Manage` | 3 |
| `GET` | `/api/v1/projects/{id}/templates/{templateId}/approval-route` | `Project.Manage` | 3 |
| `PUT` | `/api/v1/projects/{id}/templates/{templateId}/approval-route` | `Project.Manage` | 3 |
| `POST` | `/api/v1/projects/{id}/templates/{templateId}/approval-route/preview` | `Project.Manage` | 3 |
| `GET` | `/api/v1/projects/{id}/template-routes` | `Project.Manage` | 3 |
| `GET` | `/api/v1/templates/{id}/approval-route` | `Template.Edit` або `Template.View` | 3 |
| `PUT` | `/api/v1/templates/{id}/approval-route` | `Template.Edit` | 3 |
| `POST` | `/api/v1/templates/{id}/approval-route/preview` | `Template.Edit` | 3 |
| `GET` | `/api/v1/approval-route/default` | `Security.ManageRoles` | 3 |
| `PUT` | `/api/v1/approval-route/default` | `Security.ManageRoles` | 3 |
| `POST` | `/api/v1/approval-route/default/preview` | `Security.ManageRoles` | 3 |
| `GET` | `/api/v1/projects/{id}/document-template` | `Document.Create` | 4 |
| `POST` | `/api/v1/projects/{id}/activate` | `Project.Manage` | 1 |
| `POST` | `/api/v1/projects/{id}/archive` | `Project.Manage` | 1 |
| `DELETE` | `/api/v1/projects/{id}` | `Project.Manage` | 3 |
| `POST` | `/api/v1/projects/{id}/clone` | `Project.Manage` | 3 |
| `GET` | `/api/v1/projects/{id}/deletion-preview` | `Project.DeleteWithData` (✎ 25.11) | 8 |
| `POST` | `/api/v1/projects/{id}/purge` | `Project.DeleteWithData` (✎ 25.11) | 8 |
| `GET` | `/api/v1/documents/{id}/deletion-preview` | `Project.DeleteWithData` (✎ 29.11) | 8 |
| `POST` | `/api/v1/documents/{id}/purge` | `Project.DeleteWithData` (✎ 29.11) | 8 |
| `PUT` | `/api/v1/projects/{id}/current-period` | `Period.Configure` (✎ 2026-11-07: **застаріло** — `…/settings/current-period`) | 3 |
| `GET` | `/api/v1/projects/{id}/settings/current-period` | `Document.View` | 3 |
| `PUT` | `/api/v1/projects/{id}/settings/current-period` | `Period.Configure` | 3 |
| `DELETE` | `/api/v1/projects/{id}/settings/current-period/pin` | `Period.Configure` | 3 |
| `PUT` | `/api/v1/projects/{id}/timezone` | `Project.Manage` | 8 |
| `PUT` | `/api/v1/projects/{id}/document-access-mode` | `Project.Manage` ∧ `Security.ManageRoles` (грант Manage; обробник) | 8 |
| `POST` | `/api/v1/projects/{id}/window/preview` | `Project.Manage` + грант Manage (✎ project-window: нічого не змінює) | 8 |
| `PUT` | `/api/v1/projects/{id}/window` | `Project.Manage` + грант Manage | 8 |
| `POST` | `/api/v1/projects/{id}/stream-enforcement/preview` | `Project.Manage` + грант Manage (✎ project-window, етап 4: порушення «один потік — один об'єкт»; нічого не змінює) | 8 |
| `PUT` | `/api/v1/projects/{id}/stream-enforcement` | `Project.Manage` + грант Manage (причина обов'язкова; увімкнення з порушеннями — 409) | 8 |
| `PUT` | `/api/v1/projects/{id}/templates/{projectTemplateId}/rule` | `Project.Manage` + грант Manage | 8 |
| `PUT` | `/api/v1/projects/{id}/owner` | `Project.Manage` + грант Manage | 8 |
| `GET` | `/api/v1/projects/{id}/rollover` | `Project.Manage` + грант Manage (✎ project-window, етап 5: стан переходу року) | 8 |
| `POST` | `/api/v1/projects/{id}/rollover` | глобальне `Project.Manage` + грант Manage на попередника (чернетка наступного року) | 8 |
| `PUT` | `/api/v1/projects/{id}/rollover/settings` | `Project.Manage` + грант Manage (✎ етап 5b: перехід року на проєкті; `null` — як у системі) | 8 |
| `GET` | `/api/v1/projects/{id}/rollover/recipients` | `Project.Manage` + грант Manage (✎ етап 6: перелік отримувачів проєкту і хто отримає сповіщення зараз) | 8 |
| `PUT` | `/api/v1/projects/{id}/rollover/recipients` | `Project.Manage` + грант Manage (порожній перелік — «як у системі») | 8 |
| `GET` | `/api/v1/projects/{id}/archive-readiness` | `Project.Manage` + грант Manage (✎ project-window, етап 7: готовність року до архіву; нічого не змінює) | 8 |
| `GET` | `/api/v1/projects/{id}/archive-readiness/returned/{documentId}` | `Project.Manage` + грант Manage (✎ fx-lifecycle-not-submitted-grouped, огляд #1257: аркуші одного документа з місяцями, повернутими на доопрацювання (і відхиленими з них), для відкритої групи панелі готовності; нічого не змінює; ✎ 16.12 — колишній `…/not-submitted/{documentId}`) | 8 |
| `POST` | `/api/v1/projects/{id}/sheet-waivers` | `Project.Manage` + грант Manage (✎ етап 7: «не подається»; 201; поданий/погоджений — 409) | 8 |
| `DELETE` | `/api/v1/projects/{id}/sheet-waivers/{waiverId}` | `Project.Manage` + грант Manage (✎ етап 7: повернути в очікування; 204) | 8 |
| `GET` | `/api/v1/projects/{id}/unarchive` | `Project.Manage` + грант Manage (✎ етап 7, порція 2, P8b: поставлене нічне повернення з архіву; нічого не змінює) | 8 |
| `POST` | `/api/v1/projects/{id}/unarchive` | `Project.Unarchive` (глобальне, нікому автоматично) + `Project.Manage` з грантом Manage і видимістю всіх документів (✎ P8b: повернення з архіву; 200 `Active` або `PendingRestore`; H14: 202 `Returning` з `jobId`, повтор — та сама задача; решта повторів — 409) | 8 |
| `DELETE` | `/api/v1/projects/{id}/unarchive` | `Project.Unarchive` (глобальне) + `Project.Manage` з грантом Manage і видимістю всіх документів (✎ archive-tails: скасувати поставлене нічне повернення; 204; нічого не поставлено чи ніч уже почалась — 409) | 8 |
| `GET` | `/api/v1/projects/{id}/periods` | `Document.View` (✎ policy-calendar 12.12: адитивне `projectYearGraceOffsetDays` — річне зміщення, яке сервер застосовує до проєкту, знімок на мить створення; `policy.yearGraceOffsetDays` — поточне значення політики, може відрізнятися; ✎ F-2, рішення власника 17.12: `endsAt`/`graceEndsAt` місяця = `min(політика, кінець вікна проєкту)`, так само стан, строк подання і блокер архівації `OpenPeriods`) | 3 |
| `GET` | `/api/v1/projects/{id}/template-versions` | `Document.View` | 3 |
| `GET` | `/api/v1/projects/{id}/templates` | `Document.View` (✎ B74 P3, D-576: шаблони проєкту — основний і приєднані, чинна версія, кількість документів; невидимий проєкт — 404; ✎ policy-calendar 12.12: адитивне `yearEditWindow` — прапорець шаблону D-579) | 8 |
| `POST` | `/api/v1/projects/{id}/templates` | `Project.Manage` + грант Manage (✎ D-576: `{templateVersionId}` → 201; 409 `ECR-PRD-0409` templateAlreadyAttached / projectArchivedTemplates; 422 yearlyProjectNeedsYearLayout) | 8 |
| `DELETE` | `/api/v1/projects/{id}/templates/{templateId}` | `Project.Manage` + грант Manage (✎ D-576: 204; 409 `ECR-PRD-0409` templateHasDocuments / primaryTemplate / templateHasRoute; 404 `ECR-TMPL-0404` templateNotInProject) | 8 |
| `POST` | `/api/v1/projects/{id}/recalculate` | `Calculation.Recalculate` | 3 |
| `POST` | `/api/v1/periods/{id}/reopen` | `Period.Reopen` | 3 |
| `GET` | `/api/v1/documents` | `Document.View` | 1 |
| `GET` | `/api/v1/documents/summary` | `Document.View` | 6 |
| `GET` | `/api/v1/documents/owners` | `Document.View` (✎ D-450: власники лише серед видимих викликачу документів; без імені — поза переліком) | 6 |
| `GET` | `/api/v1/documents/template-versions` | `Document.View` (усі версії шаблону лише серед видимих викликачу документів; `projectId`, `periodKey` → `{ items: [{ version, count }], withoutVersionCount }`, природний порядок, ≤ 200) | 6 |
| `GET` | `/api/v1/documents/years` | `Document.View` (✎ b27: роки періодів проєктів, які викликач бачить — межа `ReadableProjects` переліку; → `{ years: [int] }`, від новішого; варіанти фільтра «Year») | 6 |
| `POST` | `/api/v1/documents` | `Document.Create` | 1 |
| `GET` | `/api/v1/documents/{id}` | `Document.View` | 1 |
| `GET` | `/api/v1/documents/{id}/opening` | `Document.View` (C06: what a link without a month opens on; → `DocumentOpeningDto { periodKey, calendar, document, tables }`: the current month of the project, for a year document the first month of that year, and for it the same answers as `GET /projects/{id}/periods`, `GET /documents/{id}?periodKey=` and `GET /documents/{id}/tables?periodKey=`; no current month - `periodKey` and `document` are `null`) | 1 |
| `DELETE` | `/api/v1/documents/{id}` | `Document.Delete` | 6 |
| `POST` | `/api/v1/documents/{id}/business-key` | `Document.ChangeKey` | 6 |
| `GET` | `/api/v1/documents/{id}/migrate-version` | `Template.Edit` | 8 |
| `POST` | `/api/v1/documents/{id}/migrate-version` | `Template.Edit` | 8 |
| `GET` | `/api/v1/documents/{id}/header` | `Document.View` | 8 |
| `PATCH` | `/api/v1/documents/{id}/header` | — (через грант Write на проєкт) | 8 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}` | `Document.View` | 1 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/compact` | `Document.View` (perf-doc93: той самий зріз, ті самі права й відмови, компактною формою `CompactTableSliceDto`; ✎ `?rows=N` (0..2000; doc-server-paging: 0 = frame without rows, every `rows` answer adds `rowsetToken`, `hasRowLabels` (any live row of the table has a label) and `paging { cellBudget, minRows, maxRows, pageRows }`) — лише перші N рядків у порядку сітки й `totalRows` — скільки рядків у зрізі всього (перший екран великої таблиці) — коди колонок один раз, комірка — пара «індекс, значення», десяткові без хвостових нулів; читає сітка документа) | 1 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/rows` | `Document.View` (doc-server-paging PR 1: `from` (0..) + `count` (1..`Documents:Paging:MaxRows`, else 422) rows in grid order, `rowset` = the client's token; → `CompactRowsPageDto { from, totalRows, rowsetToken, rowsetChanged, page }` - `page` is the compact slice of these rows (same rights, masking and maps, columns in the frame `compact?rows=0`); hidden - the same 404 as the slice) | 1 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/totals` | `Document.View` (doc-server-paging §4: totals row of the whole table with the read rights and masking of the slice; → `TableTotalsDto { columns: { code: { sum, count, units? } }, watermark, totalRows, rowsetToken }`; summed types Decimal/Int/Formula/Calculated, value = cell → row default → column default, empty or non-numeric is not an addend; `watermark`: every edit with a row version at or below it is in the sums, none above it is; `null` - NOT settled (the table kept changing or another transaction was open during the read): do not add own deltas, do not replace settled totals, ask again; hidden - the same 404 as the slice) | 1 |
| `POST` | `/api/v1/documents/{id}/tables/{tableInstanceId}/rows/by-keys` | `Document.View` (doc-server-paging PR 1: `{ rowKeys (1..MaxRows), rowset }` → the same `CompactRowsPageDto` for those rows in grid order, unknown keys skipped, `from` - only for ONE key: the place of its row in grid order, for a jump to a row that is not loaded) | 1 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/rows/lost-references` | `Document.View` (doc-server-paging: rows of the whole table whose reference is lost → `{ total, positions, page }`: `total` counts all, `page` has the first MaxRows of them in grid order as `CompactRowsPageDto`, `positions` their places) | 1 |
| `POST` | `/api/v1/documents/{id}/tables/{tableInstanceId}/query` | `Document.View` (doc-server-paging PR 4: one «Apply» on a table larger than one page - `{ filters: [{ col, op, v, v2, vs }], sort: [{ col, dir }], manualOnly? }` with the #1415 semantics (C# port `TableQueryEngine`, golden fixture `tests/fixtures/table-query-matrix.json` gated in vitest and xUnit) → `TableQueryResultDto { viewToken, matched, total, rowKeys, groups[{ rowKey, shown, total }], totals{ code: { sum, count } }, watermark, manualToken }`; `manualOnly` - only rows with a manual value the reader sees, `total` counts those rows, `manualToken` - the set they were taken from (as in `GET …/manual-cells`), + 1 command; `totals` - over the matching data rows only, `watermark` - as in `GET …/totals`, for the rows and the sums alike (`null` - not settled); 13 commands whatever the size (15 for a year layout); same rights and per-cell mask as the page (Q-17 owner-masked cells are absent); a column outside the reader's view, existing or not - one 422 `err.ECR-REQ-0422.tableQueryColumn`; an empty item, an operator the column's kind does not have or an unknown `dir` - 422 `…tableQueryInvalid`; more than `Documents:Paging:MaxFilters` / `MaxSortLevels` / `MaxFilterValues` (at least `DistinctCap`) - 422 `…tableQueryTooLarge`; hidden table - the slice's 404) | 1 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/manual-cells?step=&rowKey=&columnCode=&index=` | `Document.View` (manual values of a table larger than one page: counter and ‹ › steps → `ManualCellsDto { count, token, cell: { rowKey, columnCode, position, index } }`; `step` 1 / -1 - the next / previous manual cell from the place given, round the end, 0 - `cell` is `null`; a place that is no longer manual or a row that is gone gives the nearest cell; `position` - grid row, so the page need not be loaded; `token` - changes with the set; the size does not depend on the number of cells; same mask as the slice's `manualCells`) | 1 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/columns/{code}/distinct` | `Document.View` (doc-server-paging PR 4, owner decision 21.12: set filter list - the first N values by count, N = `Documents:Paging:DistinctCap` → `ColumnDistinctDto { values[{ value, label, count }], truncated, totalDistinct, cap }`; note `grid.query.valuesShown` «showing N of M, refine by search»; same mask and 422 as `query`) | 1 |
| `POST` | `/api/v1/documents/{id}/tables/{tableInstanceId}/columns/{code}/distinct` | `Document.View` (doc-server-paging PR 4: the same list searched over ALL values - `{ search }`, contains, any case, by the label of a lookup, in the UI language; `totalDistinct` and `truncated` are those of the matches; in the body, because the text may be document data; longer than `Documents:Paging:MaxSearchLength` - 422 `…tableQuerySearchTooLong`) | 1 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/cell-source` | `Document.View` (D-463 «Звідки це значення»: `rowKey`, `columnDefId`; доступ рівно до комірки — видимість документа, право в проєкті, Deny аркуша/таблиці/колонки, прихована колонка, Q-17, існування рядка; невидиме — та сама `404 err.ECR-DOC-0404.document`, що й у зрізу; комірка без мапінгу — `200` з порожнім `sources`; вікно — `Period.FoldBounds`, як у матеріалізації: колонка місяця — лише свій місяць (`windowMonth`), Q-17 — період-власник (`windowPeriodKey`), поза періодом — `periodFromUtc = null`; `binding.closedMonth` — закритий місяць, який тримає число всього року, тож значення PI до комірки не дійшло, інакше `null`; `sources[].fold` — значення за правилом згортки тим самим кодом (`CollectedFold`, ≤ 50 000 точок, інакше `TooManyPoints`) і порівняння з останнім записом журналу змін комірки: `Match`/`ManualEdit`/`NotUpdated`/`NotWritten`/`NotComparable`; D-465: `eventSources[]` — для рядка події `EF-…`: подія (ID, назва, час у поясі проєкту й UTC, елемент, `Modified`, стан зв'язку, останній синк), шаблон, атрибут колонки, значення PI за останнім прочитанням, «що записав би синк», комірка, `comparison`/`reason`; інші рядки — порожньо без жодного звернення) | 5 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/cell-source/points` | `Document.View` (D-463: те саме + `mapId` мапінгу комірки (чужий — та сама 404); точки лише вікна періоду комірки; `limit` 1..500) | 5 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/cell-source/series` | `Document.View` (D-463: те саме + `mapId`; ≤ `buckets` (1..2000) кошиків за період комірки) | 5 |
| `PATCH` | `/api/v1/documents/{id}/cells` | — (через `IAccessDecisionService`) | 1 |
| `PATCH` | `/api/v1/documents/{id}/tables/{tableInstanceId}/cell-styles` | — (грант `Write` на комірку через `IAccessDecisionService`, як `PATCH …/cells`; документ/період редаговані; 12.10 — користувацька заливка/колір тексту/жирність) | 1 |
| `POST` | `/api/v1/documents/{id}/rows` | — | 1 |
| `DELETE` | `/api/v1/documents/{id}/tables/{tableInstanceId}/rows/{rowKey}` | — (через `IAccessDecisionService`, як `POST …/rows`) | 1 |
| `POST` | `/api/v1/documents/{id}/validate` | `Document.View` | 2 |
| `GET` | `/api/v1/documents/{id}/validation` | `Document.View` | 2 |
| `POST` | `/api/v1/documents/{id}/recalculate` | `Document.View` | 2 |
| `POST` | `/api/v1/documents/{id}/submit` | — | 3 |
| `POST` | `/api/v1/documents/{id}/approve` | — (✎ аудит BL-1: необов'язкове `expectedStatusRevision` — `statusRevision` з `GET …/changes`, яку бачив погоджувач; інша в транзакції рішення — 409 `ECR-DOC-0409` `err.ECR-DOC-0409.approvalStateChanged` з поточною `statusRevision`; без поля — не порівнюється) | 3 |
| `POST` | `/api/v1/documents/{id}/reopen` | `Document.Reopen` (✎ b31: аркуш уже в `Draft` → `409 ECR-DOC-0409 reopenWrongState`, а не `403`; без права — `403 permission` першим) | 3 |
| `POST` | `/api/v1/documents/{id}/source-impact/recalculate-approved` | `Calculation.RecalculateApprovedDependents` (✎ B80 N5, D-554, рішення людини 19.11: адміністратор явно просить перерахувати й ЗАТВЕРДЖЕНІ залежні після правки джерела; тіло `{ sheetDefId, periodKey, hash, reason }`; без права — 403, без причини — 422 `ECR-SRC-0422`, застарілий відбиток — 409 `ECR-SRC-0409`; → 200 `{ queued, approvedDependents }`; подія безпеки `ApprovedDependentsRecalculationRequested`) | 5 |
| `GET` | `/api/v1/documents/{id}/source-impact` | `Document.View` (✎ B80 N5, D-554: вплив затвердження / повернення із затвердженого аркуша документа-джерела на залежні документи; невидимий документ чи аркуш — 404) | 5 |
| `GET` | `/api/v1/documents/{id}/workflow/history` | `Document.View` | 3 |
| `GET` | `/api/v1/documents/{id}/version-moves` | `Document.View` (F191: moves of the project to other template versions that touched the period, or its year with `year=true`, newest first, at most 20, `olderOmitted` says there are more; `typedColumns` - columns whose typed numbers the next load may replace, only those the reader may see. Kept in the journal of structure changes, written in the transaction of the move; moves before the document was created are not shown, nor moves older than the archive threshold of the journal; moves before this change have no record) | 3 |
| `POST` | `/api/v1/documents/{id}/sheets/{sheetDefId}/copies` | `Document.Create` + запис у проєкті (додає порожню копію аркуша, позначеного в шаблоні `isCopyable`; → 201 `{ sheetCopyId, ordinal }`; не копіювальний аркуш — 422 `ECR-DOC-0422`; джерело завжди оригінал) | 8 |
| `PUT` | `/api/v1/documents/{id}/sheets/{sheetDefId}/name` | `Document.Create` + запис у проєкті (перейменовує групу «<Назва> N» для всіх копій; тіло `{ nameL10n }`; → 204) | 8 |
| `DELETE` | `/api/v1/documents/{id}/sheet-copies/{sheetCopyId}` | `Document.Create` + запис у проєкті (видаляє копію в усіх періодах і перенумеровує решту; оригінал — 409 `ECR-DOC-0409` `sheetCopyIsOriginal`; копія з поданням/затвердженням/зрізом у будь-якому періоді — 409 `sheetCopyHasWorkflow`; → 204) | 8 |
| `GET` | `/api/v1/documents/{id}/sheets/{sheetDefId}/activity` | `Document.View` | 3 |
| `GET` | `/api/v1/documents/{id}/sheets/{sheetDefId}/cells-changed-since-submission` | `Document.View` | 3 |
| `GET` | `/api/v1/documents/{id}/sheets/{sheetDefId}/changes-since-submission` | `Document.View` | 3 |
| `GET` | `/api/v1/documents/{id}/sheets/{sheetDefId}/changes` | `Document.View` (живе оновлення сітки: `periodKey`, `since` — маркер попереднього опитування; → `SheetChangesDto { marker, changed, lastChangedByUserId, lastChangedBy, lastChangedAt, changedTables: [{ tableCode, tableInstanceId }] }`; власні записи викликача лише пересувають маркер; схована таблиця не потрапляє в `changedTables`; невидимий документ і схований аркуш — 404; `Cache-Control: no-store`) | 8 |
| `GET` | `/api/v1/documents/{id}/calc-status` | `Document.View` (✎ D-577 L3: `periodKey`; → `DocumentCalcStatusDto { resultsStale, resultsStaleSince, staleMonths: [{ periodKey, since, recalculable, lockedReason }], activeJobs: [{ jobId, state, kind, percent, queuePosition, estimatedStartAt, stepDone, stepTotal, currentPeriodKey, own, startedByDisplayName }], calculatedAt, lastFailure }`; `resultsStale` — лише місяці, які перерахунок перерахує (Q3); невидимий документ — 404; `Cache-Control: no-store`) | 8 |
| `GET` | `/api/v1/documents/{id}/source-refresh` | `Document.View` (fx-source-refresh: `sheetDefId`, `periodKey`, `sheetCopyId?`; → `SourceRefreshOptionDto`) | 8 |
| `POST` | `/api/v1/documents/{id}/source-refresh` | `Document.View` (fx-source-refresh: takes part in the sheet; → `202` `SourceRefreshStartedDto`) | 8 |
| `GET` | `/api/v1/documents/{id}/source-templates` | `Document.View` (✎ no-hardcode-templates PR9d: → `DocumentSourceTemplateDto[] { templateId, templateCode }` — шаблони, документи яких цей документ читає напряму (ребра `DOCVALUE` графа залежностей), за Id; порожньо — джерел немає; невидимий документ — 404. Клієнт: «Відкрити джерело» панелі проблем шукає документ року цих шаблонів замість коду шаблону в коді) | 8 |
| `GET` | `/api/v1/documents/{id}/tables/{tableInstanceId}/required-inputs` | `Document.View` (✎ D-577 L6 / D-578: порожні обов'язкові входи методологій у рядках з введеним значенням і наперед заданих; → `RequiredInputsDto { cells: [{ rowKey, columnCode, level: block або warn, methodologies, message, derived }], total, truncated }`; доступ як у зрізу; сховані колонки відсутні) | 8 |
| `GET` | `/api/v1/documents/{id}/required-inputs` | `Document.View` (✎ perf-missing-inputs-panel: те саме для УСІХ видимих таблиць документа за період `?periodKey=` одним запитом, фіксована кількість звернень до бази незалежно від таблиць і рядків; → `DocumentRequiredInputsDto { periodKey, tables: RequiredInputsDto[] }`; невидимий у періоді документ — 404, сховані таблиці й колонки відсутні) | 8 |
| `GET` | `/api/v1/documents/{id}/submission-target` | `Document.View` | 3 |
| `GET` | `/api/v1/documents/{id}/submission-targets/compact` | `Document.View` (✎ perf-live-doc96 / perf-doc93: цілі кількох аркушів одним запитом — `periodKey`, `sheetDefId[]`, `sheetCopyId[]` (0 = оригінал); ціль аркуша — те саме, що окремий `submission-target`, або `null`, якщо окремий запит дав би 404/403 (клієнт питає такий аркуш окремо); ≤ 200 аркушів, решта `null`; невидимий документ — 404; повну пакетну форму `GET …/submission-targets` прибрано — її єдиним споживачем був клієнт; → `CompactSubmissionTargetItemDto[] { sheetDefId, sheetCopyId, target, full }`: `target` — `{ targetPeriodKey, nextPeriodKey, periods, monthStates[{periodKey, sheetStatus, canDecide, canRecall, canReturn, unapprovedSourcePeriodKey}], monthTables[], anchorUnapprovedSourcePeriodKey, monthColumnCodes }` — стан місяця один раз; `monthColumns` клієнт відновлює з `monthColumnCodes` колонок таблиць `monthTables`; `full` — повна ціль, якщо компактна форма втратила б дані) | 8 |
| `GET` | `/api/v1/documents/{id}/jobs/{jobId}/settle` | `Document.View` + як `GET /jobs/{jobId}` (✎ perf phase 2: `periodKey`, `waitMs` 0..20000 — сервер чекає кінця задачі правки, перечитуючи стан кожні 200 мс; → `JobSettleResponse { job: JobStatus, calcStatus: DocumentCalcStatusDto }`, `calcStatus` прочитано ПІСЛЯ задачі; не дочекався — поточний стан; задачі немає — 404; `Cache-Control: no-store`) | 8 |
| `POST` | `/api/v1/documents/{id}/revalidate` | `Document.View` (✎ perf phase 2: тиха перевірка після збереження одним запитом; тіло `RevalidateRequest { periodKey, months?, year }`; → `RevalidateResponse { validations: ValidationResultResponse[], yearValidation, tableStatus: TableStatusDto[], calcStatus }` — кожен місяць як `POST …/validate` (≤ 13, послідовно), `yearValidation` лише `year` (як `GET …/validation?year=true`); ліміт той самий, що `validate` (429)) | 8 |
| `GET` | `/api/v1/documents/{id}/versions` | `Document.View` | 3 |
| `GET` | `/api/v1/documents/{id}/compare` | `Document.View` | 3 |
| `POST` | `/api/v1/documents/{id}/recall` | — | 3 |
| `GET` | `/api/v1/documents/{id}/waiting-values` | `Document.View` (✎ fx-waiting-values-which-left: наступні 100 чисел одного зауваження `waitingValues` після `skip`; параметри `periodKey`, `stamp`, `left`, `skip`; комірка, погоджене, число джерела, назва джерела, для лишених — хто й коли (`leftBy`, `leftAt`); схованих таблиць і колонок немає, їх лише рахує `hiddenCount` зауваження; зауваження вже інше — 409 `ECR-DOC-0409` `waitingListChanged`) | 8 |
| `POST` | `/api/v1/documents/{id}/waiting-values/decision` | те саме право, що повернення місяця в роботу (✎ fx-held-back-values: «Лишити погоджене» для чисел джерела, що чекають на погоджений місяць; тіло `{ sheetDefId, periodKey, stamp, left, sheetCopyId? }`, `stamp` — із `waitingValues` відповіді `GET …/calculation-issues`, `left: false` — скасувати рішення; чисел і станів не змінює, пише історію аркуша; → 204; побачене вже інше — 409 `ECR-DOC-0409` і що саме: `waitingSourceChanged`, `waitingApprovalChanged`, `waitingAlreadyDecided`, `waitingListChanged`) | 8 |
| `GET` | `/api/v1/documents/{id}/retired-field-reads` | `Document.View` і видимість документа (розрахунки місяця `periodKey`, що читають виведене з ужитку поле довідника; `year=true` — непогоджені місяці його року; кожен пункт — назви формули, поля, довідника й коли виведено, без кодів; `canBringBack` — чи може читач повернути поле; нічого не змінює). Панель Issues показує ці рядки й не рахує їх (`D-616`) | 8 |
| `GET` | `/api/v1/documents/{id}/edit-assignments` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `DELETE` | `/api/v1/documents/{id}/edit-assignments/{assignmentId}` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments/{assignmentId}/fill` | — (лише сам виконавець; інакше 404) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments/{assignmentId}/recall` | — (лише сам виконавець; інакше 404) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments/{assignmentId}/validate` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments/{assignmentId}/return` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `GET` | `/api/v1/documents/{id}/edit-assignments/candidates` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `GET` | `/api/v1/me/stand-ins` | — (F384: хто працює замість читача і замість кого працює читач; лише власні записи) | 8 |
| `GET` | `/api/v1/projects/{projectId}/stand-ins` | — (F384: власник бачить свої записи; усі — хто бачить усі документи проєкту і має `Manage`; обробник) | 8 |
| `GET` | `/api/v1/projects/{projectId}/stand-ins/candidates` | — (як `POST` для `ownerUserId`; `q` від 2 знаків, до 20 людей, лише імена; обробник) | 8 |
| `POST` | `/api/v1/projects/{projectId}/stand-ins` | — (власник документів або хто бачить усі документи проєкту і має `Manage`; погодження дозволяє лише власник або хто погоджує в усьому проєкті; обробник) | 8 |
| `PUT` | `/api/v1/stand-ins/{id}` | — (як `POST`; `baseVersion` — версія, яку бачив читач, інакше 409; обробник) | 8 |
| `POST` | `/api/v1/stand-ins/{id}/end` | — (власник, сам заступник або хто керує всіма записами; повтор нічого не змінює; обробник) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments/apply-set` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments/copy` | — (автор документа ∨ `Manage` проєкту; обробник) | 8 |
| `GET` | `/api/v1/me/edit-assignments` | — (лише рядки самого викликача) | 8 |
| `POST` | `/api/v1/documents/{id}/edit-assignments/{assignmentId}/reassign-issuer` | — (той, хто видає передачі документа: власник у режимі власника / `SysAdmin`; Legacy — автор ∨ `Manage`; обробник) | 8 |
| `POST` | `/api/v1/documents/{id}/owner` | — (власник документа ∨ `Manage` проєкту; обробник; D-443: передача власника, подія `DocumentOwnerTransferred`; ✎ аудит BL-3: поки хоч один аркуш×період документа `Submitted` — 409 `ECR-DOC-0409` `err.ECR-DOC-0409.documentOwnerTransferSubmitted` з `count`, перевірка під `UPDLOCK, HOLDLOCK` у транзакції передачі) | 8 |
| `GET` | `/api/v1/documents/{id}/discussions/summary` | `Document.View` (чат таблиці, TC: лічильники всіх таблиць документа одним запитом; лише таблиці, які викликач бачить, і лише з повідомленнями; невидимий документ — 404; рядок несе `revision` чату; `ETag` з усіх полів → `If-None-Match` дає 304; ✎ WEB-5: `Cache-Control: no-store`; ✎ TC02: чат копії аркуша — окремий рядок із `sheetCopyId` і ключем `key` = `КОД` (оригінал) / `КОД#<sheetCopyId>` (копія), як `sheetStates`) | 8 |
| `GET` | `/api/v1/documents/{id}/tables/{tableCode}/messages` | `Document.View` (TC: те саме рішення про доступ, що й зріз таблиці — схована таблиця = 404 `ECR-DOC-0404`; `before`/`after`/`limit`/`periodKey`; `ETag` → 304; ✎ WEB-5: `Cache-Control: no-store`; ✎ TC02: необов'язковий query `sheetCopyId` (`doc.DocumentSheet.Id` копії; немає — оригінал) на КОЖНОМУ маршруті чату таблиці нижче; `sheetCopyId`, що не є копією аркуша цієї таблиці у цьому документі, — та сама 404, що й схована таблиця; копія видима, коли видима таблиця; права `Document.Discuss`/`DiscussModerate` ті самі) | 8 |
| `GET` | `/api/v1/documents/{id}/tables/{tableCode}/mention-candidates` | `Document.Discuss` (TC: лише користувачі, які бачать таблицю (і період `periodKey`); імена решти не повертаються; межа частоти — політика `search`, 30 за 10 с на користувача, понад — 429) | 8 |
| `POST` | `/api/v1/documents/{id}/tables/{tableCode}/messages` | `Document.Discuss` (TC: будь-який стан документа; простий текст ≤ 4000; згадки без доступу відкидаються; роль, звужена періодами, пише лише у видимі періоди, інакше 403 `discussionPeriodForbidden`; бачить лише повідомлення видимих періодів; межа 20/хв на користувача (`discussion-post`), понад — 429 `tooManyChatMessages` із `Retry-After`; повтор з тим самим `clientMessageId` теж рахується) | 8 |
| `PATCH` | `/api/v1/documents/{id}/tables/{tableCode}/messages/{messageId}` | `Document.Discuss` (TC: лише автор, впродовж 15 хв) | 8 |
| `DELETE` | `/api/v1/documents/{id}/tables/{tableCode}/messages/{messageId}` | `Document.Discuss` ∨ `Document.DiscussModerate` (TC: м'яке видалення; автор або модератор) | 8 |
| `PUT` | `/api/v1/documents/{id}/tables/{tableCode}/read` | `Document.View` (TC: «прочитано до», монотонно; знімає згадки) | 8 |
| `GET` | `/api/v1/me/table-discussion-mentions` | — (TC: лише непрочитані згадки самого викликача в таблицях, які він досі бачить; ✎ TC02: елемент несе `sheetCopyId` (`null` — чат оригінала)) | 8 |
| `GET` | `/api/v1/me/approval-queue` | — (лише аркуші, які викликач може затвердити зараз; обробник) | 8 |
| `GET` | `/api/v1/me/returned-sheets` | — (✎ D-449: лише аркуші, повернені на доопрацювання власнику документа, учаснику з наданням ≥ Write або останньому подавачу з правом писати; обробник) | 8 |
| `GET` | `/api/v1/me/permit-tasks` | `Registry.View` + `Registry.EditData` (or a grant to write the type); only documents the caller sees (F295) | 8 |
| `GET` | `/api/v1/catalogue?text=&kind=&cursor=&limit=` | `Calculation.View` or `ReportDataset.View`; what the caller may not see is only counted (F400) | 7 |
| `POST` | `/api/v1/catalogue/describe` | `Calculation.View` or `ReportDataset.View`; changes nothing (F400) | 7 |
| `GET` | `/api/v1/me/project-tasks` | — (✎ project-window етап 6: лише завдання проєктів самого викликача, і лише ті, чию сторінку він відкриє: активація й аркуші архівації — `Period.Configure` + `Project.Manage` глобально, `Document.View` і `Project.Manage` у проєкті з грантом `Manage` (для активації — ще й отримувач переходу року з «Мої завдання»); джерело на рік — `Calculation.View` + `Integration.Manage` + `Calculation.ManageSourceBinding`, видимий проєкт; обробник) | 8 |
| `GET` | `/api/v1/me/editor-sets` | — (лише власні набори) | 8 |
| `POST` | `/api/v1/me/editor-sets` | — (лише власні набори) | 8 |
| `PUT` | `/api/v1/me/editor-sets/{setId}` | — (лише власні набори; чужий — 404) | 8 |
| `DELETE` | `/api/v1/me/editor-sets/{setId}` | — (лише власні набори; чужий — 404) | 8 |
| `GET` | `/api/v1/documents/{id}/recall` | — | 3 |
| `GET` | `/api/v1/documents/{id}/approver-edit` | `Document.View` (✎ D-448: чи може викликач правити поданий аркуш як погоджувач поточного кроку; невидимий документ — 404) | 3 |
| `GET` | `/api/v1/documents/{documentId}/period-reopen` | — (✎ приймальна 08.11 (i): видимий документ; стан місяця `?periodKey=` для документа — діючий виняток, `canOpen`/`denial` для викликача, `defaultOpenUntil` = кінець доби майданчика; невидимий документ — 404) | 3 |
| `POST` | `/api/v1/documents/{documentId}/period-reopen` | `Period.Reopen` у проєкті документа (✎ приймальна 08.11 (i): відкриває ЗАКРИТИЙ місяць лише для цього документа до `openUntil`, причина обов'язкова; решта документів місяця закрита; діючий виняток замінюється; аудит `DocumentPeriodReopen/Reopen` і `Close`; 404 — невидимий документ чи немає місяця, 409 `ECR-PRD-0409` — місяць не закритий / проєкт архівований, 422 `ECR-PRD-0422` — причина порожня/задовга, строк не в майбутньому; ✎ аудит BL-5: строк далі за 366 діб — `err.ECR-PRD-0422.reopenUntilTooFar`; ✎ 2026-12-27: a month outside the months of the person's role is answered 404 like a document that is not there, here and for `DELETE`) | 3 |
| `DELETE` | `/api/v1/documents/{documentId}/period-reopen` | `Period.Reopen` у проєкті документа (✎ приймальна i4, «Close now» на вкладці Periods: закриває діючий виняток `?periodKey=` до строку — місяць знову закритий і для цього документа; нічого відкритого — 204 без змін; аудит `DocumentPeriodReopen/Close` із причиною `document.reopen.audit.closedManually`; 403 — немає права, 404 — невидимий документ) | 3 |
| `GET` | `/api/v1/documents/{documentId}/row-locks` | — (✎ B75: видимий документ; незняті й не прострочені блокування рядків `?periodKey=`, лише таблиці, які читач бачить; невидимий документ — 404) | 3 |
| `POST` | `/api/v1/documents/{documentId}/row-locks` | власник документа з `Write` на таблицю або `Document.RowLock` у проєкті документа (✎ B75: блокує рядки на проміжок дат, усе або нічого; 403 `rowLockDenied`, 404, 409 `rowAlreadyLocked`, 422 `lockRangeInvalid`) | 3 |
| `DELETE` | `/api/v1/documents/{documentId}/row-locks/{lockId}` | власник блокування або `Document.RowLock` у проєкті документа (✎ B75: знімає блокування, історія лишається; 403, 404) | 3 |
| `GET` | `/api/v1/projects/{projectId}/document-reopens` | — (✎ приймальна i4: видимий проєкт; діючі винятки «місяць відкрито для документа» — `items` (документ, номер, місяць, `openUntil`, причина, хто відкрив) лише ВИДИМИХ документів, за місяцем і номером; `canClose` — `Period.Reopen` у проєкті; невидимий проєкт — 404) | 3 |
| `GET` | `/api/v1/documents/{documentId}/permit-history` | — (✎ (j) 09.11: видимий документ; історія дозволів полів шапки й видимих рядків «KZ…A до 14.02 · KZ…B з 15.02» і місяці, які ще треба поділити між дозволами (`cellsNeedingSplit`); ✎ 2026-12-23: комірки лише тих колонок, які читач бачить у таблиці, `hasHidden` — щось не показано, у періоді `?periodKey=`; невидимий документ — 404; ✎ 2026-11-11 (C-10): `splitMonths[].monthTo` — останній день одиниці, коли вона довша за місяць (колонка без місяця в квартальному/річному проєкті: одиниця — сам період, ключ частин `doc.CellPermitPart.PeriodKey` — `PeriodKey` комірки); `null` — місяць; ✎ 2026-12-27 (F200): числа методик теж у `cells`, `wholeBecause` — чому число не ділиться: `severalResults`, `placeUnknown`) | 3 |
| `POST` | `/api/v1/documents/{documentId}/permit-history/rows` | право редагувати комірку дозволу рядка (`CanEditCell`) (✎ (j1) 09.11: дозвіл рядка «з дати» в тому самому документі й рядку; аудит `PermitSegment/Add` — хто, обидва дозволи, дата; 403 `ECR-ACCS-0403 deniedCells`; 422 `ECR-CELL-4223 permitGap` — дні без чинного дозволу між дозволами названо (j4); 422 `ECR-CELL-4223 missingEntry`; 422 `ECR-REQ-0422 permitHistoryTarget`/`permitHistoryDate`; 409 `ECR-CELL-0409 concurrentChange` — шкалу дозволу змінив інший користувач між читанням і записом, ✎ D-1 аудиту 2026-11-10) | 3 |
| `PUT` | `/api/v1/documents/{documentId}/permit-history/splits` | право редагувати місячну комірку (`CanEditCell`) (✎ (j2/jh3) 09.11: частини місяця, який ділять два дозволи рядка, — вводить користувач, без пропорції за днями; комірка з усіма частинами отримує суму звичайним записом комірки (аудит значення, перерахунок, `baseVersion`), часткове збереження лишає старе значення «неподіленим»; частини — `doc.CellPermitPart`, аудит `CellPermitPart/Split` (хто, частини, дозволи, дні); 409 `ECR-CELL-0409` (✎ fx-permit-split-lost-update: `expectedParts` — частини, які показав діалог; збережені інші — `batchStale` з усіма комірками, поля немає — `reloadPage`); 422 `ECR-REQ-0422 permitSplitInvalid`; ✎ 2026-12-27 (F200): 422 `ECR-REQ-0422 permitPartsSeveralResults`/`permitPartsPlaceUnknown` — число методики не є одним результатом із відомим місцем; 409 `ECR-CELL-0409 concurrentChange` — шкалу дозволу змінив інший користувач між читанням і записом, ✎ D-1 аудиту 2026-11-10) | 3 |
| `POST` | `/api/v1/documents/{documentId}/permit-history/rows/undo` | право редагувати комірку дозволу рядка (✎ (j) 09.11: скасовує останній доданий дозвіл рядка; аудит `PermitSegment/Remove`; 422 `ECR-REQ-0422 permitHistoryNothingToUndo` — нічого не додано або його місяці вже поділено; 409 `ECR-CELL-0409 concurrentChange` — шкалу дозволу змінив інший користувач між читанням і записом, ✎ D-1 аудиту 2026-11-10) | 3 |
| `POST` | `/api/v1/documents/{documentId}/permit-history/header` | грант Write на проєкт + стан документа, як запис шапки (✎ (jh1) 09.11: дозвіл поля шапки «з дати»; Ship 1 — лише з 1-го числа; посеред місяця — 422 `ECR-HDR-4223 permitChangeMidMonth` з переліком рядків, що спираються на дозвіл шапки й мають дані в тому місяці («додайте дозвіл у рядках»); 422 `ECR-HDR-4223 permitGap`; аудит `PermitSegment/Add`; 409 `ECR-CELL-0409 concurrentChange` — шкалу дозволу змінив інший користувач між читанням і записом, ✎ D-1 аудиту 2026-11-10) | 3 |
| `POST` | `/api/v1/documents/{documentId}/permit-history/header/undo` | грант Write на проєкт (✎ (j) 09.11: скасовує останній доданий дозвіл поля шапки; аудит `PermitSegment/Remove`; 422 `ECR-REQ-0422 permitHistoryNothingToUndo` — нічого не додано або його місяць уже поділено, ✎ C-9 аудиту 2026-11-10; 409 `ECR-CELL-0409 concurrentChange` — шкалу дозволу змінив інший користувач між читанням і записом, ✎ D-1 аудиту 2026-11-10) | 3 |
| `GET` | `/api/v1/documents/{id}/tables` | `Document.View` (✎ TC02: таблиця копії несе `chatMessageCount` (оригінал — `null`) — живих повідомлень чату цієї копії в усіх її таблицях; клієнт показує число ДО підтвердження видалення копії, яка забирає чат разом з даними; `DELETE …/sheet-copies/{sheetCopyId}` пише його в журнал безпеки як `chatMessages`) | 6 |
| `GET` | `/api/v1/documents/{id}/tables/status` | `Document.View` | 6 |
| `POST` | `/api/v1/documents/{id}/export` | `Document.Export` (PT-6: межа 6/хв на користувача, політика `document-export`; понад — 429 `tooManyExports` із `Retry-After`) | 5 |
| `GET` | `/api/v1/documents/{id}/export/{exportId}` | `Document.Export` | 5 |
| `POST` | `/api/v1/documents/{id}/import/preview` | `Document.Import` | 5 |
| `POST` | `/api/v1/documents/{id}/import/apply` | `Document.Import` | 5 |
| `GET` | `/api/v1/registries?includePermitHeaders=&documentId=` | `Registry.View`; з `documentId` — лише цілі Lookup цього документа, які читач може обирати: `Document.View` у ньому і `Registry.View` глобально, з ролі на проєкт документа або грант (P-1201-VERIFY-LIVE); без полів і лічильників; нема чого обирати — 403, документ невидимий — 404 | 4 |
| `GET` | `/api/v1/registries/{code}/entries?asOf=&parentEntryId=&documentId=&accessDocumentId=` | `Registry.View`; з `documentId` (вікно проєкту документа) або `accessDocumentId` (набір — за `asOf`) — і з ролі на проєкт цього документа | 4 |
| `POST` | `/api/v1/registries/{code}/entries` | `Registry.EditData` | 4 |
| `PUT` | `/api/v1/registries/source-kind` | `Integration.Manage` | 4 |
| `GET` | `/api/v1/users/{id}/roles` | `Security.ManageUsers` | 3 |
| `PUT` | `/api/v1/users/{id}/roles` | `Security.ManageUsers` | 3 |
| `GET` | `/api/v1/users/{id}/role-assignments` | `Security.ManageUsers` | 3 |
| `PUT` | `/api/v1/users/{id}/email` | `Security.ManageUsers` | 3 |
| `POST` | `/api/v1/users/{id}/reset-password` | `Security.ManageUsers` | 3 |
| `POST` | `/api/v1/users/{id}/lock` | `Security.ManageUsers` | 3 |
| `POST` | `/api/v1/users/{id}/unlock` | `Security.ManageUsers` | 3 |
| `PUT` | `/api/v1/users/{id}/windows-sid` | `Security.ManageUsers` | 3 |
| `GET` | `/api/v1/units` | — | 4 |
| `POST` | `/api/v1/units` | `Uom.EditCatalog` | 4 |
| `POST` | `/api/v1/units/convert` | — | 4 |
| `GET` | `/api/v1/units/{id}/usage` | `Uom.EditCatalog` | 4 |
| `DELETE` | `/api/v1/units/{id}` | `Uom.EditCatalog` | 4 |
| `GET` | `/api/v1/units/{id}` | `Uom.EditCatalog` | 4 |
| `PUT` | `/api/v1/units/{id}` | `Uom.EditCatalog` | 4 |
| `GET` | `/api/v1/methodologies` | `Calculation.View` | 4 |
| `POST` | `/api/v1/methodologies` | `Calculation.EditFormula` | 7 |
| `POST` | `/api/v1/methodologies/package/export` | `Calculation.View` | 7 |
| `POST` | `/api/v1/methodologies/package/import` | `Calculation.EditFormula` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions` | `Calculation.View` | 7 |
| `POST` | `/api/v1/methodologies/{id}/versions` | `Calculation.EditFormula` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/formulas` | `Calculation.View` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/rules` | `Calculation.View` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/versions/{vid}/rules/{code}` | `Calculation.EditRule` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/substances` | `Calculation.View` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/versions/{vid}/substances` | `Calculation.EditFormula` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/required-inputs` | `Calculation.View` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/derived-inputs` | `Calculation.View` (✎ D-578: поля, які читає скрипт версії, — виведені обов'язкові входи; `status` available/notRecorded/notCompiled/notScript; виняток методолога з `required-inputs`) | 8 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/input-sources` | `Calculation.View` (✎ all1217-pi-data-flow, PI-FLOW v2: для кожного поля, яке читає скрипт версії, — сутності джерел (мапінги полів, мапи подій), що заповнюють його колонку в таблицях методології; потоки розрахунку методології з сутністю джерела; лише читання метаданих) | 7 |
| `PUT` | `/api/v1/methodologies/{id}/versions/{vid}/required-inputs/{columnDefId}` | `Calculation.ManageRequiredInputs` | 7 |
| `DELETE` | `/api/v1/methodologies/{id}/versions/{vid}/required-inputs/{columnDefId}` | `Calculation.ManageRequiredInputs` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/tests` | `Calculation.View` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/versions/{vid}/tests/{code}` | `Calculation.EditFormula` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/versions/{vid}/modes` | `Calculation.EditFormula` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/row-activity-filter` | `Calculation.Publish` | 7 |
| `GET` | `/api/v1/methodologies/{id}/trace-steps` | `Calculation.View` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/trace-steps` | `Calculation.EditFormula` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/name` | `Calculation.EditFormula` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/coverage` | `Calculation.View` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/diff` | `Calculation.View` | 7 |
| `DELETE` | `/api/v1/methodologies/{id}/versions/{vid}` | `Calculation.EditFormula` | 7 |
| `GET` | `/api/v1/methodologies/{id}/versions/{vid}/script` | `Calculation.View` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/versions/{vid}/script` | `Calculation.EditFormula` | 7 |
| `POST` | `/api/v1/methodologies/{id}/versions/{vid}/script/validate` | `Calculation.View` | 7 |
| `POST` | `/api/v1/methodologies/{id}/versions/{vid}/script/preview` | `Calculation.View` (+ доступ до документа; власний текст — ще `Calculation.EditFormula`) | 7 |
| `POST` | `/api/v1/methodologies/{id}/versions/{vid}/script/format-const` | `Calculation.View` | 7 |
| `GET` | `/api/v1/methodologies/script/tables?codes=T1,Шаблон.T2` | `Calculation.View` | 7 |
| `POST` | `/api/v1/methodologies/{id}/versions/{vid}/script/parity` | `Calculation.Publish` (+ доступ до документа) | 7 |
| `POST` | `/api/v1/methodologies/script-migration/apply?dryRun=` | `Calculation.Publish` | 7 |
| `POST` | `/api/v1/methodologies/script-migration/switch` | `Calculation.Publish` | 7 |
| `POST` | `/api/v1/methodologies/script-migration/finalize` | `Calculation.Publish` | 7 |
| `GET` | `/api/v1/methodologies/{id}/bindings` | `Calculation.View` | 7 |
| `GET` | `/api/v1/methodologies/{id}/bindings/summary` | `Calculation.View` | 7 |
| `GET` | `/api/v1/methodologies/{id}/bindings/page` | `Calculation.View` | 7 |
| `PUT` | `/api/v1/methodologies/{id}/bindings/{columnDefId}/{outputCode}` | `Calculation.EditRule` | 7 |
| `GET` | `/api/v1/methodologies/{id}/publications` | `Calculation.View` | 7 |
| `GET` | `/api/v1/documents/{id}/calculation-results` | `Calculation.View` | 7 |
| `GET` | `/api/v1/documents/{id}/calculation-results/changed-registries` | `Calculation.View` | 8 |
| `GET` | `/api/v1/documents/{id}/calculation-results/year/summary` | `Calculation.View` | 7 |
| `GET` | `/api/v1/documents/{id}/calculation-results/year/rows` | `Calculation.View` | 7 |
| `POST` | `/api/v1/documents/{id}/calculation-results/year/export` | `Document.Export` (PT-6: той самий кошик `document-export`, 429 `tooManyExports`) | 7 |
| `GET` | `/api/v1/documents/{id}/calculation-run` | `Calculation.View` | 7 |
| `GET` | `/api/v1/documents/{id}/calculation-issues` | `Document.View` | 7 |
| `GET` | `/api/v1/documents/{id}/calculation-steps` | `Calculation.View` | 7 |
| `GET` | `/api/v1/documents/{id}/calculation-row-status` | `Calculation.View` | 7 |
| `POST` | `/api/v1/methodologies/{id}/versions/{vid}/publish` | `Calculation.Publish` | 4 |
| `POST` | `/api/v1/methodologies/{id}/simulate` | `Calculation.View` | 4 |
| `POST` | `/api/v1/expressions/validate` | `Calculation.View` | 4 |
| `GET` | `/api/v1/expressions/metadata` | `Calculation.View` | 4 |
| `GET` | `/api/v1/roles` | `Security.ManageRoles` | 3 |
| `GET` | `/api/v1/roles/approvers` | `Security.ManageRoles`, `Template.Edit` або `Project.Manage` | 3 |
| `GET` | `/api/v1/permissions` | `Security.ManageRoles` | 3 |
| `POST` | `/api/v1/roles` | `Security.ManageRoles` | 3 |
| `GET` | `/api/v1/users` | `Security.ManageUsers` | 3 |
| `GET` | `/api/v1/users/search` | `Security.ManageUsers` (✎ project-window, етап 6: пошук для вибору отримувача; `q`, `limit` 1–50; ✎ 15.12 — також `Project.Manage` глобальне або в проєкті з грантом Manage, тоді `email` = `null` і без пошуку за адресою) | 8 |
| `GET` | `/api/v1/roles/{id}/grants` | `Security.ManageRoles` | 3 |
| `PUT` | `/api/v1/roles/{id}/grants` | `Security.ManageRoles` | 3 |
| `POST` | `/api/v1/roles/{id}/permissions/preview` | `Security.ManageRoles` | 3 |
| `PUT` | `/api/v1/roles/{id}/permissions` | `Security.ManageRoles` | 3 |
| `GET` | `/api/v1/security/projects` | `Security.ManageRoles` або `Security.ManageUsers` | 3 |
| `GET` | `/api/v1/security/project-sheets` | `Security.ManageRoles` або `Security.ManageUsers` | 3 |
| `POST` | `/api/v1/roles/{id}/clone` | `Security.ManageRoles` | 3 |
| `PUT` | `/api/v1/roles/{id}/code` | `Security.ManageRoles` | 3 |
| `DELETE` | `/api/v1/roles/{id}` | `Security.ManageRoles` | 3 |
| `POST` | `/api/v1/users` | `Security.ManageUsers` | 3 |
| `PUT` | `/api/v1/users/{id}/alerts` | `Security.ManageUsers` | 5 |
| `GET` | `/api/v1/audit/cells` | `Security.ViewAudit` | 3 |
| `GET` | `/api/v1/audit/cells/summary` | `Security.ViewAudit` | 3 |
| `GET` | `/api/v1/audit/structure` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/structure/export.csv` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/security` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/cells/export.csv` | `Security.ViewAudit` (історія однієї комірки — `Document.View`) | 7 |
| `GET` | `/api/v1/audit/security/export.csv` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/workflow` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/workflow/export.csv` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/security/event-types` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/structure/entity-types` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/authors` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/audit/cells/columns` | `Security.ViewAudit` | 7 |
| `GET` | `/api/v1/consistency/issues` | `System.ViewHealth` | 5 |
| `GET` | `/api/v1/consistency/summary` | `System.ViewHealth` | 5 |
| `POST` | `/api/v1/consistency/run` | `System.RunJob` | 5 |
| `GET` | `/api/v1/health/facts` | `System.ViewHealth` | 5 |
| `GET` | `/api/v1/health/partitions/script` | `System.ViewHealth` | 5 |
| `GET` | `/api/v1/health/orphaned-edit-assignments` | `System.ViewHealth` | 8 |
| `POST` | `/api/v1/health/orphaned-edit-assignments/reassign` | `Document.AdministerAll` (обробник) | 8 |
| `GET` | `/api/v1/document-sources` | `Calculation.ManageSourceBinding` (✎ P4: замінює `/document-source-bindings`) | 5 |
| `PUT` | `/api/v1/document-sources/{templateId}/source-state` | `Calculation.ManageSourceBinding` | 5 |
| `PUT` | `/api/v1/document-sources/{templateId}/flags` | `Calculation.ManageSourceBinding` (тіло: лише `recalculateDependents`; біта `readFromDocument` немає; порт `IDocumentSourceStore` замінює `IDocumentSourceBindingStore`) | 5 |
| `GET` | `/api/v1/dependency-graph` | `Calculation.ManageSourceBinding` | 5 |
| `GET` | `/api/v1/jobs` | `System.ViewHealth` | 5 |
| `GET` | `/api/v1/jobs?mine=true` | — (власні задачі) | 5 |
| `GET` | `/api/v1/jobs/count` | `System.ViewHealth` (or `mine=true`: one's own jobs). The filters of `GET /api/v1/jobs`; answer `{ total }`, all pages together. Older pages of the list: `before` + `beforeId` = `updatedAt` and `jobId` of the last job given (one without the other: `err.ECR-REQ-0422.jobCursor`) | 5 |
| `GET` | `/api/v1/jobs/summary` | `System.ViewHealth` (або `mine=true` — власні задачі) | 5 |
| `GET` | `/api/v1/jobs/statistics` | `System.ViewHealth` (або `mine=true` — власні запуски). Параметри: `from`, `to` (моменти UTC, вікно `[from, to)` до 32 діб), `compareFrom` (початок попереднього періоду, `< from`), `groupBy` — `type`, `project`, `document` або `author`. Відповідь `JobStatistics`: підсумки періоду й попереднього (запуски, сумарний час, медіана, p95, найдовший, середнє очікування в черзі, провали), групи (до 200 найбільших за часом, `groupCount` — скільки їх усього), 5 найдовших запусків, години UTC із часом виконання й найдовшим очікуванням. Джерело — `itg.JobRunHistory` (порт `IJobRunHistoryReader`), а не журнал; понад 400 000 запусків у вікні — `truncated: true`. Помилки: `err.ECR-REQ-0422.jobStatisticsGroupBy`, `err.ECR-REQ-0422.jobStatisticsWindow` | 5 |
| `GET` | `/api/v1/jobs/{jobId}` | `System.ViewHealth` (✎ 2026-12-25: місяці поза роллю читача в тексті — «…», у `writtenPeriods` їх немає; так само перелік задач) | 5 |
| `POST` | `/api/v1/jobs/{jobId}/restart` | `System.RunJob` (чужа чи системна задача, S-2/D-496; свою — автор з `System.ViewHealth` або за L1-19; повтор збору/синку — ще `Integration.Manage`; ✎ аудит BL-4: повтор перерахунку «з затвердженими» — `includeApproved: true` у payload чи ціль `…-dependents-approved`; payload перерахунку невідомий — так само — ще `Calculation.RecalculateApprovedDependents`, інакше 403 `err.ECR-AUTH-0403.permission`) | 5 |
| `POST` | `/api/v1/jobs/{jobId}/cancel` | `System.RunJob` (чужа чи системна задача, S-2/D-496; свою — автор без права, Q-156) | 5 |
| `GET` | `/api/v1/sources` | `Integration.Manage` | 5 |
| `POST` | `/api/v1/sources` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/sources/{id}/registry` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/sources/{id}/registry/policy` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/sources/{id}/key-attribute` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/sources/{id}/element-id` | `Integration.Manage` (✎ all1217-pi-data-flow: `{ elementId }` — вибір адміністратора для неоднозначного імені елемента AF; лише ID з кандидатів того самого імені, інакше `422 ECR-REQ-0422` `elementIdInvalid`; журнал `ResolveSourceElementId`) | 7 |
| `PUT` | `/api/v1/sources/{id}/columns` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/sources/{id}/active` | `Integration.Manage` (fx-source-entity-active-toggle: `{ isActive }`, вмикає/вимикає окрему сутність збору; ідемпотентно; журнал `aud.StructureChange`; вимкнена не збирається — розклад знімається з планувальника; 404 `err.ECR-INT-0404.sourceEntity`) | 7 |
| `POST` | `/api/v1/sources/{id}/dry-run` | `Integration.Manage` (integ-pi-source-wizard lane 4: пробне читання по місяцях `yyyy-MM`, ≤ 12, місяць за Start у поясі майданчика; по одному місяцю, стеля 5000 подій на місяць; подій, суми Value, незіставлені Dimension; нічого не зберігає) | 7 |
| `GET` | `/api/v1/sources/{id}/stream-config` | `Integration.Manage` (integ-pi-source-wizard lane 5: поля потоку розрахунку з ролей колонок; без запису) | 7 |
| `POST` | `/api/v1/sources/{id}/collect` | `Integration.Manage` | 5 |
| `GET` | `/api/v1/sources/{id}/mapping/preview` | `Integration.Manage` | 5 |
| `GET` | `/api/v1/gas-composition/streams` | `GasComposition.View` (D-610: потоки зі зведенням версій, `canEdit`/`canImport`, стан разового імпорту FLERT) | 8 |
| `GET` | `/api/v1/gas-composition/components` | `GasComposition.View` (D-610: компоненти для редактора складу, з групою показу) | 8 |
| `GET` | `/api/v1/gas-composition/streams/{id}` | `GasComposition.View` (D-610: потік, кейси, версії з компонентами й замкненими періодами) | 8 |
| `POST` | `/api/v1/gas-composition/streams` | `GasComposition.Edit` (D-610: новий потік, Id = найбільший + 1) | 8 |
| `PUT` | `/api/v1/gas-composition/streams/{id}` | `GasComposition.Edit` (D-610: атрибути потоку; поля, які читають розрахунки, — лише без замкнених версій) | 8 |
| `DELETE` | `/api/v1/gas-composition/streams/{id}` | `GasComposition.Edit` (D-610: логічне видалення потоку з версіями; 409 — замкнено або є посилання) | 8 |
| `POST` | `/api/v1/gas-composition/streams/{id}/versions` | `GasComposition.Edit` (D-610: нова версія кейсу з 1-го числа місяця; версія, що містить дату, обрізається) | 8 |
| `PUT` | `/api/v1/gas-composition/streams/{id}/cases` | `GasComposition.Edit` (D-610: перейменування кейсу — усіх версій) | 8 |
| `PUT` | `/api/v1/gas-composition/versions/{versionId}` | `GasComposition.Edit` (D-610: значення і/або місяць версії; сусід тягнеться) | 8 |
| `DELETE` | `/api/v1/gas-composition/versions/{versionId}` | `GasComposition.Edit` (D-610: видалення версії; попередня продовжується) | 8 |
| `POST` | `/api/v1/gas-composition/import` | `GasComposition.Edit` + `Integration.Manage` (D-610: разовий імпорт FLERT лише в порожню базу; `202 JobAcceptedResponse`, 409 — дані вже є) | 8 |
| `GET` | `/api/v1/calc-subjects` | `Calculation.View` (integ-calc-subject: розрахунки без документа; `canRun`/`canApprove` у відповіді) | 5 |
| `POST` | `/api/v1/calc-subjects/{id}/inputs` | `Integration.Manage` і `Calculation.ManageSourceBinding` (integ-pi-source-wizard lane 5, «Add input from PI»: джерело потоку з ролей сутності, решта конфігурації без змін; колонки перевіряються як при зміні потоку) | 7 |
| `GET` | `/api/v1/calc-subjects/{id}/periods` | `Calculation.View` (стани періодів суб'єкта; 404 — невідомий суб'єкт) | 5 |
| `GET` | `/api/v1/calc-subjects/{id}/periods/{periodKey}/results` | `Calculation.View` (актуальні результати періоду, ≤ 5000 рядків, `truncated`) | 5 |
| `GET` | `/api/v1/calc-subjects/{id}/periods/{periodKey}/rejections` | `Calculation.View` (✎ sync-months-outside-project: rejected rows of the last finished run of the month, ≤ 1000, each with its reason — the missing source document or the rule) | 5 |
| `POST` | `/api/v1/calc-subjects/{id}/periods/{periodKey}/run` | `Calculation.Recalculate` (`202 JobAcceptedResponse`, злита задача `ICalcSubjectRunJob`; 409 — період погоджено) | 5 |
| `POST` | `/api/v1/calc-subjects/{id}/periods/{periodKey}/approve` | `Document.ApproveAny` (погодження періоду; 409 — уже погоджено або ще не пораховано) | 5 |
| `POST` | `/api/v1/calc-subjects/{id}/periods/{periodKey}/reopen` | `Calculation.ReopenSubjectPeriod` (✎ project-window §7.6: погоджений місяць знову відкритий; причина обов'язкова; 409 — не погоджено, немає проєкту-власника, вікно власника закрите або він в архіві) | 5 |
| `GET` | `/api/v1/calc-subjects/{id}/source-projects` | `Calculation.View` (✎ project-window, екран «рік → проєкт-джерело»: записи `calc.CalcSubjectSourceProject` розрахунку й `canManage`) | 5 |
| `GET` | `/api/v1/calc-subjects/{id}/source-projects/{year}/candidates` | `Integration.Manage` + `Calculation.ManageSourceBinding` (проєкти, які можна поставити на рік: видимі, не в архіві, цього року) | 5 |
| `PUT` | `/api/v1/calc-subjects/{id}/source-projects/{year}` | `Integration.Manage` + `Calculation.ManageSourceBinding` (додає запис року або заміняє проєкт; 422 — рік, проєкт; 409 — архів, погоджені місяці року; журнал `CalcSubjectSourceProject` / `Set`) | 5 |
| `DELETE` | `/api/v1/calc-subjects/{id}/source-projects/{year}` | `Integration.Manage` + `Calculation.ManageSourceBinding` (прибирає запис року; 409 — погоджені місяці року; журнал `CalcSubjectSourceProject` / `Remove`) | 5 |
| `GET` | `/api/v1/calc-subjects/export` | `Calculation.View` (integ-flert-ui: вивантаження «Flaring» у xlsx з `rpt.v_FlaringResults`, `periodKey` + необов'язковий `subjectId`; 404 — невідомий суб'єкт; 422 — більше 200 000 рядків; 429 — межа частоти `DocumentExportRateLimitPolicy`, кошик спільний з іншими вивантаженнями, AZ-7) | 5 |
| `GET` | `/api/v1/calc-subjects/{id}/stream` | `Calculation.View` (integ-calc-pi-1: конфігурація потоку з PI; 404 — не потік; ✎ SRC-4/AZ-4: `query` і `queryOverridden` — лише з `Integration.View` чи `Integration.Manage`, інакше `null`/`false`) | 5 |
| `POST` | `/api/v1/calc-subjects/streams` | `Integration.Manage` + `Calculation.ManageSourceBinding` (✎ SRC-4/AZ-4: потік прив'язує джерело до розрахунку — методологія/правила/проєкти, синк ставить перерахунки; створення потоку; колонки перевіряються на 20 рядках вʼюхи; 409 — код зайнятий; 422 — конфігурація неправильна, зокрема `scheduleCron` частіший за раз на 5 хв — SRC-5) | 5 |
| `PUT` | `/api/v1/calc-subjects/{id}/stream` | `Integration.Manage` + `Calculation.ManageSourceBinding` (зміна потоку цілком; розклад синку переставляється; правила 422 — як `POST .../streams`) | 5 |
| `POST` | `/api/v1/calc-subjects/{id}/sync` | `Integration.Manage` + `Calculation.ManageSourceBinding` (`202 JobAcceptedResponse`, злита задача `ICalcSubjectSyncJob`) | 5 |
| `GET` | `/api/v1/calc-subjects/{id}/sync-state` | `Calculation.View` (стан синку: діапазон з проєктів, водяний знак, лічильники запобіжників) | 5 |
| `GET` | `/api/v1/calc-subjects/{id}/pipeline` | `Calculation.View` (ланцюг стану: джерело → рядки → по проєктах → поза проєктами → періоди → результати) | 5 |
| `GET` | `/api/v1/sources/{id}/views/{name}/preview` | `Integration.Manage` (integ-calc-pi-1: перші 20 рядків вʼюхи за вікно часу; ✎ SRC-6: межа ≥ 30 с і стеля одночасних читань — спільна з майстром `objects/*`, 4 на процес і 2 на користувача; `503 ECR-INT-0503` `streamPreviewBusy`/`streamPreviewTimeout` — так само перевірка запиту в `POST .../streams`/`PUT .../stream`) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/tags` | `Integration.View` (або `Integration.Manage`; D-463: теги сутності — поля мапінгів, без мапінгів — шлях сутності) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/points` | `Integration.View` (або `Integration.Manage`; D-463: `path` 1..400, вікно `fromUtc`/`toUtc` ≤ 400 діб, типово 7 діб; keyset за міткою часу, новіші першими; `limit` 1..500, типово 100) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/series` | `Integration.View` (або `Integration.Manage`; D-463: ≤ `buckets` (1..2000, типово 500) кошиків мін/макс/середнє на все вікно, згортка в SQL) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/coverage` | `Integration.View` (або `Integration.Manage`; D-463: злиті покриті інтервали, прогалини вікна, останній прогін і останній успіх) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/export.csv` | `Integration.View` (або `Integration.Manage`; D-463: потоком, стеля `Integration:RawDataExportMaxRows` (100 000) — понад неї `422 auditExportTooLarge` до першого байта; подія безпеки `PiRawDataExported` без значень) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/events/maps` | `Integration.View` (або `Integration.Manage`; D-465: мапінги подій сутності-шаблону (документ — лише якщо читач його бачить: інакше `documentVisible=false` без `documentId`/`documentKey`), `hasMonthColumnFields`, періоди проєктів, що перетинають вікно ≤ 400 діб) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/events` | `Integration.View` (або `Integration.Manage`; D-465: зв'язки ОДНОГО мапінгу (`mapId`, типово перший) за вікном початку ≤ 400 діб, keyset (початок, Id), новіші першими, `limit` 1..200 (типово 50), фільтри `status[]`, `element` (префікс), `name` (містить, ≤ 200); кожна подія — значення атрибутів за останнім прочитанням синку, «що записав би синк», комірка (лише видимого документа й колонки), `comparison`/`reason`; чужий `mapId` — 404) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/events/removed` | `Integration.View` (або `Integration.Manage`; D-465: журнал `aud.StructureChange` `SourceEventRowRemoved` сутності за вікном моменту видалення, ≤ 200 записів, без значень комірок; рядок — лише видимого документа) | 5 |
| `GET` | `/api/v1/sources/{id}/raw-data/events/export.csv` | `Integration.View` (або `Integration.Manage`; D-465: «подія × поле мапінгу» потоком, ті самі фільтри; стеля `Integration:RawDataExportMaxRows` → `422 auditExportTooLarge` до першого байта; захист від формул; подія безпеки `PiEventDataExported` без значень; комірки невидимого документа — порожні) | 5 |
| `GET` | `/api/v1/collection-schedules` | `Integration.EditSchedule` | 7 |
| `POST` | `/api/v1/collection-schedules` | `Integration.EditSchedule` | 7 |
| `PUT` | `/api/v1/collection-schedules/{id}` | `Integration.EditSchedule` | 7 |
| `DELETE` | `/api/v1/collection-schedules/{id}` | `Integration.EditSchedule` | 7 |
| `GET` | `/api/v1/collection-runs` | `Integration.View` | 7 |
| `GET` | `/api/v1/collection-runs/{id}` | `Integration.View` | 7 |
| `GET` | `/api/v1/collection-runs/coverage-events` | `Integration.View` | 7 |
| `GET` | `/api/v1/data-sources` | `Integration.View` | 7 |
| `POST` | `/api/v1/data-sources` | `Integration.Manage` (✎ SRC-1, 12.2026: адреса PiSqlClient — рівно одна ціль ODBC: `Driver={PI SQL Client}` або ім'я з `PiSqlClient:AllowedDrivers`, `DSN=` — лише з `PiSqlClient:AllowedDsns`; заборонені ключі SqlClient і `DBQ`/`DefaultDir` → `422 dataSourceEndpointSqlForbiddenOption`; інший драйвер/DSN → `422 err.ECR-REQ-0422.dataSourceEndpointDriverNotAllowed`; те саме при з'єднанні — `503 err.ECR-INT-0503.endpointDriverNotAllowed`) | 7 |
| `PUT` | `/api/v1/data-sources/{id}` | `Integration.Manage` (правила адреси — як `POST`) | 7 |
| `GET` | `/api/v1/data-sources/{id}/delete-impact` | `Integration.Manage` (integ-source-delete-cascade: наслідки видалення — групи, лічильники рядків, блоки, що йде зараз; `ETag` = версія; `impactHash`) | 7 |
| `DELETE` | `/api/v1/data-sources/{id}` | `Integration.Manage` (+ `Calculation.ManageSourceBinding`, якщо тягне потоки; тіло `SourceDeleteRequest` — назва точно, причина, `impactHash`; `If-Match`; `202 SourceDeleteAccepted` — м'яке видалення в кошик, стирання після `Sources:DeleteRetentionDays`; блок `409` — погоджене/архів/STREAMVALUE/`deleteBusy`) | 7 |
| `POST` | `/api/v1/data-sources/{id}/restore` | `Integration.Manage` (у межах утримання; `409 sourceRestoreExpired`) | 7 |
| `GET` | `/api/v1/sources/{id}/delete-impact` | `Integration.Manage` (як для з'єднання; сутність з підлеглими) | 7 |
| `DELETE` | `/api/v1/sources/{id}` | `Integration.Manage` (як для з'єднання) | 7 |
| `POST` | `/api/v1/sources/{id}/restore` | `Integration.Manage` (батько в кошику — `409 sourceRestoreParentDeleted`) | 7 |
| `GET` | `/api/v1/calc-subjects/{id}/delete-impact` | `Integration.Manage` (+ `Calculation.ManageSourceBinding`) | 7 |
| `DELETE` | `/api/v1/calc-subjects/{id}` | `Integration.Manage` (+ `Calculation.ManageSourceBinding`; як для з'єднання) | 7 |
| `POST` | `/api/v1/calc-subjects/{id}/restore` | `Integration.Manage` (+ `Calculation.ManageSourceBinding`) | 7 |
| `GET` | `/api/v1/source-deletions` | `Integration.Manage` (кошик: останні 200 записів, `canRestore`) | 7 |
| `POST` | `/api/v1/data-sources/{id}/test` | `Integration.Manage` | 7 |
| `POST` | `/api/v1/data-sources/test-connection` | `Integration.Manage` (P-1126-SRCCRED §13.1: перевірка з незбережених значень форми, лише PiSqlClient/Sql; пароль з тіла або збережений за `sourceId` при тій самій цілі й логіні; 5/хв на користувача → `429 tooManySourceTests`, 3 відмови входу поспіль → пауза цілі 15 хв `429 sourceTestTargetPaused`; нічого не зберігає) | 7 |
| `GET` | `/api/v1/data-sources/{id}/catalog` | `Integration.Manage` | 7 |
| `GET` | `/api/v1/data-sources/{id}/objects/columns` | `Integration.Manage` (integ-pi-source-wizard: колонки вʼюхи `[Master].[Category]` чи табличної функції RTQP — `?kind=` (`TemplateView` або `TableFunction`) і `&name=`; тип, порожність, підказана роль `SourceColumnRole`; вʼюхи немає — `422 sourceViewMissing`; межа `Integration:CatalogTimeoutSeconds`, PI мовчить — `503`) | 7 |
| `POST` | `/api/v1/data-sources/{id}/objects/preview` | `Integration.Manage` (integ-pi-source-wizard: перші 1–100 рядків (типово 5) вʼюхи від найновішого за колонкою ролі Start або власного запиту RTQP — один `SELECT`, `@PeriodStart`/`@PeriodEnd` параметрами, типово останній 31 день; нічого не зберігає; межа ≥ 30 с; ✎ SRC-6: понад 2 одночасні читання одного користувача — `503 catalogUnavailable`) | 7 |
| `GET` | `/api/v1/data-sources/{id}/objects/element-paths` | `Integration.Manage` (✎ all1217-pi-data-flow: `?elementId=` — усі повні шляхи ієрархії AF елемента (`[Master].[Element].[ElementHierarchy]`, перевизначення `PiSqlClient:[код:]ElementPathsQuery`), спершу найглибший, до 20; імена елементів в AF повторюються — шлях їх розрізняє; лише читання) | 7 |
| `POST` | `/api/v1/data-sources/{id}/probe` | `Integration.Manage` | 7 |
| `POST` | `/api/v1/data-sources/{id}/entities/reclassify` | `Integration.Manage` (D-597, AC-R: перекласифікація наявних сутностей збору за видами; `?apply=false` — лише звіт, `true` — запис однією транзакцією з журналом; нових рядків не створює; `?revert=true` — зворотна дія: усі класифіковані рядки знову `Element` без власника, зайнята пара — `conflict`; неоднозначне ім'я — і шаблон, і елемент `x` — лишає код «x, атрибут y» елементом з `conflict`) | 7 |
| `POST` | `/api/v1/data-sources/{id}/entities/element-ids` | `Integration.Manage` (✎ all1217-pi-data-flow: звірка ID елементів AF сутностей `Element`/`Attribute` — імена AF не унікальні, збір читає за `ext.SourceEntity.ExternalElementId`; `?apply=false` — лише звіт; правила: `?element=<ID>` → `token`, одне ім'я → `unique`, кілька → `Ambiguous` з кандидатами (ID + шляхи) БЕЗ вгадування, нуль → `NotFound`, каталог не відповів → без змін; запит `PiSqlClient:[код:]ElementsByNameQuery` над `[Master].[Element].[ElementHierarchy]`; збір сутності `Ambiguous` відмовляє `ECR-INT-0422` `elementAmbiguous`) | 7 |
| `POST` | `/api/v1/entity-field-maps` | `Integration.Manage` | 5 |
| `POST` | `/api/v1/entity-field-maps/{id}/pause` | `Integration.Manage` | 5 |
| `POST` | `/api/v1/entity-field-maps/{id}/resume` | `Integration.Manage` | 5 |
| `POST` | `/api/v1/entity-field-maps/{id}/accept-unit-change` | `Integration.Manage` | 5 |
| `DELETE` | `/api/v1/entity-field-maps/{id}` | `Integration.Manage` | 5 |
| `GET` | `/api/v1/data-sources/{id}/event-templates` | `Integration.View` | 7 |
| `POST` | `/api/v1/data-sources/{id}/probe-events` | `Integration.Manage` | 7 |
| `GET` | `/api/v1/sources/{id}/source-events` | — (`Read` на документ мапінгу) | 7 |
| `POST` | `/api/v1/sources/{id}/source-events/sync` | `Integration.Manage` | 7 |
| `GET` | `/api/v1/source-event-maps` | `Integration.View` | 7 |
| `GET` | `/api/v1/source-event-maps/{id}` | `Integration.View` | 7 |
| `POST` | `/api/v1/source-event-maps` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/source-event-maps/{id}` | `Integration.Manage` | 7 |
| `DELETE` | `/api/v1/source-event-maps/{id}` | `Integration.Manage` | 7 |
| `GET` | `/api/v1/row-window-maps` | `Integration.View` | 7 |
| `GET` | `/api/v1/row-window-maps/{id}` | `Integration.View` | 7 |
| `POST` | `/api/v1/row-window-maps` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/row-window-maps/{id}` | `Integration.Manage` | 7 |
| `DELETE` | `/api/v1/row-window-maps/{id}` | `Integration.Manage` | 7 |
| `GET` | `/api/v1/tables/{tableDefId}/cell-bindings` | `Integration.View` | 7 |
| `GET` | `/api/v1/tables/{tableDefId}/cell-binding-support` | `Integration.View` | 7 |
| `POST` | `/api/v1/cell-bindings` | `Integration.Manage` | 7 |
| `PUT` | `/api/v1/cell-bindings/{id}` | `Integration.Manage` | 7 |
| `DELETE` | `/api/v1/cell-bindings/{id}` | `Integration.Manage` | 7 |
| `POST` | `/api/v1/cell-bindings/window-preview` | `Integration.View` | 7 |
| `POST` | `/api/v1/cell-bindings/convert-legacy` | `Integration.Manage` | 7 |
| `GET` | `/api/v1/campaign/documents` | `Report.ViewCampaign` | 5 |
| — | ~~`/api/v1/reports*`~~ (описи звітів, зрізи: перелік, побудова, перевірка, рядки, XLSX) | ✎ 2026-11-24, `D-609` (P-1124-3): прибрано разом із конструктором звітів; звітність — SSRS над сирим шаром `rpt.*` | — |
| `GET` | `/api/v1/languages` | — (будь-який автентифікований) | 3 |
| `GET` | `/api/v1/public/bootstrap` | — (анонімний) | 7 |
| `POST` | `/api/v1/csp-report` | — (анонімний; приймач звітів CSP від браузера, S14) | 7 |
| `GET` | `/api/v1/ui-strings/{lang}?scope=public` | — (анонімний) | 3 |
| `GET` | `/api/v1/ui-strings/{lang}?scope=private` | — (будь-який автентифікований) | 3 |
| `PUT` | `/api/v1/ui-strings/{lang}/{key}` | `System.ManageLocalization` | 3 |
| `GET` | `/api/v1/ui-strings/coverage` | `System.ManageLocalization` | 7 |
| `GET` | `/api/v1/ui-strings?lang=&missingOnly=` | `System.ManageLocalization` | 7 |
| `GET` | `/api/v1/ui-strings/export.csv?lang=` | `System.ManageLocalization` | 7 |
| `POST` | `/api/v1/ui-strings/import?lang=&dryRun=` | `System.ManageLocalization` | 7 |
| `POST` | `/api/v1/security/simulation` | `Security.Simulate` | 3 |
| `DELETE` | `/api/v1/security/simulation` | — (власний сеанс) | 3 |
| `GET` | `/api/v1/security/my-groups` | — (власний сеанс) | 3 |
| `GET` | `/api/v1/security/users/{id}/groups` | `Security.ManageUsers` | 3 |
| `GET` | `/api/v1/security/users/{id}/effective-access` | `Security.ManageUsers` | 6 |
| `GET` | `/api/v1/security/group-assignments` | `Security.ManageUsers` | 3 |
| `POST` | `/api/v1/security/group-assignments` | `Security.ManageUsers` | 3 |
| `DELETE` | `/api/v1/security/group-assignments/{id}` | `Security.ManageUsers` | 3 |
| `GET` | `/api/v1/notifications/channels` | `System.ManageNotifications` | 7 |
| `POST` | `/api/v1/notifications/channels` | `System.ManageNotifications` | 7 |
| `PUT` | `/api/v1/notifications/channels/{id}` | `System.ManageNotifications` | 7 |
| `DELETE` | `/api/v1/notifications/channels/{id}` | `System.ManageNotifications` | 7 |
| `PUT` | `/api/v1/notifications/channels/{id}/secret` | `System.ManageNotifications` | 7 |
| `POST` | `/api/v1/notifications/channels/{id}/test` | `System.ManageNotifications` | 7 |
| `GET` | `/api/v1/notifications/smtp` | `System.ManageNotifications` | 7 |
| `PUT` | `/api/v1/notifications/smtp` | `System.ManageNotifications` | 7 |
| `POST` | `/api/v1/notifications/smtp/test` | `System.ManageNotifications` | 7 |
| `GET` | `/api/v1/notifications/rules` | `System.ManageNotifications` | 7 |
| `PUT` | `/api/v1/notifications/rules` | `System.ManageNotifications` | 7 |
| `GET` | `/api/v1/notifications/deliveries` | `System.ManageNotifications` | 7 |
| `POST` | `/api/v1/auth/change-password` | — (власний пароль) | 3 |
| `GET` | `/api/v1/registries/{code}/entries/{id}?accessDocumentId=` | `Registry.View`; з `accessDocumentId` — і з ролі на проєкт документа, тоді без значень полів | 4 |
| `GET` | `/api/v1/registries/{code}/entries/names?ids=&accessDocumentId=` | як `…/entries/{id}`; назви до 200 записів одним запитом, без значень полів; чого немає або не видно, того немає у відповіді | 4 |
| `POST` | `/api/v1/registries/{code}/entries/{id}/validity` | `Registry.EditData` | 4 |
| `DELETE` | `/api/v1/registries/{code}/entries/{id}` | `Registry.EditData` | 4 |
| `GET` | `/api/v1/registries/by-id/{id}` | `Registry.View` або грант `Read` на довідник | 8 |
| `GET` | `/api/v1/registries/{code}/definition` | `Registry.View` | 8 |
| `PUT` | `/api/v1/registries/{code}/definition` | `Registry.EditDefinition` + `Registry.Publish` | 8 |
| `GET` | `/api/v1/registries/{code}/definition/draft` | `Registry.View` | 8 |
| `PUT` | `/api/v1/registries/{code}/definition/draft` | `Registry.EditDefinition` | 8 |
| `DELETE` | `/api/v1/registries/{code}/definition/draft` | `Registry.EditDefinition` | 8 |
| `POST` | `/api/v1/registries/{code}/definition/publish` | `Registry.Publish` | 8 |
| `GET` | `/api/v1/registries/{code}/history` | `Registry.View` | 8 |
| `GET` | `/api/v1/registries/{code}/usage` | `Registry.EditDefinition` | 8 |
| `GET` | `/api/v1/registries/archived` | `Registry.Delete` (✎ 29.11) | 8 |
| `GET` | `/api/v1/registries/{code}/deletion-preview` | `Registry.Delete` (✎ 29.11) | 8 |
| `POST` | `/api/v1/registries/{code}/archive` | `Registry.Delete` (✎ 29.11) | 8 |
| `POST` | `/api/v1/registries/{code}/restore` | `Registry.Delete` (✎ 29.11) | 8 |
| `POST` | `/api/v1/registries/{code}/purge` | `Registry.Delete` (✎ 29.11) | 8 |
| `GET` | `/api/v1/registries/{code}/entries/{entryId}/usage` | `Registry.EditDefinition` (+ `Document.View` у проєкті документа: чужі документи не рахуються) | 8 |
| `GET` | `/api/v1/registries/{code}/impact` | `Registry.View` + `Calculation.View` | 8 |
| `POST` | `/api/v1/registries/{code}/recalculate-impacted` | `Calculation.Recalculate` | 8 |
| `POST` | `/api/v1/registries/{code}/entries/import?dryRun=` | `Registry.EditData` | 8 |
| `POST` | `/api/v1/registries` | `Registry.EditDefinition` | 8 |
| `POST` | `/api/v1/registries/{code}/keys/check` | `Registry.EditDefinition` | 8 |
| `GET` | `/api/v1/registries/{code}/fields/{fieldCode}/usage` | `Registry.EditDefinition` | 8 |
| `GET` | `/api/v1/registries/{code}/value-readers?field=` | `Registry.EditData` або грант `Write` на довідник (назви читачів - лише з `Registry.EditDefinition`) | 8 |
| `POST` | `/api/v1/registries/{code}/fields/{fieldCode}/retire` | `Registry.EditDefinition` + `Registry.Publish` | 8 |
| `POST` | `/api/v1/registries/{code}/fields/{fieldCode}/bring-back` | `Registry.EditDefinition` + `Registry.Publish` | 8 |
| `GET` | `/api/v1/registries/{code}/rows?asOf=&asOfUtc=&parentEntryId=&id=&q=&cursor=&limit=` | `Registry.View` | 8 |
| `POST` | `/api/v1/registries/{code}/entries/batch?dryRun=` | `Registry.EditData` | 8 |
| `GET` | `/api/v1/registries/{code}/entries/{id}/history?cursor=&limit=` | `Registry.View` | 8 |
| `GET` | `/api/v1/registries/{code}/export?format=&asOf=` | `Registry.View` | 8 |
| `GET` | `/api/v1/registries/{code}/hierarchy` | `Registry.View` або грант `Read` на довідник | 8 |
| `PUT` | `/api/v1/registries/{code}/hierarchy` | `Registry.EditDefinition` або грант `Write` на довідник | 8 |
| `GET` | `/api/v1/registries/{code}/tree?asOf=&includeRetired=&q=` | `Registry.View` або грант `Read` на довідник | 8 |
| `GET` | `/api/v1/registries/system-codes` | — (будь-який автентифікований; ✎ no-hardcode PR9a: роль системного довідника → код) | 8 |
| `POST` | `/api/v1/registries/{code}/entries/{id}/move` | `Registry.EditData` або грант `Write` на довідник | 8 |
| `POST` | `/api/v1/registries/{code}/entries/{id}/retire` | `Registry.EditData` або грант `Write` на довідник | 8 |
| `POST` | `/api/v1/registries/{code}/entries/{id}/unretire` | `Registry.EditData` або грант `Write` на довідник | 8 |
| `DELETE` | `/api/v1/registries/{code}/entries/{id}/purge` | `Registry.EditData` або грант `Write` на довідник | 8 |
| `GET` | `/api/v1/registries/{code}/entries/{id}/references` | `Registry.View` або грант `Read` на довідник; дозволи — лише з реєстрів шапки, які читач бачить (S-5, C4) | 8 |
| `POST` | `/api/v1/nae-tree/af-import` | `Registry.EditDefinition` + `Registry.EditData` | 8 |
| `POST` | `/api/v1/nae-tree/roots` | `Registry.EditData`; +`Registry.EditDefinition` і `Registry.Publish`, коли довідник створюється | 8 |
| `POST` | `/api/v1/nae-tree/seed-roots` | `Registry.EditData`; +`Registry.EditDefinition` і `Registry.Publish`, коли довідник створюється | 8 |
| `GET` | `/api/v1/nae-tree/import/template` | `Registry.View` | 8 |
| `POST` | `/api/v1/nae-tree/import/analyse` | `Registry.EditData` | 8 |
| `POST` | `/api/v1/nae-tree/import/preview` | `Registry.EditData` | 8 |
| `POST` | `/api/v1/nae-tree/import/apply` | `Registry.EditData`; +`Registry.EditDefinition` і `Registry.Publish`, коли довідник створюється | 8 |
| `POST` | `/api/v1/air-limits/provision` | `Permit.EditType` + `Permit.PublishType` | 8 |
| `GET` | `/api/v1/air-limits/import-profiles` | `Registry.View` | 8 |
| `GET` | `/api/v1/air-limits/import-profiles/{code}` | `Registry.View` | 8 |
| `PUT` | `/api/v1/air-limits/import-profiles/{code}` | `Registry.EditDefinition` | 8 |
| `DELETE` | `/api/v1/air-limits/import-profiles/{code}?rowVersion=` | `Registry.EditDefinition` | 8 |
| `POST` | `/api/v1/air-limits/import/analyse` | `Registry.EditData` | 8 |
| `POST` | `/api/v1/permits/{permitId}/air-limits/import/preview` | `Registry.EditData` + грант `Write` на таблиці дозволу | 8 |
| `POST` | `/api/v1/permits/{permitId}/air-limits/import/apply` | `Registry.EditData` + грант `Write` на таблиці дозволу | 8 |
| `GET` | `/api/v1/permits/{permitId}/air-limits` | `Registry.View` або грант `Read` на реєстр шапки | 8 |
| `GET` | `/api/v1/air-limits/scope-codes` | `Registry.View` | 8 |
| `GET` | `/api/v1/air-limits/scope-fields` | `Registry.View` | 8 |
| `GET` | `/api/v1/permit-tables/{code}/import-mapping` | `Registry.View` або грант `Read` на таблицю | 8 |
| `PUT` | `/api/v1/permit-tables/{code}/import-mapping` | `Permit.EditType` | 8 |
| `POST` | `/api/v1/permit-tables/{code}/import/lookups` | `Registry.View` або грант `Read` на таблицю | 8 |
| `POST` | `/api/v1/permit-tables/{code}/import/workbook` | `Registry.EditData` або грант `Write` на таблицю | 8 |

Вставка/імпорт рядків таблиці дозволу (людина 06.11, зіставлення стовпців): `…/import-mapping` - збережене СПІЛЬНЕ зіставлення «нормалізований заголовок файлу → код стовпця» (профіль `PASTE_DEFAULT` у `cfg.RegistryImportProfile` реєстру таблиці; `PUT` з `If-Match` = `rowVersion`, чужа зміна - `409 ECR-REG-0409 importMappingChanged`); `…/import/lookups` - значення стовпців-посилань за КОДОМ або НАЗВОЮ будь-якою мовою (2+ записи - `ambiguous`, НАЕ - лише джерела `SRC`, інакше `notSource`) і Region/Area, виведені з предків джерела в дереві НАЕ (`AirScopeMatcher`, лише однозначний збіг); `…/import/workbook` - аркуш `.xlsx` (до 5 МБ) текстом із переліком аркушів, нічого не пишеться. Рядки пишуться, як і раніше, `entries/batch`. Порт `IPermitImportWorkbook` - аркуш `.xlsx` як текст за `XlsxSafetyGate` (адаптер Excel).

Порт NAE N3: `IRegistryImportProfileStore` - збережені профілі імпорту таблиці `AIR_SOURCES` (`cfg.RegistryImportProfile`): список, пошук за кодом, додавання, перевірка `RowVersion` для `PUT …/import-profiles/{code}`.
| `GET` | `/api/v1/permit-types?category=&status=&q=&limit=&cursor=` | `Registry.View` | 8 |
| `GET` | `/api/v1/permit-types/{code}` | `Registry.View` | 8 |
| `GET` | `/api/v1/permit-types/{code}/usage` | `Registry.View` | 8 |
| `POST` | `/api/v1/permit-types` | `Permit.EditType` | 8 |
| `PUT` | `/api/v1/permit-types/{code}` | `Permit.EditType` | 8 |
| `DELETE` | `/api/v1/permit-types/{code}` | `Permit.EditType` | 8 |
| `POST` | `/api/v1/permit-types/{code}/publish` | `Permit.PublishType` | 8 |
| `POST` | `/api/v1/permit-types/{code}/new-version` | `Permit.EditType` | 8 |
| `GET` | `/api/v1/permit-groups` | `Registry.View` | 8 |
| `GET` | `/api/v1/permit-groups/{code}` | `Registry.View` | 8 |
| `POST` | `/api/v1/permit-groups` | `Permit.EditType` | 8 |
| `PUT` | `/api/v1/permit-groups/{code}` | `Permit.EditType` | 8 |
| `PUT` | `/api/v1/permit-groups/{code}/types` | `Permit.EditType` | 8 |
| `DELETE` | `/api/v1/permit-groups/{code}` | `Permit.EditType` | 8 |
| `GET` | `/api/v1/permit-lists` | `Registry.View` | 8 |
| `GET` | `/api/v1/permit-lists/{key}` | `Registry.View` | 8 |
| `PUT` | `/api/v1/permit-lists/{key}/items` | `Registry.EditData` (спільний довідник) або `Permit.EditType` («лише для типу») | 8 |
| `GET` | `/api/v1/template-versions/{id}/permit-bindings` | `Template.View` | 7 |
| `GET` | `/api/v1/template-versions/{id}/permit-bindings/{code}` | `Template.View` | 7 |
| `PUT` | `/api/v1/template-versions/{id}/permit-bindings/{code}` | `Template.Edit` | 7 |
| `DELETE` | `/api/v1/template-versions/{id}/permit-bindings/{code}` | `Template.Edit` | 7 |
| `GET` | `/api/v1/template-versions/{id}/permit-bindings/{code}/preview?documentId=&periodKey=&facilityName=&periodEnd=&permitEntryId=` | `Template.View` (+ `Document.View` з `documentId`); фактичні комірки — лише таблиці/колонки в межах читання (S6, D-214), приховані колонки не накладаються (S-1); колонка таблиці «місяці в колонках» з іншим власником — лише коли область ролі містить період власника, як у зрізі (B44, Q-17) | 7 |
| `POST` | `/api/v1/documents/{documentId}/permit-bindings/{code}/refresh?periodKey=` | — (через `IAccessDecisionService`, як `POST …/rows`) | 7 |
| `GET` | `/api/v1/permits?type=&status=&q=&asOf=&limit=&cursor=` | `Registry.View` | 8 |
| `POST` | `/api/v1/permits` | `Registry.EditData` | 8 |
| `GET` | `/api/v1/permits/{id}?asOf=` | `Registry.View` | 8 |
| `GET` | `/api/v1/permits/{id}/usages?periodKey=&limit=` | `Registry.View` (+ `Document.View` у проєкті документа: чужі документи не рахуються); комірки поза межами читання документа (S6, D-214) не віддаються, `linkCount` зменшується на сховані з поточної сторінки (S-4). ✎ 2026-11-14 (B56): `documentCount` — різні ДОКУМЕНТИ з дозволом у шапці, комірці або в історії дозволів (`doc.PermitSegment`, `doc.CellPermitPart`), документ рахується один раз, хоч би скільки в ньому місць чи сегментів; нове поле `historyDocumentCount` (int, додаткове) — скільки з них мають дозвіл в історії (у `linkCount` не входять). ✎ 2026-11-15 (B128c, додатково): записи історії перелічуються в `items` новим видом `kind = "history"` з новим полем `validFrom` (date, `null` для `header`/`cell`): сегмент поля шапки (`tableCode = null`), сегмент рядка (`periodKey = null`) або частина поділеного місяця (свій `periodKey`); нове поле `historyLinkCount` (int) — скільки записів історії під тими самими правилами; `truncated` і `limit` рахують їх разом із полями й комірками; запис історії рядка схований так само, як комірка (S-4: колонка в межах читання хоч в одному з періодів — для частини місяця її період, для сегмента рядка — періоди, де рядок живий і сегмент чинний, з фільтром — період фільтра), запис поля шапки — як шапка; клієнт, що не знає виду `history`, може його пропустити; логічно видалені рядки не рахуються й через історію (сегмент рядка чи частина без живого рядка — не використання); частина 1 поділеного місяця несе базовий дозвіл комірки, тож `historyDocumentCount` — «є в історії», а не «лише в історії»; фільтр періоду для сегментів — документ має таблиці в періоді І `ValidFrom` ≤ кінець періоду (`Period.PeriodEnd` проєкту) І (для сегмента рядка) рядок живий САМЕ в цьому періоді, як комірки — і сегмент чинний бодай частково в періоді: немає наступного сегмента тієї ж цілі (шапка — документ + поле; рядок — документ + таблиця + копія аркуша + ключ + колонка) з `ValidFrom` ≤ початок періоду (B128); без фільтра — рядок живий бодай в одному періоді, у якому сегмент чинний (B128c: лічильники рахують рівно ті записи, що й перелік; так само `usedInDocumentCount` і C-13); частина місяця — за періодом частини й рядком саме її місяця; рядок копії аркуша з тим самим ключем не оживляє ціль оригіналу. Те саме правило живих рядків — у «де використовується» запису довідника (C-13). Те саме правило документів — у `usedInDocumentCount` переліку дозволів і типів (`GET /permits`, `GET /permit-types`, `GET /permit-types/{code}/usage`). ✎ 2026-11-15 (B136, додатково): нове поле item `linkPeriodKey` (int, nullable) — лише для `history` рядка: період, який відкриває посилання на місце, — найраніший з періодів, де рядок живий, запис чинний І колонку цьому читачу видно (частина місяця — її місяць; з фільтром — період фільтра); для `header`, `cell` та історії поля шапки — `null`. Клієнт бере його для посилання на сегмент рядка (фільтр періоду вкладки має пріоритет), а не місяць `validFrom`, який обмеженому читачеві може бути недоступний | 8 |
| `PUT` | `/api/v1/permits/{id}` | `Registry.EditData` | 8 |
| `DELETE` | `/api/v1/permits/{id}` | `Registry.EditData` | 8 |
| `POST` | `/api/v1/permits/{id}/activate` | `Registry.EditData` | 8 |
| `POST` | `/api/v1/permits/{id}/end` | `Registry.EditData` | 8 |
| `POST` | `/api/v1/permits/{id}/renew` | `Registry.EditData` | 8 |
| `GET` | `/api/v1/search` | — (кожен тип під правом свого переліку й грантами проєкту) | 8 |
| `GET` | `/api/v1/registries/{code}/external-keys?entryId=&dataSourceId=&cursor=&limit=` | `Registry.View` | 8 |
| `POST` | `/api/v1/registries/{code}/external-keys` | `Registry.EditData` | 8 |
| `DELETE` | `/api/v1/registries/{code}/external-keys/{id}` | `Registry.EditData` | 8 |

> ✎ 2026-11-02 (методології, похідні аргументи + перелік категорій; lane `integ-methodology`). **Формула:**
> список аргументів більше не вводиться. Необов'язковий аргумент пишеться у виразі маркером упритул за іменем —
> `@Land_Measure_RunningHours?` (лише діалект методологій; тернарний оператор над голим аргументом — з пробілом,
> `@A ? 1 : 2`). Відповіді `GET …/formulas` і `PUT …/formulas/{code}` несуть похідний `argumentsCsv`
> (`@A?;CST.K;!F`, лише читання) і структурований `arguments[]` (`kind` = `Argument`/`Constant`/`Formula`, `name`,
> `isOptional`, `text`). Поле запиту `argumentsCsv` — **застаріле, приймається один реліз**: з нього беруться лише
> маркери `Name?` і переносяться у вираз, решта ігнорується. Рантайм не змінено: маркери читаються з похідного
> `ArgumentsCsv` і об'єднуються по версії (`OptionalArguments`). Старі списки вирівнює крок старту
> `MethodologyArgumentsBackfill` (звіт — у журнал старту). **Категорії:** `GET …/categories` → `[{ id, code,
> description, ordinal, isRetired, constantCount }]`; `PUT …/categories/{code}` з тілом `{ description?, ordinal?,
> isRetired? }` створює або змінює (код не перейменовується); `DELETE` — лише невживаної. Категорія константи
> (`PUT …/constants/{code}`) — з переліку або порожня (= спільна). `GET …/constants` приймає `category` (повторюваний),
> `shared`, `code`, `substanceEntryId`, `sort` (`Code`/`Category`/`ValidFrom`), `desc`; рядок несе
> `substanceEntryId`. Публікація попереджає (`publish.warning.categoryRuleLiteralNoCategory`) про літерал, який
> правило категорії може повернути, без категорії в переліку.

> ✎ 2026-10-22 (Permits PRMG, групи типів дозволів): група («Вода» = `WATER_DISCHARGE` + `WATER_INTAKE` + `WATER_GENERAL`) є ціллю Lookup колонки шаблону чи поля шапки. Ціль зберігається як `LookupRegistryDefId` ПРИХОВАНОГО реєстру `PRMG_<код>` (без полів і записів; префікс зарезервований); значення в комірці — id запису реєстру шапки `PRM_<TYPE>` типу зі складу групи. `GET /permit-groups` → `PermitGroupDto[]` (`code`, `nameL10n`, `descriptionL10n`, `isActive`, `registryCode`, `registryDefId`, `types[]`, `usedInColumns`, `usedInTemplates`, `rowVersion`, `updatedAt`); `POST` створює групу разом із реєстром (склад необов'язковий), `PUT {code}` змінює назву, опис і `isActive` (деактивація; `rowVersion` обов'язковий, `409 ECR-PRM-4099`), `PUT {code}/types` замінює склад цілком — коди ОПУБЛІКОВАНИХ типів у порядку показу (`422 ECR-PRM-0422`, `messageKey` `permitGroupMemberUnknown`/`permitGroupMemberNotPublished`/`permitGroupMemberDuplicate`; тип може бути в кількох групах), `DELETE {code}` лише для невикористаної групи (`409 ECR-PRM-4098` — тоді лише деактивація). Інші `422 ECR-PRM-0422`: `permitGroupNameRequired`, `permitGroupCodeInvalid` (код ≤ 59 символів), `permitGroupTextTooLong`. Права: читання `Registry.View` (+ заборона S18 на реєстр групи → `404 ECR-PRM-0405`), зміна `Permit.EditType`. Склад змінюється ЛИШЕ через `PUT {code}/types`. `RegistryDefDto` (`GET /registries`) отримав `descriptionL10n` (опис групи; для решти `null`) і `kind` (`Dictionary` / `PermitHeader` / `PermitGroup`) — вид цілі визначає сервер, клієнт не розпізнає його за префіксом коду; ту саму ознаку віддає `GET /registries/{code}/definition` (опція «unlisted» для цілі поза переліком). `GET /registries?includePermitHeaders=true` додатково віддає групи (без прапора їх немає). `RegistryEntryDto` отримав `typeCode` і `typeName` (піклер групи: підпис «номер — тип»; для решти `null`). Правила чекають значення: уже обрані значення лишаються в комірці при виході типу з групи, PATCH перевіряє лише змінені; неактивна група не приймає нових значень (відмова — та сама «немає запису», `ECR-CELL-4223`/`ECR-HDR-4223`). **Неоднозначність номера:** номер унікальний лише в межах типу, тому при імпорті Excel номер, що збігається у кількох типах групи, ВІДХИЛЯЄТЬСЯ з переліком кандидатів (тип + номер), без пріоритету типу й без вгадування. Порт для споживачів — `IPermitGroupResolver` (він же `ILookupTargetResolver`): `EnsureFreshAsync`, `IsGroup`, `Accepts(target, entryRegistryId)`, `AcceptsFor(profile, …)`, `MemberRegistryIds`, `ExpandRegistryIds`; порівняння `entry.RegistryDefId == target` лишається першим, порт кличеться лише при незбігу.

> ✎ 2026-10-23 (Permits, рішення людини «Deny блокує і вибір запису»; `D-312`): `Deny` на реєстр забороняє не лише читання, а й **вибір запису** цього реєстру в Lookup шапки (`PATCH …/header`) і комірки (`PATCH …/cells`): і коли реєстр є прямою ціллю, і коли він — член групи цілі. Відповідь — та сама, що для неіснуючого запису: шапка `422 ECR-HDR-0422` (`messageKey` `lookupEntryMissing`), комірка `422 ECR-CELL-4223` (`missingEntry`); код, повідомлення й `Details` побайтно ті самі (без оракула існування запису, клас S18). Єдина точка рішення — `LookupTargetMatcher.Belongs` (профіль `null` у системних шляхів — без перевірки Deny). Значення, збережені до появи `Deny`, не перевіряються (PATCH звіряє лише змінені поля). Попередній перегляд імпорту Excel під `Deny` на пряму ціль відповідає так само, як для запису, якого немає.

> ✎ 2026-10-22 (Permits PRMG, «unlisted»): `GET /registries/by-id/{id}` → `RegistryTargetDto` (`id`, `code`, `nameL10n`, `descriptionL10n` — опис групи, інакше `null`, `kind` — `Dictionary`/`PermitHeader`/`PermitGroup`, `isActive`): мінімальні відомості про довідник-ціль за `lookupRegistryDefId` колонки чи поля шапки, коли цілі немає в переліку `GET /registries` (група деактивована, шапка не опублікована, довідник прихований). Права: `Registry.View` або грант `Read` на цей довідник. S18: неіснуючий Id і довідник під забороною дають ОДНУ `404 ECR-REG-0404` (`messageKey` `registryId`; у тексті й `details` лише переданий Id, без коду чи назви); без права й гранта — `403` однаково для існуючого й неіснуючого Id. Публікація шаблону: `ECR-TMPL-0422` `lookupGroupNoRegistryForms` тепер і для форм `REG*` у ПРАВИЛАХ валідації таблиці (активне правило, що посилається на колонку-групу через `[Код]` або прив'язане до неї).

> ✎ 2026-10-22 (Permits PRMG, розгортання складу групи): прихований реєстр групи `PRMG_*` записів не має, тож місця, що ЧИТАЮТЬ записи цілі за `registryId`, розгортають групу в реєстри-члени (`ILookupTargetResolver.ExpandRegistryIds`, спільний читач `LookupTargetEntries`): Excel-експорт і CSV/JSON-експорт даних та шапки друкують для колонки/поля-групи підпис **«номер — тип»** (`N100 — WATER_B`; тип = код реєстру шапки без префікса `PRM_`), а не Id; слайс таблиці читає КОД (номер) запису для умовного форматування; `GET /registries/{PRMG_код}/entries/{id}` (unlisted-запис у комірці) віддає запис реєстру-члена з полями його власного реєстру (запис поза складом чи реєстр члена під Deny — `404 ECR-REG-0404 registryEntry`, як неіснуючий); автопідбір запису `SourceEventSyncJob` бере записи реєстрів складу. **Імпорт Excel за кодом для колонки-групи** (номер унікальний лише в межах типу): підпис «номер — тип» і голий номер, що є лише в одному типі групи, розв'язуються в Id; голий номер, що збігається в КІЛЬКОХ типах, ВІДМОВЛЯЄ рядок у перегляді (`ECR-CELL-0422`, `messageKey` `err.ECR-CELL-0422.importAmbiguousPermitNumber`; кандидати «номер — тип; …» — у тексті відмови), БЕЗ пріоритету типу. Нових кодів помилок немає. Не розгортається (обмеження v1): `REGSUM`/`REGFIELD` над колонкою-групою (відмова публікації — на стороні Permits), `CalculationBindingStore` (знімок реєстрів аргументів `REGFIELD`), прив'язка поля дозволу `PRM_X` до колонки-групи (`ECR-PRM-0422 bindingLookupMismatch`). Автопідбір події за кодом/назвою (`SourceEventLookupEntry`) не розрізняє однакових номерів різних типів групи: неоднозначний номер лишається без відповідника (unmapped), тихого вибору першого немає. Імпорт Excel не розкриває типи під Deny: кандидати неоднозначності будуються лише з доступних користувачеві типів, номер лише в Deny-типі відхиляється як невідомий. Імпорт приймає підпис і з «—», і з «-».

> ✎ 2026-10-18 (Permits PM-09): прив'язки таблиць аркуша версії шаблону до таблиць типів дозволів. `PUT …/permit-bindings/{code}` — створення й заміна за кодом (код унікальний по всій системі; колонки замінюються цілком; таблицю аркуша, тип і таблицю типу наявної прив'язки змінити не можна — `422 bindingIdentityChanged`): тіло `{sheetTableDefId, permitTypeCode, permitTableCode, mode: Rows|Formulas, selectionRule: ByFacilityPeriodEnd|FromHeaderLookup, headerFieldDefId?, isActive, columns: [{role: RowKey|Limit|Info, permitFieldCode, sheetColumnDefId}]}`. Лише чернетка (`409 ECR-TMPL-0409`), лише опублікований тип; `PUT`/`DELETE` НЕ приймають `rowVersion` (відповідь віддає його довідково): правки однієї чернетки серіалізує блок версії, а далі діє **last-write-wins** — остання вдала правка замінює прив'язку цілком, навіть якщо редактор читав застарілий токен (поведінка двох перекритих у часі запитів окремо не закріплена); відмови — `422 ECR-PRM-0422` (`details.caseKeys` — усі випадки: ролі, сумісність типу/одиниці/точності/довідника, `Limit`/`Info` лише `IsReadOnly`, режим `Rows` вимагає `Dynamic`/`Mixed` і `MaxDynamicRows` ≥ рядків дозволу, `Formulas` — без колонок), `409 ECR-PRM-4101` (таблицю аркуша зайнято / код зайнятий), `404 ECR-PRM-0404` (`binding`); `DELETE` у версії з документами — `409 ECR-SCHM-0409` (`permitBindingBreaking`). **Робоче припущення R6:** об'єкт документа — поле шапки версії з кодом `Facility` (`String` або `Lookup`, порівняння з `Location` шапки дозволу без регістру); дозвіл — активний, не видалений, чинний на кінець періоду `[from, to)`, найпізніший `ValidFrom`, далі найбільший `Id`, запасного немає. `GET …/preview` не пише нічого й, крім `Template.View` (+ `Document.View` з `documentId`), вимагає право читати реєстри дозволу: `Registry.View` (або ресурсний грант `Read`) на реєстр шапки типу ТА на реєстр таблиці дозволу — без нього `403 ECR-AUTH-0403` (`err.ECR-AUTH-0403.permission`, `permission = Registry.View`) без жодних даних дозволу у відповіді, явна заборона на реєстр — `404 ECR-PRM-0404` (`binding`), як неіснуюча прив'язка; `{binding, permit: {entryId, number, validFrom, validTo, reasonIfNone}, columns: [{columnCode, header, role: RowKey|Limit|Info|Fact|Formula, locked, dataType, unit}], rows: [{rowKey: "P<id>", cells, locked}], warnings: [{code, text}]}`; дозвіл не знайдено — `200` із `reasonIfNone` (`noFacility`/`noPermit`/`headerEmpty`/`headerUnknown`); `documentId`+`periodKey` беруть об'єкт/поле шапки й кінець періоду з документа та накладають фактичні комірки на незіставлені колонки, явні `facilityName`/`periodEnd`/`permitEntryId` перекривають документ, без документа `periodEnd` типово сьогодні; дозвіл із шапки, нечинний на кінець періоду, — попередження `permitNotValidAtPeriodEnd` (`REGSUM` над ним дав би 0).
> ✎ 2026-10-19 (Permits PM-10): рантайм прив'язок. Документ отримує рядки таблиці й ЗАБЛОКОВАНІ значення (ліміти, довідкові, ключ) з дозволу при ЗАВЕДЕННІ екземплярів таблиць (`RowStore.EnsureTableInstancesAsync`, під замком `doc-structure`): рядки `P<id запису таблиці дозволу>` (`RowDefId = null`), значення пишуться напряму (`ICellStore.ApplyAsync` + аудит `Origin = Permit`, автор — системний користувач 0; `PATCH …/cells` їх відхиляє `ColumnReadOnly`). `Permit` — МАШИННЕ походження: рядок з останнім значенням від дозволу ручно не видаляється (`ECR-ROW-0409 sourceRowNotDeletable`). Дозволу немає (`noPermit`) або збій ПЛАНУВАННЯ (вибір дозволу, читання довідників; `planFailed`) — екземпляр без рядків, відкриття документа не падає (попередження в журналі); збій ЗАПИСУ рядків/комірок/аудиту виходить назовні й відкочує транзакцію разом із щойно створеними екземплярами. Стеля `MaxDynamicRows` урізає рядки з попередженням. `POST /documents/{documentId}/permit-bindings/{code}/refresh?periodKey=РРРРММ` → `200 {added, updated, removedFromPermit[], warnings[{code,text}]}`: додає рядки `P<id>`, яких ще немає; перезаписує Limit/Info лише там, де остання зміна комірки — `Permit` (чужу правку не чіпає, попередження `cellNotFromPermit`); рядків НЕ видаляє (зниклі з дозволу ключі — у `removedFromPermit`); ставить перерахунок зміненим коміркам. Право і стан — як у `POST …/rows`, ПЛЮС право читати реєстри дозволу (`Registry.View` або грант `Read` на реєстр шапки типу і таблиці; без нього `403 ECR-AUTH-0403` `Registry.View`, явна заборона — `404 ECR-PRM-0404`; перевірка до створення екземпляра і запису), бо відповідь несе дані дозволу: закритий період, поданий і затверджений аркуш — `403 ECR-ACCS-0403` (`addRowDenied`); невідома прив'язка — `404 ECR-PRM-0404`; вимкнена чи формульна — `200` із попередженням `notRowsBinding`. Нових кодів помилок немає. Після переносу документа на нову версію шаблону рядки `P<id>` і журнал `Permit` зберігаються, а «оновити» впізнає свої комірки за КОДОМ колонки (колонка, перейменована при переносі, вважається чужою й не затирається; PM-10c). Імпорт Excel у таблиці з прив'язкою «рядки з дозволу» не приймає значень зіставлених колонок (`deny.ColumnReadOnly`); нових рядків імпорт не створює й так (`ECR-ROW-0404`).
> ✎ 2026-11-10 (PERMITES §3, «Edit selected…» вкладки Columns): `PATCH /api/v1/template-versions/{id}/presentation` приймає НЕОБОВ'ЯЗКОВИЙ query-параметр `expectedPresentationRevision` (int) — ревізію вигляду, яку бачив клієнт (`TemplateStructureDto.presentationRevision` з `GET …/structure`). Не збігається з поточною — `409 ECR-TMPL-0409` `presentationRevisionConflict` (деталі `expectedRevision`, `actualRevision`), нічого не змінено; перевірка остаточна під блокуванням рядка версії. Без параметра — як раніше (інструменти, діалог однієї колонки). Тіло без змін: масив `{entityType, entityId, field, value}`; масове призначення групи — одна зміна `ColumnDef.HeaderGroupId` на колонку (`value: null` знімає), ВСЕ АБО НІЧОГО (рішення людини 10.11): `ECR-TMPL-4229 notContiguous` відкочує всю пачку; рядок аудиту на кожну колонку, ревізія +1 один раз.
> ✎ 2026-10-12 (CELL-STYLE L2): стиль рядка і шапки таблиці шаблону. `PUT …/template-versions/{id}/tables/{tableId}/rows/{code}` приймає `styleId` (стиль цієї версії, інакше `422 err.ECR-TMPL-0422.presentationValueInvalid`, field `StyleId`); на відміну від колонки (повний PUT), `null`/відсутній `styleId` стиль рядка НЕ чіпає. Скинути або задати на опублікованій версії — `PATCH …/presentation` з `RowDef.StyleId` / `TableDef.HeaderStyleId` (`value: null` скидає; презентаційні поля, нової версії не потрібно, у т. ч. з документами). Зріз `GET …/tables/{id}` віддає `TableSliceDto.headerStyle` і `RowDto.style` (`CellStyleDto`); схована таблиця не віддає зрізу (404).
> ✎ 2026-12-23 (R4): `POST /documents/{id}/rows` у таблицю року, коли в запиті екземпляр ЗАТВЕРДЖЕНОГО місяця, — `403 ECR-ACCS-0403`, `messageKey = err.ECR-ACCS-0403.addRowMonthApproved`, `month` (`MM.РРРР`), `reason = DocumentApproved`; рядок не додається ніде. З незатвердженого місяця рядок додається як досі, але в затверджені місяці не потрапляє, доки їх не повернуть у роботу. Новий рядок зі значеннями (`PATCH …/cells`, `baseVersion = null`) - так само: `403 ECR-ACCS-0403`, `messageKey = err.ECR-ACCS-0403.addRowsMonthApproved`, `month`, `count`, `rowKeys` (перші 100, через кому), без `reason`; пакет не записується цілком. Імпорт Excel нових рядків не створює взагалі (`ECR-ROW-0404` на рядок). Повернення місяця в роботу показує сховані рядки (`wf.ApprovedHiddenRow`) з тими самими ключами й значеннями і в тій самій транзакції додає рядки року, яких місяцю бракує. ✎ 2026-12-24: у РІЧНІЙ версії (`YearWithMonthColumns`) обидві відмови за місяцем екрана не діють: рядок додається, доки незатверджений хоч один місяць (усі затверджено - `403`, `addRowDenied`). Значення затвердженого місяця в новому рядку річної версії - `403 ECR-ACCS-0403`, `messageKey = err.ECR-ACCS-0403.newRowApprovedMonthValues`, `months` (`MM.РРРР` через кому), `count`, `rowKeys`; пакет не записується цілком.
> ✎ 2026-12-25 (колонка, додана до шаблону посеред року): `GET …/tables/{id}` - у `ColumnDto` два нові необов'язкові поля: `addedAfterApprovalOf` (`int[] | null` - `periodKey` затверджених місяців, які затвердили до появи колонки) і `isLeftOut` (`bool` - на цій сторінці колонка порожня: сторінка такого місяця або року, де затверджено всі місяці). На сторінці затвердженого місяця значення й типове значення колонки не віддаються, колонка не обов'язкова, у підсумках, відборі, переліку ручних значень і лічильниках її немає; сторінка року показує значення. Заперечувати правку такої комірки можуть лише затвердження, які колонку вже мали. `POST …/version-migration`: у `items` новий вид `ColumnAfterApproval` (лише примітка, `newValue` - місяці); обчислювана спільна колонка (формула чи методологія) переносу теж не заважає; відмова `409 ECR-DOC-0409` з `messageKey = err.ECR-DOC-0409.migrateLockedNewCalculated` (`columns`, `months`) лишається для нових колонок, у яких затверджений місяць одразу показав би число: колонка місяця з наявним результатом, затвердження без збережених прив'язок. `GET …/calculation-results/year/rows`: у `states` нова літера `l` - місяць затверджено до появи колонки: числа немає, у `yearTotal` і `monthsIncluded` місяць не входить; число, одне на рік, стоїть у першому місяці, де колонка є. Затвердження аркуша, поданого до перенесення: порожня обов'язкова колонка, якої тоді не було, - `422 ECR-SUB-4221`, `messageKey = err.ECR-SUB-4221.requiredAddedAfterSubmission` (`columns`, `messageCount`, `messages`).
>
> ✎ 2026-10-12 (D3-A): `DELETE /documents/{id}/tables/{tableInstanceId}/rows/{rowKey}` — м'яке видалення рядка, доданого користувачем (`RowDefId = null`), 200 `{recalculationJobId}`. Відмови — наявні коди: `404 ECR-ROW-0404` (рядка немає або видалено — одне тіло), `409 ECR-ROW-0409` (`templateRowNotDeletable`, `sourceRowNotDeletable`), `403 ECR-ACCS-0403` (`deleteRowDenied`). «Чужий/відсутній/недоступний екземпляр» — одне тіло `404 err.ECR-DOC-0404.document` (так само тепер і в `POST …/rows`; раніше чужий екземпляр давав `tableInstanceNotInDocument`). Правила: аркуш Draft/Rejected; право на рядок (`CanCreateRowsAsync`) І право «стерти» кожну непорожню комірку (`CanClearCellsAsync`: грант на колонку, правила доступу до періоду; ознаки колонки «обчислювана/лише читання» не заважають). Дозвіл «за підтвердженням»/«з позначкою» поза вікном = відмова (каналу підтвердження немає). ⚠ Рядок лише з ПОРОЖНІМИ комірками перевіряє вікно періоду тільки через право на рядок (`CanEdit` із `ColumnDefId = 0`): прийнято свідомо. Рядок, чиє останнє значення від інтеграції (`Origin = Integration`, гарячий і архівний журнал) або чий зв'язок — `SourceEventLink`, не видаляється; імпорт книги — правка людини й не блокує. `aud.StructureChange` (`doc.TableRow`/`RowDeleted`) містить лише склад комірок, без значень.
> ✎ 2026-10-12 (CELL-STYLE P1-A): `GET …/tables/{id}` віддає `TableSliceDto.styleAccess` — чи може користувач фарбувати комірки зрізу (клієнт вимикає кнопки кольору наперед, а не відкатом після `403`). Поля: `canStyle`; `deniedReason` — ім'я `EditDenyReason` (текст клієнт бере з ключа `deny.{reason}`); `styleDeniedRowKeys`, `styleDeniedColumnCodes` — ключі рядків і коди колонок, у яких фарбувати не можна; `styleDeniedCells` — `{"rowKey:colCode": reason}` для окремих комірок; `truncated` — переліки обрізано (ліміт 500). Рішення приймає той самий `Decide(ignoreColumnFlags: true)`, що й `PATCH …/cell-styles`, тож `readOnly`/обчислювана колонка кнопку не вимикає. Порожній зріз → `canStyle = false` без причини. ⚠ При `truncated = true` відсутність ключа в переліку **не** означає «дозволено»: остаточне рішення — за `403 ECR-ACCS-0403` на `PATCH`. Нерозкриття: переліки містять лише видимі колонки й рядки зрізу. Зміна адитивна, міграції немає.
> ✎ 2026-10-12 (D14): `GET /documents/{id}/calculation-run?periodKey=` → `CalculationRunStatusDto { runId, finishedAt, unmatchedRows? }` — рядки документа, яким не підійшло жодне правило розрахунку (інформація, не помилка; до 10 ключів + `count`). **Формат `calc.CalculationRun.ModulesProfileJson` змінено**: корінь — об'єкт `{"modules":[{module,ms,rows,calls}],"unmatched":[{documentId,count,rows:[{tableInstanceId,rowNumber,rowKey}]}]}` (`unmatched` — лише коли такі рядки є) замість масиву модулів. Прогони, записані раніше, лишаються масивами; читач (`ModuleProfile.ReadUnmatched`) підтримує обидві форми, а профіль часу назовні не віддається. Міграції немає (стовпець той самий `nvarchar(max)`).
> ✎ 2026-10-05: `GET /documents/{id}` — `sheetStates` і `sheets` повертаються лише за вказаного `periodKey`: стан робочого процесу має гранулярність «аркуш × період» (`D-38`); без `periodKey` обидва поля порожні — це свідомо (`DocumentSummary`: «порожньо без періоду»). Клієнт завжди передає `periodKey`.
> ✎ 2026-11-04 (AN-69): `GET /api/v1/documents/{id}/calculation-issues?periodKey={int}&sheetCopyId={long?}` → `{ "items": [{ "tableCode", "sheetCopyId", "rowNumber", "rowKey", "kind", "methodologyCode", "detectedAt" }] }`. Право `Document.View`; невидимий документ — той самий 404, що й інші читання документа. Віддає лише ПОТОЧНІ проблеми останнього проходу розрахунку (`kind` нині `NoMatchingRule`; до 1000 на таблицю за прохід); без `sheetCopyId` — оригінал аркуша (`sheetCopyId` у відповіді `null`), із ним — лише ця копія. Рядки схованих таблиць (власна чи аркуша заборона) у відповіді відсутні. Нових кодів помилок немає; значень комірок немає. Зберігання — `calc.CalculationIssue` (міграція CI01); порт `ICalculationIssueStore`: `ReplaceAsync` — у транзакції завершення прогону разом з перемиканням актуальності, `ListAsync` — одна SQL-команда на GET.
> ✎ 2026-11-08 (UAT 08.11 b3, банер «рядки без правила»): відповідь `calculation-issues` доповнено НЕОБОВ'ЯЗКОВИМИ полями — `tables: [{ "tableCode", "sheetCopyId", "methodologies": [{ "code", "nameL10n" }], "columns": [{ "code", "nameL10n" }], "options": [[string]] }] | null` (методології — код і назва, людині показується назва; ✎ 08.11 пізніше: поле `methodologyCodes` до видачі замінено на `methodologies`; що приймають правила методологій таблиці: колонки, які згадують правила, і допустимі комбінації значень у порядку `columns`; `""` у позиції — колонка не обмежена; до 500 на таблицю) і в кожному `items[]` — `currentValues: [string] | null` (значення рядка в тих самих колонках; `""` — комірка порожня). Версія методології — чинна на кінець періоду (той самий вибір, що в прогоні й gate запису), ключі правил — через C1-переклад на версію шаблону документа; правило потрапляє в таблицю лише коли всі його ключі — колонки цієї таблиці; `{}` не потрапляє. ⛔ Хоч одна колонка підказки прихована від читача — `tables` для таблиці немає, `currentValues` = `null`. Право й коди помилок — без змін; старі клієнти поля ігнорують.
> ✎ 2026-11-11 (C-1, `D-475`): помилка формули комірки — значення НЕ перезаписується (лишається останнє правильне), формули, що її читають, не перераховуються. Поточний стан — `calc.FormulaError` (міграція FE01; лише поточний, без партицій і FK; `Kind` = `Error` | `Blocked`), порт `IFormulaErrorStore`: `ReadInstancesAsync` (один запит, лише коли екземпляр має прапорець `TableInstanceRef.HasFormulaErrors` — EXISTS у тій самій команді переліку екземплярів), `ApplyAsync` (у транзакції запису перерахунку), `ListAsync` (одна команда, лише живі рядки). Журнал `aud.CellChange`: походження `CalcError` (поява помилки; `oldValue = newValue`, код і входи — у `reason`) і `CalcErrorResolved` (усунення; у `reason` — колишній код), без дублів, поки та сама помилка триває; читачі «зміни входу» (застарілість результатів, машинне походження рядка, банер чужих змін, лічильник змін колонки) їх не рахують. Подання: `422 ECR-SUB-4221 validationBlocked` з повідомленнями `ruleCode = FORMULA-ERROR` (`validation.formula.error` / `validation.formula.blocked`); ✎ 2026-11-12 (PO: «якщо є помилки то затвердити теж не можна») — так само й `POST …/approve` (затвердження; відхилення — ні): `422 ECR-SUB-4221`, `messageKey = err.ECR-SUB-4221.formulaErrorsApprove`, ті самі `messages`; «Перевірити» показує ті самі повідомлення зі збереженого стану. Відповідь `calculation-issues` доповнено НЕОБОВ'ЯЗКОВИМ `formulaErrors: [{ "tableCode", "sheetCopyId", "rowKey", "rowNumber", "rowLabelL10n", "columnCode", "columnHeaderL10n", "kind": "Error"|"Blocked", "errorCode", "formula", "inputs": [{ "tableCode", "rowKey", "columnCode", "periodOffset", "value" }] | null, "source": { "tableCode", "rowKey", "columnCode", "periodKey" } | null, "since", "dependentCount" }] | null` і `formulaErrorTotal: int | null` — ОДИН запис на корінь помилки (`Error`) з `dependentCount` — скільки видимих комірок не оновлено через нього (самі залежні позначає зріз `calcErrors`); залежні, чий корінь не показаний (закритий, інший період чи копія), — один запис `Blocked` на таке джерело (адреса — перша з комірок, `dependentCount` — усі); не більше 500 записів; `formulaErrorTotal` — усі видимі комірки; `formula` = `null`, якщо хоч один вхід читачеві закритий (закриті входи відсутні); `source` = `null`, якщо джерело закрите. Зріз таблиці: `calcErrors: { "rowKey:columnCode": { "kind", "errorCode", "since", "source" } } | null` — лише видимі колонки, читається лише коли екземпляр має стан (нуль звернень без помилок). Право й коди помилок — без змін; старі клієнти нові поля ігнорують.
> F159: `calcErrors[…].miss`, `formulaErrors[].miss` and `steps[].miss` (`RegistryMissDto { registry, value } | null`, optional) - the registry search that found nothing (`#N/A` of `REGFIND`): name of the registry in the language of the reader and the value, cut to 100 characters. `null` - another error, recorded before, a formula or step that reads another document (`DOCVALUE`), a key that is not made only of literals, cells of the row, the period, constants, named formulas and plain functions over them, more inputs than are recorded, or a reader without `Registry.View` (or a grant) on that registry, denied it in this project, or without one of the inputs. Stored in `calc.FormulaError.InputsJson` as an entry with `tableDefId = 0`, `tableCode` = code of the registry; in `TraceJson` v1 as `miss`.
> ✎ 2026-11-15 (B66, з B47): `calculation-issues` — нові значення `items[].kind` (перелік відкритий, рядок): `StepError` — вихід методики рядка лишився без результату через помилку формули (`#VALUE`, `#ARG`, `#DIV/0`…; `#NULL` — ні, це `MissingInputs`; помилка формули, що до виходу не дійшла — невикористана формула бібліотеки, гілка IF, — проблеми не дає), ОДНА проблема на рядок × методологію; `RowInactive` — рядки, відсіяні фільтром активності `D-425`, ОДИН підсумок на таблицю (`rowNumber`/`rowKey` — перший такий рядок). НЕОБОВ'ЯЗКОВІ поля `items[]`: `stepCode: string | null` і `errorCode: string | null` (лише `StepError`: перший вихід без результату і код помилки), `affectedCount: int | null` (`StepError` — скільки різних виходів рядка без результату; `RowInactive` — скільки рядків таблиці відсіяно). Рядок із `MissingInputs` проблеми `StepError` не отримує. Стеля 1000 на таблицю — як і для решти видів; підсумок `RowInactive` у стелю не входить. Зберігання — нові NULL-колонки `calc.CalculationIssue.StepCode/ErrorCode/AffectedCount` (міграція B66). Право й коди помилок — без змін; старі клієнти нові поля ігнорують, а невідомий вид показують як «без правила».
> ✎ 2026-10-23 (AN-63, A6): `DocumentSummary.periodKind` (рядок, адитивне, nullable) у `GET /documents` і `GET /documents/{id}` — періодичність ПРОЄКТУ документа: `Monthly` | `Quarterly` | `Yearly` | `Custom` (ім'я `Project.PeriodKind`; джерело істини — проєкт, документ власної періодичності не має). `null` — лише якщо проєкт не знайдено. Рядок, а не enum: nullable-enum додає `null` у спільну схему `PeriodKind` і ламає типи клієнта. `periodKey` у відповіді НЕ віддається (це вісь запиту). Метадані проєкту не секрет — звуження читача поле не знімає. Міграції немає.
> ✎ 2026-12-12 (аудит BL-2): `PUT /api/v1/projects/{id}/approval-route` (право `Project.Manage` без змін) — та сама заміна, що й маршрут області `(проєкт, –)` — одна транзакція, аудит `wf.ApprovalRoute` у `aud.StructureChange`, подані аркуші, що їх маршрут проєкту реально веде, перезапускаються з першого кроку; режим власника без видимості всіх документів при чужих поданих — 403 fail-closed; тіло й відповідь `AffectedStepsResponse` без змін; `GET` читає лише маршрут області `(проєкт, –)`, не виняток шаблону.
> ✎ 2026-12-12 (аудит BL-5): `POST /api/v1/periods/{id}/reopen` (право `Period.Reopen` без змін) — `until` не далі за 366 діб від поточного моменту (`ReopenDeadlineLimit`, та сама стеля, що `EditAssignment.MaxLifetimeDays`), інакше 422 `ECR-PRD-0422` `err.ECR-PRD-0422.reopenUntilTooFar` з `maxDays`; системне відкриття року (`PeriodStateJob`) не обмежується.
> ✎ 2026-11-04 (AN-59, варіант C, `D-466`): `DocumentSummary.stepApproverNames` (`string[] \| null`) і `stepApproverNamesTruncated` (`bool`, за замовчуванням `false`) — лише в `GET /documents/{id}` (перелік поля не несе). Відображувані імена (`D-86`) тих, хто МОЖЕ діяти на ПОТОЧНОМУ кроці кожного поданого (`Submitted`) аркуша і копії аркуша документа за `periodKey`: об'єднання, без повторів, за іменем (інваріантна культура), не більше 20 (`truncated` — понад 20 або кандидатів обрізано до 100). `[]` — подане є, діяти нікому; `null` — немає поданих, немає `periodKey`, або читач звужений нижче проєкту (як `ownerDisplayName`/`approverDisplayName`, `D-300`). Лише імена. Склад визначає те саме рішення, що й `POST …/approve` (`CanApproveAsync`/`CanApproveCopyAsync`), без власних правил; `D-278` скасоване `D-440`, тож подавач у списку, якщо рішення його пропускає. Передфільтр кандидатів — порт `IStepApproverStore` (`LoadAsync`: подані аркуші й до 100 рядків «користувач × роль», 3 звернення до бази незалежно від числа носіїв ролі); рішення про право лишається за `IAccessDecisionService`. Адитивно, міграції й нових кодів помилок немає.
> ✎ 2026-11-21 (PSS-19a): `DocumentSummary.projectStatus` (рядок, адитивне, nullable) — лише в `GET /documents/{id}` (перелік поля не несе, `null`): стан ПРОЄКТУ документа `Draft` | `Active` | `Archived` (ім'я `Project.Status`), рядком, як `periodKind`. Сторінка документа читала заради нього ВЕСЬ перелік проєктів (`GET /projects` до 20 сторінок по 500, послідовно), щоб замкнути дії в архівованому проєкті; тепер — з картки, тим самим запитом. Метадані проєкту не секрет — звуження читача поле не знімає. `null` — проєкт не знайдено.

> ✎ 2026-09-30 (ФВ-2.6/2.7): `GET /documents/{id}/tables/{tableInstanceId}` → `TableSliceDto.cellFormats`
> (необов'язкове; `null`/відсутнє = правил немає) — `{ "{rowKey}:{columnCode}": { backgroundHex, foregroundHex, isBold } }`,
> той самий ключ, що `cellPermissions`. Це ГОТОВИЙ результат правил версії шаблону
> (`cfg.ConditionalFormatRule`): сервер рахує єдиною чистою функцією
> `ConditionalFormatEvaluator.Evaluate` (Application), яку викликає й Excel-експорт, тож клієнт
> правил НЕ обчислює — лише фарбує комірки з ключем. Колір `#rrggbb` або `null` (колір теми);
> комірки без спрацювання в мапі немає. Операнди числові (кома = крапка), `between` включно й
> без залежності від порядку меж; текст/дата/булеве числових операторів не задовольняють;
> `empty`/`notEmpty` — `null` або пробіли; перше правило за `ordinal` виграє. Порожня
> (нематеріалізована) комірка оцінюється як `null`. Значення беруться з ЗБЕРЕЖЕНОГО
> стану: ще не збережена правка в мапі не відображена до повторного читання зрізу.
> Excel-експорт (зі `IncludeStyles`) кладе заливку/колір шрифту/жирність тими ж правилами.

> ✎ 2026-10-21 (Permits, lookup-prm): `GET /registries?includePermitHeaders=true` додає до переліку реєстри ШАПОК
> опублікованих типів дозволів (`PRM_<TYPE>`) — ціль Lookup для поля шапки й колонки шаблону; права ті самі
> (`Registry.View`, S18-заборона довідника), таблиці й списки «лише для типу» лишаються прихованими, без параметра
> перелік «Довідники» не змінюється. `GET /registries/{code}/entries?documentId=` звужує перелік до записів,
> придатних у вікні проєкту документа `[PeriodStart, PeriodEnd]` (активні, не видалені, чинні бодай один день вікна —
> правило `ECR-HDR-4223` запису шапки); `asOf` тоді не потрібен; невидимий документ — `404 ECR-DOC-0404`.

> ✎ 2026-09-29 (RT-13): `GET /registries/{code}/rows` — `PagedResult<RegistryRowDto>`, курсор за
> `Id`, `limit` 1…500 (інакше `422 pageSizeOutOfRange`). `asOf` — бізнес-дата чинності
> (обов'язкова для темпорального довідника чи частини темпорального батька — `422 asOfRequired`);
> `asOfUtc` — системний момент (`FOR SYSTEM_TIME AS OF`), без нього — поточні дані. Видимість — правило
> пікера (`RegistryResolver`, частини невидимого батька приховано). `parentEntryId` — батько
> композиції (для частини) або каскаду. Фільтри полів — `field.<КОД>=значення` у поданні `value`
> (невідоме поле чи значення не того типу — `422 registryRowsFilter`). `values.<КОД>.value` — рядком
> (`decimal` без втрати знаків), `version` — жетон конкуренції (`D-166`: найпізніший `PeriodStart`
> запису та значень).

> ✎ 2026-09-29 (RT-14): `POST /registries/{code}/entries/batch?dryRun=` — `{items[≤2000]}`
> (`RegistryBatchRequest`: `clientRowId`, `op` = `upsert`|`delete`, `id?`, `code?` — лише для нового
> запису довідника з ручним кодом, `baseVersion?`, `values`) → завжди `200 RegistryBatchResult`
> (`applied`, `dryRun`, лічильники, `rows[]` зі `status` = `added`|`updated`|`unchanged`|`deleted`|`error`,
> `entryId`, `version` після запису, `errors[]` `{field, errorCode, messageKey, params}`). Весь пакет —
> одна транзакція: хоч одна помилка рядка або `dryRun` — відкат, не записано нічого (і номер
> послідовності авто-коду не витрачається). Застарілий `baseVersion` — помилка рядка
> `ECR-REG-4093 entryChanged`; ключ, який тримає запис поза пакетом, — помилка рядка `4092 keyTaken`;
> обмін ключами між записами пакета законний. `409 ECR-REG-4092` — лише гонка під час застосування;
> `422 ECR-REQ-0422 batchTooLarge` (> 2000) / `batchItemInvalid` (невідома дія, `delete` без `id`,
> повтор `id`).

> ✎ 2026-09-30 (RT-13/RT-14, доповнення): `GET …/rows` приймає `id` (повторюваний, ≤ 500 — інакше
> `422 registryRowsIdsTooMany`): лише ці записи, правило видимості діє й тут. Рядок пакета
> `POST …/entries/batch` для НОВОГО запису приймає `name` (назва мовою за замовчуванням; порожньо —
> код), `validFrom`, `validTo` (порожнє вікно — помилка рядка в полі `@validity`); для наявного — `422
> batchItemNewOnly` (назву й вікно наявного змінюють форма запису й `POST …/validity`).

> ✎ 2026-09-30 (RT-15): `GET /registries/{code}/entries/{id}/history?cursor=&limit=` →
> `PagedResult<RegistryEntryHistoryItemDto>` від найновішого: `{at, byUserId, byDisplayName, kind, field,
> oldValue, newValue, oldDisplay, newDisplay}`, `kind` ∈ `created`, `value`, `name`, `validity`, `active`,
> `deleted`. Джерело — системні версії `dic.RegistryEntry`/`dic.RegistryValue` (`FOR SYSTEM_TIME ALL`,
> автор версії — `ChangedByUserId`, D-158), тож історію має кожен шлях запису. Значення, задані разом зі
> створенням, окремих рядків не дають (їх підсумовує `created`); `value` зі `newValue = null` — значення
> прибрано. Значення — у поданні `GET …/rows` (`Lookup` — Id, `oldDisplay`/`newDisplay` — назва цілі чи
> код одиниці); `validity` — інтервал ISO 8601 `2026-01-01/..`. Видалений запис має історію; запис
> іншого довідника — `404 REG-0404 registryEntry`. Курсор — ключ рядка (момент, вид, поле), не зсув.

> ✎ 2026-09-30 (RT-16): `GET /registries/{code}/export?format=csv|xlsx&asOf=` — файл. Формат — `format`,
> без нього — `Accept` (`text/csv` або тип книги Excel), інакше CSV; невідомий — `422
> registryExportFormatUnknown`. Записи — ті, що бачить `GET …/rows` на `asOf` (без нього — сьогодні, UTC).
> Посилання — кодами: `Lookup` — код запису-цілі, поле `Unit` — код одиниці. CSV (UTF-8 із BOM) —
> `code` і коди полів, рівно те, що приймає `POST …/entries/import` (той тепер приймає код одиниці в полі
> `Unit`, невідомий — помилка рядка `unitCodeUnknown`); XLSX додає `@name`, `@validFrom`, `@validTo`,
> число лягає числом, лише коли `double` тримає його без втрат, інакше — текстом. Стеля
> `Registries:ExportMaxRows` (50 000) — `422 registryExportTooLarge`. Кожен експорт — подія
> `RegistryExported` у `aud.SecurityEvent` (незалежна від транзакції, C4).

> ✎ 2026-09-30 (RT-16 `includeChildren`, ФВ-8.16): `GET /registries/{code}/export?includeChildren=true` —
> разом із дочірніми довідниками композиції, рекурсивно (частина частини теж). Частини — ОКРЕМИМИ
> таблицями, у порядку імпорту: батько, далі його частини за кодом, кожна одразу зі своїми. CSV —
> архів `application/zip` (`registry-{code}-{yyyyMMdd}.zip`) із файлами `01-{КОД}.csv`, `02-{КОД}.csv`…;
> кожен — рівно той CSV, що дав би експорт цього довідника окремо, тож імпорт файлів архіву за номерами
> нічого не змінює (поле композиції несе КОД батька). XLSX — одна книга, аркуш на довідник (назва —
> код; однакові в перших 31 символі — суфікс `~2`, `~3`…). Записи частин — ті, що бачить `GET …/rows`
> частини на той самий `asOf` (частину видно рівно тоді, коли видно батька). Кожен дочірній вимагає
> читання (`Registry.View` або грант `Read`): без нього — `403`, заборонений — `404`. Стеля
> `Registries:ExportMaxRows` — на ВСІ довідники файлу разом. Подія `RegistryExported` додає
> `includeChildren` і `registries` (код і кількість записів кожного).

> ✎ 2026-09-29 (RT-17a, ФВ-8.18, FEATURE-REGISTRY-TABLES §6, §7.1): правила довідника виконуються
> під час запису — `POST …/entries`, `POST …/entries/batch`, `POST …/entries/import` — на стані ПІСЛЯ
> запису, у тій самій транзакції, для записаних записів і для батьків композиції, чиї правила читають
> змінений (чи видалений) дочірній довідник. Рівень `Error` — `422 ECR-REG-4221` (див. §7), не
> записано нічого; `Info`/`Warning` — запис збережено, порушення в кінці відповіді:
> `RegistryEntryIdResponse.warnings[]`, `RegistryBatchResult.rules[]`, `RegistryEntryImportReport.warnings[]`,
> елемент — `RegistryRuleViolationDto` `{entryId, entryCode, rule, severity, messageKey, params}`
> (`messageKey` = `registries.rules.violated`, параметри `rule`, `entryCode`, `message`; для шаблону
> «Сума дочірніх» — `value` = Σ; помилка-значення виразу — `errorCode`; правило, яке не розбирається, —
> `registries.rules.invalid`; правило, не перевірене через вичерпаний спільний бюджет обчислень пакета (L5-12), —
> `registries.rules.budgetExhausted` свого рівня, без `errorCode`). Пакет із `dryRun` повертає в `rules[]` і рівень `Error` (відповідь 200,
> нічого не записано); прев'ю CSV (`dryRun`) правил не виконує. `UniqueWithin` не виконується (`R-5`).
> `rules[].messageL10n` of a stored rule is laid over the stored text: a language that is not sent, or is sent empty, stays as it is.
> Збереження опису (`PUT …/definition`, публікація чернетки): нові, змінені й знову ввімкнені правила
> розбираються граматикою правил (діалект `Template`, `THIS`, `ROW.`) і перевіряються за формами
> довідників — `422 ECR-REG-0422 ruleExpressionInvalid` з `ruleCode` і `diagnostics[]`
> `{messageKey, params, position, length}`; нове `UniqueWithin` — `422 uniqueWithinReplacedByKeys`;
> шаблон `{"template":"childSum", child, field, target, tolerance}` розгортається у вираз
> `ABS(REGSUM(child, ROW.<поле композиції> = THIS, ROW.field) - target) <= tolerance OR REGCOUNT(child, ROW.<поле композиції> = THIS) = 0`
> (склад, якого ще немає, — не порушення: батько зберігається раніше за дітей).
> The condition in the request is ignored for such a rule, also while the rule is off; a `tolerance` that is not a number from zero up is refused, and so is an
> `incompleteBelow` (optional, no part of the condition) that is not above zero and below `target`. A stored
> `childSum` rule sent with `parametersJson = null`: with the same condition its parameters stay, with another one - `422 sumRuleParametersMissing` (`ruleCode`).
>
> ✎ 2026-12-31 (F404, F405): версія запису довідника — номер бази (`RowVer`), а не початок транзакції; рядок непрозорий, виданий до
> оновлення відповідає `ECR-REG-4093 entryChanged`. `POST …/entries/import?dryRun=true` віддає `baseVersions`; застосування приймає його
> полем форми `baseVersions`: рядок, чий запис хтось змінив, створив чи видалив після перевірки, не пишеться й названий у `conflicts`, решта
> пишеться. Без поля — як раніше. Синхронізація так само лишає змінений тим часом запис і називає його в журналі запуску
> (`err.ECR-REG-4093.syncEntryChanged`).
>
> ✎ 2026-12-31 (F418): the gas composition and the import of emission limits do the same. `GET /gas-composition/streams/{id}` gives `version` (attributes) and
> `contentVersion` (the stream with everything below it), and a `version` for each case and each composition. `PUT` takes it back as `baseVersion` in the body,
> `DELETE …/streams/{id}` (`contentVersion`) and `DELETE …/versions/{versionId}` as `?baseVersion=`: changed since - `409 ECR-REG-4093` `gasStreamChanged`
> (`stream`), `gasCaseChanged` (`caseName`), `gasVersionChanged` (`caseName`, `from`), nothing is written. The preview of an import gives `baseVersion`, the
> apply takes it in `request`: rows it replaces that were changed, created or deleted since are named, `409 ECR-REG-4093 importRowsReplaced` (`count`, `keys`:
> the first 20), nothing is written. Renaming a case whose name is not in the stream (renamed or deleted since) - `404 ECR-REG-0404 gasCompositionCase`
> (`caseName`). Without `baseVersion` the last save wins, as before; the import still refuses a change made while it is being applied.

> ✎ 2026-09-21: `GET /sources/{id}/mapping/preview` — `fields[].isActive`
> (обов'язкове; `false` — мапінг призупинений, `BE-27`, і його точки адрес не
> дають). `GET /units/{id}/usage` і `GET /registries/{code}/usage` — `kind`
> лише з `UsageKinds` (`Ecr.Application/Common/UsageKinds.cs`), значення на
> дроті незмінні.

> ✎ 2026-10-02 (ФВ-8.14, B5.4): `UsageItemDto` дістала необов'язкове `name` (читабельна
> назва: колонка шаблону, поле довідника, методика; `null` — назви немає, клієнт показує
> `label`). `label` лишається кодом — семантику не змінено.

> ✎ 2026-11-10 (ФВ-8.14): нові `kind` — `validationRule` (колонка: правило таблиці, прив'язане до
> колонки або з посиланням у виразі), `registryRule` (довідник: правило з ребра `cfg.RegistryUse`),
> `document`. Колонка дає ще `data`/`cells` (значення в документах), довідник — `templateFormula` і
> `methodologyFormula` (`id` = `версія:код`) з ребер `cfg.RegistryUse`. Новий
> `GET /registries/{code}/entries/{entryId}/usage` — `UsageResponse` з одним рядком `document` на
> документ (комірки невидалених рядків або шапка; `label` — бізнес-ключ, `name` — назва проєкту,
> `route` — `/documents/{id}`), перші 20, `total` — усі видимі; запис іншого довідника — `404 ECR-REG-0404`.

> ✎ 2026-10-05 (AN-35, L5-02, **breaking для старих клієнтів**): `PUT /registries/{code}/definition/draft`
> потребує заголовок `If-Match` = `definitionVersion` опису, з якого збудовано форму (як
> `PUT …/definition`). Без нього — `422 ECR-REQ-0422` (`err.ECR-REQ-0422.definitionVersionRequired`),
> інша версія — `409 ECR-REG-0409` (`err.ECR-REG-0409.definitionChanged`). Заголовок не `[FromHeader]`
> (конвенція проєкту) і описаний у `summary` ендпоінта; коди 409/422 вже були в `responses`.

> ✎ 2026-09-29 (RT-11, FEATURE-REGISTRY-TABLES §4.1, §4.8, §7.1): опис довідника
> (`GET`/`PUT …/definition`, `…/definition/draft`, `…/definition/publish`) несе
> `keys[]` (`RegistryKeyDto`/`RegistryKeySaveDto`: `code`, `nameL10n`,
> `fieldCodes[]`, `isPrimary`, `ignoreCase`, `isActive`), `codeMode`
> (`Manual`/`Auto`) і `fields[].relationKind`/`fields[].onParentDelete`; у
> відповіді композиція — `relations[].kind = Composition` з `onParentDelete`.
> У запиті `keys = null` і `codeMode = null` означають «без змін»; ключ, якого
> немає в переліку, вимикається. Склад, `isPrimary`, `ignoreCase` ключа і
> відношення поля не змінюються (`422 ECR-REG-0422 keyImmutable`,
> `relationKindImmutable`), режим коду — лише в довіднику без записів
> (`codeModeImmutable`). Публікація ключа на даних із дублікатами —
> `409 ECR-REG-4092 existingDuplicates`; без дублікатів рядки
> `dic.RegistryEntryKey` заповнюються в тій самій транзакції.
> Ціль посилання наявного поля (`lookupRegistryDefId`) змінюється чи знімається (`null`)
> лише поки жодне значення поля не вказує на запис; інакше `422 ECR-REG-0422`
> `lookupRetargetInUse`; неіснуючий довідник — `lookupTargetUnknown`; композиція й
> ключове поле — `relationKindImmutable` (`ФВ-8.12`).
> `POST …/keys/check` `{fieldCodes[], ignoreCase}` →
> `{checked, groups, sample[≤20]:{keyText, entries:[{id, code}]}}` — той самий
> алгоритм до збереження. `GET …/entries` не пропонує частин композиції,
> батько яких невидимий на дату, і вимагає `asOf`, якщо темпоральний хоч один
> батько ланцюжка.

> **`GET /jobs?mine=true` — межа доступу, а не фільтр зручності** (`BE-08`,
> `Q-156`). Параметри переліку: `state` (`Queued`, `Running`, `Succeeded`,
> `Failed`, `Cancelled`), `code` (тип задачі), `mine`, `limit` (1…50),
> `hideRoutine` (шухляда «Мої задачі»). ✎ F390: разом із `mine` лишає все, про що людина просила (`itg.JobRequest`), а з
> поставленого від її імені після збереження — лише те, що чекає, виконується або провалилося; без `mine` — без успішних
> `IFormulaRecalculationJob`. `mine` — поставлені від імені людини і ті, про які вона просила, хоч би хто поставив їх першим.
>
> ⛔ `hideRoutine` (F4-01, audit-9): кожне автозбереження після старту попереднього
> прогону додає рядок перерахунку формул, а стеля 50 застосовується ДО клієнтського
> фільтра — тож без цього прапорця готовий експорт чи імпорт випадав зі шухляди за
> кілька хвилин введення. Рутина відсікається в запиті, до `TOP`; провалений чи
> незавершений перерахунок лишається видимим.
>
> ⛔ Рядок таблиці з `?mine=true` і правом «—» — не дубль, а друга межа на
> тому самому шляху. Автор бачить ВЛАСНІ задачі без `System.ViewHealth`: це
> право на стан СИСТЕМИ, і вимагати його означало б, що оператор, який щойно
> отримав `jobId` у відповіді `202`, не має способу побачити перелік власних
> перерахунків — та сама відмова, що `S-28` для читання одного стану.
>
> ⛔ Ідентифікатор власника береться ЛИШЕ з сеансу. Ані в дії контролера, ані
> в обробнику немає параметра, яким можна назвати іншого автора, — інакше
> звільнення від права перетворилося б на спосіб читати чужу чергу, назвавши
> чуже число.
>
> ⛔ Без `mine` і без права — `403`, а не порожній перелік. «Задач немає» і
> «вам їх не показують» — різні відповіді, і перша тут була б неправдою саме
> для того, хто прийшов подивитися, що в системі коїться.
>
> ⚠ Невідомий `state` і `limit` поза межами — `422` (`ECR-REQ-0422`), а не
> мовчазне звуження: друкарська помилка у фільтрі інакше відповідала б
> «таких задач немає».

> **`GET /api/v1/notifications/deliveries` — параметри** (`BE-33`): `limit`
> (1…200, `0` = 50), `cursor`, `channelId`, `status` (`Sent`, `Failed`,
> `Suppressed`). Обидва фільтри необов'язкові й звужують САМ ЗАПИТ: журнал
> відкривають із шухляди каналу, і сторінка, відфільтрована після вибірки,
> віддавала б там два рядки з п'ятдесяти, а «більше немає» означало б «більше
> немає в цих п'ятдесяти».
>
> ⚠ Невідомий `status` — `422 ECR-REQ-0422`
> (`err.ECR-REQ-0422.notificationDeliveryStatus`), як і `state` у задачах.
> Приймається лише ІМ'Я зі списку: число переліку (`2`) — не значення фільтра.
>
> ⚠ `channelId` — фільтр, а не адресація: неіснуючий канал дає порожню
> сторінку, а не `404`. Журнал переживає видалення каналу навмисно.

> **`GET /api/v1/collection-schedules` — параметр** (`UI-09`): `dataSource` —
> код з'єднання (`DataSource.Code`), необов'язковий. Звужує САМ ЗАПИТ (до стелі
> переліку в 1000): вкладку розкладу відкривають із шухляди з'єднання.
> Невідомий код — порожній перелік, а не `404`, як `channelId` вище. Кожен рядок
> несе `dataSourceId` і `dataSourceCode`; ті самі два поля має й
> `GET /api/v1/sources`.

> ✎ **2026-09-28 — сутність збору з вебу** (`ФВ-13.11`, `ФВ-8.11`).
> `POST /sources` — тіло `{ dataSourceId, code, displayName?, entityPath?,
> sourceKind? }` (позиція каталогу `GET /data-sources/{id}/catalog`; каталог
> сервер НЕ перечитує), `201` з `SourceEntityDto`. Код порожній чи довший за
> 200 — `422` (`sourceEntityInvalid`); код уже є в з'єднанні — `409
> ECR-INT-0409` (`sourceEntityDuplicate`). `PUT /sources/{id}/registry` —
> `{ registryDefId | null }`, `200`; довідника немає — `404 ECR-REG-0404`
> (`registryId`); довідник уже тримає інша сутність того ж з'єднання —
> `409 ECR-INT-0409` (`registryAlreadyBound`, AN-34 L4-01: одна сутність на
> довідник у з'єднанні, відв'язка першої звільняє довідник).
> `GET /sources` несе `registryDefId`. Мапінг на поле
> довідника (`POST /entity-field-maps`, `targetKind=RegistryField`) —
> `422 ECR-REQ-0422`, якщо названо `targetRowKey`/`aggregation`
> (`entityFieldMapRegistryFieldMaterialization`), сутність не прив'язана
> (`entityFieldMapRegistryNotBound`) або поле з іншого довідника
> (`entityFieldMapRegistryFieldForeign`).

> ✎ **2026-12-10 — PI-FLOW-C2: дані з вʼюх і запит за шаблоном** (`D-597`, AC-7/8/9).
> `POST /sources` приймає необов'язкове `keyAttribute` (рядок ≤ 128; порожній — `422
> ECR-REQ-0422` `keyAttributeInvalid`), `SourceEntityDto` його повертає: атрибут бізнес-ключа
> (`ext.SourceEntity.KeyAttribute`), за значенням якого рядки вʼюхи / запиту за шаблоном
> зіставляються з записами довідника (синк довідника) і рядками подій (синк подій) замість
> `ID` AF; рядок без значення ключа пропускається з подією `RegistryValueRejected`
> (`sourceRowKeyMissing`) чи прогресом `jobs.sourceRowsKeyMissing`, і прогін про зниклі не судить.
> Вибір шляху читання — за видом сутності: `TemplateView` → вʼюха (`PiSqlClient:[код:]ViewQuery`
> для форми Element/wide, `PiSqlClient:[код:]ViewEventQuery` з межами `StartTime` для EF-форм);
> `ElementTemplate` / `EventTemplate` → запит за шаблоном (`PiSqlClient:[код:]TemplateElementValuesQuery`,
> `PiSqlClient:[код:]TemplateEventValuesQuery`; плейсхолдери `{template}`, `{columns}`), але лише коли
> `ElementListQuery` / `EventQuery` джерела не налаштовані — налаштоване працює як раніше. Форми:
> Element/wide → рядки довідника; EF/wide → довга форма `SourceEventResult` (атрибут на рядок); EF/long
> (`ParameterName`/`ParameterValue`) — як є. Ім'я вʼюхи — у `[…]` з подвоєнням `]`, шаблон і атрибути —
> літералом `N'…'`. Вʼюхи немає в PI — відмова `ECR-INT-0422` (`sourceViewMissing`, `{ view, dataSource }`),
> подія покриття `SourceDataRefused` (`coverageEvents.sourceViewMissing`), задача — `Failed`, нічого не
> видалено, watermark не рухається. Запит за шаблоном без жодного атрибута — `422`
> (`templateAttributesRequired`). Розклад для `TemplateView` дозволено (відмова лишилась `EventTemplateAttribute`).
> `PUT /sources/{id}/key-attribute` (`{ keyAttribute: string|null }`, право `Integration.Manage`) змінює ключ
> після заведення: `null` — зіставлення за `ID`; `404` сутності, `422` `keyAttributeInvalid`; `422
> ECR-REQ-0422` `err.ECR-REQ-0422.keyAttributeLocked` (`{ entity }`) — за цим ключем уже є синхронізовані зв'язки
> (запис довідника цього з'єднання або зв'язок події мапінгу сутності): інший ключ — нова сутність; зміна — у журнал
> структурних змін (`SetSourceEntityKeyAttribute`, повтор без запису). `GET /sources` (`SourceEntityStatus`) несе `keyAttribute`.
> Одне значення ключа в кількох рядках / подіях AF (огляд #1104): синк довідника лишає перший рядок і пише відмову
> `sourceRowKeyDuplicate` (ключ і обидва `ID`); синк подій відкидає ВСІ такі події, пише подію покриття
> `SourceDataRefused` (`coverageEvents.sourceRowKeyDuplicate`, `{ key, attribute, ids }`). В обох випадках знімок /
> читання неповне — зниклі в цьому прогоні не визначаються.

> ✎ **2026-09-29 — зовнішні ідентифікатори запису довідника** (`ФВ-8.10`,
> FEATURE-REGISTRY-SYNC S2; порт `IRegistryExternalKeyStore`). `GET
> /registries/{code}/external-keys` — `PagedResult<RegistryExternalKeyView>` за
> зростанням `id`, `limit` 1…200 (`0` = 50; інше — `422 pageSizeOutOfRange`),
> фільтри `entryId`, `dataSourceId`. `POST` — `{ entryId, dataSourceId, externalId }`,
> `201`; запис відсутній, видалений або з іншого довідника — `404 ECR-REG-0404`
> (`registryEntry`); джерела немає — `404 ECR-INT-0404` (`dataSource`); `externalId`
> порожній чи довший за 200 — `422 ECR-REQ-0422` (`externalKeyInvalid`); пара
> `(dataSourceId, externalId)` уже прив'язана — `409 ECR-REG-0409` (`externalKeyTaken`;
> одночасна вставка — `externalKeyTakenConcurrently`). `DELETE …/{id}` — `204`;
> зв'язок запису іншого довідника — `404 ECR-REG-0404` (`externalKey`). Довідника зі
> шляху немає — `404` (`registry`). Право — на дані довідника: `Registry.EditData`
> або грант `Write` (перелік — `Registry.View` або грант `Read`), без
> `Integration.Manage`.

> ✎ **2026-09-20 — `settings` каналу Smtp: транспорт із налаштувань застосунку.**
> Канал тримає рівно `recipients` (адресати) і `title` (для пошти — префікс
> теми, для Teams — заголовок картки). Сервер, порт, TLS і адресу відправника
> бере ПРОЦЕС (`Smtp:Host`, `Smtp:Port`, `Smtp:UseStartTls`, `Smtp:From`;
> пароль — за іменем секрету, `ФВ-6.11`).
>
> ⛔ `host`, `port`, `useTls`, `from` у тілі `POST`/`PUT …/channels` — `422
> ECR-REQ-0422`, ключ `err.ECR-REQ-0422.notificationChannelTransportFromConfiguration`.
> Досі форма їх приймала, а `SmtpChannelSender` ігнорував: екран обіцяв
> налаштування, якого не ставалося, і лист однаково йшов транспортом процесу.
> Мовчки відкинути їх було б тим самим обманом, лише тихішим.
>
> ⚠ Канали, збережені ДО зміни, читаються далі: зайві поля старого
> `SettingsJson` — невідомі члени, `System.Text.Json` їх пропускає, і у видачі
> їх просто немає. Перше ж збереження такого каналу прибирає їх і зі сховища.
>
> ⚠ Адресати перевіряються ЯК АДРЕСИ (`MailAddress.TryCreate`): для Smtp
> порожній перелік — `422` (`…notificationChannelInvalid`), рядок, що адресою
> не є, — `422` (`…notificationChannelRecipientInvalid`). Друкарська помилка
> інакше спливала б аж рядком `Failed` у журналі доставок.
>
> ⚠ У відповіді кожного каналу є `transportFromConfiguration`: `true` для
> Smtp — екрану є чим пояснити відсутність полів сервера; `false` для Teams,
> де адреса доставки живе в секреті самого каналу.
>
> ✎ **2026-09-21 — `transportConfigured` (адитивне).** Чи є каналу чим
> доставляти: Smtp — `INotificationSender.IsConfigured` процесу (те саме, що
> `notificationTransport.isConfigured` у `GET /health/facts`; порожній
> `Smtp:Host` → `false`), Teams — `hasSecret` (секрет і є адресою вебхука).
> ⛔ Лише булеве: хост, адресант, порт у відповідь не йдуть.
>
> ✎ **2026-09-21 — «налаштовано» = «можна надіслати».** Для Smtp і
> `isConfigured`, і `transportConfigured` — `true` лише коли непорожні (після
> trim) **обидва** `Smtp:Host` і `Smtp:From`; хост без адресанта → `false`, і
> `OutboxDispatcher` лишає події в черзі без спроби. Умова одна —
> `SmtpNotificationSender.IsConfigured`.

> ✎ **2026-11-24, `D-609` (P-1124-3): ендпоінти `/api/v1/reports*` і порт `IReportSnapshotBuilder` прибрано разом із конструктором звітів і зрізами. Абзаци нижче про `/reports` — історія рішень.**
>
> ✎ **R7 — `GET /reports/snapshots/{id}/export.xlsx`.** Книга приходить
> ВІДПОВІДДЮ, без `202` і фонової задачі: аркуш плаский, стеля —
> `ExportSnapshotHandler.MaxRows` = 50 000 рядків, понад неї `422 ECR-RPT-0422`,
> ключ `err.ECR-RPT-0422.exportTooLarge`. Доступ — `Report.Export` ПЛЮС грант
> `Read` на проєкт зрізу; чужий зріз = неіснуючий (`404`), як у `…/rows`.
>
> ✎ **X-1 / X-8 (аудит 2026-11, рішення PO 11.11) — імена файлів експорту.**
> `GET /documents/{id}/export/{exportId}` віддає файл з іменем
> `{назва документа} ({File Number}) {період}.{xlsx|zip|json}`, а
> `GET /reports/snapshots/{id}/export.xlsx` —
> `{назва звіту} ({код звіту}) {період} #{id}.xlsx`. Період: `2026-11` (місяць),
> `Q2 2026` (квартал), `2026` (рік), інакше `2026-P05`. Назва — мовою
> замовника; заборонені у Windows символи замінюються, основа імені — до 100
> символів (ріжеться назва, а не код і період). Заголовок:
> `Content-Disposition: attachment; filename="<ASCII-запасне>"; filename*=UTF-8''<повне>`.
> Ключа сховища (`exportId`) в імені немає. Тіло й схема не змінюються.
>
> ⚠ **Числа в книзі мають 15 значущих цифр, а не 16.** Excel зберігає число
> `double` — це формат книги, не наш вибір, — тож `decimal(38,16)` бази в неї
> повністю не поміщається. Для звірки без утрат лишається `GET …/rows`, де
> число їде десятковим. Рішення «усюди 16 знаків» стосується ЗБЕРІГАННЯ;
> книга його не витримує, і мовчати про це дорожче, ніж назвати.
>
> ⛔ D-52a не зсувається: це вивантаження ЗРІЗУ, а не державної форми. PDF
> держформи лишається в SSRS (`D-52`).

> **Опис звіту — дані, а не конструктор звітів** (`ФВ-10.4`, `ФВ-10.6`,
> директива №09 `W7`). Веб-переглядач і конструктор звітів ТЗ виносить за
> обсяг: рендеринг лишається в SSRS (`D-52`). Ці чотири маршрути не роблять
> звіту — вони заводять РЯДОК, без якого `POST /reports/{code}/build` не має
> за що зачепитися.
>
> ⛔ Причина, чому вони знадобилися, вимірювана: `rpt.ReportDef` і
> `rpt.ReportVersion` не створювало НІЩО — ні код, ні seed, ні тести. Тобто
> побудова зрізу існувала, була доступна з інтерфейсу і не могла завершитися
> успіхом жодного разу: версія резолвиться за кодом, а кодів у базі не було.
>
> ⛔ `POST /reports` створює опис РАЗОМ із першою версією-чернеткою. Два кроки
> означали б стан, у якому в переліку є звіт, що мовчки відмовляє на кожну
> побудову: `ReportDef` без версії побудувати не можна взагалі.
>
> ⛔ Правити версію не можна — лише завести НОВУ (`POST …/versions`), як у
> методології (`ФВ-9.1`). Опублікована версія незмінна, бо на її колонки
> посилаються вже побудовані зрізи, які читає SSRS.
>
> ✎ R5 (`D-52a`): `rules` у `POST /reports` і `POST …/versions` приймає
> необов'язкове `rules: [{ when, then: { set: { column, value } } | { hideRow: true } }]`
> (схема 2 `RulesJson`, `02b` §8a). Зламане правило — `422 ECR-RPT-0422`,
> ключ `err.ECR-RPT-0422.rule` (`ruleNo`, `part`, `reason`), при СТВОРЕННІ версії.
>
> ✎ R6 (`D-52a`): там само — необов'язкове
> `parameters: [{ code, type, required, default }]` (`02b` §8a): те, на що
> посилається `@Code` у виразах правил. Типи — `Number`/`Text`/`Boolean`/`Date`,
> той самий словник, що в `POST /expressions/validate`. Зламане оголошення —
> `422 ECR-RPT-0422`, ключ `err.ECR-RPT-0422.parameter`; `default` не того типу —
> `err.ECR-RPT-0422.parameterType`.
>
> ✎ R8 (`D-52a`): там само — необов'язкове
> `layout: { groupBy, totals: [{ column, fn }], showGroupHeader }` (`02b` §8a):
> **одна** група й підсумки (`sum`/`count`/`avg`/`min`/`max`). Колонки
> групування й підсумків мусять бути ОПИСАНІ у версії, `sum`/`avg` — лише над
> числовими; інакше `422 ECR-RPT-0422`, ключ `err.ECR-RPT-0422.layout` (`part`,
> `reason`).
>
> ⛔ Макет **не змінює зрізу**: `rpt.ReportRow` лишається плоским, а
> `ContentHash` — тим самим, що й без макета (`D-53`, зміна адитивна). Він
> застосовується на ВИДАЧІ — `GET …/rows` віддає рядки в порядку груп і додає
> поля `groups`, `totals`, `showGroupHeader`, а книга `.xlsx` малює ті самі
> групи й підсумки, беручи числа з тієї самої сторінки. ⚠ Групи й підсумки
> рахуються по всьому зрізу, тож приходять однакові на кожній сторінці; з
> макетом `cursor` означає «скільки рядків уже віддано», а не останній `RowNo`
> (без макета це те саме число).
>
> ✎ R9 (`D-52a`): кожна колонка в `columns` приймає необов'язкове
> `nameL10n: { "<код мови>": "<підпис>" }` (`02b` §8a) — підпис колонки мовами
> каталогу. Порожня назва або ключ, що не є кодом мови, — `422 ECR-RPT-0422`,
> ключ `err.ECR-RPT-0422.columnName` (`columnCode`, `language`, `part`).
>
> ⚠ `GET …/rows` віддає в кожній колонці `name` — підпис уже МОВОЮ ЗАПИТУ
> (`ICurrentUser.Language`: профіль → `Accept-Language` → `en`), із розгорнутим
> фолбеком `мова → en → код колонки`. Заголовки книги `.xlsx` — ті самі, з тієї
> самої сторінки. Опис без `nameL10n` дає `name` = `code`, тобто рівно те, що
> віддавалося до `R9`.
>
> ⛔ Назва — ПОДАННЯ: у `rpt.ReportRow` вона не потрапляє, і `ContentHash` її не
> бачить (`D-53`). Інакше перейменована колонка читалася б сумою як підміна
> звіту.
>
> ⛔ **Значення** параметрів задаються при побудові — `POST /reports/{code}/build`,
> поле `parameters: { "Code": значення }`, — і зводяться з оголошеннями чинної
> версії В ОБРОБНИКУ, до постановки задачі в чергу. Тому невідоме ім'я
> (`err.ECR-RPT-0422.parameterUnknown`), обов'язковий параметр без значення і без
> `default` (`err.ECR-RPT-0422.parameterRequired`) і значення не того типу
> (`err.ECR-RPT-0422.parameterType`) дають `422` у відповіді на сам запит. У
> задачі це було б «задача завершилася помилкою» через хвилину, коли запит давно
> повернув `202` і виправляти вже нема чого. Використані значення (із
> підставленими замовчуваннями) лягають у `rpt.ReportSnapshot.ParametersJson`.
>
> ⚠ Публікація (`POST …/publish`) стоїть під тим самим правом, що й
> редагування, а не під власним. Це НЕ те саме, що публікація методології
> (`Calculation.Publish`, `D-40`, правило чотирьох очей): та тихо змінює числа
> у вже поданих формах, а ця не змінює жодного побудованого зрізу — зріз
> незмінний і назавжди прив'язаний до версії, за якою його побудували
> (`ФВ-9.17`). Наступна побудова візьме нову версію і дасть НОВИЙ зріз із
> власною контрольною сумою.
>
> ⚠ `Report.EditDefinition` — небезпечне право (`IsDangerous = 1`), і не через
> ризик втратити дані. Вбудована роль `Approver` має шаблон `Report.%`, виданий
> тоді, коли вся родина означала «дивитися, будувати, подавати,
> вивантажувати». Авторство державної форми — інша річ, і роздати його кожному
> погоджувачу правкою одного рядка каталогу було б зміною повноважень людей
> без жодного рішення (`ФВ-6.12`, `D-40`).
> ✎ 2026-09-28: рішення людини на `Q-153` (`D-203`) — `Approver` право
> отримує, але явним окремим рядком seed; позначка `IsDangerous = 1` лишається,
> і шаблони інших ролей його не роздають.
>
> ✎ 2026-12-16 (campaign-attention): `GET /api/v1/campaign/summary` ПРИБРАНО — екран перейшов на
> `GET /api/v1/campaign/documents` (нижче); `ICampaignSummaryStore.ListAsync` лишився як еталон правила станів у
> тестах сховищ. Нижче — історія рішення, правила класів і строку чинні для нового кінця.
>
> ⛔ `GET /api/v1/campaign/summary?periodKey=` (`BE-22`) — огляд кампанії по
> ВСІХ проєктах періоду: лічильники етапів (`documents`, `draft`, `submitted`,
> `approved`, `rejected`) і скільки побудовано поточних зрізів. **Межі грантів
> тут немає навмисно** — пряме рішення людини на `Q15-07`: замість неї окреме
> право `Report.ViewCampaign`, яке видається явно. Тому воно теж небезпечне
> (`IsDangerous = 1`) і з шаблону `Report.%` не приїжджає. Значень у відповіді
> немає жодного — лише лічильники; інакше право на огляд стало б обходом
> грантів. Перелік має стелю `GetCampaignSummaryHandler.MaxProjects`, і
> `totalProjects` каже, скільки проєктів насправді: обрізана відповідь не
> прикидається повною.
>
> ✎ 2026-09-21 (адитивно): `totals { projects, documents, draft, submitted,
> approved, rejected, snapshots, done, overdue, atRisk, inProgress }` — по ВСІХ
> проєктах періоду одним агрегатом, без стелі переліку; у кожному рядку —
> `progress` (`Done`/`Overdue`/`AtRisk`/`InProgress`) і `submissionDeadline`
> (строк подання = `Period.ComputedGraceAt`, момент `Open → Grace`, у поясі
> проєкту, виключно; `null` — межі не пораховано). «Готово» — усі документи
> затверджено **і** є поточний зріз; «прострочено» — строк минув; «під
> ризиком» — до останнього дня подання ≤ `Campaign:AtRiskDays` (типово 3) діб
> поясу проєкту. Рішення людини, підтверджене в чаті клієнтської сесії
> 2026-09-21; правило — `CampaignProgressRule`.
>
> ✎ 2026-12-16 (campaign-attention, макет ★ `docs/design/hybrid/campaign`): `GET /api/v1/campaign/documents?periodKey=
> &filter=&projectId=&search=&cursor=&limit=` — кампанія **по документах** усіх проєктів періоду (`B1`), право те саме.
> Відповідь: `totals` (документи за найгіршим станом, аркуші за станами для смуги потоку, класи
> `overdue/atRisk/inProgress/done`, `attention/rework/onTrack`) по ВСІХ документах; `nextDeadline`; `projects` (останній
> день, діб до нього, затверджено, прострочено, під ризиком, кінець вікна — `B3`, власник); `items` — сторінка рядків
> «спершу найгірші» (`attention`: `Overdue` → `AtRisk` → `Rework` → `OnTrack` → `Done`, далі менше діб, більше
> відхилених, довше очікування), `matching`, `nextCursor` (курсор — ключ порядку; зіпсований — перша сторінка), `limit`
> 1–100 (типово 50). Фільтр (чип, проєкт, пошук) — сервер. **Строк документа** — за правилом ЙОГО шаблону в проєкті
> (`ProjectTemplate.RuleKind`: помісячне з власним набором зсувів — опівніч `PeriodEnd + GraceOffsetDays` набору, обрізана
> вікном шаблону; «усе вікно, всі дані» — кінець року вікна; лише в активному проєкті), інакше проєктний
> `Period.ComputedGraceAt` (`TemplatePeriodRule.SubmissionDeadlineUtc`; `ownLastDay` — відрізняється від проєктного).
> Строку погодження ні шаблон, ні проєкт не задають, тож критерію «чекає погодження задовго» немає (рішення власника
> 16.12: без нових налаштувань); скільки чекає поданий аркуш (`waitingSince/waitingDays`, `ApprovalState.SubmittedAt`) —
> лише факт. `canOpen` (`B4`) — те саме рішення, що картка документа (`Document.View` у проєкті ∧ видимість / звужена роль
> / надання учасника). R-1: усе, що залежить від станів аркушів, — `null`, фільтр класів не застосовується
> (`filterApplied = false`), порядок — за кодами.
>
> ✎ 2026-12-17 (F-6, нічний прогін L9): `totals` і `nextDeadline` — по документах **обсягу** = період ∩ `projectId` ∩
> `search` (не «по ВСІХ», як вище); фільтр класу (`filter`) обсяг не звужує — лічильник чипа = `matching` за цим чипом.
> `totals.projects` — проєктів в обсязі (з пошуком — з знайденими документами). `projects` лишається повним переліком
> періоду (вибір проєкту, секції); «у періоді немає документів» клієнт рахує з `Σ projects[].documents`. Форма відповіді
> не змінилась; описи полів у `openapi.snapshot.json` (`CampaignDocumentsResponse.Totals` «по ВСІХ документах періоду»)
> оновляться разом зі знімком контракту.
>
> ⛔ **B2 — розширення `Q15-07`** (рішення власника 16.12): «лише лічильники» доповнено **іменами тих, хто має діяти**
> по документу (`nextStep { actor: DataEntry | Approver | None, names, namesTruncated }`), і для проєктів, на які в
> читача кампанії немає гранту. Лише відображувані імена (`D-86`), не більше 5 на роль: введення даних — подавачі
> відхилених аркушів і автор документа; погоджувачі — носії ролі поточного кроку маршруту з грантом `Approve` на проєкт
> (дійсні сьогодні, область охоплює проєкт), без маршруту — будь-яка роль з таким грантом, режим власника — автор.
> Це передфільтр (як `IStepApproverStore`), без рішення `CanApprove` на кожного: точний список — у картці документа.

> **Опис довідника і його записи — різні маршрути** (`ФВ-8.12`).
> `GET /registries` віддає перелік для вибору: десятки довідників, самі
> метадані. `GET /registries/{code}/definition` віддає ОДИН довідник у
> повноті — поля, зв'язки, правила, мапінг, — тобто те, що конструктор показує
> чотирма вкладками, а зібрати можна лише з чотирьох таблиць. Класти це в
> перелік означало б робити три зайві запити на кожне відкриття сторінки
> довідників.
>
> ⛔ Чотири області приходять ОДНІЄЮ відповіддю. Вони описують один об'єкт і
> читаються разом: поле, наповнюване ззовні, без мапінгу поруч виглядає як
> звичайне, а правило `CrossRegistry` без переліку зв'язків не має контексту.
> Чотири запити давали б чотири різні моменти часу на одному екрані.
>
> ⛔ `PUT` стоїть під `Registry.EditDefinition`, а не `Registry.EditData`: це
> різні люди. Той, хто заводить речовину, і той, хто вирішує, що в довіднику
> речовин узагалі є поле «клас небезпеки», — не одна роль (`ФВ-8.12`).
>
> ⚠ Видів правил довідника **чотири** (директива №06 `H-10`): `RequiredWhen`,
> `UniqueWithin`, `Expression`, `CrossRegistry`. П'ятого — `ValidityWindow` —
> немає навмисно: вікно чинності це **поля запису** `ValidFrom`/`ValidTo`
> (`ФВ-8.5`), а не правило, і правило-дублер дало б два джерела істини про
> чинність, які розійшлися б мовчки на межі вікна.

> **`POST /registries` заводить довідник-контейнер, без жодного поля**
> (директива №11, T4). До цього маршруту в контролері не існувало взагалі:
> `RegistriesController` умів лише читати перелік і правити опис НАЯВНОГО
> довідника — сам довідник заводив тільки офлайновий seed, тобто новий
> довідник, якого там немає, не міг з'явитися в системі жодним шляхом,
> доступним людині.
>
> ⛔ Право те саме, що на `PUT …/{code}/definition` — `Registry.EditDefinition`,
> а не окреме: заведення довідника і зміна складу його полів — той самий клас
> рішення, і ухвалює його одна й та сама людина.
>
> ⚠ Дублікат коду відхиляється `409` (`ECR-REG-4091`), а не мовчазним
> перезаписом: код — те, чим на довідник посилаються поля-посилання інших
> довідників і колонки шаблону типу `Lookup`.

> **Методології читаються двома різними маршрутами, і це не дублювання**
> (`ФВ-9.15`). `GET /methodologies` віддає те, чим **рахують**: лише
> опубліковані версії, з обчисленою межею вікна дії. `GET
> /methodologies/{id}/versions` віддає те, що **правлять**: усі версії, включно
> з чернетками, і без вікна — у чернетки його немає.
>
> ⛔ Один маршрут із параметром «показати й чернетки» мав би дві відповіді на
> питання, чи можна взяти цю версію в розрахунок. Помилка тут не має симптому:
> незавершена версія порахувала б числа, і побачити це можна було б лише за
> розбіжністю в поданому звіті.
>
> ⚠ Формула адресується **кодом**, а не ключем: код — те, чим на неї
> посилаються вирази (`!Name`), і саме тому `PUT` створює її й змінює однією
> дією. Порядок обчислення (`evaluationOrder`) віддається, але не приймається:
> він топологічний і рахується при публікації (`ФВ-9.4`).

> **Каталог розділений на дві області** (`D-114`). `scope=public` анонімний —
> сторінка входу потребує підписів кнопок раніше, ніж хтось автентифікований;
> туди входять форма входу, загальний chrome і помилки автентифікації.
> `scope=private` — усе інше, лише після входу: підписи адміністративних
> областей і назви прав не мають бути видимі тому, хто ще не увійшов
> (`ФВ-14.2`). Кожна область має **власний** `ETag = revision`; на
> `If-None-Match` — `304`. Тексти помилок (`err.<код>`, `ФВ-14.9a`) розподілені
> між областями за тим самим правилом: помилки входу — публічні, решта — ні.

> **Діагностика доступу — два маршрути, а не один із параметром** (`H-21`).
> `my-groups` віддає **власні** групи і не потребує права: людина, яка після
> входу бачить порожні екрани, має отримати відповідь «чому» без звернення до
> адміністратора, а власні SID вона й так бачить у своєму квитку.
> `users/{id}/groups` віддає те саме про **чужий** запис і тому стоїть під
> `Security.ManageUsers`.
>
> ⚠ Один маршрут із `?userId=` мав би дві різні відповіді на питання «яке
> право потрібне» — тобто рядок у цій таблиці, який не можна заповнити чесно.
>
> ⛔ Членство в групах приходить **із квитка** (`ФВ-6.15a`), а квитка чужої
> сесії в нас немає (`P-02`). Тому відповідь про чужого користувача називає
> `groupsFromTicket: false` **явно**: порожній перелік груп там означає «ми не
> знаємо», а не «людина в жодній групі не перебуває», і сплутати ці два стани
> — рівно той дефект, заради якого маршрути й заведені.

> **Зв'язки таблиць живуть під ВЕРСІЄЮ, а не під шаблоном** (`ФВ-2.12`,
> `ФВ-2.13`). Зв'язок посилається на `cfg.TableDef.Id`, а таблиці належать
> версії; маршрут під шаблоном мусив би питати «якої версії таблиця», тобто
> той самий ідентифікатор іншим шляхом. Версія в адресі ще й задає межу
> правки: `PUT` і `DELETE` приймає лише **чернетка** — опублікована версія
> структурно заморожена (`ФВ-7.1`, `ECR-TMPL-0409`), і зв'язок є структурою,
> бо від нього залежить, звідки в таблиці беруться числа.
>
> ⚠ Зв'язок адресується **кодом** (`UQ_TableRelationDef`), як і формула
> методології (`D2-147`): код задає викликач, тому `PUT` створює зв'язок і
> змінює його однією дією, а повторний запит із тим самим тілом дає той самий
> стан.
>
> ⛔ Окремого маршруту «перелік таблиць версії» немає навмисно: таблиці для
> вибору джерела й приймача бере `GET …/structure`. Другий перелік тих самих
> таблиць розійшовся б із першим на першій же зміні структури, і форма
> пропонувала б вибрати таблицю, якої у версії вже немає.

---

<a id="dto"></a>
## 10. DTO

```csharp
// src/Ecr.Application/Templates/Dto/TemplateDiffDto.cs

using Ecr.Domain.Enums;

namespace Ecr.Application.Templates.Dto;

/// <summary>
/// Diff двох версій шаблону. Зіставлення — **за ідентичністю** (`Code`,
/// `RowKey`), не за позицією: інакше будь-яке перевпорядкування дало б
/// «змінено все».
/// </summary>
/// <param name="Changes">Зміни з класифікацією за ризиком (`ФВ-7.3`).</param>
/// <param name="AffectedDocumentCount">Скільки документів прив'язано до вихідної версії.</param>
public sealed record TemplateDiffDto(
    IReadOnlyList<TemplateChangeDto> Changes,
    int AffectedDocumentCount);

/// <param name="ElementPath">Шлях: <c>Sheet.Table.Column</c> або <c>Sheet.Table.RowKey</c>.</param>
/// <param name="Kind">`Added` / `Removed` / `Modified` / `Presentation`.</param>
/// <param name="ChangeClass">Клас ризику; `Breaking` у версії з документами — відмова.</param>
/// <param name="OldValue">Значення до зміни; <c>null</c> для <c>Added</c>.</param>
/// <param name="NewValue">Значення після зміни; <c>null</c> для <c>Removed</c>.</param>
public sealed record TemplateChangeDto(
    string ElementPath,
    string Kind,
    ChangeClass ChangeClass,
    string? OldValue,
    string? NewValue);
```

```csharp
// src/Ecr.Application/Templates/Dto/TemplateStructureDto.cs

using Ecr.Application.Documents.Dto;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Templates.Dto;

/// <summary>
/// Структура опублікованої версії — те, що віддається клієнту й кешується за
/// ключем <c>v{id}:r{rev}</c> (`ФВ-2.5`).
/// </summary>
public sealed record TemplateStructureDto(
    int TemplateVersionId,
    int PresentationRevision,
    bool IsEditable,
    IReadOnlyList<SheetDto> Sheets);

public sealed record SheetDto(
    int Id, string Code, LocalizedText NameL10n, int Ordinal,
    string? SheetGroup, bool IsMandatory, bool IsVisible,
    IReadOnlyList<TableDto> Tables);

public sealed record TableDto(
    int Id, string Code, TableLayoutKind LayoutKind, TableRowMode RowMode,
    int? MaxDynamicRows,
    IReadOnlyList<ColumnDto> Columns,
    IReadOnlyList<TemplateRowDto> Rows);

/// <summary>
/// Рядок у СТРУКТУРІ шаблону — опис, а не дані.
/// </summary>
/// <remarks>
/// ⚠ Окремий тип від <see cref="RowDto"/> (`Q-012`). Той описує рядок
/// ДОКУМЕНТА і несе <c>Cells</c>, <c>RowVersion</c> та <c>IsOrphaned</c> — усе
/// три належать <c>doc.TableRow</c> і в структурі шаблону не існують:
/// значень там немає, версії рядка немає, а осиротіти може лише посилання в
/// даних. Спільний тип означав би, що половина полів відповіді завжди
/// порожня, і клієнт не міг би відрізнити «немає значення» від «тут значень
/// не буває».
/// </remarks>
/// <param name="RowKey">Стабільна бізнес-ідентичність (`R-B6`).</param>
/// <param name="Ordinal">Порядок відображення; презентаційне поле.</param>
/// <param name="RowKind">Вид рядка: <c>Item</c>, <c>Group</c>, <c>Balance</c>, <c>Note</c>.</param>
/// <param name="Label">Локалізований підпис.</param>
/// <param name="ParentRowKey">Батьківський рядок в ієрархії; <c>null</c> — корінь.</param>
/// <param name="IsReadOnly">Рядок недоступний для введення.</param>
public sealed record TemplateRowDto(
    string RowKey,
    int Ordinal,
    string RowKind,
    string? Label,
    string? ParentRowKey,
    bool IsReadOnly);
```

```csharp
// src/Ecr.Application/Registries/Dto/RegistryEntryDto.cs

using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Registries.Dto;

/// <summary>
/// Запис довідника для UI і резолвінгу. У комірці зберігається
/// <see cref="Id"/>, а не <see cref="Display"/> (`ФВ-8.8`) — саме тому
/// перейменування не змінює історичні дані.
/// </summary>
public sealed record RegistryEntryDto(
    long Id,
    string Code,
    string Display,
    long? ParentEntryId,
    DateOnly? ValidFrom,
    DateOnly? ValidTo);

/// <summary>Створення або оновлення запису довідника.</summary>
/// <param name="Id"><c>null</c> — створення нового запису; інакше — оновлення наявного.</param>
/// <param name="RegistryDefId">Довідник, до якого належить запис.</param>
/// <param name="Code">Стабільний код; не змінюється при перейменуванні (`ФВ-8.8`).</param>
/// <param name="Display">Локалізована назва для показу.</param>
/// <param name="ParentEntryId">Батьківський запис в ієрархії; <c>null</c> — корінь.</param>
/// <param name="Values">Значення полів: код поля → значення відповідного типу.</param>
public sealed record RegistryEntryUpsertDto(
    long? Id,
    int RegistryDefId,
    string Code,
    LocalizedText Display,
    long? ParentEntryId,
    IReadOnlyDictionary<string, object?> Values);
```

```csharp
// src/Ecr.Application/Calculations/Dto/SimulationResultDto.cs
namespace Ecr.Application.Calculations.Dto;

/// <summary>
/// Результат прогону методології **без запису** (`ФВ-13.5`): що вийде, якщо
/// опублікувати.
/// </summary>
/// <param name="Outputs">Код виходу → значення й одиниця.</param>
/// <param name="DiffWithPublished">
/// Різниця з чинною опублікованою версією. Порожня — версія нічого не змінює;
/// саме це і треба бачити перед публікацією (`ФВ-9.6`).
/// </param>
/// <param name="Trace">Покроковий журнал; у симуляції завжди повний.</param>
public sealed record SimulationResultDto(
    IReadOnlyDictionary<string, decimal> Outputs,
    IReadOnlyDictionary<string, decimal> DiffWithPublished,
    IReadOnlyList<string> Trace);
```

```csharp
// src/Ecr.Application/Documents/Dto/PatchCellsRequest.cs
namespace Ecr.Application.Documents.Dto;

/// <summary>
/// Пакетна зміна комірок. Часткове застосування заборонене: конфлікт у
/// будь-якому рядку відхиляє весь батч (B04 §2.3).
/// </summary>
/// <param name="TableInstanceId">Екземпляр таблиці.</param>
/// <param name="PeriodKey">Ключ періоду.</param>
/// <param name="Origin">Джерело зміни: <c>UserEdit</c>, <c>Import</c>, <c>Recalculation</c>.</param>
/// <param name="Rows">Рядки зі змінами.</param>
public sealed record PatchCellsRequest(
    long TableInstanceId,
    int PeriodKey,
    string Origin,
    IReadOnlyList<PatchRow> Rows);

/// <summary>
/// Рядок у пакетній зміні.
/// </summary>
/// <param name="RowKey">Ідентичність рядка.</param>
/// <param name="BaseVersion">
/// Версія рядка, від якої відштовхується клієнт (hex <c>rowversion</c>).
/// <c>null</c> означає <b>створення</b> нового рядка (R-B2).
/// </param>
/// <param name="Cells">Зміни комірок.</param>
public sealed record PatchRow(
    string RowKey,
    string? BaseVersion,
    IReadOnlyList<PatchCell> Cells);

/// <summary>
/// Зміна однієї комірки. Три різні операції (R-B4):
/// значення — записати; <c>Value = null</c> — стерти (рядок видаляється);
/// <c>IsEmpty = true</c> — явна порожнеча; поле відсутнє в запиті — не чіпати.
/// </summary>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="Value">Значення; <c>null</c> = стерти.</param>
/// <param name="IsEmpty">Явна порожнеча.</param>
public sealed record PatchCell(
    string ColumnCode,
    object? Value,
    bool IsEmpty = false,
    string? OverrideReason = null,
    ExpectedCellValue? Expected = null,
    IReadOnlyList<decimal?>? ExpectedParts = null);
```

```csharp
// src/Ecr.Application/Documents/Dto/PatchCellsResponse.cs
namespace Ecr.Application.Documents.Dto;

/// <summary>Результат пакетної зміни.</summary>
/// <param name="AppliedCells">Скільки комірок записано.</param>
/// <param name="RowVersions">Нові версії рядків, зачеплених цим запитом (не всієї таблиці): <c>RowKey</c> → Base64 (AN-162).</param>
/// <param name="Validation">Результати валідації рівнів, які не блокують запис (R-B3).</param>
public sealed record PatchCellsResponse(
    int AppliedCells,
    IReadOnlyDictionary<string, string> RowVersions,
    IReadOnlyList<ValidationMessageDto> Validation);

/// <summary>Повідомлення валідації.</summary>
/// <param name="Severity">Рівень: <c>Info</c>/<c>Warning</c>/<c>Error</c>.</param>
/// <param name="RuleCode">Код правила з <c>cfg.ValidationRule</c>.</param>
/// <param name="Message">Локалізований текст.</param>
/// <param name="RowKey">Рядок, якого стосується; <c>null</c> — рівень таблиці.</param>
/// <param name="ColumnCode">Колонка; <c>null</c> — рівень рядка.</param>
public sealed record ValidationMessageDto(
    string Severity,
    string RuleCode,
    string Message,
    string? RowKey,
    string? ColumnCode);
```

```csharp
// src/Ecr.Application/Documents/Dto/CellConflictDto.cs
namespace Ecr.Application.Documents.Dto;

/// <summary>
/// Конфлікт паралельного редагування. Повертається в
/// <c>Extensions2.conflicts</c> при <c>ECR-CELL-0409</c>.
/// «Перезаписати мовчки» не є опцією: користувач має побачити розбіжність.
/// </summary>
public sealed record CellConflictDto(
    string RowKey,
    string ColumnCode,
    object? YourValue,
    object? TheirValue,
    string TheirUser,
    DateTime TheirChangedAt,
    string CurrentVersion,
    IReadOnlyList<decimal?>? TheirParts = null);
```

```csharp
// src/Ecr.Application/Documents/Dto/TableSliceDto.cs
namespace Ecr.Application.Documents.Dto;

/// <summary>
/// Зріз таблиці для grid. Порожні комірки не передаються — клієнт бере
/// <c>DefaultValue</c> з опису колонки (ФВ-3.8).
/// Бюджет усієї операції: p95 1.5 с на 500×60 (tz/08 §8.2).
/// </summary>
/// <param name="CellConfirmations">
/// Комірки, дозволені лише після ЯВНОГО підтвердження оператора
/// (<c>ФВ-2.16</c>, <c>AllowWithConfirmation</c>, <c>#43</c>). Ключ — той
/// самий формат, що й у <c>CellPermissions</c>; значення — пояснення для
/// діалогу підтвердження.
/// </param>
public sealed record TableSliceDto(
    long TableInstanceId,
    int PeriodKey,
    IReadOnlyList<ColumnDto> Columns,
    IReadOnlyList<RowDto> Rows,
    IReadOnlyDictionary<string, string> CellPermissions,
    IReadOnlyDictionary<string, string> CellConfirmations);

/// <summary>Опис колонки для клієнта.</summary>
/// <remarks>
/// ⚠ <c>IsRequiredByMethodology</c> — колонка є обов'язковим входом
/// (<c>Domain.Entities.Calculations.MethodologyRequiredInput</c>) бодай
/// однієї методології, чинної зараз для цієї таблиці. Інша вісь, ніж
/// <c>IsRequired</c>, але на екрані обидві позначаються однаково (`*` у
/// заголовку) — з погляду оператора різниця джерела не має значення.
/// </remarks>
public sealed record ColumnDto(
    int Id,
    string Code,
    string Header,
    string DataType,
    int Ordinal,
    bool IsReadOnly,
    bool IsRequired,
    string? DisplayFormat,
    string? DefaultValue,
    int? LookupRegistryDefId,
    int? UnitId,
    string? UnitSymbol,
    byte? Precision = null,
    byte? Scale = null,
    bool IsRequiredByMethodology = false);

/// <summary>Рядок зі значеннями. Ключ у <paramref name="Cells"/> — код колонки.</summary>
/// <param name="RowKey">Ідентичність рядка.</param>
/// <param name="Ordinal">Позиція.</param>
/// <param name="RowKind">Режим рядків таблиці.</param>
/// <param name="Label">Підпис для фіксованих рядків.</param>
/// <param name="RowVersion">Версія для оптимістичного блокування.</param>
/// <param name="Cells">Значення; ключ — код колонки. Присутній ключ зі значенням
/// <c>null</c> означає <b>явну порожнечу</b>, відсутній ключ — «не заповнювали» (R-B4).</param>
/// <param name="IsOrphaned">
/// Рядок посилається на запис реєстру, що втратив чинність (ФВ-8.13).
/// ⚠ Читається зі збереженого поля <c>doc.TableRow.IsOrphaned</c>, а не
/// обчислюється при читанні: перерахунок на кожен зріз не вкладається в
/// бюджет 400 мс. Читання не блокує, <c>Submit</c> блокує.
/// </param>
public sealed record RowDto(
    string RowKey,
    int Ordinal,
    string RowKind,
    string? Label,
    string RowVersion,
    IReadOnlyDictionary<string, object?> Cells,
    bool IsOrphaned = false);
```

---

<a id="observability"></a>
## 11. Спостережуваність

**Логи** — вбудований `ILogger<T>`, структуровані. Обов'язкові поля:
`CorrelationId`, `UserId`, `DocumentId`/`TemplateVersionId` де доречно.
**Секрети і паролі не логуються ніколи** (ФВ-6.11) — це перевіряється тестом.

**`CorrelationId`** — ✎ WEB-6 (аудит 2026-12): генерує СЕРВЕР для кожного запиту (32 hex), значення клієнта
ідентифікатором НЕ стає. Повертається у відповіді (`X-Correlation-Id`) і в тілі помилки; саме він іде в
`aud.SecurityEvent`, задачі черги й лог. Заголовок `X-Correlation-Id` клієнта (лише `A-Za-z0-9-_`, до 64 символів)
пишеться тільки в лог окремим полем `ClientCorrelationId` (у scope запиту).

**Метрики** (`System.Diagnostics.Metrics`, лічильники з префіксом `ecr.`):

| Метрика | Тип | Навіщо |
|---|---|---|
| `ecr.cells.read` | Histogram (ms) | бюджет п.3 |
| `ecr.cells.write` | Histogram (ms) | бюджет п.5 |
| `ecr.formula.evaluate` | Histogram (ms) | бюджет п.7 |
| `ecr.access.profile.build` | Histogram (ms) | має бути раз на сесію |
| `ecr.job.duration` | Histogram (s) | фонові задачі |
| `ecr.calc.full_year` | Histogram (s) | **бюджет ≤ 10 хв** (ПРД-13) |
| `ecr.conflict.count` | Counter | конкурентність |
| `ecr.consistency.issues` | Counter | знахідки `ConsistencyCheckJob` |
| `ecr.job.start_latency` | Histogram (ms) | **бюджет `< 10 с` авто / `< 5 с` ручний** (`ФВ-12.2`, `tz/08` §8.3); тег `job` |

**Правило:** якщо ендпоінт є в таблиці бюджету `tz/08` §8.2 — він **зобов'язаний**
мати метрику. Інакше твердження «вкладаємося» нічим не перевірити.

---

<a id="health"></a>
## 12. Health

| Шлях | Що перевіряє |
|---|---|
| `/health/live` | процес живий; без звернень до БД |
| `/health/ready` | БД доступна, міграції застосовані, метадані прогріті |
| `/health/db` | редакція, версія, RCSI, файлові групи, запас партицій |
| `/health/jobs` | планувальник живий, немає задач у стані `Failed` понад поріг |
| `/health/sources` | доступність зовнішніх джерел і журнал покриття |

`/health/db` **обов'язково** повідомляє поточний режим редакції і **що система
втрачає** в цьому режимі — наприклад «перебудова індексів потребує вікна
обслуговування» (АРХ-7 п. 5).

---

<a id="migrations"></a>
## 13. Міграції і SQL поза EF

Межа проходить між **формою** і **фізичним розміщенням**.

**EF Core міграції** створюють **форму**: таблиці, стовпці з типами й
довжинами, ключі, FK, індекси, `CHECK`-обмеження, іменовані `DEFAULT`-обмеження,
`SEQUENCE`. Це артефакт розгортання, який накочує конвеєр окремим обліковим
записом (`D-14`).

**Окремі SQL-скрипти** (`src/Ecr.Infrastructure/Persistence/Sql/`) відповідають
за **фізичне розміщення** і серверні об'єкти, бо їх виконує SQL Agent під
окремим principal (`D-66`) — застосунок не має DDL-прав:

| Скрипт | Що |
|---|---|
| `01-filegroups.sql` | `DATA_HOT`, `DATA_ARCHIVE`, `AUDIT`, `INDEXES` |
| `02-partitions.sql` | `pf_ByPeriodKey`, `ps_ByPeriodKey`, `pf_AuditByMonth`, `ps_AuditByMonth` |
| `03-archive-proc.sql` | процедура архівації: `INSERT…TABLOCK` → звірка сум → `TRUNCATE … WITH (PARTITIONS)` |
| `04-partition-maintenance.sql` | `SPLIT` наступних партицій на 6 місяців уперед |
| `05-rpt-views.sql` | генеровані вʼюхи `rpt.v_*` |
| `06-rcsi.sql` | `ALTER DATABASE … SET READ_COMMITTED_SNAPSHOT ON` |
| `07-partition-tables.sql` | **прив'язка партиційованих таблиць до схем** + `DATA_COMPRESSION = PAGE` на `PK_CellValue` |
| `08-system-tables.sql` | таблиці `sys_ecr.*`: `Language`, `SystemSetting`, `UiString`, `UiStringRevision`, ✎ `ProjectRolloverRecipient` (етап 6 вікна проєкту) |
| `09-seed.sql` | seed чистої БД — **єдиний скрипт, який виконує застосунок**, а не SQL Agent |
| `10-triggers.sql` | тригери незмінності `TR_ColumnDef_Immutable`, `TR_RowDef_Immutable`, `TR_FormulaDef_Immutable`, `TR_TableDef_Immutable`, `TR_SheetDef_Immutable`, `TR_FormulaDependency_Immutable` |
| `11-audit-tables.sql` | таблиці `aud.*`: `CellChange`, `StructureChange`, `SecurityEvent`, `PublicationEvent`, `SimulationSession` |

⚠ `07` існує тому, що `ON ps_ByPeriodKey(PeriodKey)` — частина `CREATE TABLE`, а
`migrationBuilder` цього не вміє: анотації для розміщення на схемі
партиціонування в EF Core немає. Без `07` таблиці лягають на `PRIMARY`, і
модель архівації **мовчки** не працює — `TRUNCATE … WITH (PARTITIONS)`
виконається і не звільнить нічого (`Q-035`).

⚠ `08` існує з тієї самої причини, з іншого боку: у таблиць `sys_ecr.*` **немає
доменних сутностей** (доступ через порт `IUiStringCatalog`), а чого немає в
моделі EF — того міграція не створить. Без `08` seed падає на першому ж
`MERGE sys_ecr.Language` (`Q-041`).

⚠ `09-seed.sql` — виняток із правила `D-66`: його виконує **застосунок**
(`SeedRunner`), бо seed це DML, а не DDL, і без нього застосунок не стартує
(§14). Файл вбудований у збірку як `EmbeddedResource` і витягнутий скриптом із
`02a-db-schema.md` §17, щоб не з'явилося другої, розбіжної копії.

⚠ `10` існує тому, що **`HasTrigger()` тригера не створює**. Ця анотація лише
каже EF Core не користуватися `OUTPUT`-клаузою на таблиці — інакше
`SaveChanges` падає в рантаймі (ТЗ §13.5 п.1). Сам тригер не створює ні
міграція, ні будь-що інше. Без `10` незмінність опублікованої структури
(`ФВ-7.1`) не тримає **ніщо**: структурна зміна колонки в опублікованій версії
проходить без помилки (`Q-045`).

**Порядок:** `01` → `02` → міграції EF → `07` → `03`, `04`, `05` → `06`.
Скрипти `03` і `05` посилаються на `calc.*` і `arc.*`, тому до етапів 3–5 їх
запускати ще нема на чому.

**Стартовий режим** (`Schema:StartupMode`): `Validate` у прод (є незастосована
міграція → фатально), `Migrate` у dev/test із `sp_getapplock`, щоб два інстанси
не мігрували одночасно.

---

<a id="seed-data"></a>
## 14. Seed чистої БД

Ідемпотентний: повторний запуск не створює дублікатів. Без нього застосунок
не стартує. Повні набори — [`02a-db-schema.md#seed`](02a-db-schema.md#seed).

| Набір | Склад |
|---|---|
| `sys.Language` | `en`, `ru`, `kz` |
| `sec.Permission` | повний каталог функціональних прав (див. `tz/07` §7.2) |
| `sec.Role` | `SystemAdministrator`, `TemplateAdministrator`, `PeriodAdministrator`, `DataEntry`, `Approver`, `Viewer`, `Auditor` |
| `sec.PasswordPolicy` | мінімум 12 символів, блокування після 5 спроб |
| `uom.Dimension` | `Mass`, `Volume`, `Energy`, `Time`, `Temperature`, `Amount`, `Dimensionless`, `MassFlow`, `MassPerMass`, `MassPerEnergy`, `MassPerVolume` |
| `uom.Unit` | базові: `kg`, `m3`, `J`, `s`, `K`, `mol`; похідні: `t`, `g`, `mg`, `l`, `GJ`, `MWh`, `h`, `min`, `day`, `year`, `degC`, `g_per_s`, `t_per_year`, `kg_per_t`, `g_per_GJ`, `mg_per_m3`, `kg_per_m3` |
| `doc.PeriodPolicy` | `ECR-Standard`: `Open=0`, `Grace=15`, `HardClose=45`, `YearGrace=45` |
| `sec.User` | `admin` з роллю `SystemAdministrator`; пароль задається змінною оточення при першому старті |

> **Одиниці — не «довідник за смаком».** Набір вище фіксований, бо на нього
> посилаються фікстури і тести конверсій. Додавати можна, змінювати
> `FactorToBase` наявних — ні.

### Передача місяця виконавцям (EA)

#### `ITableDiscussionStore`

Сховище чатів таблиць документа (TC; `doc.TableDiscussionMessage`, `doc.TableDiscussion`, `doc.TableDiscussionRead`, `doc.TableDiscussionMention`, міграція `TC01_TableDiscussion`). Порт не знає про права: рішення про доступ (документ видимий, таблиця читається межею читання, період у межах звуженої ролі) приймає обробник ДО звернення. Чат ключується `(DocumentId, TableDefCode)`. In a project that stands on several versions of the template a code asked for a period is the table of the version of that period; a table renamed by a move is found by the stored renames (`cfg.ColumnRename`), and where no rename leads to that version the code is refused, unless nothing is closed to the reader in the period. Without a period the current version answers. `SummaryAsync` — підсумок усіх таблиць документа ОДНІЄЮ командою (таблиці з повним доступом — зі зведень `doc.TableDiscussion` + корельовані лічильники «непрочитано» по індексу чату; таблиці, видимі лише в частині періодів, — з повідомлень дозволених періодів, `UNION ALL` у тій самій команді). `LockStateAsync` — зведення під `UPDLOCK, HOLDLOCK`: ревізія (ETag опитування) і лічильник оновлюються в ТІЙ САМІЙ транзакції, що й повідомлення. Видалення м'яке (`DeletedAt`), текст лишається в рядку й у журналі безпеки. Порт НЕ торкається комірок, розрахунків і станів аркушів. Видалення документа прибирає чат явно (`DocumentDeletionStore`).

#### `IDocumentCalcStatusStore`

✎ D-577 (L3): факти стану розрахунку документа для `GET …/calc-status` — застарілі місяці (той самий предикат, що картка, `StaleResultsByIdsQuery`, по місяцю), задачі перерахунку документа в черзі й у роботі (`IX_JobProgress_Document_Active`), кінець останнього актуального прогону, провал за добу (`IX_JobProgress_State_UpdatedAt`). Лише читання; які місяці можна перерахувати й видимість — у `GetDocumentCalcStatusHandler`/`DocumentStaleMonths`.

#### `ISheetChangeStore`

Маркер змін даних аркуша для живого оновлення сітки (`GET …/sheets/{sheetDefId}/changes`). Лише читання, без нових індексів і колонок. Маркер — `rowversion` рядків `doc.TableRow` (кожна зміна комірки «торкається» рядка, B04 §2.4); межа — `MIN_ACTIVE_ROWVERSION()`, прочитана окремим оператором ДО знімка рядків (RCSI), тож зміна довгої транзакції не губиться між опитуваннями; змінене — напівінтервал `[since, marker)`. `ProbeAsync` — екземпляри видимих таблиць документа за період (`UQ_TableInstance`) → рядки (`UQ_TableRow_Key` + key lookup версії), до 50 найсвіжіших змінених рядків на екземпляр. `AttributeAsync` — авторство цих рядків за `aud.CellChange` (`IX_CellChange_Cell`, вікно від моменту видачі маркера мінус 15 хв) за ОСТАННЬОЮ не-перерахунковою зміною кожного рядка: «своє» (викликач) і перерахунок не є чужими (власна правка рядка, який хтось правив перед маркером, банера не дає); сховані колонки в авторство не входять; рядок без жодного запису журналу — чужий з невідомим автором. Порт не знає про права — видимі таблиці й сховані колонки називає обробник.
#### `IDocumentAccessModeStore`

P-1129-ACCESS (порція 4): перемикання режиму доступу до документів проєкту (`PUT /projects/{id}/document-access-mode`). `FindForUpdateAsync` — проєкт під блоком рядка (`UPDLOCK, HOLDLOCK`, той самий, що бере створення документа); `ListBusyAsync` — причини `409 accessModeBusy` (подані аркуші, надіслані й не погоджені передачі, діючі передачі не від власника). Усе — в транзакції викликача.

#### `IOrphanedEditAssignmentStore`

integ-access-gaps AC-19 (✎ 17.12): чинні передачі (не прострочені), чий видавець (`DelegatedByUserId`) вимкнений — за R7 вони не діють. `CountAsync` і `ListAsync(limit)` — один запит (передача ⋈ видавець ⋈ документ ⋈ власник), без N+1; рядок несе `OwnerActive`, щоб масова переприв'язка пропускала документ із вимкненим власником. Дії: `POST …/edit-assignments/{assignmentId}/reassign-issuer` — переприв'язати видавця (режим власника — до власника документа, Legacy — до викликача; `409 ECR-DOC-0409 editAssignmentState` зі `state` = `IssuerActive` | `OwnerInactive`; подія `EditAssignmentIssuerReassigned` {documentId, assignmentId, fromIssuerUserId, toIssuerUserId, via}); `GET /health/orphaned-edit-assignments` (`System.ViewHealth`, count + до 200 рядків) і `POST …/reassign` (`Document.AdministerAll`; новий видавець — за тим самим правилом, що й у дії над документом: режим власника — власник документа, Legacy — сам адміністратор; перелік — лише кандидати, стан кожної передачі (видавець досі вимкнений, новий видавець активний, передача й документ є) перевіряється знову в транзакції під її блоком; відповідь `{reassigned, skippedOwnerInactive, skippedChanged, remaining}`; огляд L PR #1307, LOW-1/LOW-2). `EditAssignmentDto.issuerActive` = `false` — панель документа показує «не діє: видавець вимкнений». R7 не змінюється: вимкнення людини гасить її повноваження, відновлює їх лише явна дія з аудитом.

#### `IEditAssignmentStore`, `IEditorSetStore`, `IEditAssignmentManagementStore`

Сховища передач зрізу документа виконавцям (`doc.EditAssignment*`, міграція `EA1EditAssignment`) і наборів виконавців власника (`doc.EditorSet*`). Вибірка конкретної передачі — завжди за парою `(DocumentId, Id)`, набору — `(OwnerUserId, Id)`: чужа чи відсутня дає `null` (одна відповідь «не знайдено»). `FindForUpdateAsync` — рядок передачі під `UPDLOCK` для переходів станів (Fill/Validate/Return). `ReadFactsForGateAsync` — факти передач документа для користувача, що пише, під `REPEATABLEREAD, ROWLOCK` на передачах І на його рядку виконавця: повторна перевірка в транзакції запису під блокуванням аркуша (`PatchCellsHandler`, `CreateRowHandler`); спільні блокування тримаються до коміту, тож перехід станів чекає запис, а зафіксований перехід видно (блокуюче читання не користується RCSI-знімком). Рішення «підйом Read → Write / `LockedByOwner` / `AssignmentFilled` / `AssignmentValidated` / `AssignmentExpired`» — чиста функція `EditAssignmentGuard` у `EditRules.CanEdit`; `AccessDecisionService` читає передачі лише для документа, у якого вони є (ознака — `EXISTS` у запиті умов доступу).

**Прийняті вікна (EA-B).** (1) Документ, що на момент рішення передач НЕ мав (AssignmentsPresent = false), повторно під гейтом передач не читає: якщо між рішенням і гейтом створено ексклюзивну передачу, правка третьої особи з Write пройде — без ескалації (вікно мілісекунд; запис, що почався раніше за коміт створення, впорядкований «до»); платити +1 читання на кожну правку кожного документа без передач не прийнято. (2) Активність делегатора й автор документа читаються під гейтом БЕЗ блокування: вимкнення делегатора лише знімає підйом, ескалації немає. (3) Порядок блокувань переходів станів (Fill/Validate/Return): sheet-gate → рядок передачі (U) → рядок виконавця; UPDATE рядка виконавця ніколи не передує sheet-gate, інакше дедлок 1205 із записом (він бере sheet-gate, потім спільні блокування передачі й виконавця).

**Одержувач «має Read» (EA-C, Q1).** Перевірка при передачі (`POST …/edit-assignments`) будується за ПРОФІЛЕМ одержувача без членства в AD-групах: групи чужої людини з токена його сесії невідомі (`AccessDecisionService.GroupSidsFor`, P-02), а гейт запису (EA-B) груп одержувача й не читає — він порівнює лише `userId`. Наслідок і рішення: користувач, який бачить документ ЛИШЕ через AD-групу, отримає `422 editAssignmentRecipientInvalid` (однакове з «немає/вимкнено/без доступу», без оракула); адміністратор видає йому роль «Виконавець» прямим призначенням (D-214). Хибне «так» неможливе — відмова безпечна.

**Черга «До погодження» (ФВ-12.5, рішення людини 12.10 17:12Z, квіз 6, №4).** `GET /api/v1/me/approval-queue?limit=&cursor=` → `ApprovalQueueDto { items: ApprovalQueueItemDto[], nextCursor: string | null }`. Елемент: `documentId` (int64), `documentKey` (string), `projectCode` (string), `templateCode` (string), `sheetDefId` (int32), `sheetCode` (string), `periodKey` (int32, `Рік*100+№`), `submittedAt` (UTC), `submittedByDisplayName` (string | null), `stepOrdinal` / `stepCount` / `stepRoleCode` (int | null / int | null / string | null — `null`, коли маршруту погодження немає й затвердження одноетапне). У списку рівно ті аркуші, які викликач МОЖЕ затвердити зараз (`POST …/approve` дав би `204`), тож окремого `canApprove` немає: аркуш Submitted; проєкт документа видимий викликачу (`SeesDocumentsOf`), а за обмежень нижче проєкту — аркуш у складі документа й читається в цьому періоді (як `RequireSheetVisible`); крок маршруту — роль викликача (`RoleIdsAt`, лише чинний маршрут `ApprovalRoute.Resolve`, ЄДИНИЙ вибір із затвердженням); рівень гранта на аркуш у періоді ≥ `Approve` (`EditRules.CanApprove`); ~~подав не сам викликач (F-25)~~ — ✎ 2026-10-23 (D-440, AN-127): власне подання викликача в черзі ЛИШАЄТЬСЯ, і він затверджує його сам, якщо роль кроку й грант це дають (`err.ECR-ACCS-0403.approveOwnSubmission` виведено). Невидиме не розкривається: ні назви, ні існування документа/аркуша, схованого від викликача, у відповіді немає. Симуляція «очима користувача» й профіль інтеграції — порожня черга. Порядок — за давністю подання (`submittedAt`, далі внутрішній id), `limit` 1..200 (за замовчуванням 50; поза межами — стискається), `cursor` — непрозорий рядок з `nextCursor`; зіпсований `cursor` → `422 ECR-REQ-0422` `err.ECR-REQ-0422.approvalQueueCursorInvalid`. Сторінка може бути коротшою за `limit` при непорожньому `nextCursor` (за один запит переглядається обмежена кількість кандидатів — продовжувати за курсором). Читання — порт `IApprovalQueueStore` (проєкти, чинні маршрути з кодами ролей, подані аркуші keyset-порціями; рішення — в пам'яті обробника, без звернень на кандидата). Міграції немає.

**Журнал аркуша: позначка «погоджено автором подання» (D-440, AN-127, ✎ 2026-10-23).** `GET /api/v1/documents/{id}/workflow/history?periodKey=` → `WorkflowEventDto[]`; до полів додано `approvedBySubmitter` (bool, обов'язкове): `true` лише для `Approve`/`ApproveStep`, які виконав той самий користувач, що й найближче ПОПЕРЕДНЄ `Submit` цього аркуша за період (за журналом `wf.ApprovalEvent`, не за рядком стану — повторне подання іншою людиною позначку старої події не змінює). Клієнт (`WorkflowHistory`) показує підпис `workflow.historyApprovedBySubmitter`. Міграції немає. ✎ 2026-12-23: `olderOmitted` (bool, необов'язкове) — лише `year=true`, на останній (найстаршій) події: `true` — старіші події року не вмістились у відповідь; немає або `null` — відповідь повна.

**✎ D-461: ручне значення замість формули (рішення людини 30.10).** `PUT /template-versions/{id}/formulas/{formulaId}/manual-override` `{allow, dryRun}` → `200 {formulaId, allowManualOverride, changed, overriddenDocuments, overriddenCells}` — і на опублікованій версії (без нової версії; `aud.StructureChange`); `404 ECR-TMPL-0404` (`formulaById`). `PATCH …/cells`: поле комірки `overrideReason` — обов'язкове для запису в комірку формули, що дозволяє ручне значення, за правом `Document.OverrideFormula` (без права/прапорця — `403 ECR-ACCS-0403 CalculatedCell`; без причини — `422 ECR-CELL-0422 overrideReasonRequired`); `value: null`/`isEmpty` у ручній комірці повертає формулу. Зріз: `formulaOverride {canOverride, overridableColumns[], overridableCells[], manualCells{"rowKey:code": {reason, setBy, setAt}}}` (лише таблиці з формулами колонки/комірки). Структура: `formulaId`/`allowManualOverride` колонки й рядка, `cellFormulas[]` таблиці. Журнал: `reason`, походження `FormulaOverride`/`FormulaRestored`. Імпорт: `replacesFormula` у змінах перегляду. Перенос версії: `lostFormulaOverrides`, пункти `OverrideLost`.

**Запис у таблицю документа: нерозкриття існування (EA6-D1, рішення «Аудиту» 12.10).** `PATCH …/documents/{id}/cells` (екземпляр таблиці — з тіла) віддає ТЕ САМЕ тіло `404 ECR-DOC-0404`, `err.ECR-DOC-0404.document`, що й `POST …/rows` і `DELETE …/rows/{rowKey}` (D3-A S-4), для: відсутнього екземпляра, екземпляра ЧУЖОГО документа, невидимого й неіснуючого документа — байт у байт з точністю до id (`DocumentVisibility.ResolveInDocumentAsync`). Перебором пар (документ, екземпляр) існування чужих документів і екземплярів не розкривається. Схована від читача таблиця ВИДИМОГО документа лишається `err.ECR-DOC-0404.tableInstance` (D-6; те саме в поштучному записі, книзі й читанні зрізу). Читання зрізу (`GET …/tables/{id}`) лишає окремий `tableInstanceNotInDocument` — не писальний шлях.
**Видимість виконавця, причина «не передано вам», копіювання без примітки (RC20 D-2/D-3/D-4).** (1) `EditAssignmentRecipientDto.visibility` (enum `RecipientVisibility`: `Unknown` | `Visible` | `NotVisible`): чи бачить виконавець документ (і аркуш передачі) за ПРЯМИМИ призначеннями ролей — профіль будується так само, як при передачі. Доменний обліковий запис без видимості за профілем — `Unknown` (групи AD чужої людини з токена його сесії невідомі, P-02), а не `NotVisible`. Обчислюється лише в переліку `GET …/edit-assignments` (стеля 200 профілів, решта — `Unknown`); у відповідях upsert/fill/validate/return/copy поле — `Unknown`. Прихований від виконавця аркуш НЕ блокує створення передачі (як і раніше): клієнт показує позначку. (2) Нова причина відмови запису `EditDenyReason.NotAssignedToYou` (текст `deny.NotAssignedToYou`): виконавець хоча б однієї діючої передачі цього документа (в межах того ж аркуша/таблиці/періоду, делегатор активний), у якого за роллю лише `Read`, у комірці поза своїми передачами. Замінює `InsufficientGrantLevel` лише для виконавця; дозволів не змінює, рівень рядка (створення) і `NoGrant` — як були. (3) `POST …/edit-assignments/copy` НЕ переносить `note` джерела (вона писана про місяць джерела): нова цільова передача — без примітки, примітка наявної цільової лишається (раніше перезаписувалась приміткою джерела).

**Термін дії передачі (EA6-D2).** `POST …/edit-assignments` приймає необов'язкове `expiresAt` (ISO 8601; Local переводиться в UTC, без зсуву — UTC; точність — мілісекунда, колонка `datetime2(3)`): не в минулому й не пізніше ніж через 366 діб від моменту запиту (`EditAssignment.MaxLifetimeDays`), інакше `422 ECR-REQ-0422` з ключем `err.ECR-REQ-0422.editAssignmentExpiresAtInvalid` (деталь `maxDays`). Семантика PATCH: поле ВІДСУТНЄ в тілі — термін наявної передачі НЕ змінюється (нова передача — без терміну); явний `null` — термін знімається; значення — замінює (на відміну від `note`, який замінюється завжди). Минуле значення відхиляється й тоді, коли воно збігається з наявним, тож прострочену передачу продовжують новим `expiresAt` або знімають термін (`null`). Зміна терміну — зміна ознак: нова `version`, подія `EditAssignmentChanged` (`via: flags`), ідемпотентний повтор того самого значення нічого не пише. Відповідь передачі (`EditAssignmentDto`, також у переліку) повертає `expiresAt` (UTC) або `null`. `apply-set` і `copy` поля терміну не мають і термін наявної передачі НЕ чіпають (нова передача — без терміну). Після спливу строку виконавець бачить `deny.AssignmentExpired` (EA-B); продовжити — повторним upsert із новим `expiresAt` і `baseVersion`. Міграції немає: колонка `ExpiresAt` є з `EA1EditAssignment`.

**Керування передачами: нерозкриття, блокування, пакети (EA-C, аудит).** (1) Передача, аркуш якої схований від викликача (Deny/звуження ролі), для `GET/DELETE/validate/return/copy` і `fill` — та сама відповідь `404 ECR-DOC-0404 editAssignment`, що й відсутня чи чужого документа; передача, застосована з набору іншого менеджера, копіюється зі знімком назви (набір не шукається за викликачем). (2) Створення передачі бере `UPDLOCK` на `doc.Document` (серіалізується з видаленням документа, яке бере його перед видаленням передач); зміна наявної цього НЕ робить — вона тримає U на передачі, і документ видалитися не може. Усі дії керування виставляють `SET LOCK_TIMEOUT` (15 с): вичерпане очікування — `409 ECR-DOC-4091 lockTimeout`, а не висіння. (3) `apply-set`/`copy` спершу перевіряють ВСІ зрізи, потім пишуть послідовно (кожен зріз — власна транзакція); вони ЯВНО перезаписують склад без `baseVersion` наявної передачі (це задум дії), а відповідь повертає кожну застосовану передачу з новою версією; знімок `AppliedSetId` оновлюється й тоді, коли склад і ознаки ті самі. (4) `/me/editor-sets` — лише для користувачів із `Write` хоча б в одному проєкті; кандидати — лише користувачі з Read на проєкт документа, пошук за відображуваним ім'ям (за логіном не шукається), межа частоти як у пошуку (429). (5) Порядок блокувань створення: документ → діапазон передачі (як у видалення документа); існування зрізу перед цим читається без блокування, а «зріз зник між читанням і блокуванням» дає `409` на повтор. (6) `AppliedSetId` у `POST …/edit-assignments`: відсутній набір у запиті мітку наявної передачі НЕ знімає (повтор без набору — `200` без змін); мітку замінює лише інший набір (`apply-set`) або видалення набору. (7) Склад набору перевіряється тим самим правилом, що кандидати (активний, не власник, `Read` хоча б в одному проєкті): «немає / вимкнений / без Read» дають одну й ту саму `422 editorSetMemberInvalid`. (8) Вичерпане очікування блокування в діях передач — `409 ECR-DOC-4091` з ключем `editAssignmentBusy` (нейтральний текст, не про міграцію шаблону).

## ✎ 2026-11-07 UAT-recalc-ux: перерахунок без глухого кута і стан погодження документа

Слово людини 07.11: «тільки погоджені не мають перераховуватися … навіть якщо подана лише одна таблиця в документі інші таблиці мають перерахуватися. це також має логуватися».

### Перерахунок (`POST /projects/{id}/recalculate`, `POST /documents/{id}/recalculate`)

✎ 2026-11-08 (UAT recalc-progress): перерахунок проєкту ставиться злиттям з ціллю `project{id}-year` /
`project{id}-p{periodKey}` і з автором-ініціатором (тепер видно в `mine=true`). Прогрес — `GET /jobs?mine=true&kind=projectRecalculation&projectId={id}`:
рядок батька несе `projectId`, `projectCode`, `fanOut {total, queued, running, succeeded, failed, skippedSheets}` і
`effectiveState` (`FannedOut` поки документи рахуються). Нові звуження `GET /jobs`: `projectId`, `parentJobId`,
`hideChildren`, `kind` (`projectRecalculation` | `documentRecalculation`; інше — `422 err.ECR-REQ-0422.jobKind`);
`JobSummary.canRepeat` - whether the reader may repeat this failed job (`RestartJobHandler.Offers`: the rule of `POST /jobs/{jobId}/restart` without a command for each row); "My tasks" shows Retry only then.
`JobSummary.fanOutParentJobId` — батько дочірньої задачі. Дзеркала Quartz дочірніх задач теж несуть батька.
Дочірня задача, злита з уже поставленою на той самий документ, лишається за старим батьком (відома межа).

`DELETE /api/v1/projects/{id}` (`Project.Manage` + грант Manage): лише `Draft` без документів і без історії
(прогони, зрізи, архівації); пише `aud.StructureChange` (`Project`/`Delete`). Відмови `409 ECR-PRD-0409`:
`deleteNotDraft` {status, documentCount}, `deleteHasDocuments` {documentCount}, `deleteHasHistory` {historyCount}.
Збереження політики зсувів і зміна поточного періоду одразу доганяють стани місяців до ефективних (аудит
`Period`/`AdvanceState`).

- Відмови `ECR-CALC-4221 sheetsSubmitted` на цих маршрутах більше немає. Гранулярність — **аркуш × період**:
  - `Approved` — **пропускається** (комірки й результати методологій не змінюються; результати переносяться в новий прогін);
  - `Submitted`, `Draft`, `Rejected` (повернуто) — **перераховуються**. ~~Поданий аркуш перераховується лише ручним
    перерахунком (`TriggeredByUserId` заданий); нічний розклад і автотригери поданих не чіпають.~~ ✎ 2026-11-16 B79:
    поданий аркуш перераховує кожен прогін (кнопка, автотригери, нічний розклад); позначка — лише за зміною чисел
    (розділ «B79 (lane 1)» нижче).
- Відповідь `202` (задачу поставлено) або `200` (рахувати нічого, `jobId: null`):
  `{ jobId, projectId|documentId, periodKey, skipped: SkippedSheet[], skippedTruncated, nothingToRecalculate }`.
  `SkippedSheet = { documentId, documentCode, documentName, sheetDefId, sheetCode, sheetName, periodKey, state: "Approved" }`;
  стеля переліку 200 (`skippedTruncated`). Проєкт: лише аркуші, видимі читачеві (S18). Документ: аркуші області
  (аркуш або склад документа).
- «Рахувати нічого» (`nothingToRecalculate`): документ — затверджено аркуш області / всі аркуші складу; проєкт із
  названим періодом — у кожного документа всі аркуші складу затверджені. Це не помилка.
- Закритий НАЗВАНИЙ період без погодження — як і раніше `422 ECR-CALC-4221 periodClosed`. Проєкт за весь рік (`periodKey: null`) закриті періоди без погодження вилучає зі скоупу (як задача), а не відмовляє; їхні аркуші в `skipped` не потрапляють.
- Журнал: на кожен пропущений і кожен перерахований поданий аркуш × період — запис `aud.StructureChange`
  (`EntityType = SheetRecalc`, `Operation = SkippedApproved | RecalculatedAfterSubmission`, `EntityId = SheetDefId`,
  `CorrelationId = sheet-recalc:{documentId}:{sheetDefId}:{periodKey}`, `NewJson` — документ, аркуш, період, причина).
  Останнє повідомлення задачі — `jobs.recalcSheetLog {skipped, recalculatedSubmitted}`.
- Позначка для погоджувача: `GET /documents/{id}?periodKey=` → `sheets[].recalculatedAfterSubmission = true`, коли
  аркуш `Submitted` і в журналі є `RecalculatedAfterSubmission` пізніший за `SubmittedAt`. Зникає з повторним поданням
  (новий `SubmittedAt`) або затвердженням (стан уже не `Submitted`). Окремого стовпця немає.

### Стан погодження документа (фільтр `GET /documents?state=`, смуга `GET /documents/summary`)

Рахується за період і лише за аркушами складу, **видимими читачеві** (схований аркуш не входить, S18/N1-01):

| Значення `state` | Визначення | Підпис у UI |
|---|---|---|
| `Rejected` | хоч один аркуш `Rejected` (повернуто погоджувачем) | Returned |
| `Draft` | жодного відхиленого і **жодного** поданого чи затвердженого (документ без складу — теж тут) | Draft |
| `PartlySubmitted` | жодного відхиленого; є поданий/затверджений **і** є неподаний (чернетка або без стану) | Partly submitted |
| `Submitted` | жодного відхиленого й неподаного; хоч один лише поданий | Submitted |
| `Approved` | усі аркуші затверджено | Approved |

П'ять станів не перетинаються; смуга віддає `partlySubmitted` поруч із рештою лічильників (`draft` більше не включає
частково подані). «Повернуто» тут — лише `Rejected`; `Reopen` (D-449) у фільтр не входить — для цього є «Мої задачі».

## ✎ 2026-11-07 Period clarity (квіз людини 07.11)

### Створення документа без періоду (п. e)

`POST /api/v1/documents` періоду не приймає і не вимагає: документ річний, стан — за аркушем × періодом (`D-93`), рядок `wf.ApprovalState` з'являється з першим поданням (`S-17`). Майстер клієнта кроку періоду не має; зайве поле `periodKey` старого клієнта ігнорується (контракт `CreateDocumentRequest` не змінено). `D-67`/`D-70` не зачеплено: правка поданого — лише Reopen, пізні правки позначаються як і раніше.

### Рік у переліку документів: смуга станів і фільтр за рік (п. e2)

`GET /api/v1/documents?year=YYYY` (необов'язковий, `2000..2999`, інакше `422 ECR-REQ-0422 documentYearOutOfRange`):

- кожен документ сторінки несе `periodStates: [{ periodKey, state }]` — по одному на КОЖЕН період проєкту в році (усі,
  і `Scheduled`), за зростанням ключа; без `year` — `null`. Рахується ОДНИМ запитом на сторінку (без N+1).
- `state` клітинки «документ × період» — те саме визначення, що в таблиці «Стан погодження документа» вище (UAT-recalc-ux),
  лише за аркушами складу, видимими читачеві (S18/N1-01, D-444): `Rejected` / `Draft` / `PartlySubmitted` / `Submitted` /
  `Approved`. Документ без складу — `Draft`.
- **Фільтр `state` за рік** (задано `year`, не задано `periodKey`): **те саме п'ятистанове правило над усіма клітинками
  «видимий аркуш × РОЗПОЧАТИЙ період року»** (стан періоду не `Scheduled`): `Rejected` — хоч одна клітинка повернута;
  `Draft` — жодна не подана/затверджена; `PartlySubmitted` — є подана/затверджена і є неподана; `Submitted` — неподаних
  немає, хоч одна лише подана; `Approved` — усі затверджені (і є хоч одна клітинка). Майбутні місяці рік не «псують».
  З `periodKey` фільтр, як і раніше, — за цей місяць. Без обох — `422 documentStateNeedsPeriod`.
- ~~`GET /documents/summary` лишається помісячним (`periodKey` обов'язковий); лічильники за рік — **[debt]**~~ ✎ 07.11
  (координатор, «без боргів», lane `integ-period-clarity-b`): **`GET /documents/summary?year=YYYY`** (без `periodKey`) —
  лічильники ЗА РІК тим самим правилом, що й фільтр `state` за рік вище (клітинки «видимий аркуш × розпочатий період
  року»), ОДНИМ агрегованим запитом, тією самою межею видимості (гранти, сховані аркуші, документи-надання), що й за
  місяць: `draft + partlySubmitted + submitted + approved + rejected` = кількість видимих документів, і кожне число
  дорівнює кількості рядків переліку з відповідним фільтром `state` за рік. `withIssues` — ~~документи, у яких хоч в одному
  розпочатому періоді року ОСТАННІЙ підсумок перевірки має помилки~~ ✎ 22.12 (`fx-doc-list-year-issue-counts`): документи, у
  рядку яких `errorCount + warningCount` > 0. Ці два числа рядка (за місяць, а без `periodKey` — за всі місяці `year`) разом —
  те, що панель Issues показує як «Whole document»: знахідки останньої збереженої перевірки кожного місяця і поточні проблеми
  розрахунку (`DocumentIssueCounts`, одне джерело для рядка й смуги), крім попереджень про документ-джерело (порожній,
  неоднозначний, не затверджений чи змінений після затвердження місяць): їх рахує лише панель, тож у документа, що читає
  документ-джерело, `issuesAtLeast = true`, а перелік ~~показує «N+»~~ ✎ 25.12 (F85): каже словами поруч із числом (~~«needs a new check» / «more in the document»~~ ✎ 30.12 (F385): «Issues: N · new check needed» / «Issues: N · not all counted»), причина й дія — у підказці. `null` — нічого не перевіряли або читач бачить не весь
  документ (звуження — як за місяць); `sheetsApproved`/`sheetsTotal`
  — клітинки; ~~`staleResultsCount`/`staleResultsMineCount` = 0 (застарілість належить місяцю, фільтр `resultsStale` без
  `periodKey` — `422`)~~ ✎ 08.11 (координатор, рядок приймання g4: «State filter, counters and the Needs recalculation
  chip count for the selected year only»): `staleResultsCount`/`staleResultsMineCount` — видимі документи (проєкт має
  період у році), застарілі **хоч в одному періоді року** (див. «Застарілі результати за рік» нижче). `periodKey` важить
  більше за `year`; без обох — `422 documentStateNeedsPeriod`; рік поза `2000..2999` — `422 documentYearOutOfRange`.
- **Застарілі результати за рік** (✎ 08.11, g4): з `year` і без `periodKey` фільтр `resultsStale=true|false` (і
  `staleBy=me`) приймається; документ застарілий за рік, якщо застарілий хоч в одному періоді року (об'єднання місячних
  карт застарілості, той самий предикат, що й за місяць; беруться періоди року з актуальним прогоном). Позначка рядка
  `resultsStale` за рік — `true`/`false` (не `null`), `resultsStaleSince` — найраніший момент серед місяців; правила
  невизначеності (`resultsStaleUndetermined`, проєкти зі звуженням поза фільтром в обох напрямках, D-446) — як за місяць.
  Без `periodKey` і без `year` — як і раніше `422 resultsStaleNeedsPeriod`. Форма відповіді не змінена.

### Поточний період — у налаштуваннях проєкту (п. c)

Поточний період визначається **автоматично за датою** (режим `Auto`, веде `PeriodStateJob`: найраніший `Open`, інакше
найпізніший `Grace`); ручне закріплення і «Повернути автоматичний» — у налаштуваннях проєкту. `D-77` без змін: значення —
лише за замовчуванням (документи, розклади, параметри звітів), **ніколи** не рішення про доступ.

- `GET /projects/{id}/settings/current-period` (`Document.View`, невидимий проєкт — 404) →
  `CurrentPeriodSettingDto { projectId, mode: "Auto"|"Pinned", currentPeriodId, currentPeriodKey, automaticPeriodId,
  automaticPeriodKey, pinnedReason, changedAt }`; `automatic*` — який період був би поточним у `Auto` зараз.
- `PUT /projects/{id}/settings/current-period` (`Period.Configure` + Manage на проєкт) — тіло
  `{ mode, pinnedPeriodId?, reason? }`; `Pinned` вимагає період проєкту (`422 ECR-PRD-0422 periodNotInProject`) і причину
  (`pinReasonRequired`, ≤ 400 — `pinReasonTooLong`); аудит `Project.CurrentPeriod` Pin/Unpin як і раніше. Відповідь — DTO.
- `DELETE /projects/{id}/settings/current-period/pin` — «Повернути автоматичний»: режим `Auto`, і поточний період
  перераховується ОДРАЗУ за тим самим правилом (раніше — до наступного прогону `PeriodStateJob`). Відповідь — DTO.
- `PUT /projects/{id}/current-period` — **застаріло** (`deprecated` в OpenAPI), лишається для старого клієнта; той самий
  обробник (і та сама негайна зміна при знятті закріплення).

## ✎ 2026-11-15 B75: HSE401 без подання й затвердження; блокування рядків

Рішення людини 13.11: шаблон може працювати **без подання й затвердження** (значення одразу доступні звітності), а
власник може **заблокувати рядки** на проміжок дат. Міграція `RL01_RowLocksWorkflowMode`. Усе — лише додаванням.

- **Режим погодження версії.** `cfg.TemplateVersion.WorkflowMode tinyint NOT NULL DEFAULT 0` (`DF_TV_WorkflowMode`):
  `SubmitApprove` (0, усі наявні версії) | `None` (1). `PUT /template-versions/{id}/workflow-mode` (тіло
  `{ "workflowMode": "…" }`, право `Template.Edit`) → `TemplateWorkflowModeDto { templateVersionId, workflowMode }`.
  Лише чернетка (`ECR-TMPL-0409` інакше) без документів (`409 ECR-SCHM-0409`, `workflowModeBreaking`); `None` для версії
  з власним діючим маршрутом погодження з кроками — `422 ECR-TMPL-0422 workflowModeHasRoute`. Клон успадковує режим.
  `TemplateStructureDto.workflowMode`, рядок переліку версій `workflowMode`, `DocumentSummary.workflowMode` (рядок, лише в
  картці `GET /documents/{id}`; у переліку `null`).
- **`None` у дії.** `POST …/submit`, `…/approve`, `…/recall` для документа, версія якого за період — `None`: `422
  ECR-SUB-4221`, `messageKey = err.ECR-SUB-4221.workflowDisabled` (після видимості документа й аркуша, до гранта й
  стану). Рішення про запис (`EditRules` через `AccessDecisionService`) для такої версії ігнорує старий стан
  `wf.ApprovalState` (Q4) — аркуш редагується як `Draft`.
- **Блокування рядків** `doc.RowLock` (`Id int`, `DocumentId`, `PeriodKey`, `SheetCopyId?`, `SheetCode`, `TableCode`, `RowKey`,
  `LockFrom`/`LockUntil` UTC `[from, until)`, `OwnerUserId`, `Note?`, `CreatedAt`, `ReleasedAt?`/`ReleasedByUserId?`,
  `RowVersion`; індекс `IX_RowLock_Doc_Period` з фільтром `ReleasedAt IS NULL`). Діє, поки `LockFrom ≤ now < LockUntil`
  і не знято; задачі немає, історія лишається.
  - `GET /documents/{id}/row-locks?periodKey=` → `RowLockDto[] { id, sheetCode, tableCode, sheetCopyId, rowKey, lockFrom,
    lockUntil (дати проєкту, кінець включно), ownerUserId, ownerDisplayName, note, isActive, canUnlock }` — незняті й
    не прострочені (зокрема ще не початі), лише таблиці, які читач бачить.
  - `POST /documents/{id}/row-locks { periodKey, sheetCopyId?, sheetCode, tableCode, rowKeys[1..500], fromDate, toDate, note? }`
    → `RowLockDto[]`. Усе або нічого. Дозволено власнику документа з рівнем `Write` на таблицю АБО носію проєктного права
    `Document.RowLock` із видимим документом (Q6); той, хто блокує, — власник блокування. `403
    err.ECR-ACCS-0403.rowLockDenied` (`reason`/`reasonKey`: `NoGrant`, `ProjectArchived`, `ArchivingInProgress`,
    `PeriodClosed`, `SimulationReadOnly`); `404` — документ, таблиця (`tableNotInDocument`) чи рядки (`lockRowsMissing`)
    відсутні/невидимі; `409 ECR-ROW-0409 rowAlreadyLocked` — незняте й не прострочене блокування того самого рядка (копія, аркуш, таблиця, ключ) перетинає проміжок;
    `422 ECR-REQ-0422 lockRangeInvalid` (проміжок порожній, минув, довший за 3660 днів чи за межею календаря), `lockRowsInvalid`, `lockNoteTooLong` (≤ 400).
  - `DELETE /documents/{id}/row-locks/{lockId}` → `204` — власник блокування або носій `Document.RowLock`; ті самі
    заборони стану. Обидві дії — `aud.StructureChange`, `EntityType = RowLock`, `Operation = Lock|Unlock`.
- **Відмова запису `EditDenyReason.RowLocked = 21`** (`deny.RowLocked`): рядок із діючим блокуванням ІНШОЇ людини —
  на всіх шляхах запису (`PATCH …/cells`, застосування книги — під правилом «усе або нічого», створення й видалення рядка
  `CanCreateRowsAsync`, колір/очищення). Порядок: після симуляції, архіву, періоду, стану аркуша й ознак
  колонки/рядка/комірки, ДО гранта (поруч із забороною передачі). Власник блокування пише (Q1); інтеграція (збір) і
  перерахунок блокування не бачать (Q2). Блокування — на весь рядок, усі місячні колонки (Q3).
- **F384. `EditDenyReason.StandInMayNotReopenApproved = 23`** (`deny.StandInMayNotReopenApproved`): аркуш погоджено, людина
  працює замість власника без права погоджувати — повернути в роботу може власник або заступник із цим правом. Одне правило —
  `EditRules.InPlaceOfOwnerReopens`.
- **Право `Document.RowLock`** — проєктне, не звужуване, не небезпечне; `SystemAdministrator` отримує його шаблоном `%`.
- **F13 (B75).** Код таблиці унікальний лише в межах аркуша — рядок ідентифікує `(SheetCopyId, SheetCode, TableCode,
  RowKey)`. Стан аркуша під замком (`SheetEditGate`) для версії документа за період із `WorkflowMode = None` — `Draft`
  (перенос версії переносить `wf.ApprovalState`; старий Submitted/Approved не замикає записувачів, перерахунок і оновлення
  з дозволу). Видалення рядка знімає його незняті блокування (`aud.StructureChange` `RowLock/RowDeleted`). Оновлення
  таблиці з дозволу (`POST …/permit-bindings/{code}/refresh`), що зачіпає чужі заблоковані рядки, — `403 addRowDenied`,
  `reason = RowLocked`, `rowKeys` (до 20) і `deniedCount`: одна дія над таблицею, усе або нічого.
- **Гонка «блокування між рішенням і записом» (F13 п.4).** `POST …/row-locks` бере структуру (спільно) і замок аркуша ×
  період × копія ВИНЯТКОВО (як подання), потім UPDLOCK документа. Записувачі (PATCH, книга, колір, створення й видалення
  рядка) під своїм спільним замком перечитують блокування (`RowLockRecheck`, `IRowLockStore.LockedByOthersAsync`) і
  відмовляють `403 deniedCells`/`addRowDenied` з `reason = RowLocked`. Перечитування — лише коли замок бачив незняті
  блокування: `ISheetEditGate.RowLocksSeen` (EXISTS тим самим запитом, що й стан аркуша; 0 нових звернень без блокувань).
- **Порт `IRowLockStore`** (`Application/Ports`): факти документа за період (`RowLockTarget`: проєкт, власник, стан
  проєкту/архівації, ефективний стан періоду з винятком документа, часовий пояс, версія за період), наявні ключі рядків
  екземпляра, перетин незнятих блокувань, перелік з іменем власника, пошук для зняття, UPDLOCK рядка документа (серіалізує
  перевірку перетину й вставку). Рішення про запис читає `doc.RowLock` напряму в `AccessDecisionService` (EXISTS-ознака в
  запиті умов — документ без блокувань не платить нічого).
- **Порт `ITemplateVersionStore.HasApprovalRouteStepsAsync`**, **`IDocumentStore.GetWorkflowModeForPeriodAsync`** — нові
  методи з типовою реалізацією для двійників у тестах.

## ✎ 2026-11-16 B147: перелік документів — стан «без погодження»

Рішення людини (квіз 16.11): документ, чия версія шаблону **за період** — без подання й затвердження
(`WorkflowMode.None`), у переліку документів показується як «Без погодження», а не чернеткою. Усе — лише додаванням;
міграції немає.

- **Одне правило в чотирьох місцях** (U-03: плитка = фільтр = рядок): смуга `GET /documents/summary`, фільтр `state`
  переліку, рядок/картка, клітинки року. Версія за період — як усюди: власний шаблон документа
  (`doc.fn_TemplateVersionOf`) першим, без нього — основний шаблон проєкту (`doc.fn_VersionOf`). Старі стани
  `wf.ApprovalState` (лишилися після переносу версії) для такого документа не діють.
- **Смуга.** `DocumentListSummaryResponse.noApproval` — кількість документів «без погодження». У п'ять чисел стану
  (`draft`, `partlySubmitted`, `submitted`, `approved`, `rejected`) і в `sheetsApproved`/`sheetsTotal` вони не входять;
  шість чисел у сумі — кількість видимих документів.
- **Фільтр.** `GET /documents?state=NoApproval` (з `periodKey` або `year`; без обох — 422 `documentStateNeedsPeriod`, як
  решта станів). Документ «без погодження» під жоден із п'яти станів не потрапляє.
- **Рядок і картка.** `DocumentSummary.workflowMode` з `periodKey` — режим версії документа ЗА ЦЕЙ ПЕРІОД
  (`None` | `SubmitApprove`), тепер і в переліку (доти — лише картка, і за типовою версією проєкту). За `None` аркуші
  (`sheets[].state`, `sheetStates`) віддаються `Draft`. Без періоду: картка — режим типової версії проєкту, перелік —
  `null`.
- **Рік (`year` без `periodKey`).** По періодах: `periodStates[].state = NoApproval` для кожного періоду, де версія
  документа без погодження (і розпочатого, і ні). Стан за рік (плитки й фільтр): клітинки таких періодів не рахуються,
  решта — за п'ятистановим правилом; документ, у якого ВСІ розпочаті періоди року без погодження (і хоч один розпочатий
  є), — `NoApproval`. Рік без розпочатих періодів — `Draft`, як і доти.
- **Продуктивність.** Функція версії викликається один раз на різну пару «проєкт, шаблон» × період (один дрібний запит
  `WorkflowNoneScope` на звернення переліку чи смуги, число запитів від даних не залежить); великі запити лише приєднують
  готові ключі (`OPENJSON`). Версій без погодження немає — функція не викликається зовсім.

## ✎ 2026-11-16 B79 (lane 1): загальний стовпець річної таблиці проти затверджених місяців

Рішення людини 13.11: зміну загального (не місячного) значення блокують **лише затверджені** місяці.

- **Відмова запису `EditDenyReason.DependentMonthsLocked = 22`** (`deny.DependentMonthsLocked`), без нового коду `ECR-*`:
  той самий `403 ECR-ACCS-0403`, `messageKey = err.ECR-ACCS-0403.deniedCells`, `reason = DependentMonthsLocked`.
  Додаткові подробиці відмови: `months` — масив ключів періодів (`YYYYMM`, за зростанням) затверджених місяців, що
  блокують; `monthsText` — ті самі ключі одним рядком.
  ✎ Квіз 16.11 (людина: «і користувач має побачити чому»): `sheets` — масив `{ sheetCode, months[] }` аркушів, чиї
  затверджені місяці залежать від стовпця (за кодом аркуша); `months` — їх об'єднання. Повторна перевірка під замками
  (місяць, затверджений між рішенням і комітом) знає лише аркуш правки й `sheets` не несе. Зріз таблиці
  (`GET …/tables/{id}`) несе те саме для підказки сірої комірки: `dependentMonths` — `{ код колонки: [{ sheetCode,
  months[] }] }`, лише для видимих колонок із відмовою `DependentMonthsLocked`; `null` — таких немає. Клієнт додає до
  тексту `deny.DependentMonthsLocked` «КОД_АРКУША: місяць, місяць; …» (назви місяців — `periods.month.N`, нового ключа
  каталогу немає). Діалог «повернути місяці» (lane 2) бере аркуші звідси ж. ⚠ Код аркуша-читача називається й тоді, коли
  той аркуш користувачеві не видно (структура шаблону, не дані) — питання до AU в листі готовності.
- **Кого стосується.** Введений не-місячний і не обчислюваний стовпець таблиці з маршрутизацією власників (Q-17 / річна
  розкладка), який читає хоч одна жива формула версії: залежність-комірка зі зсувом 0 або міжперіодне ребро
  (`cfg.FormulaDependency`, точність — до стовпця, як у `CrossPeriodReaders`). Залежні місяці — усі місяці календаря року.
- **Що блокує.** ✎ Квіз 16.11: `Approved` хоч одного місяця БУДЬ-ЯКОГО аркуша документа, чия формула читає стовпець
  (аркуш формули — з графа версії; аркуш самої правки — лише якщо його формула теж читає; для нього — стан тієї самої
  копії, для інших аркушів — будь-якої копії). `Submitted`, `Draft`, `Rejected` не блокують; такий
  стовпець річний агрегат стану аркуша більше не замикає (рік «усі місяці подано» його не закриває). Стан періоду
  (агрегат Open/Grace/Closed) — без змін. Версія з `WorkflowMode = None` не блокується ніколи.
- **Порядок.** Правило — останнє: після `EditRules.CanEdit` (архів, період, ознаки колонки/рядка, `RowLocked`, грант) і
  правил доступу до періоду шаблону; будь-яка з цих причин перемагає.
- **Під блокуванням.** `PATCH …/cells` і застосування книги під спільними замками аркушів усіх місяців року повторюють
  правило на прочитаних станах: місяць, затверджений між рішенням і комітом, відхиляє запис тією самою відмовою.
- **Поза правилом (без змін).** Стовпець без залежних формул і текст якоря (AN-142) — річний агрегат, як і було
  (`DocumentSubmitted`/`DocumentApproved`). Створення й видалення рядка, комірки НОВОГО рядка, колір/очищення
  (`CanClearCellsAsync`, `CanStyleSliceAsync`), збір (інтеграція) і симуляція.
- **Записувачі історії дозволу (Q9).** `POST …/permit-history/rows`, `…/rows/undo` і `PUT …/permit-history/splits` беруть
  те саме рішення про комірку, але пишуть не через PATCH. Річне рішення вони повторюють у транзакції запису під спільними
  замками аркушів усіх місяців року (`AnnualDecisionRecheck`): стовпець із залежними — `DependentMonthsLocked` з `months`,
  решта річних — агрегат (`DocumentSubmitted`/`DocumentApproved`; текст якоря пише й поданий рік). Нерічні комірки — як були.
- **Каскад після правки (lane 3; правило людини 07.11 «пропускати лише погоджені; подані — з позначкою», загальне).**
  Слово людини 16.11, дослівно: «якщо документ поданий або інші статуси окрім погоджений ми маємо перераховувати його
  якщо вхідні дані для нього змінилися, це можуть бути дані з 400 тощо».
  Каскад формул після БУДЬ-ЯКОЇ правки (`FormulaRecalculationJob`: період насіння і місяці-читачі, ланцюжком) пише й
  ПОДАНІ аркуші, а кожному поданому аркушу (аркуш × копія), у який справді записав, ставить позначку «перераховано
  після подання» — той самий запис `aud.StructureChange` `SheetRecalc / RecalculatedAfterSubmission` з кореляцією
  `sheet-recalc:{документ}:{аркуш}[#копія]:{період}`, що й B63/B83 (`source = cascade`, автор 0). ЗАТВЕРДЖЕНІ аркуші
  каскад не пише ніколи (їхні числа лишаються старими й видні в перевірці узгодженості); чернетки й відхилені — без
  позначки. Правка погоджувача поточного кроку (D-442) позначки своєму аркушу не ставить. Позначки в payload задачі
  немає: правило однакове для всіх насінь. Це замінює колишнє «поданий аркуш каскад пропускає» (ФВ-9.17 для каскаду).
  **Повний перерахунок (`RecalculationJob`) — те саме правило на всіх маршрутах:** кнопка документа й проєкту,
  автоперерахунок після збору PI, подій і залежних (B63/B83) і **нічний розклад** пишуть `Draft`, `Rejected` і
  `Submitted`; пропускають лише `Approved` (запис `SkippedApproved`, як і був). Розрізнення `WritesSubmitted`
  («без людини подані не чіпаються») прибрано; поле payload `recalculateSubmitted` лишилось, але на запис не впливає.
  Аркуш, поданий ПІД ЧАС прогону, перемикання більше не відхиляє (`ECR-CALC-0409` — лише затверджений чи закритий період).
  **Позначка — лише за зміною чисел, на всіх шляхах.** Поданий аркуш отримує запис `RecalculatedAfterSubmission` (і
  позначку) тоді й лише тоді, коли прогін змінив у ньому хоч одне збережене число: (а) комірку формули — це знає шлях
  запису (`RecalculationService` незмінене значення не пише; набір `submittedWritten` каскаду й повного прогону);
  (б) результат методології — порівняння нового прогону з актуальним у транзакції перемикання, до переносу
  (`ICalculationResultStore.ChangedResultsAsync`, лише за перерахованими методологіями: екземпляр таблиці, рядок, код
  виходу, вид, речовина, одиниця, значення; версія методології не порівнюється; перший прогін — зміна). Спільний
  збирач — `SubmittedSheetChanges` (його ж бере B80).
  Прогін над незмінними входами (типова ніч) поданому аркушу не лишає ні запису, ні позначки; лічильник
  `recalculatedSubmitted` повідомлення `jobs.recalcSheetLog` рахує лише позначені. ⚠ Це змінює й кнопку: доти ручний
  перерахунок позначав КОЖЕН поданий аркуш області, навіть якщо числа не змінились.
  **Річна розкладка, не-місячне число.** Не-місячна комірка маршрутизованої таблиці живе в якорі року й пишеться за
  агрегатом стану аркуша (відкритий якір B60, закритий B24), тож може змінитися, коли частина місяців подана. Запис
  такої комірки дає позначку КОЖНОМУ поданому місяцю року цього аркуша (кореляція `sheet-recalc:{документ}:{аркуш}:{місяць}`),
  а не періоду прогону: каскад пише запис за кожен такий місяць, повний прогін — теж, зокрема за місяці поза областю
  задачі (кнопка за названий місяць, закритий якір). Місячна комірка поданого якоря (C_M01) — як звичайна: аркушу
  періоду прогону. Затверджений місяць поза областю задачі в «пропущені» не потрапляє.
  ✎ Квіз 16.11 (вибір людини, як його передав координатор): річний підсумок якоря — не затверджене число, доки не
  затверджено ВСІ місяці; тож якір перераховується (з позначкою поданим місяцям), поки рік затверджено не цілком, а
  затверджені МІСЯЧНІ значення не змінюються ніколи. Рік затверджено цілком — якір пропускається (ні запису, ні позначки).
  ✎ 25.12 (F61, `D-508`): це діє лише для ПІДСУМКУ. Інше спільне число, яке показує затверджений місяць, лишається:
  без місяців у формулі — завжди, з місяцями — коли змінилося ще щось, що вона читає (`SheetWriteRule.KeepsShared`).
  Комірка якоря дістає `calcErrors[].errorCode = "#YEARAPPROVED"` (попередження, як `#APPROVED`), якщо сьогодні число було б іншим.
  Поля відповіді й `recalculatedAfterSubmission` не змінюються: затверджений місяць його не дістає.
  Правка погоджувача (D-442) знімає позначку лише своєму аркушу × МІСЯЦЮ правки; інші подані місяці того ж аркуша її
  отримують (доти — дефект: губив увесь рік аркуша).
  ⚠ Зміна результату без `TableInstanceId` (записаного до D-401) відноситься до всіх таблиць, до яких методологія
  прив'язана, — у сумнівному випадку позначка ставиться.
  **Поправка до ФВ-9.17:** подане число може змінитися каскадом; сигнал — позначка «перераховано після подання»
  (`GET /documents/{id}` → `sheets[].recalculatedAfterSubmission`, банер аркуша); зріз подання (`calc.SubmissionSnapshot`)
  каскад НЕ оновлює — він зберігає значення, якими аркуш подано.
- **Позначка в черзі «До погодження» (Q13).** `GET /api/v1/me/approval-queue` → `items[].recalculatedAfterSubmission`
  (`bool`, нове поле `ApprovalQueueItemDto`): те саме правило й те саме джерело, що `sheets[].recalculatedAfterSubmission`
  картки документа (спільний `RecalculatedAfterSubmissionMark`: запис журналу `SheetRecalc / RecalculatedAfterSubmission`
  цього аркуша, копії й періоду, пізніший за `SubmittedAt`); повторне подання позначку знімає. Один запит на сторінку
  черги (за Id станів рядків сторінки), без звернень на рядок; порожня сторінка запиту не робить. Клієнт: позначка в
  рядку черги шухляди «My tasks» (`myTasks.approval.recalculated`, підказка `myTasks.approval.recalculatedHint`).
- **⚠ Відома межа до lane 4.** Залежності через МЕТОДОЛОГІЇ (аргументи `@Код`, `MethodologyRequiredInput`, `MatchJson`
  прив'язки) у графі версії не зберігаються. Загальний стовпець, який читає ЛИШЕ методологія (жодної формули шаблону),
  правило `DependentMonthsLocked` не блокує; методологічний перерахунок поданих місяців ОДРАЗУ після правки — теж у
  lane 4 (до того їх доганяє нічний розклад чи кнопка, з позначкою за зміною чисел).
  Закривається lane 4 разом із налаштуванням на стовпець (`cfg.PeriodAccessRuleDef`, міграція).
- **Ще не зроблено.** «Повернути місяці» (lane 2); налаштування на стовпець і методології (lane 4).

## ✎ 2026-11-17 B80 N1: зв'язка документа-джерела і ворота «лише затверджене»

Рішення людини 16.11: «так лише з погодженого HSE400»; сід лишає кожен стенд на `any`, `approvedOnly` — лише явне
перемикання. Усе — лише додаванням; міграція `B80DocumentSourceBinding` (дві таблиці `cfg`).

- **Таблиці.** `cfg.DocumentSourceBinding` (`Code` унікальний, `SourceTemplateId` → `cfg.Template`, `RegistryDefId` →
  `cfg.RegistryDef`, унікальна пара; `MappingKind` = 1 — відображення складу HSE400 у коді; `SourceTableCodes` null;
  `Policy` 0–3 `None`/`Warn`/`ConfirmWithReason`/`Block`; `SourceState` 0 `Any` / 1 `ApprovedOnly`, DEFAULT 0;
  `ReadFromDocument`, `RecalculateDependents`; `UpdatedAt`, `UpdatedByUserId`) і `cfg.DocumentSourceBindingConsumer`
  (`BindingId`, `TemplateId`). Сід (`99-epilogue.sql`, секція `B80:source-binding`): рядок `HSE400_LAND_COMPOSITION`
  лише коли є шаблон `HSE400` і довідник `LAND_HSE400_COMPOSITION`, лише INSERT відсутнього (`Any`, `ConfirmWithReason`,
  біти 1/1); споживач — шаблон `LAND_UI`. ✎ B179 L7 (D-574): `cfg.DocumentSourceBindingConsumer` знято міграцією
  `B179L7DropSourceBindingConsumer` (рядки — одним записом `DocumentSourceBindingConsumerRetired` в `aud.SecurityEvent`),
  сід споживачів не заводить; споживачів називає лише граф залежностей.
- **Ворота в завантажувачі.** `Hse400CompositionSnapshotLoader`: за `ApprovedOnly` місяць `MM` обраного документа HSE400
  дає рядки складу лише коли аркуш таблиці (оригінал) має `Approved` у періоді-власнику місяця (місячний проєкт —
  `yyyyMM`); інший місяць — без вводу, без `F_`, без нульового паритету, і довідник за рік документа не повертається.
  За `Any` — запиту станів немає, рядки ті самі, що до B80.
- **Перекриття ключем — виведено** (✎ P-0118-31/33, «один вимикач»): `Calculations:Hse400CompositionFromDocument`
  прибрано з `appsettings.json` і переліку перевірки; застосунок його не читає, залишкова змінна оточення live без дії.
  Вирішує лише біт зв'язки `ReadFromDocument`; зв'язки немає — вимкнено. ✎ B179 L2 (P-0118-34): ключ
  `Calculations:Hse400RecalculateLandDependents` прибрано (постачався `false` і вимикав біт `RecalculateDependents` —
  корінь дефекту live); перерахунок залежних вимикає лише біт зв'язки.
- ✎ **B179 L2 — автоматичні залежні.** Успіх `RecalculationJob` або `FormulaRecalculationJob` документа шаблону-джерела
  зв'язки за `Any` (біт `RecalculateDependents`) ставить злиту `IRegistryImpactRecalculationJob` з ціллю
  `source-change-b{binding}-y{year}-m{month}` (payload: `bindingId`, `year`, `month`, `hop`; старі форми розбираються);
  споживачі — з графа залежностей (`IDependencyGraphProvider`, формули шаблонів і методології, що читають довідник),
  документи × періоди за обсягом ребра (`Month` — період-власник місяця, `Year` — рік, `All` — усі відкриті), лише
  `Open`/`Grace`; ланцюжок джерел — до 8 ланок; споживач у циклі з джерелом не ставиться. За `ApprovedOnly` — те саме
  від Approve/Reopen/видалення джерела. `cfg.DocumentSourceBindingConsumer` не читається.
- ✎ **B179 L3 — відмова на цикл залежностей.** `POST /template-versions/{id}/publish` версії шаблону, що наповнює
  довідник зв'язкою, відмовляє 422 `ECR-TMPL-0422` з `messageKey` **`err.ECR-TMPL-0422.dependencyCycle`** (деталь
  `cycle` — шлях кодами шаблонів і довідників за порядком, `T → R → … → T`), коли граф «поточні ребра без формул цього
  шаблону + довідники формул нової версії» має цикл через шаблон, якого до публікації не було. Наявні цикли, що не
  проходять через шаблон (і цикл, на якому шаблон уже лежав), публікацію не блокують. Перемикання `source-state` ребер
  не додає (стан не впливає на граф) — перевірки там немає; зв'язки заводить лише сід. Тексти — сід
  `B179-dependency-cycle.sql`; нового коду й полів контракту немає.
- **`GET /api/v1/document-source-bindings`** → `DocumentSourceBindingDto[]` (`id`, `code`, `sourceTemplateCode`,
  `registryCode`, `sourceState` `any`|`approvedOnly`, `policy`, `readFromDocument`, `recalculateDependents`,
  `readFromDocumentEffective`, `readFromDocumentSource` `configuration`|`binding`, `consumerTemplateCodes`, `updatedAt`,
  `updatedByUserId`). Право `Calculation.ManageSourceBinding` (нове, глобальне, не небезпечне: з вбудованих ролей —
  лише `SystemAdministrator`); без нього 403 `ECR-AUTH-0403`.
- **`PUT /api/v1/document-source-bindings/{id}/source-state`** `{ sourceState }` → `SwitchDocumentSourceStateResponse`
  (`binding`, `changed`, `queuedYears`). Те саме право. `approvedOnly` — 409 `ECR-CALC-0409`, доки документ-джерело
  поточного року (UTC) не лежить у місячному проєкті з погодженням: `sourceBindingNoDocument`, `sourceBindingNotMonthly`,
  `sourceBindingWorkflowNone` (деталі `bindingId`, `year`, `documentId`). `any` — завжди. Невідомий стан — 422
  `ECR-REQ-0422` `sourceStateInvalid`; немає зв'язки — 404 `ECR-CALC-0404` `sourceBinding`. Справжня зміна: подія
  `DocumentSourceBindingChanged` у `aud.SecurityEvent` (`bindingId`, `code`, `oldState`, `newState`, `queuedYears`,
  автор) у тій самій транзакції і, коли читання з документа діє, злита задача `IRegistryImpactRecalculationJob` на
  кожен рік джерела (✎ B179 L2: `source-change-b{id}-y{year}`; затверджені аркуші Land не перераховуються, подані — з
  позначкою). Повтор того самого стану — `changed = false`, нічого не пише.
- **`GET /api/v1/health/facts` → `calculations.sourceDocuments`** (✎ `integ-source-doc-reader-generic`: замість одного
  набору полів, зведеного за всіма джерелами) — по елементу на кожен шаблон-джерело, який хтось читає, за кодом шаблону:
  `templateCode`, `state` (`any`|`approvedOnly`), `approvedMonths` (затверджених місяців обраного документа поточного року;
  `null` — документа немає), `warning` (документ року є і ворота `any` або `approvedOnly` з незатвердженим місяцем, де є
  дані). Ніхто не читає — порожній масив.
- Порти: `IDocumentSourceBindingStore` (перелік, `UPDLOCK` зв'язки, обраний документ-джерело року з періодичністю проєкту й режимом погодження, роки джерела) і `IDocumentSourceFlagOverrides` (✎ P-0118-31/33: продукт завжди дає `null` — ключ виведено; порт лишається для тестів).
- ✎ B179 L2 perf — порт `ISourceBindingGateInvalidation`: перемикач стану зв'язки після коміту скидає процесний кеш воріт
  хука джерела (`SourceBindingGateCache`: активні зв'язки + версії шаблонів-джерел; TTL 60 с — межа застарілості для
  інших процесів). Задача формул не-джерела — 0 звернень до бази в хуку, джерела — 1. Без нових ендпоінтів і полів.
- Помилки — наявні коди (`ECR-CALC-0404/0409`, `ECR-REQ-0422`) з новими `messageKey`; §7 не змінюється.
- ✎ B80 N2a — порт `ISourceApprovalChangeTrigger` (без нових ендпоінтів і полів): остаточне затвердження аркуша-джерела
  × періоду (`ApproveSheetHandler`), повернення з `Approved` (`ReopenDocumentHandler`) і видалення документа-джерела
  (`DeleteDocumentHandler`; роки читаються до видалення) ПІСЛЯ коміту ставлять ту саму злиту задачу
  `IRegistryImpactRecalculationJob` на рік — лише коли зв'язка на `approvedOnly` і біт `recalculateDependents` (або ключ)
  увімкнено; лише оригінал аркуша; збій постановки — лише в журнал. Хук завершення перерахунку HSE400 за `approvedOnly`
  мовчить, за `any` — як доти. A deletion under `any` asks for the recalculation of the documents that read the deleted one
  (`ListReadersInAnyStateAsync`) in its own transaction (`IRecalcOutbox`); submit and approval of them wait for it.
- ✎ B80 N2b — порт `ISourceMonthApprovalGate` (без нових ендпоінтів, полів і кодів): `POST /documents/{id}/submit` і
  `POST /documents/{id}/approve` (`approved: true`, будь-який крок маршруту, і оригінал, і копія аркуша) відмовляють
  422 `ECR-SUB-4221` з `messageKey` **`err.ECR-SUB-4221.sourceMonthNotApproved`** (деталі `sourceDocumentId`,
  `sourcePeriodKey` - the period of the source project, its month, quarter or year, with `periodKind` beside it, -
  `sourceProjectCode`, `sourceDocumentKey`; for a reader who may not open the source document
  `err.ECR-SUB-4221.sourceMonthNotApprovedHidden` with `sourcePeriodKey` and `periodKind` only), коли водночас: шаблон документа є споживачем
  зв'язки на `approvedOnly` і читання з документа діє (біт `readFromDocument` або ключ); документ-джерело року є (той
  самий вибір, що в завантажувачі); місяць джерела, яким володіє період аркуша (річний якір — кожен із 12), не має
  `Approved` на оригіналі аркуша. За `any`, без зв'язки, без документа-джерела року — як доти (один запит зв'язки).
  Відхилення, відкликання і повернення в роботу не блокуються.
- ✎ F5 (рішення людини «Заборонити, поки йде перерахунок») — порт `ISourceCascadePendingGate` (без нових ендпоінтів,
  полів і кодів): `POST /documents/{id}/submit` і `POST /documents/{id}/approve` (`approved: true`, будь-який крок
  маршруту) відмовляють 422 `ECR-SUB-4221` з `messageKey` **`err.ECR-SUB-4221.sourceCascadePending`** (деталь
  `periodKey`), поки період документа чекає каскаду від зміни документа-джерела (`D-566`): жива (`Queued`/`Running`)
  задача `doc{id}-y{рік}-dependents` з періодом у `cascadePeriods`/`cascadeAppend`/`chainPlan` (до ухвалення плану — і
  кожен пізніший період за найменший неспланований: план допише читачів), або `doc{id}-p{період}-dependents`, або —
  ДО постановки каскаду — жива ланка джерела: `source-change-b{зв'язка}-y{рік}[-m{місяць}]`, `doc{id}-p{період}-auto` чи
  `doc{id}-formula…` документа-джерела, коли граф називає шаблон документа споживачем зв'язки, а обсяг ребра доводить
  зміну до періоду (`D-567`). Крок, що завершився, знімає свій період із плану — відмова зникає. Без живих задач — як
  доти (один запит; розширений ланками джерел, лише коли в графі є ребра «джерело → споживач»). «З затвердженими» (`-dependents-approved`), відхилення, відкликання і
  повернення в роботу не блокуються.
  ✎ b11 (огляд b11-2 (A) + огляд координатора 24.11): ворота тримають рік і тоді, коли жива ВЛАСНА задача перерахунку чи
  формул документа (натискання, `-auto`, прохід читача, формули, SHEETNAME); тоді той самий 422 `ECR-SUB-4221` несе
  `messageKey` **`err.ECR-SUB-4221.ownRecalculationPending`** (перерахунок документа в черзі або йде). Так само тримає
  кожен перерахунок усього проєкту (`project{id}-…`: кнопка, перенос версії), доки не поставить завдань документів, і задача після
  зміни довідника - ті документи, які вона назвала або знайде за довідником і роком. Доки документ не має власної задачі, ключі -
  **`….projectRecalculationPending`** і **`….registryRecalculationPending`** з `percent`, `ahead` (задач попереду), `minutes`.
  integ-recalc-self-heal: a stored recalculation of changed rows (`itg.RecalcOutbox`, `DocumentPeriods`) that cannot be read holds every document of its
  project for `Jobs:RecalcOutbox:SubmitHoldMinutes` (default 5) from the moment it was stored, `messageKey` **`err.ECR-SUB-4221.recalculationNotQueued`**
  (`minutes`: at most so long, `intentId`). After that it holds nothing; `POST /documents/{id}/validate` returns the warning
  **`err.ECR-SUB-4221.recalculationOverdue`** (`minutes`: how long it waits, `intentId`), unless the refusal `staleMethodologyResults` is already there. The
  nightly check names every record that cannot be read: rule **`RECALCULATION_UNREADABLE`** (weight 2, entity `itg.RecalcOutbox`), text
  `consistency.finding.RECALCULATION_UNREADABLE` (`intentId`, `key`). Rule **`ARCHIVE_PART_OF_YEAR`** (weight 2, entity `arc.Year`, id = the year) names a year with
  some months in the archive and some outside of it (`year`, `archived`, `live`, `call`: the call that ends it). Rule **`SOURCE_UNIT_NOT_OF_CELL`** (weight 2, entity `ext.EntityFieldMap`) names an active
  mapping that fills a cell with a unit but not in that unit (`field`, `source`, `table`, `column`, `row`, `unit`, `mapUnit`). Rule **`MONTHS_IN_ROWS`** (weight 2) names a year table whose rows are the
  months of the year while every month keeps a copy (`table`, `sheet`, `versionId`; what stands against one table of the year is in the key:
  `…MONTHS_IN_ROWS_TYPED`, `_ARCHIVED`, `_DIFFERS` with `periods`, `_PERIOD_FORMULA`, `_METHODOLOGY`, `_MANUAL`, `_NOT_COMPARED` with `setting`, `_NOT_PROVEN` with `rows` and
  `months`, `_NOT_RECORDED` when nothing does) and a typed value in a copy
  that is not read (`…MONTHS_IN_ROWS_NOT_SHOWN`: `documentId`, `period`, `table`). A part of a publish (`MethodologyDocument`) that
  cannot be read holds its own document the same way. Stored recalculations that can be read have no limit (see below). Каскад залежних
  документа (`-dependents…`) і ланки джерел — як доти, `sourceCascadePending` (текст `D-567` без змін).
  ✎ integ-recalc-self-heal: після публікації методології ворота тримають рік і тоді, коли перерахунок ще не поставлено в чергу
  (`itg.RecalcOutbox`), без обмеження в часі. Той самий 422 `ECR-SUB-4221` (і знахідка `validate`) несе один із ключів
  **`err.ECR-SUB-4221.publishWaiting`** (почнеться сам), **`….publishFailing`** (не вдається поставити; читач може перерахувати
  документ сам), **`….publishFailingNoRight`** (те саме, читач не має права), **`….publishSourceFailing`** (чекає документ-джерело; читачеві без доступу до нього — **`….publishSourceFailingHidden`** без його назви й місяців, як у панелі проблем),
  **`….publishFailingHidden`** і **`….publishSourceFailingMonthsHidden`** (читач не бачить одного з місяців, які треба перерахувати, свого документа чи джерела: `months` немає),
  **`….publishNotPrepared`** (не складено навіть перелік документів). Деталі: `methodology`; крім `publishWaiting` — `attempts`,
  `minutes` (до наступної спроби), `nextAttemptAt` (UTC), `months` (`yyyy-MM, …`; лише коли читач бачить кожен із них), `intentId`, для джерела — `sourceDocument`.
  Успішний перерахунок усього документа, що почався після публікації, закриває її частину, коли охоплено всі місяці.
  Після переносу версії шаблону та після погодження чи повернення аркуша-джерела ворота так само тримають рік від коміту зміни. Доки
  задачу ставлять уперше або вона жива - ключі `ownRecalculationPending` / `sourceCascadePending`; коли поставити не вдалося і нічого не
  йде - **`….queueFailing`** (зміна проєкту самого документа) або **`….queueSourceFailing`** (зміна документа-джерела) з деталями
  `attempts`, `minutes`, `nextAttemptAt`, `intentId`. Перерахунок руками цієї відмови не знімає.
  An opened month whose recalculation cannot be queued: **`….openedMonthFailing`** (the reader may recalculate) or **`….openedMonthFailingNoRight`**,
  with `months` as well; a reader who may not see one of these months gets **`….openedMonthFailingHidden`** without them. A successful recalculation of the whole document in each of these months, started after they were opened, ends the refusal
  for this document and for the documents that read it; the stored recalculation goes on waiting for the others.
- ✎ F59: `POST …/submit` answers 422 `ECR-SUB-4221` also when a formula of the sheet reads a stored number, of another sheet or another month, that is not worked
  out from today's data: a registry changed since, or the job of the formulas of an edit was lost. The same month: `staleSources…`; other months:
  **`err.ECR-SUB-4221.staleSourceMonths`** or **`….staleSourceMonthsNoRight`** with `months` (`yyyy-MM, …`), or
  **`….staleSourceMonthsHidden`** without them when the reader may not see one. Approved sheets and months that no recalculation may
  write don't count. In a year layout a number is looked for in the month that keeps it: that of a month column in its month, any other in the first
  month of the year. The numbers of the year on the sheet itself count too, except in the first month, whose submission calculates them.
  A submission counts as calculated with a change only if the change was committed before it began. One that begins while a registry read by the calculations
  is being saved contains no change, whatever its moment: the sheets that read it are told so until it is submitted or calculated again.
  The refusals about this month (`neverCalculated…`, `staleMethodologyResults`, `staleSourceSheet`, `staleSources…`) have it as `month` (`yyyy-MM`): the
  text says which month to recalculate and with which button.
- ✎ F21: `calculation-issues`, `items[].kind = YearResultOutdated`: a methodology result of the whole year stays, because its first month is approved, and what the
  sheet reads in another month was changed after the calculation. One item per column (`columns[0]`, `stepCode`), `errorCode` - the approved months as twelve
  digits, as in `YearResultHeld`. Nobody has compared the numbers. Read from the approval and the mark `ReadByOtherMonth`, never stored; no migration.
- ✎ fx-submit-never-calculated: `submission-target` and `submission-targets/compact`, `periods[].neverCalculated` (bool): a methodology writes to the sheet and nobody
  has calculated it for that month, so `POST …/submit` answers 422 `neverCalculated`. The page keeps Submit unavailable and offers the recalculation. Sheets whose
  results the sheet reads and an out-of-date result are still told by the refusal only.
- ✎ B80 N4 (R3.2) — `GET /documents/{id}/calculation-issues` (і `?year=true`): нове необов'язкове поле
  **`sourceIssues`** (`SourceIssueDto[] | null`, лише додаванням) у `CalculationIssuesDto`. Запис: `kind`, `monthNumber`
  (місяць споживача 1–12), `sourcePeriodKey` (`yyyyMM`), `sourceDocumentId`, `sourceProjectCode`, `sourceDocumentKey`,
  `sourceApprovedAt`, `approvedAt` (UTC). Види: **`SourceMonthNotApproved`** — період споживача не затверджено, а місяць
  джерела не затверджено (те саме правило, що відмова `sourceMonthNotApproved` N2b); **`SourceChangedAfterApproval`** —
  період споживача затверджено, а місяць джерела зараз не `Approved` або його `ApprovedAt` пізніший за `ApprovedAt`
  споживача (консервативно: і за тих самих чисел). Період споживача «затверджено» — стани оригіналів УСІХ його аркушів є
  і всі `Approved`; `approvedAt` — найраніший із них; копії аркушів не враховуються; `sheetCopyId` запиту на поле не
  впливає. Річний режим — місяці року разом. Лише коли шаблон документа є споживачем зв'язки на `approvedOnly`, читання
  з документа діє і документ-джерело року є; інакше поле **`null`** (за `any` — один дрібний запит зв'язок і нічого
  більше). `null` — і коли проблем немає. Документ-джерело, якого читач не може відкрити (`CanReadDocumentAsync`, та сама
  видимість, що 404 читань документа), не називається: `sourceDocumentId`, `sourceProjectCode`, `sourceDocumentKey` і
  `sourceApprovedAt` — `null`; вид і місяці лишаються (D-6). Порт `ISourceIssueReader` (реалізація — та сама
  `DocumentSourceMonthGate`).
- ✎ sweep-B-1 — `sourceIssues[].approvedSheets` (`LocalizedText[] | null`, an addition; only `SourceChangedAfterApproval` of an `any` link): the
  month as a whole is not approved, or its sheets were calculated apart, and these approved sheets hold the older numbers; `null` — the row is
  about the month. A reader with restrictions is told only the sheets he sees; a row with none of them is left out. Two changed sources of
  one month are one row with the sheets of both. `sourceChangedPeriods` of the document list follows the same rows
  (`ISourceIssueReader.ListSourceChangedPeriodsAsync`: the month with its approved sheets).
- ✎ fx-source-state-misses-computed-cell — `sourceIssues` має ще вид **`SourceChangedAfterCalculation`** (зв'язка `any`): період
  споживача НЕ затверджено, його числа пораховано за старішими даними джерела, і задачі перерахунку в черзі немає. Подання такого
  аркуша — 422 `ECR-SUB-4221` з `messageKey` **`err.ECR-SUB-4221.sourceDataChanged`** (`periodKey`); знімає перерахунок САМОГО
  аркуша, затверджений сусідній аркуш не заважає (прогін частини місяця пише стан джерела за аркушем, ключі `s{аркуш}/…` у
  `CalculationRun.SourceStateJson`). Затвердження цієї перевірки не має. Відбиток джерела з формулами несе частину `|I:` — суму
  версій `doc.TableInstance` (запис формул рядків не чіпає); запис без неї для такого джерела — «змінено» один раз. Задача, що не
  змогла поставити залежних у чергу, — `Succeeded` з підсумком `jobs.dependentsNotQueued`. Місяць закрито й вікно проєкту
  закінчилось (перерахунок відмовив би) — вид **`SourceChangedInClosedMonth`**: попередження без відмови подання.
- ✎ hse400-direct-ref P1 (P-1130-HSE400-DIRECT/-PROJ/-NOSRC) — функція `DOCVALUE('HSE400', таблиця, рядок)` формул шаблону
  й методологій (рік — з періоду, місяць — `MonthNumber` колонки, інакше місяць періоду; проєкт — документа прогону).
  Порт `ISourceDocumentValues` (реалізація `SourceDocumentReader`): `ProjectOfDocumentAsync`, `GetAsync(projectId,
  templateCode, year)` — документ шаблону ПРОЄКТУ за рік (`null` — немає), `ListSourceTemplatesAsync` — шаблони з одним
  документом на проєкт з таблицями й показниками поточної версії. `GET /expressions/metadata` віддає їх полем **`sources`**
  (`code`, `tables[].code`, `tables[].rows`). Перевірка виразу/публікації — `expr.sourceTemplateMustBeLiteral`,
  `expr.sourceTemplateUnknown`, `expr.sourceTableUnknown`, `expr.sourceRowUnknown` (код `ECR-TMPL-4222`). Документ із
  `DOCVALUE` у проєкті без документа-джерела за рік: подання/затвердження — `ECR-SUB-4221` з
  `err.ECR-SUB-4221.sourceProjectMissing` (`projectCode`, `template`, `year`), у `sourceIssues` — вид `SourceProjectMissing`.
- ✎ B80 N4 — правило нічної перевірки узгодженості **`STALE_APPROVED_DEPENDENT`** (вага 2, сутність
  `wf.ApprovalState`, `EntityId` — найменший id стану оригіналу аркуша документа × періоду, `PeriodKey` — період
  споживача): одна знахідка на документ-споживач × затверджений період у випадку `SourceChangedAfterApproval`; конверт
  `consistency.finding.STALE_APPROVED_DEPENDENT` з підстановками `documentId`, `periodKey`, `sourceDocumentId`,
  `sourcePeriodKey`, `reason` (`notApproved` | `reapproved`). Лише для зв'язок на `approvedOnly` з читанням з документа
  (лише біт зв'язки; ключ `Calculations:Hse400CompositionFromDocument` виведено, P-0118-31/33); за `any` знахідок немає, а старі знахідки
  правила закриваються (прохід повний). Тексти en/ru/kz — сід `B80-stale-approved-dependent.sql`; переклад на клієнті —
  N6.
- ✎ 2026-11-24 (аудит «Consistency issues», lane `integ-consistency-checks`) — правила результатів розрахунку й
  методологій (`CalculationConsistencyChecks`; чинна версія — правило оркестратора: Published, `EffectiveFrom ≤ кінець
  періоду`, `MethodologyVersionKey.Currency`). Код → вага, сутність, підстановки конверта `consistency.finding.<CODE>`:
  - `CALC_RESULT_VERSION_NOT_EFFECTIVE` — 2, `calc.CalculationResult` (найменший id групи прогін × документ × період ×
    версія); `documentId`, `period`, `methodology`, `methodologyId`, `resultVersion`, `effectiveVersion`, `results`,
    `runId`. Місяць із затвердженим аркушем оригіналу — ключ `…_APPROVED` (та сама вага 2, рішення людини 24.11).
  - `EFFECTIVE_VERSION_FORMULAS` — 2, `calc.MethodologyVersion`; `methodology`, `methodologyId`, `version`, `effectiveFrom`.
  - `ROW_INPUTS_COMPLETE_NO_RESULT` — 2, `doc.TableRow` (≤ 50 на документ × період); `documentId`, `period`, `table`,
    `row`, `methodology`, `methodologyId`, `runId`; надлишок — одна знахідка `calc.CalculationRun` з ключем `…_MORE`
    (`documentId`, `period`, `more`, `runId`).
  - `CURRENT_RUN_NO_RESULTS_WITH_BINDINGS` — 3, `calc.CalculationRun`; `runId`, `documentId`, `period`, `tables`,
    `methodologies`.
  - `CALC_ISSUE_WITHOUT_RUN` — 3, `calc.CalculationRun` (id зниклого прогону); `runId`, `documentId`, `period`, `issues`.
  - `OUTPUT_WITHOUT_BINDING` — 1, `calc.MethodologyOutput`; `methodology`, `methodologyId`, `version`, `output`.
  - `BINDING_DEAD_COLUMN` — 1, `cfg.CalculationBinding` (лише живі версії шаблонів); `methodology`, `methodologyId`,
    `table`, `column`, `version`, `bindingId`.
  - `RESULT_COLUMN_OTHER_UNIT` — 2, `cfg.CalculationBinding` (лише живі версії шаблонів): результат і колонка в різних одиницях,
    число пишеться без переведення; `methodology`, `methodologyId`, `output`, `outputUnit`, `table`, `column`, `columnUnit`,
    `version` (номер версії шаблону), `bindingId`.
  - `BINDING_YEAR_COLUMN` (E17, 27.12) — 2, `cfg.CalculationBinding`: чинна прив'язка опублікованої живої версії веде в колонку, що
    зберігається раз на рік (умова публікації `yearLayoutNonMonthBinding`); `methodology`, `methodologyId`, `output`, `table`,
    `column`, `version` (номер версії шаблону), `bindingId`.
  Деталі прогону (`itg.MaintenanceRun.DetailsJson`) — масив `checks` (`code`, `found`, `complete`, `skipped`, `ms`) у
  порядку `ConsistencyCheckJob.KnownRules`; `GET /api/v1/consistency/summary` віддає його як `lastRun`
  (`startedAt`, `finishedAt`, `status`, `checks[]` — `ruleCode`, `found`, `complete`, `skipped`; `null` — завершених
  прогонів ще не було). Тексти — сід `CONS-calc-checks.sql`; назви правил `consistency.rule.<CODE>`.

## ✎ 2026-11-18 B179 L1: граф залежностей документів (без ендпоінтів, міграцій і сіду)

Рішення людини P-0118-33 (дизайн B179 §2–§4, §7–§9). Лише читання того, що вже пише публікація; поведінка продукту не
змінюється (споживач — L2+).

- **Порт `IDependencyGraphProvider`** (`GetAsync` → `DependencyGraphSnapshot`): вузли шаблон/довідник/методологія;
  ребра `Fills` (`cfg.DocumentSourceBinding`), `TemplateFormula` (`cfg.FormulaDependency` вид 2 без таблиці, `RowKey` =
  код довідника; `REGFIELD([Lookup])` — довідник колонки; версія без жодного такого ребра — AST усіх формул),
  `Methodology` (`cfg.RegistryUse` вид 1, опубліковані версії), `WritesInto` (`cfg.CalculationBinding`),
  `RegistryRule` (`cfg.RegistryUse` вид 2) з доказами; згорнуті ребра «шаблон-джерело → шаблон-споживач» з
  обсягом за періодом; рівні Кана над конденсацією і цикли (СЗК) — лише як зауваження. Версії шаблонів —
  опубліковані плюс ті, що діють за незакритим періодом документа. `cfg.DocumentSourceBindingConsumer` граф не читає.
  Кеш — `IMemoryCache` під ключем ревізії вхідних даних (вікно ревізії 5 с, стеля 30 хв), без явної інвалідації.
- **Порт `IMethodologyRegistryEdges`**: єдиний читач таблиць методологій для графа (ревізія, читання довідників
  опублікованими версіями з виразом формули, активні прив'язки; ✎ MS × B179: `ListResultReadsAsync` — читання результатів між
  методологіями, `calc.MethodologyDependency`; ревізія включає рушій опублікованих версій, ребра довідників методологій і
  залежності); сторож `DependencyGraphMethodologyReadGuardTests`. Ребро графа `MethodologyResult` (джерело результатів →
  читач) дає читача споживачем довідників джерела транзитивно з обсягом «усі періоди». `IDependencyGraphProvider.GetFreshAsync` —
  граф без вікна мемоїзації ревізії (перевірка циклу після запису ребер у транзакції публікації методології).
  Публікація версії-скрипта (`POST /methodologies/{id}/versions/{versionId}/publish`) і `script-migration/switch`, чиї ребра
  замкнули б новий цикл залежностей документів, відмовляють 422 `ECR-TMPL-0422`, `messageKey`
  `err.ECR-TMPL-0422.dependencyCycle`, `cycle` — шлях кодами; відкат транзакції. Нового коду й полів немає.
- **`PeriodScope`** (`Ecr.Expressions`, `RegistryReadScopes`): `REGFIND` з ключами `[Period].Year` + `[Period].Sequence`
  → `Month`; `[Period].Year` + літерал 1…12 (річна розкладка D-474) → `Year` з маскою місяця; лише рік → `Year`;
  інакше → `All`. Області рядка — рівності `ROW.f = [Period].*` у ланцюжку `AND`.

## ✎ 2026-11-19 B179 L4–L6: ендпоінт графа, перемикачі зв'язки, споживачі з графа (D-553)

Лише додаванням; міграції немає. Право всіх трьох — `Calculation.ManageSourceBinding` (з вбудованих ролей — лише
`SystemAdministrator`); без нього 403 `ECR-AUTH-0403`.

- **`GET /api/v1/dependency-graph`** → `DependencyGraphDto`: `revision` (ревізія вхідних даних), `nodes[]`
  (`kind` `template`|`registry`|`methodology`, `id`, `code`), `edges[]` (`kind` `fills`|`templateFormula`|`methodology`|
  `writesInto`|`registryRule`|`methodologyResult`, `fromKind`/`fromId`, `toKind`/`toId`, `scope` `month`|`year`|`all`,
  `monthMask` — біти 1…12 літеральних місяців для `year`, 0 — увесь рік, `evidence[]` {`source`, `id`, `versionId`,
  `detail`}, `evidenceTotal`), `templateDependencies[]` (згорнуте ребро «джерело → споживач»: `sourceTemplateId`,
  `consumerTemplateId`, `bindingId`, `registryDefId`, `scope`, `monthMask`, `viaTemplateFormula`, `viaMethodology`),
  `levels[]` (`level` з 0, `templateIds[]` — порядок обчислення), `cycles[]` (`templateIds[]`), `diagnostics[]` (`key`
  `cycle`|`astFallback`|`parseFailed`|`unknownRegistry`, `detail`), `truncated`. Стелі: 5000 ребер (`truncated`), 25
  доказів на ребро (`evidenceTotal` — скільки всього). Граф кешований під ключем ревізії (до 5 с несвіжості).
  Вид доказу `source`: `formulaDependency`, `ast`, `lookupColumn` (формула шаблону), `registryUse` (методологія;
  `detail` — код формули), `calculationBinding`, `sourceBinding` (`id` — зв'язка, `detail` — стан), `registryRule`,
  `methodologyDependency`.
- **`PUT /api/v1/document-source-bindings/{id}/flags`** `{ readFromDocument?, recalculateDependents? }` →
  `SwitchDocumentSourceFlagsResponse` (`binding`, `changed`, `queuedYears`). Обидва поля необов'язкові, хоч одне
  обов'язкове — інакше 422 `ECR-REQ-0422`, `messageKey` `err.ECR-REQ-0422.sourceFlagsInvalid`; немає зв'язки — 404
  `ECR-CALC-0404` `sourceBinding`. Справжня зміна: подія `DocumentSourceBindingChanged` у `aud.SecurityEvent` з
  `kind = flags`, `oldReadFromDocument`/`newReadFromDocument`, `oldRecalculateDependents`/`newRecalculateDependents`,
  `queuedYears`, автор — у тій самій транзакції; зміна `readFromDocument` за ввімкненого `recalculateDependents` ставить
  злиту `IRegistryImpactRecalculationJob` на кожен рік джерела (як `source-state`); зміна лише `recalculateDependents`
  перерахунку не ставить. Повтор тих самих бітів — `changed = false`, нічого не пише. Після коміту скидається процесний
  кеш воріт хука джерела.
- **Споживачі зв'язки — з графа (L6).** `GET /document-source-bindings` → `consumerTemplateCodes` тепер коди шаблонів-
  споживачів з графа (прямі й транзитивні через `methodologyResult`), а не з `cfg.DocumentSourceBindingConsumer`; ворота
  `POST /documents/{id}/submit` і `…/approve` (`ECR-SUB-4221`), `calculation-issues.sourceIssues` і правило
  `STALE_APPROVED_DEPENDENT` вважають споживачем шаблон, якого називає граф. Таблицю `cfg.DocumentSourceBindingConsumer`
  не читає жоден код (сторож `SourceBindingConsumerTableReadGuardTests`), сід її рядки лишає; зняття — L7.
- ✎ **B179 L7 — таблицю споживачів знято (D-574).** Міграція `B179L7DropSourceBindingConsumer`: перевірка бази (жоден
  модуль, синонім чи чужий FK не посилається на таблицю, інакше `THROW 50574` без змін) → рядки з кодами зв'язки й
  шаблону — одним записом `aud.SecurityEvent` (`EventType = DocumentSourceBindingConsumerRetired`, `ChangedByUserId = 0`;
  порожня таблиця — без запису) → `DROP TABLE` з PK, FK і індексом. Нічний перерахунок (джерела документа-споживача) і
  дотик споживачів перед видаленням документа-джерела теж беруть споживачів із графа (L6 їх пропустив: читали навігацію
  `Consumers`). Контракт API не змінюється.
- **Відмова циклу при публікації версії-скрипта** (`POST /methodologies/{id}/versions/{versionId}/publish`) перевіряється
  ПІСЛЯ публікації й збереження в транзакції (граф читає лише опубліковані версії): відмова `422 ECR-TMPL-0422`
  відкочує публікацію; золотий набір відхиляється раніше за відмову циклу.
- Клієнт: екран `/admin/dependency-graph` (право `Calculation.ManageSourceBinding`), ключі каталогу `dependencyGraph.*`,
  `nav.dependencyGraph`, `nav.dependencyGraph.description` — сід `B179-dependency-graph.sql` (en/ru/kz; kz — на звірку).
- ✎ **PI-FLOW-B (D-600) — збір у графі.** Лише додаванням; міграції немає. `nodes[]` отримує види `source` (`ext.DataSource`)
  і `sourceEntity` (активна `ext.SourceEntity`; нові необов'язкові поля вузла `entityKind` — вид сутності D-597 — і
  `ownerCode` — код сутності-власника; підпис на екрані «вид · власник › код»). Новий вид ребра **`collects`** (дані
  течуть за стрілкою; ⚠ не `fills`): `source → sourceEntity` (доказ `membership`), `sourceEntity → template` (доказ
  `entityFieldMap` — мапінг поля в колонку таблиці шаблону, `detail` «таблиця.колонка ← поле»; `sourceEventMap` — мапа
  подій у таблицю), `sourceEntity → registry` (`entityFieldMap` у поле довідника; `registrySync` — довідник сутності).
  `scope` ребер збору — `all`; стеля 5000 ребер спільна (`truncated`). Шаблон чи довідник цілі, якого немає серед вузлів,
  додається вузлом. Знімок графа (рівні, цикли, каскад перерахунку) збору не бачить. Призупинений мапінг у ребрах лишається. Порт читання —
  `IDataLineageReader` (`DataLineageReader`: `ext.*`, `cfg.*`, `calc.MethodologyReadField`; він же дає «Показати ланцюг»).
- ✎ B80 N5 (D-554) — вплив затвердження й повернення аркуша-джерела на залежні документи; контракт лише додаванням:
  - **`GET /api/v1/documents/{id}/source-impact?sheetDefId=&periodKey=&action=approve|reopen[&sheetCopyId=]`** →
    `SourceImpactDto` (`action`, `policy` — `None|Warn|ConfirmWithReason|Block`, `required`, `blocked`, `reasonRequired`,
    `impactHash`, `sourceMonths[]` `yyyyMM`, `dependentCount`, `approvedCount`, `consumers[]`
    `{bindingCode, templateCode, documentId, projectCode, documentKey, periodKey, approved, willRecalculate, skipReason}`; `skipReason = approved` для затвердженого періоду, який перерахунок пропускає). Право
    `Document.View`; невидимий документ чи аркуш — 404; неприпустимий `action` — 422 `ECR-REQ-0422`
    `sourceImpactActionInvalid`. Читання без змін. `required = false`, `impactHash = ""` і порожній перелік, коли дія
    джерела НЕ змінює: копія аркуша; `reopen` не із `Approved`; `approve` не з `Submitted` чи не остаточний крок маршруту.
    Рішення людини 19.11: у відповіді УСІ залежні (метадані: документ, шаблон, період, статус; без даних комірок і без посилання), навіть якщо читач не має права перегляду їхніх документів; `hiddenCount` немає; відповідь віддає до 500 залежних, повне число — `dependentCount`. Відбиток рахується з повного переліку.
  - **Порт.** Обчислення впливу — порт `ISourceImpactAssessor` (`AssessAsync(documentId, sheetDefId, periodKey, change, ct)` → `SourceImpact`; реалізація `SourceImpactAssessor`, читання лише станів ОРИГІНАЛІВ аркушів, `SheetCopyId IS NULL`); ним користуються `GetSourceImpactHandler`, `SourceImpactCheck` (ворота `approve`/`reopen`) і `RecalculateApprovedDependentsHandler`.
  - **Що вважається впливом.** Зв'язки, чий шаблон-джерело — шаблон документа, у стані `approvedOnly`, з бітом
    «читати з документа», чий аркуш містить таблиці зв'язки, а документ — той, який завантажувач обрав би за рік. Споживачі —
    шаблони графа залежностей (`IDependencyGraphProvider`, як у воротах подання). Залежний період — документ × період,
    що має стани оригіналів аркушів і володіє зачепленим місяцем джерела (за періодичністю СВОГО проєкту); `approved` —
    усі стани затверджено. **Потребує рішення людини (`required`)** лише коли політика не `None` і є хоч один
    **затверджений** залежний період: його перерахунок не чіпає (R3.2), він застаріє мовчки; незатверджені залежні
    просто перерахуються.
  - **`POST /documents/{id}/approve`** і **`POST /documents/{id}/reopen`**: нове необов'язкове поле тіла
    **`confirmedImpact`** `{ hash, reason }` (у `ApproveSheetRequest` і `ReopenDocumentRequest`). Сервер перевіряє його сам,
    у транзакції дії, ДО зміни стану (відмова відкочує, аркуш не змінено), лише для остаточного затвердження оригіналу
    аркуша й повернення оригіналу ІЗ `Approved` (відхилення, проміжні кроки, копії, повернення з `Submitted` — без
    перевірки):
    - `None` — підтвердження не потрібне;
    - `Warn` без `confirmedImpact.hash` — **409 `ECR-SRC-0409`** `err.ECR-SRC-0409.impactConfirmationRequired`;
    - `ConfirmWithReason` без причини — **422 `ECR-SRC-0422`** `err.ECR-SRC-0422.impactReasonRequired`;
    - `Block` — **422 `ECR-SRC-0422`** `err.ECR-SRC-0422.sourceImpactBlocked` (підтвердження не діє, доки є затверджений
      залежний період);
    - `hash` не збігається з відбитком, який сервер рахує ЗАРАЗ (вплив змінився) — **409 `ECR-SRC-0409`**
      `err.ECR-SRC-0409.impactChanged`.
    Тіло кожної відмови несе `impactHash` (актуальний відбиток), `policy`, `approvedDependents`, `dependents`. Відбиток —
    SHA-256 (32 hex) від дії, адреси джерела, політики й відсортованого переліку залежних (зв'язка, документ, період,
    затверджений).
  - **✎ Рішення людини 19.11 (D-554) — «перерахувати також затверджені».** Нове право
    **`Calculation.RecalculateApprovedDependents`** (глобальне; з вбудованих ролей лише `SystemAdministrator`; не небезпечне; каталог
    прав 50 → 51; i18n `permission.Calculation.RecalculateApprovedDependents`, `err.ECR-ACCS-0403.recalculateApproved`).
    `confirmedImpact.recalculateApproved` (необов'язкове, за умовчанням `false`) у `POST …/approve` і `POST …/reopen`:
    без права — **403** `ECR-ACCS-0403` `err.ECR-ACCS-0403.recalculateApproved`; без причини (навіть за `Warn`) — **422**
    `ECR-SRC-0422` `err.ECR-SRC-0422.recalculateApprovedReasonRequired`; `Block` відмовляє й з перекриттям; діє лише коли є
    затверджені залежні (інакше ігнорується). Перекриття переходить у задачу перерахунку залежних: поле **`IncludeApproved`**
    (+ `OverrideUserId`, `OverrideReason`) у `RegistryImpactRecalculationRequest` і `RecalculationRequest`, **без міграції**
    (payload черги); ціль черги з перекриттям окрема (`…-approved` у `RegistryImpactRecalculationTarget.ForSourceChange`,
    `…-dependents-approved` у `CalculationTrigger.DependentsApprovedTargetOf`) — задача з перекриттям не зливається з задачею без
    нього. Тільки з `IncludeApproved` `RecalculationJob` не пропускає затверджені аркуші (`ApprovedSheetsAsync`,
    `SkippedScopesAsync`) і `RecalculationService` пише їх (`writeApproved`); ланцюжок джерел далі йде БЕЗ перекриття.
    Журнал записів аркушів (`aud.StructureChange`, `SheetRecalc`): на КОЖЕН фактично перерахований затверджений аркуш —
    операція **`RecalculatedApproved`** (хто — `ChangedByUserId`, причина — `ChangeReason = recalc-approved-override: <причина>`,
    `NewJson.reason = approvedOverride`); на пропущений без перекриття — як доти `SkippedApproved`.
  - **`GET …/source-impact?action=edit`** (правка комірки джерела): лише відомості — залежні бачать джерело одразу лише за
    зв'язки `any`, тож перелік береться за зв'язками `any`; `required`/`blocked`/`reasonRequired` завжди `false` (правку сервер
    не блокує й підтвердження не вимагає). У `SourceImpactDto` нове поле **`canRecalculateApproved`** (є право) — діалог
    показує галочку «й затверджені». Для правки перерахунок затверджених — явний **`POST …/source-impact/recalculate-approved`**
    (після збереження правок; клієнт виконує його, коли черга незбереженого спорожніла), відбиток — з `action=edit`.
  - **Аудит:** успішне підтвердження пише подію журналу безпеки `SourceImpactConfirmed` у тій самій транзакції
    (`action`, `sourceDocumentId`, `sheetDefId`, `periodKey`, `policy`, `impactHash`, `approvedDependents`, `dependents`,
    `recalculateApproved`, `reason`).
  - **Правка комірки джерела** окремого підтвердження не має: затверджене джерело правити можна лише після
    `reopen` (він під воротами вище); правка незатвердженого за `approvedOnly` залежних не зачіпає, за `any` залежні
    перераховуються, а затверджені аркуші споживачів перерахунок пропускає.
  - Помилка → ключі каталогу `err.ECR-SRC-0409.*`, `err.ECR-SRC-0422.*`, `err.ECR-REQ-0422.sourceImpactActionInvalid`,
    клієнт `sourceImpact.*` — сід `B80-source-impact.sql` (en/ru/kz; **kz — робочий переклад, на звірку**).
  - Продуктивність (F13): `DocumentSourceIssues.ListAsync` читає зв'язки споживача для ВСІХ періодів двома запитами поза
    циклом (раніше 2 на період).

- **✎ 2026-11-20 (аудит PSS, лан L7 script-security) — межі авторства скрипта й ворота перемикання рушія.**
  - **PSS-21 — межі прогонів скрипта.** Право не змінюється (рішення людини §6 п. 8: перегляд/перевірка довільного
    тексту — з `Calculation.View`, збереження/публікація/перемикання — як і доти, з правами редагування). Додано:
    - `POST …/script/preview` і `POST /methodologies/{id}/versions/{vid}/script/parity` — політика **`script-run`**,
      30/хв на користувача, ОДИН кошик (`Security:RateLimit:ScriptRunPermitPerMinute`); понад — **429 `ECR-REQ-0429`**
      `err.ECR-REQ-0429.tooManyScriptRuns` із `Retry-After`. Одночасних прогонів на процес — 4, черга 8
      (`Security:RateLimit:ScriptRunConcurrency` / `ScriptRunQueueLimit`); понад чергу **або** не дочекався місця за
      **10 с** (`Security:RateLimit:ScriptRunQueueWaitSeconds`, окрема межа: годинник 30 с починається після входу) —
      **429** `err.ECR-REQ-0429.scriptRunBusy`. Найдовший запит перегляду — межа очікування + 30 с.
    - `POST …/script/validate` і `POST …/script/format-const` — політика **`script-check`**, 120/хв на користувача
      (`Security:RateLimit:ScriptCheckPermitPerMinute`); понад — **429** `err.ECR-REQ-0429.tooManyScriptChecks` із
      `Retry-After`. Редактор не мовчить: перевірки на паузі на `Retry-After` (рядок стану «повтор через N с»), під час
      паузи запитів немає, після неї — одна перевірка поточного тексту.
    - Перегляд обмежено **30 с** (компіляція з перевірками й прогін) — понад це **422 `ECR-CALC-0422`**
      `err.ECR-CALC-0422.scriptPreviewTimeout` (`seconds`); розірваний клієнтом запит скасовує прогін токеном запиту.
    - Рушій: бюджет кроків **рядка** з конфігурації **`Calculations:MaxRowEvaluationSteps`** (типово 20 000 000, мінімум
      20 000; `CalculationLimits.MaxRowEvaluationSteps`, діє і в перерахунку, детермінований): рядок, що його вичерпав, дає
      `#BUDGET` на кожен наступний оператор (проблема рядка `stepError`); спільний бюджет **запиту перегляду** 20 000 000
      кроків; скасування перевіряється перед кожним оператором. `reject when`, умова якого дала `#BUDGET`, — не
      відхилення рядка, а помилка кроку: рядок без чисел, кожен вихід — `#BUDGET`, проблема `stepError`.
    - Відповідь перегляду: не більше **50 000** величин на запит; рядок, чий перелік урізано, несе нове необов'язкове
      поле **`ScriptPreviewRow.valuesTruncated: boolean`** (`true` — `values` неповний). Вичерпаний спільний бюджет
      перегляду — нове необов'язкове поле відповіді **`ScriptPreviewDto.budgetExhausted: boolean`** (`true` — рядки з
      `#BUDGET` зупинила межа ПЕРЕГЛЯДУ, а не помилка скрипта; у перерахунку її немає). Редактор показує обидва стани
      окремими поясненнями (`methodologyScript.preview.budgetExhausted*`, `…valuesTruncated`, `…rowTruncated`).
  - **PSS-25 (частина скрипта)** — `POST …/script/preview` і `POST …/script/parity` вимагають ще й **`Document.View`** у
    проєкті документа (видимий документ без права — **403 `ECR-AUTH-0403`**): обидва віддають значення входів рядків.
  - **PSS-23 — перемикання на Script лише з зеленим золотим набором** (рішення людини §6 п. 9).
    `POST /methodologies/script-migration/switch` з `engine = Script`: після компіляції, звірки складу й матеріалізації
    золотий набір КОЖНОЇ версії групи (крім бібліотек, D-556) проганяється вже рушієм Script тими самими вердиктами, що
    й публікація; не зелений — **422 `ECR-CALC-0422`** `err.ECR-CALC-0422.switchGoldenSetEmpty` /
    `switchGoldenNoExpectations` / `switchGoldenSetDiverged` (`version`, `count`, `tests`, `goldenSet`), уся група
    відкочується. Версія в стані **Deprecated** на Script не перемикається — **409 `ECR-CALC-0409`**
    `err.ECR-CALC-0409.scriptSwitchDeprecated`; назад на `Formulas` — дозволено. Тому Deprecated-версії **не входять** у
    склад групи (`switchGroupIncomplete` їх не вимагає — ні імпортерів бібліотеки, ні версій бібліотеки з періодів
    імпортера; рецензія M1): вони лишаються на Formulas. Період імпортера на Script, для якого рантайм розв'язує саме
    Deprecated-версію бібліотеки на Formulas, відмовляє гучно (`scriptLibraryUnavailable`), а не дає інших чисел.
    Ворота в складанні — явна реєстрація `IGoldenSetGate` (той самий scoped `PublishMethodologyHandler`).
  - **PSS-31 (клієнт)** — тестовий обчислювач `evaluate.ts` тримає ту саму межу конкатенації 1 000 знаків (`#VALUE`), що й
    `Evaluator.MaxConcatenatedTextLength`; спільний набір `expression-equivalence.json` має випадки межі й знака понад.
  - Ключі каталогу — сід `MS-pss-script-security.sql` (en/ru/kz; **kz — робочий переклад, на звірку**).

## ✎ 2026-12-02 Пакет шаблону `ecr-template-package` v1: експорт (DESIGN-TEMPLATE-PACKAGE-2026-12-02)

- **`GET /api/v1/template-versions/{id}/export`** (право `Template.View`, межа частоти `DocumentExportRateLimitPolicy` — той
  самий кошик, що й експорт документа) — файл `<код шаблону>-<версія>.ecr-template.json` (`application/json`,
  `Content-Disposition` через `ExportAttachment.Header`). Версії немає — **404 `ECR-TMPL-0404`**
  (`err.ECR-TMPL-0404.templateVersion`).
  ✎ Ревʼю слайсу 1: пакет несе ВСІ записи довідників-залежностей, тож кожен такий довідник (зокрема реєстри дозволів
  і досяжні через поля-посилання) має пройти ту саму перевірку читання, що `GET /registries/{code}/entries` без документа
  (`Registry.View` або грант Read; Deny виграє). Хоч одна відмова — **403 `ECR-AUTH-0403`**
  `err.ECR-AUTH-0403.templateExportRegistries`, без часткового пакета; текст не називає довідника (Deny = відсутній).
- Пакет (`TemplatePackageDto`, `src/Ecr.Application/Templates/Package/`): верхні ключі `format`, `version`, `exportedAt`,
  `exportedFrom`, `template`, `templateVersion`, `dependencies` (`units`, `methodologies`, `registries`, `permitTypes`,
  `permitGroups`), `warnings`. **Жодного Id бази**: внутрішні посилання — кодами (аркуш/таблиця/колонка, ключ рядка,
  стиль, група заголовків), зовнішні — кодами каталогу (одиниця, довідник, запис = код довідника + код запису,
  методологія, тип дозволу). `decimal` — рядками. М'яко видалене не вивантажується; посилання без коду — у `warnings`.
- Не переносяться (рішення): `PeriodAccessRuleDef`, `PermitSheetBinding*`, вміст `CalculationBinding` (лише коди
  методологій), маршрути погодження, стан і політика джерела документа, аудит, Id. Реєстри типів і груп дозволів —
  опис без записів (`entriesOmitted = permitData`: записи там — самі дозволи, рішення 12).
- Порт **`ITemplatePackageReader`** (`ReadAsync(templateVersionId)` → `TemplatePackageSource?`) — повний граф версії
  `AsNoTracking` + замикання довідників за посиланнями; реалізація `TemplatePackageReader` (Infrastructure).
- Подія журналу безпеки **`TemplatePackageExported`** (`templateVersionId`, `templateCode`, `version`, `sha256` САМЕ
  відданих байтів, `bytes`, `registries`, `permitTypes`, `warnings`).
- Сторож `TemplatePackageFieldMapTests` (Architecture): кожна збережувана властивість сутностей шаблону (модель EF) —
  або в пакеті, або в переліку «не експортується» з причиною (`TemplatePackageFieldMap`).

## ✎ 2026-12-02 Пакет шаблону: план імпорту (слайс 2a, DESIGN-TEMPLATE-PACKAGE-2026-12-02 §4)

- Нове право **`Template.Import`** (глобальне, безпечне; `SystemAdministrator` — шаблоном `%`, `TemplateAdministrator` —
  `Template.%`), рядок каталогу — секція `TPLPKG:import` у `00-prelude.sql` (за прецедентом `Registry.Delete`).
- **`POST /api/v1/templates/import?dryRun=true|false`**, тіло `TemplateImportRequest { package, accept { createRegistries,
  extendRegistries, createPermitTypes, extendPermitTypes }, planHash }`; невідомі властивості JSON — `400`
  (`JsonUnmappedMemberHandling.Disallow`). Право перевіряється ДО читання тіла (`RequirePermissionsBeforeBody`), стеля тіла
  8 МБ (`413`), межа частоти `template-import` (`Security:RateLimit:TemplateImportPermitPerMinute`, типово 30/хв на
  користувача, `429` `tooManyTemplateImports`). Формат чи межі пакета (`TemplatePackageLimits`) — **422 `ECR-REQ-0422`**
  `templatePackageFormat` / `templatePackageLimit` (`limit`, `actual`, `max`).
- Відповідь — `TemplateImportReportDto`: `outcome` (`planned`/`blocked`/`unchanged`), `planHash`, `packageSha256`,
  `template` (`new` / `newVersionOfExisting`, номер чернетки; зайнятий номер → наступний вільний + `renames`), `registries`,
  `permitTypes`, `permitGroups` (кожна: `same`/`missing`/`differs`/`incompatible`, `required`, `requiredBy`, `additions`,
  `requiredAdditions`, `existingDifferences`, `reason`), `blockers`, `warnings`, `ssrsImpact` (нові/зниклі колонки, зміна
  родини типу D-478, зниклі таблиці, таблиці понад 1000 колонок), `renames` (номер версії, коди зв'язків).
  Нічого не прийнято наперед: обов'язкова відсутня/неповна залежність без коду в `accept` — блокер
  `dependencyNotAccepted`. Групи типів дозволів — під згодами типів дозволів.
- `dryRun=false`: `planHash` не збігається — **409 `ECR-TMPL-0409`** `templateImportPlanStale` з новим звітом; блокери —
  **422 `ECR-TMPL-0422`** `templateImportBlocked` зі звітом; тотожна чернетка того самого номера — `200 unchanged`.
  ✎ слайс 2b-1: інакше — ЗАПИС чернетки (новий шаблон або нова версія наявного) однією транзакцією разом із подією
  журналу безпеки **`TemplatePackageImported`** (хто, код, версія, SHA-256 пакета, створені/доповнені залежності, лічильники);
  `200` з `outcome = created`, `applied = true`, `templateVersionId`, `publishBlockers` (перевірки виразів публікації по
  збереженій чернетці — не відкочують її), `renames` (номер версії; коди зв'язків, зайняті в системі, — суфікс `_v<id>`, як
  у клоні). Шаблон серіалізується `sp_getapplock` на код (власник — транзакція): паралельний тотожний запис — **409**.
  Пакет посилається на відсутній довідник/запис/одиницю/колонку — **422** `templateImportReferenceMissing` (`kind`, `code`).
  Кеш метаданих інвалідується ЛИШЕ після коміту. Звіт має `missingPermissions` — глобальні права ручного шляху, яких бракує
  викликачу на залежності, що потребують згоди (`Registry.EditDefinition`/`Registry.Publish`/`Registry.EditData`,
  `Permit.EditType`/`Permit.PublishType`; для доповнення — ще `Registry.View`). ✎ слайс 2b-2: ДОВІДНИКИ зі згоди
  (`createRegistries` / `extendRegistries`) створюються й доповнюються в тій самій транзакції ДО чернетки — тими самими
  обробниками, що й вручну (`CreateRegistryHandler`, `SaveRegistryHierarchyHandler`, `SaveRegistryDefinitionHandler`,
  `UpsertRegistryEntryHandler`, `SetEntryValidityHandler`), лише ДОДАВАННЯ: наявні поля/рівні/ключі/записи (код запису без
  урахування регістру) не змінюються. Права перевіряються ДО запису: створення — `Registry.EditDefinition`, `Registry.Publish`,
  `Registry.EditData` (якщо є записи); доповнення — ще `Registry.View` і `Registry.EditData` або грант запису на ЦЕЙ
  довідник (Deny виграє); нестача — **403 `ECR-AUTH-0403`** `err.ECR-AUTH-0403.permission` з `permission` (без назви
  довідника), нічого не записано. Порядок, неактивність і одиниця окремого значення запису ручним обробником не задаються,
  тож план показує це наперед: неактивні записи пропускаються (`inactiveEntriesSkipped`; потрібний шаблону — `incompatible`
  `inactiveEntryRequired`), порядок нових записів не зберігається (`entryOrderNotPreserved`), одиниця значення, відмінна від
  одиниці поля, — `incompatible` `entryValueUnitUnsupported`. ~~Типи й групи дозволів імпортом ще не пишуться: згода на таку залежність — **422**
  `templateImportDependencyWriteUnavailable` (`codes`), нічого не записано.~~ (прибрано 02.12, див. «типи й групи дозволів»
  нижче). `publishBlockersPartial = true`: `publishBlockers` — лише перевірки виразів формул; остаточний вердикт дає публікація.
- Порт **`ITemplatePackageDraftWriter`** (`WriteAsync(package, versionNumber, userId, utcNow)` → `TemplateImportWriteResult`) —
  запис чернетки в транзакції викликача, у порядку клону; реалізація `TemplatePackageDraftWriter` (Infrastructure).
- Порт **`ITemplateImportStateReader`** (`ReadAsync(package)` → `TemplateImportState`): наявний шаблон і версії (вміст
  опублікованих/застарілих і чернетки того самого номера — у формі пакета), наявні довідники/типи/групи з кодами пакета
  (тим самим мапером, що й експорт), одиниці, методології, зайняті коди зв'язків; реалізація `TemplatePackageReader`.

- ✎ 2026-12-02 (TPLPKG, правила довідників): кожен довідник пакета несе необов'язкове `rules` (`RegistryRuleDef` за кодами:
  `code`, `ruleKind`, `expression`, `severity`, `messageL10n`, `parametersJson`, `isActive`; пакет без поля читається як
  раніше). Довідник, який імпорт СТВОРЮЄ, отримує всі правила через `SaveRegistryDefinitionHandler` (та сама перевірка правил;
  невалідне правило — `422` обробника, нічого не записано). Правила НАЯВНОГО довідника імпорт не додає й не змінює ніколи:
  відсутнє чи інше правило — `existingDifferences` (`rule:<код>`). Сторож `TemplatePackageFieldMapTests` покриває `RegistryRuleDef`.
- ✎ 2026-12-02 (TPLPKG, типи й групи дозволів імпортом): згода `createPermitTypes` / `extendPermitTypes` (групи — під тими
  самими переліками) ЗАПИСУЄ тип чи групу в транзакції імпорту — після довідників, до чернетки — ПУБЛІЧНИМИ обробниками ручного
  шляху (`CreatePermitTypeHandler` → `ReplacePermitTypeHandler` → `PublishPermitTypeHandler`; `OpenPermitTypeVersionHandler`;
  `CreatePermitGroupHandler`, `UpdatePermitGroupHandler` для неактивної групи, `ReplacePermitGroupTypesHandler`), тож ті самі
  перевірки складу й прав. Реєстри типу (шапка `PRM_<ТИП>`, таблиці `PRM_<ТИП>_<ТАБЛ>`, списки «лише для типу»
  `PRM_<ТИП>_<ТАБЛ>_<СТОВП>`) і групи (`PRMG_<ГРУПА>`) визначаються за власними посиланнями типів і груп пакета, у звіті мають
  **`ownedBy`** (`permitType <код>` / `permitGroup <код>`), згоди на довідники й права `Registry.*` не потребують, записом
  довідників не пишуться (їх створює публікація типу чи створення групи); їхній статус — довідковий, рішення й блокери — на
  власникові. Склад типу відновлюється з реєстрів пакета як `PermitTypeReader`: стовпці — поля таблиці без композиції,
  надбудова — `fields`, перевірки — активні правила-вирази реєстрів, `Choices` — активні записи прихованого списку (підпис `en`,
  інакше код). Відсутній опублікований тип — заведення → чернетка → публікація; тип у стані `Draft` — лише заведення. Наявний
  тип — лише ДОДАВАННЯ новою версією (відсутні таблиці, стовпці, перевірки, значення списків у кінець); наявне не змінюється й не
  вимикається, інша форма наявного чи неактивне наявне — `existingDifferences` (`column:T.C`, `rule:…`, `choice:T.C=… (неактивне)`).
  Наявна група — лише нові типи в кінці складу. Доповнення: `table:T`, `column:T.C`, `rule:CODE` / `rule:T.CODE`,
  `choice:T.C=підпис`, `member:ТИП`; обов'язкова лише таблиця, реєстр якої — ціль колонки-списку чи поля шапки шаблону; бракуючі
  типи складу наявної групи — необов'язкові. Чого ручний шлях безпечно не виразить — `incompatible` з кодом причини в `reason`:
  `permitRegistryCodeMismatch` (код реєстру не той, що дасть публікація/створення групи), `permitRegistryExists` (реєстр типу чи
  групи вже є без власника), `permitRegistryMissing` (реєстру типу немає в пакеті), `permitTypeRegistryMissing` (наявний тип без
  своїх реєстрів), `permitDefinitionInvalid` (перевірки заміни чернетки й публікації — з `messageKey`), `permitRuleKindUnsupported`,
  `permitUnitMissing`, `permitDraftWithTables`, `permitTypeNotPublished` (доповнення ніколи не опублікованого наявного типу),
  `permitTypeDraftOpen` (відкрита чернетка нової версії), `permitCategoryDiffers`, `permitChoiceCodeNotReproducible` (шаблон
  потребує записів списку, кодів яких публікація не відтворить), `permitGroupMemberUnknown`, `permitGroupMemberNotPublished`;
  звичайний довідник, що полем посилається на ще не створений реєстр типу чи групи, — `registryRefersToPermitRegistry`. Блокер
  `permitGroupMemberNotAccepted` — групу погоджено, а відсутній тип її складу — ні. Права ДО запису: будь-який тип чи група —
  `Permit.EditType`, публікація (створення опублікованого чи доповнення типу) — `Permit.PublishType`; заборона на реєстр
  наявного типу чи групи — нестача `Permit.EditType`; **403 `ECR-AUTH-0403`** `err.ECR-AUTH-0403.permission` з `permission`, нічого
  не записано; `missingPermissions` сухого прогону називає їх. `TemplateImportState` має `openDraftPermitTypes`, а реєстри
  наявних типів і груп читаються цілком. Кеші `IPermitRegistryIndex` і `PermitGroupSnapshotCache` інвалідуються ще раз ПІСЛЯ
  коміту (обробники скидають їх у своєму блоці — до справжнього коміту). Подія `TemplatePackageImported` несе ще
  `createdPermitTypes`, `extendedPermitTypes`, `createdPermitGroups`, `extendedPermitGroups`. Ключ
  `err.ECR-TMPL-0422.templateImportDependencyWriteUnavailable` прибрано (`#UiRemoved`).

## ✎ 2026-12-03 Пакет шаблону: план не розкриває недоступні довідники; нові зауваження плану

- Якщо пакет має залежності-довідники, типи чи групи дозволів, план (сухий прогін І запис) вимагає **`Registry.View`**
  (`403` `err.ECR-AUTH-0403.permission`, `permission = Registry.View`), інакше звіт `same/differs` розкривав би наявні довідники.
- Наявний довідник, тип чи група, на які в викликача **Deny** (та сама перевірка `RegistryAccess` рівня Read, що й в експорті),
  у звіті мають єдиний статус **`inaccessible`** (без `additions`, `requiredAdditions`, `existingDifferences`), причина —
  `dependencyInaccessible`, а в `blockers` — вид `dependencyInaccessible` (місце — код залежності). Вміст такої залежності не
  потрапляє ні у звіт, ні в `planHash`. Запис — `422 templateImportBlocked`.
- Нові зауваження плану (`warnings`): `registryRulesValidatedOnApply` (довідник, що створюється, має правила — їхні вирази
  перевіряє запис, не план; повторити перевірку без запису неможливо) і `permitInactiveItemsSkipped` (неактивні перевірки й
  значення списків «лише для типу» типу дозволу не переносяться; у `detail` — лічильники). Форма DTO не змінилась.

## ✎ 2026-12-03 Пакет шаблону: звіт імпорту локалізується ключами

- Кожне зауваження звіту (`blockers`, `warnings`, `publishBlockers`) — `TemplateImportIssueDto` — несе, крім машинних `kind` і
  `location`, **`messageKey`** (`templatePackage.msg.<ім'я>`) і **`params`** (словник рядків: коди, лічильники, назви аркушів,
  таблиць, колонок — лише дані, без прози). Текст для людини складає клієнт із каталогу (en/ru/kz, секція `TPLPKG`).
- Кожна залежність має **`reasons[]`** — `{ code, messageKey (templatePackage.reasonMsg.<код>), params, detail }`. Службові
  токени в `params`: `kind` (`registry`/`permitType`/`permitGroup`), `where` (`header`, `table:T`, `list:T.F`, `group`),
  `items` (перелік через кому; неактивні — суфікс ` (inactive)`).
- **`detail` і `reason` лишаються лише запасним НЕЛОКАЛІЗОВАНИМ українським текстом для журналів і споживачів API** — інтерфейс
  їх не показує. Винятки — тексти, що приходять з інших підсистем (розбірник виразів, валідатор ручного шляху типу дозволу, перевірки
  публікації, попередження експортера): вони лежать у `params.message`, а клієнт показує їх як є, позначивши джерело.
- Елементи `additions`, `existingDifferences`, `requiredBy`, `ssrsImpact` — токени-дані (`field:Код`, `S/T/Колонка`), не проза.
- Сторож `TemplateImportMessagesSeedTests` (Architecture): кожне ім'я зауваження й код причини, які створює код плану, є в
  `TemplateImportMessages` і має текст en/ru/kz у `TPLPKG-template-package.sql`.

## ✎ 2026-12-03 Звітні набори: вʼюхи `rpt.ds_<Код>` з мапінгом таблиць шаблону (етап 1, сервер)

План і макети — `docs/design/report-datasets/PLAN.md`. Набір — стабільний контракт для зовнішнього звіту (SSRS): вʼюха
`rpt.ds_<Код>`, зібрана з таблиць шаблону, структура яких змінюється між версіями (стара таблиця до місяця X, нова — з
місяця X). Рядків набір не зберігає; нічого не пише ні в `doc.*`, ні в `arc.*`.

- **Сховище опису** — `cfg.ReportDataset` (код = імʼя вʼюхи без `ds_`, незмінний), `cfg.ReportDatasetRevision`
  (`Status`: 0 чернетка, 1 опублікована, 2 замінена; одна чернетка й одна опублікована на набір — унікальні
  фільтровані індекси), `cfg.ReportDatasetColumn` (`Kind`: 0 текст `nvarchar(4000)`, 1 число `decimal(34,16)`, 2 дата
  `datetime2(3)`, 3 так/ні `bit`, 4 ключ `bigint`), `cfg.ReportDatasetSource` (шаблон, аркуш, таблиця, форма 0 широка /
  1 «місяць — рядок», межі `FromYearMonth`/`ToYearMonth` у форматі `yyyymm`, перелік версій, відбір рядків; F399: форми 4 permit,
  5 table of a permit, 6 registry, 7 gas composition have no template table, `BaseJson` keeps the codes, the answers about drafts and validity and
  the form of time; without a month they take no month bounds; a level of the gas composition is the registry with its role, `rpt.fn_GasLevelRegistry`,
  and `GET …/source-columns?shape=GasComposition&gasLevel=` gives its columns),
  `cfg.ReportDatasetMap` (вид: 0 колонка, 1 стала, 2 порожньо, 3 перша непорожня, 4 службове значення). Опублікована й
  замінена редакції незмінні: тригери `TR_ReportDataset{Revision,Column,Source,Map}_Immutable`, помилка 50433.
- **Вʼюха** — `UNION ALL` гілок, по одній на джерело; гілка читає стабільну вʼюху таблиці (`rpt.v_<Шаблон>_<Аркуш>_<Таблиця>`
  або `…_m`) у своїй межі періодів. Службові колонки джерела — як є; широке джерело віддає `_Month` як `NULL`. Додано
  `_SourceOrdinal`, `_SourceTemplate`, `_SourceTable`. Колонка набору зводиться до свого типу через `TRY_CAST` лише тоді,
  коли тип джерела інший. Межа для форми «місяць — рядок» рахується за місяцем РЯДКА (`_Month` 1–12 — рік періоду й цей
  місяць; рядок немісячних колонок — сам період), тож один рядок не потрапляє у дві гілки.
- **Процедури** (`17-rpt-datasets.sql`, `EXECUTE AS OWNER`; застосунок DDL не виконує, D-66) —
  `rpt.usp_GenerateDatasetViews @DatasetId = NULL` (не кидає на набір: повертає рядки `ViewName, Action, Warning`, де
  `Action` ∈ `Created | Altered | Unchanged | Kept | Blocked | Busy`; вʼюху, яку створила не вона, не чіпає),
  `rpt.usp_DescribeDatasetSource` (чи є стабільна вʼюха і які в неї колонки), `rpt.usp_DatasetViewState` (стан вʼюх:
  `Current | Missing | Stale | Foreign | Rebuilding | RebuildFailed` (the last two, F336: the view is the published one, but
  the report views it reads are being built again, or their last rebuild did not finish; from `rpt.fn_ReportViewRebuilds`, which
  reads the queue; the list and the preview say it as `viewsRebuildingSince` / `viewsRebuildFailedAt`) — картка `reportdatasets` на `/health/ready`, жовта, коли опублікована редакція
  не має своєї вʼюхи), `rpt.usp_PreviewDataset` (перші рядки
  ЧЕРНЕТКИ або редакції, проєкт обовʼязковий, `@Top` 1…1000). Довідкова вʼюха `rpt.v_DatasetColumn` — підписи колонок
  опублікованих наборів для авторів звітів.
- **Порти** — **`IReportDatasetStore`** (перелік, чернетка, опублікована редакція, створення, збереження чернетки цілком
  із `RowVersion`, публікація, історія редакцій) і `IReportDatasetViewGenerator` (оголошений у тому самому файлі:
  `GenerateAsync`, `DescribeSourceAsync`, `ViewStatesAsync`, `PreviewAsync`, `DescribeJoinAsync`, `CheckJoinAsync`,
  `GenerateRegistryViewAsync`).
- **Ендпоінти** `/api/v1/report-datasets` — таблиця §9. Тіло опису — `ReportDatasetSpec` (`schema` = 1: `code`, `name`,
  `description`, `consumer`, `columns[]`, `sources[]` з `map[]`); той самий обʼєкт — файл експорту
  `<код>.ecr-report-dataset.json` і тіло створення (імпорт = `POST` із вмістом файлу).
  - `PUT …/draft` — `{ rowVersion, spec }`; чужа зміна → `409 ECR-RDS-0409` (`draftChanged`); відповідь — нова
    позначка `rowVersion`. Зберігається й чернетка із зауваженнями: перевірка — окремим запитом.
  - `POST …/draft/validate` — `diagnostics[]` (`level`: `error | warning | info`, `messageKey` `rds.check.*`,
    `sourceOrdinal`, `columnCode`, `messageParams`). Помилки блокують публікацію; попередження (діра чи накладка меж,
    понад 6 джерел) — ні.
  - `POST …/draft/publish` — `{ rowVersion, reason }`, причина обовʼязкова; сумісність із попередньою редакцією
    перевіряється (прибрати колонку чи звузити її тип не можна — звіт зламається); подія публікації в журналі; далі
    генерується вʼюха, результат генерації — у відповіді.
  - `POST …/draft/preview` — окреме право `ReportDataset.PreviewData` (небезпечне, шаблон `%` адміністратора його не
    роздає, жодній ролі сідом не видане): перегляд показує рядки повз права на окремі документи. Проєкт обовʼязковий
    (`422 ECR-RDS-0422`, `projectRequired`); кожен перегляд — запис `ReportDatasetPreviewed` у журналі безпеки.
  - `POST …/source-columns/automap` — `{ columns[], templateCode, sheetCode, tableCode, shape }` → `{ viewName,
    sourceExists, proposals[] }`; пропозиція на кожну колонку набору: `sourceColumn` (або `null`) і `confidence`
    (`Exact` — той самий код, `Renamed` — за перейменуваннями колонок шаблону `cfg.ColumnRename`, `Similar` — схожа
    назва, `None` — пропозиції немає). Лише колонки даних сумісного типу; двозначну схожість не пропонує. У чернетку нічого не пише.
  - `GET …/coverage?datasetId=&templateVersionId=` — покриття діючих редакцій при зміні шаблону, лише структура
    (`cfg.*`), даних не читає. Відповідь — перелік `{ datasetId, datasetCode, level, messageKey, message,
    sourceOrdinal, columnCode, messageParams }`. Правила (`rds.coverage.*`): `tableUnknown` — таблиці джерела немає в
    жодній опублікованій версії (попередження); `tableGone` — таблиці немає в останній версії, межа джерела відкрита й
    наступниці не задано (попередження); `columnGone` — замапленої колонки немає в останній версії, з урахуванням
    перейменувань (попередження); `typeConflict` — колонка має різні родини типу в різних версіях (помилка);
    `newColumns` — у таблиці зʼявились колонки, яких набір не читає (довідка). З `templateVersionId` ця версія (хоч і
    чернетка) рахується останньою у своєму шаблоні, а відповідь містить лише набори, що читають цей шаблон.
  - `GET …/{id}/out-of-range-rows` — рядки з даними поза межею джерел діючої редакції: `[{ sourceOrdinal, viewName,
    periodKey, rows }]` — місяці стабільної вʼюхи джерела, яких не читає жодна гілка набору (процедура
    `rpt.usp_DatasetOutOfRangeRows`). ⚠ Читає дані повним проходом вʼюхи поза межею, віддає лише кількості; кличеться
    на вимогу, не при відкритті сторінки. Вʼюху, яку хоч одна гілка читає без межі, не перевіряє; рядок рахується,
    якщо непорожня хоч одна колонка джерела, яку набір мапить. `404` — набору немає.
  - `GET …/{id}/range-check` — підсумок останньої нічної перевірки «поза межею» з журналу обслуговування (даних не
    читає): `{ checkedAt, rows: [{ sourceOrdinal, viewName, periodKey, rows }], truncated }`; `checkedAt = null` — набір
    ще не перевірявся. `404` — набору немає.
  - `GET …/template-version-impact/{templateVersionId}` — те саме покриття з версією-кандидатом, але під правом
    `Template.Publish`: діалог публікації версії шаблону показує, які набори вона зачепить, до підтвердження.
    Публікації не блокує і відповіді `POST …/template-versions/{id}/publish` не змінює — попередження читається
    окремим запитом, а не каналом у відповіді публікації.
  - **Приєднання джерела** (`sources[].joins[]`, PLAN.md розд. 14) — довідкові вʼюхи, з яких гілка бере додаткові
    колонки: `{ alias, kind, target: { permitType, table, registry }, keys: [{ source, target, from }] }`. `kind`:
    `PermitHeader` (0) — шапка дозволу `rpt.pt_<Тип>`; `PermitTable` (1) — таблиця типу `rpt.pt_<Тип>_<Таблиця>`;
    `Registry` (2) — реєстр `rpt.reg_<Код>`. Ключ — «колонка рядка джерела = колонка приєднаної вʼюхи»; `from: "header"`
    — ключ береться з шапки документа (дозвіл стоїть у шапці). Вбудоване приєднання `header` (шапка документа
    `rpt.hdr_<Шаблон>` за `_DocumentId`) є в кожному джерелі без опису. Відповідність бере колонку приєднання полем
    `join` (псевдонім): `{ kind: 0, column: "Permit_Number", join: "permit" }`; без `join` — колонка самого джерела. У вʼюсі
    це `LEFT JOIN`; приєднання, з якого не взято жодної колонки, у текст вʼюхи не потрапляє. До 6 приєднань на джерело;
    ключі одного роду (ціле з цілим, текст із текстом, інакше той самий тип) — неявного приведення генератор не пише.
    Правила перевірки (`rds.check.*`): `tooManyJoins`, `joinAlias`, `joinAliasDuplicate`, `joinTarget`, `joinKeys`,
    `joinKey`, `joinKeySourceMissing`, `joinKeyTargetMissing`, `joinKeyType`, `joinViewMissing`, `joinUnknown` (помилки),
    `joinUnused` (довідка). Вʼюху звичайного реєстру перевірка будує сама, якщо її ще немає (далі вона йде слідом за
    полями реєстру фоновою задачею вʼюх). Зберігання: `cfg.ReportDatasetSource.JoinsJson`, псевдонім — у `ArgsJson`.
  - `GET …/join-columns?kind=&code=&table=` — колонки вʼюхи приєднання у формі `source-columns` (`viewName`, `exists`,
    `columns[]`): `kind` `PermitHeader | PermitTable | Registry`, `code` — код типу дозволу чи реєстру, `table` — код
    таблиці типу; без `kind` — шапка документа шаблону `code`. Лише метадані. Неповна ціль → `422 ECR-RDS-0422`.
  - `DELETE …/{id}` — набір, що ніколи не публікувався, видаляється цілком (`204`); опублікований → `409 ECR-RDS-0409`
    (`messageKey` `err.ECR-RDS-0409.published`). `POST …/{id}/archive` `{ reason }` — опублікований набір: вʼюха `rpt.ds_<Код>`
    прибирається, редакції й журнал лишаються, `IsActive = 0` (міграції немає) → `{ datasetId, viewName }`; вʼюху читає інший
    обʼєкт бази (`sys.sql_expression_dependencies`) → `409 ECR-RDS-0409` (`inUse`, `dependants[]`), нічого не змінено. Обидві дії —
    право `ReportDataset.Edit` і запис у `aud.PublicationEvent` (`EntityType = ReportDataset`). `GET …?includeArchived=true`
    повертає й архівні. Архівний набір не редагується й не публікується (`archived`, 409). Нового коду помилки немає.
  - `POST …/{id}/draft/check-join` — `{ sourceOrdinal, alias }` → `{ sourceRows, unmatched, duplicated }` для збереженої
    чернетки (без неї — діючої редакції): рядків джерела в його межі, рядків без пари (зокрема з порожнім ключем) і
    рядків із кількома парами — такі в наборі розмножаться, суми по них подвояться. ⚠ Читає дані джерела (лише
    лічить), тому під `ReportDataset.Edit` і на вимогу. Приєднання в редакції немає або опис не збирається → `422`.
- ✎ **«Показати ланцюг» (PI-FLOW-B, D-600).** `GET /api/v1/report-datasets/{id}/column-chain?column=<код колонки набору>` →
  `ReportDatasetColumnChainDto` (`datasetId`, `columnCode`, `fromDraft` — за чернеткою, як редактор, інакше за діючою
  редакцією, `branches[]`). Гілка — джерело набору: `sourceOrdinal`, `label`, `templateCode`, `sheetCode`, `tableCode`,
  `mapKind` (`column`, `firstNonEmpty`, `constant`, `empty`, `service`), `value` (стале чи службове значення),
  `joinKind` (колонка з довідкового приєднання — `PermitHeader`, `PermitTable`, `Registry`; приєднана таблиця того самого
  шаблону веде в свою таблицю), `columns[]` — колонки таблиці шаблону: `columnCode`, `found` (є в таблиці хоч однієї
  версії шаблону), `collectedBy[]` (збір пише напряму: `sourceId`, `sourceCode`, `entityId`, `entityKind`, `ownerCode`,
  `entityCode`, `sourceField`), `writtenBy[]` (методології з `cfg.CalculationBinding`: `id`, `code`, `outputCode`,
  `inputs[]` — поля, які читає скрипт опублікованих версій (D-568), кожне з `collectedBy[]`). Колонки зіставляються за
  кодом у всіх версіях шаблону (перейменування `cfg.ColumnRename` не розгортаються). Лише метадані, даних не читає.
  Право `ReportDataset.View` (без нього 403 `ECR-AUTH-0403`); набору немає — 404 `ECR-RDS-0404` `dataset`; колонки немає
  в наборі — 404 `ECR-RDS-0404`, `messageKey` `err.ECR-RDS-0404.column`. Клієнт: кнопка «Показати ланцюг» у редакторі
  набору, ключі `piflow.chain.*` — сід `PIFLOW-chain.sql` (en/ru/kz; kz — на звірку).
- **Права** — `ReportDataset.View`, `.Edit`, `.Publish`, `.PreviewData`; усі глобальні (опис набору спільний для проєктів).
- **Помилки** — `ECR-RDS-0404`, `ECR-RDS-0409`, `ECR-RDS-0422` (§7). Сід текстів — `RDS-report-datasets.sql`, тексти зауважень перевірки й покриття (`rds.check.*`, `rds.coverage.*`) — `RDS-report-dataset-checks.sql`
  (en/ru/kz; **kz — робочий переклад, на звірку**).
- **Фон.** `ReportViewsJob` після стабільних вʼюх шаблону оновлює й вʼюхи наборів; набір, що не зібрався, — Warning у
  журналі застосунку.
- **Ще не зроблено** (наступні кроки плану): приєднання
  (шапка документа, дозвіл, реєстри — розділ 14 плану), екран редактора, тексти `rds.check.*`.

## ✎ 2026-12-08 Пакет скриптових методологій `ecr-methodology-package` v2: експорт та імпорт

- **Навіщо.** Перенести методології-скрипти між інсталяціями (і зберегти копію у файлі). Пакет v1 (`POST
  /methodologies/import`, формули AF) не зачеплено: він лишається шляхом міграції формул і в продукті вимкнений.
- **`POST /api/v1/methodologies/package/export`** (`Calculation.View`), тіло `MethodologyPackageExportRequest { versionIds[],
  includeLibraries }` → файл `*.ecr-methodology.json` (`MethodologyScriptPackageDto`: `format`, `version = 2`, `exportedAt`,
  `productVersion`, `methodologies[]`, `warnings[]`). Множинний вибір: одна версія на методологію, лише версії на скрипті з
  текстом. `includeLibraries` додає бібліотеки, які імпортують вибрані скрипти (транзитивно, версія, чинна сьогодні), з
  позначкою `includedAsLibrary`; бібліотеку, якої додати не вдалося, названо в `warnings` (`libraryNotIncluded`). Подія
  безпеки `MethodologyPackageExported`. Межі: 200 методологій, 2000 тестів на версію.
- **`POST /api/v1/methodologies/package/import?dryRun=true|false`** (`Calculation.EditFormula`, право перевіряється ДО
  читання тіла; тіло до 32 МБ), тіло `MethodologyPackageImportRequest { package, select[]?, planHash? }` →
  `MethodologyPackageImportReportDto { dryRun, applied, outcome, planHash, packageSha256, items[], blockers[], totals }`.
  - `dryRun=true` — лише план: для кожної методології дія `createMethodology | addVersion | unchanged | blocked`, номер
    версії, блокери й зауваження (коди + параметри; тексти — ключі `methodologyPackage.issue.<код>`).
  - `dryRun=false` вимагає `planHash` попереднього плану; якщо дані змінилися — `409
    err.ECR-CALC-0409.methodologyPackagePlanStale` зі свіжим звітом у деталях, нічого не записано. `select` — коди
    методологій до запису (`null` — усі, які можна); код поза пакетом або з блокером — 422, нічого не записано.
  - **Запис лише додає**: нова методологія та/або нова версія-ЧЕРНЕТКА на скрипті, усе в одній транзакції. Наявні версії,
    назви, привʼязки не змінюються й не видаляються; опублікованих версій імпорт не створює. Зайнятий номер версії з іншим
    вмістом → наступний вільний (`versionRenumbered`); той самий вміст (хеш скрипта й режими) → `unchanged`.
  - Не переносяться: правила застосування, обовʼязкові вхідні колонки (привʼязані до шаблонів цієї інсталяції), фільтр
    активності рядків — про кожне є зауваження з лічильником. Тести версії переносяться.
  - Цілісність: `scriptHash` (SHA-256 тексту з кінцями рядків `
`) звіряється — розбіжність блокує методологію
    (`scriptHashMismatch`).
  - Подія безпеки `MethodologyPackageImported`.
- **Відмови формату (422):** `methodologyPackageFormat`, `…Legacy` (версія < 2), `…Newer`, `…Empty`, `…Limit`; експорту:
  `…NothingSelected`, `…Duplicate`, `…NotScript`; запису: `…Blocked`, `…SelectUnknown`. Тексти en/ru/kz —
  `MPKG-methodology-package.sql` (**kz — робочий переклад, на звірку**).
- **Клієнт.** Сторінка «Методології»: кнопки «Експорт…» і «Імпорт…» (`features/methodologies/package/`). Експорт — таблиця з
  прапорцями, пошуком і вибором версії; імпорт — файл → перевірка → вибір → окреме підтвердження → посилання на чернетки.

## ✎ 2026-12-12 Перерахунок у межах вікна проєкту (recalc-window, етап 3; DESIGN-PROJECT-WINDOW-2026-12-12 §1.2, §6)

Змінює правило UAT-recalc-ux «закритий період не перераховується» (розділ 2026-11-07 вище) і прибирає B24.

- **Правило** (`RecalculationWritePolicy.Check(window, state, hasSubmittedSheets)`, одне на всі маршрути: кнопка проєкту й
  документа, автоперерахунок після правки / збору / шапки, каскад залежних, задача, нічний розклад, чип стану розрахунку):
  місяць, закритий для вводу (`Closed`), перераховується, доки відкрите вікно проєкту (`IProjectWindowResolver`:
  активний проєкт, `now < PeriodEnd + зміщення`). Відмова — лише закритому місяцю ПОЗА вікном і архівованому проєкту.
  Чернетка проєкту вікна не має (закритий період відмовляє, як доти). Місяць, у який ввід відкрито (Reopen періоду,
  «місяць відкрито для документа»), рахується й поза вікном. Затверджені аркуші не перераховуються, подані —
  перераховуються з позначкою (без змін).
- **Відмова**: `422 ECR-CALC-4221`, `messageKey = err.ECR-CALC-4221.windowClosed` (замість `periodClosed`; параметр
  `period` той самий). Проєкт за весь рік вилучає зі скоупу лише закриті періоди поза вікном.
- **Позначка чернетки**: аркуш, що НЕ поданий і НЕ затверджений, чиї числа перерахунок змінив у місяці, закритому для
  вводу, отримує запис `aud.StructureChange` (`EntityType = SheetRecalc`, `Operation = RecalculatedAfterInputClosed`,
  `EntityId = SheetDefId`, кореляція `sheet-recalc:{documentId}:{sheetDefId}[#{sheetCopyId}]:{periodKey}`) і поле
  `GET /documents/{id}?periodKey=` → `sheets[].recalculatedAfterInputClosed = true` (`bool`, нове поле
  `DocumentSheetState`; у переліку документів — `false`). Зникає з поданням аркуша (запис старший за `SubmittedAt`).
  D31/D59: `sheets[].inputClosedMarks` gives the same for every closed month of the year of the card:
  `{ periodKey, kind, causePeriodKey }`, `kind` = `month` (a number of the month itself changed, or it may have), `yearTotal` (only figures of the year
  kept in it) or `null` (an entry written before the kind was kept); the field is absent when there are no marks and in the list of documents. The entry
  has `kind` and `causePeriodKey` in `NewJson`. A run that finds what the last entry of the same sheet and month says (the same `NewJson`, the same
  `ChangedByUserId`, the same month of the calendar, no submission since) adds no entry.
  Схема бази не змінена.
- **Чип стану розрахунку** (`GET /documents/{id}/calc-status`): `staleMonths[].lockedReason = "closed"` тепер означає
  «закритий і вікно проєкту закінчилось»; закритий місяць у вікні — `recalculable = true`, `lockedReason = null`.
- **B24 прибрано**: винятку «закритий якір річної розкладки — лише не-місячні цілі» (`ClosedYearAnchorRule`) немає; у вікні
  закритий місяць рахується цілим, поза вікном — не рахується.
- **Нічний перерахунок**: роки — кожен календарний рік проєкту (не пізніший за поточний у поясі майданчика), доки
  відкрите вікно проєкту (відлік від `Project.PeriodEnd`), замість «поточний рік і попередній до 31.12 + зміщення»; після
  кінця вікна — жодного. Тригер ставиться і на старті сервера, і в момент активації проєкту
  (`INightlyRecalculationRegistrar`, той самий cron і payload); активація пише подію безпеки `ProjectActivated`.
- **Запис PI в чужий місяць-власник** (`IntegrationCellPatcher`): «закритий» — за чинним станом місяця для документа
  (`IPeriodStore.FindPeriodStatesAsync`: правило шаблону, вікно, виняток документа), а не за `doc.Period.State`.
- **Оцінка впливу джерела** (`GET /documents/{id}/source-impact`, перевірка в транзакції Approve/Reopen): каже те саме,
  що зробить задача, — залежний місяць, закритий для вводу, у вікні проєкту має `willRecalculate = true`;
  `skipReason = "closed"` тепер означає «закритий, а вікно проєкту закінчилось чи проєкт в архіві» (текст
  `sourceImpact.status.closed` змінено). Причини `reason = "annualAnchor"` більше немає (ключ
  `sourceImpact.why.annualAnchor` прибрано); прибрано й невживаний `calcStatus.lockedMonths`.

## ✎ 2026-12-12 Вікно проєкту (project-window, етап 2, основа; DESIGN-PROJECT-WINDOW-2026-12-12 §2, §5)

- `doc.Project.YearGraceOffsetDays` → `WindowOffsetDays int NULL` (NULL — «як у системі»), міграція `PW01ProjectWindow`;
  наявні проєкти зберегли своє число як власне. Додано `doc.Project.OwnerUserId`, колонки правила шаблону в
  `doc.ProjectTemplate` (`RuleKind`, `PeriodPolicyId`, `WindowOffsetDays`, `YearEndAutoReopen` — поки без поведінки) і
  журнал `doc.ProjectWindowChange`.
- Системне налаштування `Projects.WindowOffsetDays` (`sys_ecr.SystemSetting`, типово 90 (було 45), межі 0…3660).
- Порти: `IProjectWindowResolver` (єдине місце арифметики вікна; прямий `YearGraceWindow.For` поза ним забороняє
  `ProjectWindowResolverOnlyTests`) і `IProjectWindowDefaults` (системне типове з кешем вузла).
- Контракт API не змінено: `projectYearGraceOffsetDays` календаря періодів — чинне зміщення проєкту (своє або системне).
- ✎ Етап 2 (дії): порт `IProjectWindowStore` — журнал `doc.ProjectWindowChange`, проєкти «як у системі», шаблони з
  власним зміщенням у неархівованих проєктах «як у системі» (`ListInheritingTemplateOffsetsAsync` — для відмови зміни
  системного типового), системні налаштування вікна (`Projects.WindowOffsetDays`, `Projects.YearEndAutoReopen` у `sys_ecr.SystemSetting`), факти вікна
  проєкту без періодів, ім'я власника. Перемикач `Projects.YearEndAutoReopen` (типово 1 — поведінка як була): 0 — задача
  станів не відкриває системно закриті місяці після кінця року і не тримає їх у Grace вікном року; уже системно відкриті
  (`ReopenReason` з префіксом `YearGraceWindow.ReopenReasonPrefix`) закриває на наступному проході з записом журналу
  (`Period` / `CloseYearReopen`). Перевизначення шаблону `ProjectTemplate.YearEndAutoReopen` діє лише на стан, виведений
  з правила шаблону (`TemplatePeriodRule`), не на збережений стан періоду проєкту.

### Дії над вікном (project-window, етап 2, §5.2 пп. 4–6; рішення 4-A, 5-A, 2-C, 24-A)

Нових кодів помилок немає: `ECR-REQ-0422`, `ECR-PRD-0409`, `ECR-TMPL-0404`, `ECR-AUTH-0403` з новими `messageKey`.
Усі чотири дії проєкту — `Project.Manage` у проєкті й грант `Manage` (`403 noProjectManageGrant`); архівований проєкт —
`409 ECR-PRD-0409 projectArchivedWindow`; невидимий проєкт — `404`, як неіснуючий.

- `POST /projects/{id}/window/preview` — тіло `{ offsetDays: int|null }` (`null` — «як у системі»; поза 0…3660 —
  `422 windowOffsetOutOfRange`) → `{ current, proposed, periods[], templates[], widerTemplates[] }`. `current`/`proposed` —
  `{ windowOffsetDays, windowOffsetSource: "Project"|"System", effectiveWindowOffsetDays, windowEndsAtUtc, windowLastDay }`;
  `periods[]` — `{ periodKey, before, after }`: рівно ті переходи стану, які збереження зробить зараз (в активному
  проєкті); `templates[]` — шаблони з власним правилом, вікно яких зсунеться; `widerTemplates[]` — шаблони, власне
  зміщення яких більше за нове вікно.
- `PUT /projects/{id}/window` — `{ offsetDays, reason }` (причина обов'язкова, до 400 символів — `422
  windowReasonRequired`) → `{ window, periods[] }`. Є `widerTemplates` — `409 ECR-PRD-0409 templateWindowWider` з переліком,
  нічого не змінено. Однією транзакцією: `doc.Project.WindowOffsetDays`, рядок `doc.ProjectWindowChange`,
  `aud.StructureChange` (`Project` / `ChangeWindow`, причина) і наздоганяння станів періодів (`PeriodStateCatchUp`, записи
  `Period` з причиною `Project window changed`); після коміту — матеріалізація й перерахунок відкритих періодів, як після
  зміни політики.
- `PUT /projects/{id}/templates/{projectTemplateId}/rule` — `{ ruleKind: "Inherit"|"Monthly"|"WholeWindowYearData"|
  "WholeWindowAll", periodPolicyId, windowOffsetDays, yearEndAutoReopen }` → `ProjectTemplateDto`. `periodPolicyId`
  обов'язковий для `Monthly` і заборонений для решти (`422 templateRulePolicy`; неіснуючий набір — `404`);
  `windowOffsetDays` — від 0 до чинного зміщення проєкту (`422 templateWindowWider`); рядка шаблону в проєкті немає —
  `404 ECR-TMPL-0404 templateNotInProject`. Журнал — `aud.StructureChange` (`ProjectTemplate` / `SetRule`).
  `yearEndAutoReopen` (`null` — як у системі) діє лише на стан, виведений із правила шаблону.
- `PUT /projects/{id}/owner` — `{ userId: int|null }` → `{ projectId, ownerUserId, ownerDisplayName }`; невідомий
  користувач — `422 projectOwnerUnknown`. Журнал — `aud.StructureChange` (`Project` / `ChangeOwner`). Власника при
  створенні й клонуванні проєкту ставить сервер (той, хто створює чи клонує); наявним проєктам його заповнила міграція
  `PW01ProjectWindow`.
- `POST /projects/{id}/stream-enforcement/preview` (✎ етап 4, рішення 13.12; без тіла) → `{ projectId, level:
  "Legacy"|"Enforced", violations[], totalViolations, canEnable, monthsWithoutOwner, rowsWithoutOwner }`. `violations[]` — `{ calcSubjectId, streamCode, kind:
  "DatesOverlap"|"TimeZonesDiffer", otherProjectId, otherProjectCode, otherPeriodStart, otherPeriodEnd, otherTimeZoneId }`:
  потоки з методологією, прив'язані до цього проєкту й до іншого, дати якого перетинаються або пояс інший (те саме
  правило, що набори 1–2 `tools/calc-streams/precheck-stream-enforcement.sql`; рівень правил іншого проєкту не важить;
  довідкові потоки не рахуються). Інший проєкт, невидимий викликачеві, — поля `other*` = `null`. Перелік — до 200 рядків,
  `totalViolations` — усі. `monthsWithoutOwner`/`rowsWithoutOwner` — ДОВІДКА, що не блокує (`canEnable` від неї не
  залежить): місяці зі збереженими рядками потоків цього проєкту без єдиного проєкту-власника і рядки в них (набір 4
  звіту, звужений до потоків проєкту). Перелік проєктів (`GET /projects`) віддає `streamEnforcement`.
- `PUT /projects/{id}/stream-enforcement` — `{ level, reason }` (причина обов'язкова, до 400 символів — `422
  streamEnforcementReasonRequired`; рівня немає — `422 streamEnforcementLevelInvalid`) → `{ projectId, level }`.
  `Enforced` за наявних порушень — `409 ECR-PRD-0409 streamEnforcementViolations` (деталі `projectCode`, `count`,
  `streams`), нічого не змінено; `Legacy` дозволено завжди; архівований проєкт — `409 projectArchivedStreamEnforcement`;
  той самий рівень — без змін і без журналу. Журнал — `aud.StructureChange` (`Project` / `ChangeStreamEnforcement`,
  причина). Перевірка й запис — під блоком рядка проєкту, однією транзакцією.
- `POST /calc-subjects/{id}/periods/{periodKey}/reopen` (✎ етап 4, §7.6) — `{ reason }` (обов'язкова, до 400 символів —
  `422 calcSubjectReopenReasonRequired`) → `CalcSubjectPeriodDto` зі станом `Open`. Право — глобальне
  `Calculation.ReopenSubjectPeriod` (сід `seed/features/CALCSUBJ-period-reopen.sql`; із вбудованих ролей — лише
  SystemAdministrator); `GET /calc-subjects` віддає `canReopen`. Відмови `409 ECR-CALC-0409`: `calcSubjectPeriodNotApproved`
  (місяць не погоджено або його немає), `calcSubjectReopenOutsideWindow` (зараз поза вікном проєкту, що читає місяць),
  `calcSubjectReopenOwnerArchived` (такий проєкт в архіві чи архівується); `projectCode` — цей проєкт. ✎ fx-stream-clone-viewcolumns-422
  (AC-2): перевіряються ВСІ проєкти, у дати яких потрапляє перший день місяця; місяць, який не читає жоден, повертається. Однією транзакцією: `calc.CalcSubjectPeriod` → `Open` (погодження очищено,
  `ReopenedByUserId`/`ReopenedAt`/`ReopenReason`) і `aud.StructureChange` (`CalcSubjectPeriod` / `Reopen`, `EntityId` —
  суб'єкт, причина). Синхронізацію дія не ставить — зміни джерела застосує наступна.
- `GET /calc-subjects/{id}/source-projects` (✎ після етапу 4f, екран «рік → проєкт-джерело») →
  `{ calcSubjectId, items[], canManage, minYear, maxYear }`; `items[]` — `{ year, projectId, projectCode, projectArchived,
  approvedMonths }` від старих років до нових (`calc.CalcSubjectSourceProject`); проєкт, невидимий викликачеві, —
  `projectId`/`projectCode` = `null`. Право — `Calculation.View`; `canManage` — чи має викликач обидва права зміни потоку.
  `GET …/source-projects/{year}/candidates` → `[{ projectId, projectCode, periodStart, periodEnd }]` — проєкти, які прийме
  `PUT`: видимі, не в архіві, відповідають рокові — усі такі (на рік їх може бути кілька). `PUT …/source-projects/{year}`
  — `{ projectId, reason }` → той самий перелік: додає запис або заміняє проєкт року; той самий проєкт — без змін і без
  журналу. `DELETE …/source-projects/{year}` — тіло `{ reason }` → той самий перелік; запису немає — без змін. `reason`
  обов'язкова в обох (до 400 символів, обрізається з країв; без неї чи без тіла — `422 ECR-REQ-0422`
  `calcSubjectSourceYearReasonRequired`) і перевіряється до читання стану: повтор без змін теж її вимагає, але нікуди не
  записує. Права трьох останніх — `Integration.Manage` + `Calculation.ManageSourceBinding`
  (як `PUT …/stream`; нового права немає). Відмови: `422 ECR-CALC-0422` `calcSubjectSourceYearInvalid`,
  `calcSubjectSourceYearProjectUnknown`, `calcSubjectSourceYearMismatch`; `409 ECR-CALC-0409`
  `calcSubjectSourceYearProjectArchived`, `calcSubjectSourceYearApproved` (рік має погоджені місяці — ні видалити, ні
  замінити проєкт; щойно місяці повернуто в роботу — можна), `calcSubjectSourceYearConcurrent` (запис на рік щойно
  створив інший запит), `calcSubjectSourceYearWindowClosed` (під суворими правилами потоків хоч один місяць року має
  проєкта-власника поза вікном — ні додати, ні замінити, ні видалити; перевіряється перед погодженими місяцями; повтор
  того самого проєкту й видалення відсутнього запису — без змін і без відмови; вікно проєкту продовжено — можна).
  `POST {id}/periods/{periodKey}/run` за тієї самої умови для місяця — `409` `calcSubjectRunWindowClosed`; автоматичний
  запуск (прохід перерахунку, синхронізація потоку) такий місяць пропускає без збою задачі. Вікно закрилось під час
  самого прогону — те саме: результати не записано, прогін `Failed` з причиною `windowClosed`, числа місяця лишаються. Якщо проєкт-власник
  закритого місяця в архіві, відмови ті самі, але з ключами `calcSubjectRunProjectArchived` і
  `calcSubjectSourceYearOwnerArchived` (без обіцянки продовжити вікно).
  Перевірка погоджених місяців і запис — однією транзакцією під блоком періодів року, разом із
  `aud.StructureChange` (`CalcSubjectSourceProject` / `Set` чи `Remove`, `EntityId` — суб'єкт, старе й нове значення,
  `ChangeReason` — причина).
  Стосується і розрахунків без потоку. Правило «один потік — один об'єкт» (прив'язки `calc.CalcSubjectProject`) записів
  років не зачіпає.
- `GET /settings/project-window` → `{ offsetDays, yearEndAutoReopen, minOffsetDays, maxOffsetDays }`.
  `POST /settings/project-window/preview` — тіло `{ offsetDays, yearEndAutoReopen? }`; `PUT /settings/project-window` —
  `{ offsetDays, yearEndAutoReopen?, reason }` (`yearEndAutoReopen` не передано — не змінюється; `reason` обов'язкова,
  до 300 символів, інакше 422 `err.ECR-REQ-0422.windowReasonRequired`). Обидва →
  `{ current, moving[], frozen[], blocking[] }`:
  - `moving` — проєкти «як у системі», рік яких не завершився (вікно зсунеться);
  - `frozen` — проєкти «як у системі» із завершеним роком: збереження тією ж транзакцією записує їм чинне (старе) число
    як власне, рядок `doc.ProjectWindowChange` і запис `aud.StructureChange` (`Project` / `ChangeWindow`) на кожен — з
    причиною `System window default changed: ended year keeps its window. <причина адміністратора>`; їхнє вікно не
    рухається;
  - `blocking` — `{ projectId, projectCode, projectTemplateId, templateId, templateCode, windowOffsetDays }`: шаблони з
    власним зміщенням, ширшим за нове вікно свого (неархівованого) проєкту «як у системі», що рухається. Поки перелік не
    порожній, `PUT` відмовляє 409 `err.ECR-PRD-0409.templateWindowWider` (той самий ключ і правило, що в зміні вікна
    одного проєкту; у подробицях — `widerTemplates`) і нічого не змінює.

  Станів періодів запит не веде: рухаються лише проєкти, рік яких не завершився, а вікно діє на стани тільки після кінця
  року; переходи від годинника лишаються задачі станів `PeriodStateJob`.
  Якщо `offsetDays` дорівнює чинному (міняється лише перемикач), нічого не фіксується й не блокується. Журнал —
  `aud.SecurityEvent` `ProjectWindowSettingsUpdated` (старі й нові значення, причина, зафіксовані проєкти). Кеш типових на вузлі, що зберіг, скидається одразу;
  інші вузли бачать нове значення за строком кешу (60 с).
- Адитивні поля читання: `ProjectSummary` (`GET /projects`) — `ownerUserId`, `ownerDisplayName`, `windowOffsetDays`,
  `windowOffsetSource`, `effectiveWindowOffsetDays`, `windowEndsAtUtc`; `PeriodCalendarDto` (`GET /projects/{id}/periods`) —
  `windowOffsetDays`, `windowOffsetSource`, `effectiveWindowOffsetDays`, `windowEndsAtUtc`; `ProjectTemplateDto`
  (`GET /projects/{id}/templates`) — `ruleKind`, `periodPolicyId`, `windowOffsetDays`, `yearEndAutoReopen`,
  `templateWindowEndsAtUtc`.
- Клієнт: типізовані виклики `features/projects/windowApi.ts`; екранів у цій порції немає (§5.3 — окремою порцією).

## ✎ 2026-12-13 Проєкт наступного року (project-window, етап 5a, сервер; DESIGN-PROJECT-WINDOW-2026-12-12 §8)

- Міграція `PW03ProjectRollover` (M3): `doc.Project.PredecessorProjectId int NULL` (FK на `doc.Project`, унікальний
  фільтрований індекс `UQ_Project_Predecessor` — один наступник), `RolloverEnabled bit NULL`, `RolloverLeadDays smallint NULL`
  (1…366; `NULL` — «як у системі»; поки без поведінки — їх читатиме завдання переходу року); таблиця `doc.ProjectRollover`
  (`PredecessorProjectId` PK, `TargetYear`, `SuccessorProjectId NULL`, `Status` 1 Created / 2 DeletedByUser / 3 ManualExists /
  4 Skipped / 5 Failed, `CreatedAt`, `CreatedByUserId NULL` — система, `ActivatedAt`, `RemindedAt`, `Message`).
- `GET /projects/{id}/rollover` → `ProjectRolloverView` `{ projectId, predecessor, successor, status, targetYear,
  createdAutomatically, createdAt, activatedAt, message, rolloverEnabled, rolloverLeadDays, eligible, suggestedCode,
  canCreate }`; `predecessor` / `successor` — `{ projectId, code, status }` або `null` (немає чи читач його не бачить).
  Право — `Project.Manage` у проєкті і грант Manage (як вікно проєкту).
- `POST /projects/{id}/rollover` — тіло `{ code?: string|null }` → `ProjectRolloverView`. Створює проєкт наступного року
  ЧЕРНЕТКОЮ (`ProjectSuccessorFactory`, однією транзакцією). Право — глобальне `Project.Manage` і грант Manage на
  попередника (як клон). Відмови: 409 `err.ECR-PRD-0409.rolloverNotSingleYear` (проєкт не на один календарний рік),
  409 `err.ECR-PRD-0409.rolloverSuccessorExists`, 409 `err.ECR-PRD-0409.rolloverCodeTaken`,
  422 `err.ECR-REQ-0422.rolloverCodeInvalid`.
  - Переноситься: дати +1 рік; код і назва (рік замінюється, інакше суфікс `_РРРР`); політика, пояс, вид періоду,
    кількість нестандартних періодів, режим доступу до документів, власник, зміщення вікна («власне/як у системі»),
    `StreamEnforcement`, налаштування переходу року; шаблони з тією самою версією та правилами; маршрути погодження з
    `ProjectId` попередника з кроками (маршрут області `PRJ_{id}…` отримує код області наступника, решта — `<код>_РРРР`);
    `sec.ResourceGrant` виду `Project` (надані й заборонені); `sec.RoleAssignment.ScopeJson` — наступник додається в
    перелік проєктів, де був попередник; аркуші й межі періодів попередника не змінюються, а наступник дістає ВЛАСНІ
    межі в `projectPeriods` — межі попередника, зсунуті на рік (рішення власника 14.12, варіант B; область без меж —
    наступник без меж; область, де наступник уже є, не чіпається); `calc.CalcSubjectProject` (зміщення
    читання; прив'язка розрахункового потоку, що порушила б `StreamBindingRule`, пропускається — лічильник у `Message`;
    довідковий потік — без методології й правил рядка — правилу не підлягає й переноситься завжди);
    `calc.CalcSubjectSourceProject` на рік наступника (наявний запис не змінюється).
  - ✎ Варіант B у контракті: `RoleScopeDto.projectPeriods` (необов'язкове; ключ — Id проєкту, значення — `{from,to}`)
    у відповідях `GET /users/{id}/role-assignments`, `GET /security/group-assignments` і в тілах
    `PUT /users/{id}/roles`, `POST /security/group-assignments`. Проєкт без запису бере `periods`. Запис проєкту, якого
    немає в `projects`, відкидається; запис без жодної межі — `422 ECR-REQ-0422`. Рішення про доступ бере межі САМЕ
    проєкту (`RoleAssignmentScope.PeriodsFor`). Видалення проєкту прибирає його з областей (`IProjectStore.RemoveFromRoleScopesAsync`,
    подія `ProjectRemovedFromRoleScopes`); призначення з областю лише на нього видаляється.
  - Не переноситься: документи, дані, періоди, повторні відкриття, закріплений поточний період, часова шкала версій,
    журнал перейменувань колонок, фільтри прив'язок потоків.
  - Журнал: `aud.StructureChange` (`Project` / `Rollover`, причина — конверт `audit.reason.projectRolledOver`), рядок
    `doc.ProjectRollover` (`Created`), `aud.SecurityEvent` `ProjectRolloverAccessCopied` (якщо перенесено доступи чи
    області); після коміту кеш профілів доступу скидається повністю.
- `DELETE /projects/{id}` (і остаточне видалення): разом із проєктом видаляються його `calc.CalcSubjectProject`,
  `calc.CalcSubjectProjectFilter`, `calc.CalcSubjectSourceProject`; рядок переходу, де проєкт був наступником, стає
  `DeletedByUser` (наступника знято); власний рядок переходу видаляється; у його наступника `PredecessorProjectId` → `NULL`.
- `POST /projects/{id}/activate`: проєкт, створений переходом року, отримує `doc.ProjectRollover.ActivatedAt`.
- Порт `IProjectRolloverStore` (замок на попередника, рядок переходу, пошук наступника, перенесення прив'язаних до
  проєкту налаштувань); реалізація — `ProjectRolloverStore`.
- Клієнт: типізовані виклики `features/projects/rolloverApi.ts`; екранів у цій порції немає (§8.5 — окремою порцією).
- ✎ Етап 5b (2026-12-13) — завдання, налаштування, попередження:
  - `ProjectRolloverView` доповнено: `effectiveRolloverEnabled`, `effectiveRolloverLeadDays` (значення проєкту або
    системне) і `activationWarnings: string[]` — лише для чернетки: `noTemplates`, `noRoutes`, `streamBindingsMissing`
    (прив'язок потоків менше, ніж у попередника), `yearSourcesMissing` (у попередника був запис «проєкт-джерело», а на
    рік проєкту його немає). Попередження, не відмова: `POST /projects/{id}/activate` їх не перевіряє.
  - `PUT /projects/{id}/rollover/settings` — тіло `{ enabled: bool|null, leadDays: int|null }` → `ProjectRolloverView`;
    пише `doc.Project.RolloverEnabled` / `RolloverLeadDays`, `aud.StructureChange` (`Project` / `ChangeRollover`).
    `leadDays` поза 1…366 — 422 `err.ECR-REQ-0422.rolloverDaysOutOfRange`.
  - `GET /settings/project-rollover` → `{ enabled, leadDays, reminderDays, minDays, maxDays }`; `PUT` — тіло
    `{ enabled, leadDays, reminderDays }` → те саме. Ключі `sys_ecr.SystemSetting`: `Projects.Rollover.Enabled` (типово
    УВІМКНЕНО — рішення людини 13.12), `Projects.Rollover.LeadDays` (60), `Projects.Rollover.ReminderDays` (14); рядка
    немає — типове з коду. Зміна — `aud.SecurityEvent` `ProjectRolloverSettingsUpdated`.
  - `ProjectRolloverJob` (щогодини, `RecurringScheduleService`, cron — константа; замок повторюваної задачі — в адаптері
    Quartz): активний проєкт на календарний рік без рядка `doc.ProjectRollover`, перехід увімкнено, сьогодні в поясі
    майданчика — у `[PeriodEnd − N; PeriodEnd]` → чернетка (`ProjectSuccessorFactory`, виконавець — система). Наступник
    уже є або код зайнятий → `ManualExists`; `DeletedByUser` не відновлюється; після кінця року сама не створює.
    Нагадування (`RemindedAt`, раз) — чернетку не активовано й до 1 січня ≤ K днів. «Дані PI без активного проєкту» —
    рік наступника почався, активного власника немає, рядки розрахункових потоків попередника за цей рік є і їх
    побільшало проти попереднього повідомлення. Брак межі партицій на рік після наступника — попередження. Підсумок —
    `itg.MaintenanceRun` з кодом `project-rollover` (лише коли є що сказати; `Degraded` — потребує дії). Адресні
    сповіщення — етап 6.
  - `POST /projects/{id}/activate`: після коміту синхронізація кожного активного потоку, прив'язаного до проєкту,
    ставиться в чергу зі злиттям за ключем потоку (`ICalcSubjectSyncJob`).
  - Порт `IProjectRolloverStore` доповнено: кандидати завдання, неактивовані переходи, рядки потоків без активного
    власника, межа партицій, факти перед активацією, потоки проєкту.
- ✎ Етап 7, перша порція (2026-12-14) — готовність року й «не подається» (§10.1, §10.2, §10.6):
  - `GET /projects/{id}/archive-readiness` → `ArchiveReadinessView`: `ready`, `blockers` (для автопозначки) і
    `manualBlockers` (для кнопки) — `WindowOpen`, `OpenPeriods`, `DocumentReopens`, `Returned`, `SubmittedNotApproved`,
    `Recalculations`, `StreamSyncs`; переліки повернутих на доопрацювання (`returned`) і поданих-непогоджених (до 200, з
    `…Total`), `waivedSheets`,
    діючі позначки `waivers`, `autoMarkEnabled`, `canWaive`. Права — як у кнопки «Архівувати».
  - ✎ fx-lifecycle-not-submitted-grouped (огляд #1257): `returnedDocuments` — рядок на кожен документ із повернутим
    (`count`, `rejectedCount`, без межі 200); `GET /projects/{id}/archive-readiness/returned/{documentId}` →
    `ArchivePendingDocumentSheets` — аркуші документа з `periodKeys` і `rejectedPeriodKeys` (той самий розрахунок готовності;
    документ без повернутого — порожній перелік). Права — ті самі. (Назви — з перейменування 16.12, див. нижче.)
  - `POST /projects/{id}/sheet-waivers` — тіло `{ documentId, documentSheetId|null, periodKey|null, reason }` → 201
    `SheetPeriodWaiverView`. Відмови: поданий/погоджений у межах позначки — 409 `err.ECR-PRD-0409.waiverSubmittedOrApproved`;
    діюча позначка вже є — 409 `waiverExists`; заархівований проєкт — 409 `projectArchivedWaiver`; нічого не очікується —
    422 `err.ECR-REQ-0422.waiverNothingToWaive`; аркуша немає в складі — 404 `err.ECR-DOC-0404.sheetNotInDocument`; період поза
    проєктом — 422 `err.ECR-PRD-0422.waiverPeriodNotInProject`; причина порожня/довша за 400 — 422. Журнал
    `aud.StructureChange` (`SheetPeriodWaiver` / `Waive`).
  - `DELETE /projects/{id}/sheet-waivers/{waiverId}` → 204 (повтор — без змін; `Revoke` у журналі); чужа/невідома — 404.
  - `POST /projects/{id}/archive`: відмова 409 `err.ECR-PRD-0409.archiveSubmittedNotApproved` (`count`, `sheets`) і
    `archivePeriodsChanged` (місяць повторно відкрито між читанням і замком); позначка пише `aud.StructureChange`
    (`Project` / `Archive`). Автопозначка — `ProjectAutoArchiveJob` (щогодини), ключ `Projects.Archive.AutoMark`
    (рядка немає — вимкнено; ✎ з порції 2 — увімкнено, див. нижче), те саме ядро `ProjectArchiving`.
  - Зведення кампанії: адитивне `waivedSheets` у підсумках і рядках проєкту.
  - Створення/клонування/чернетка наступного року на рік, уже перенесений в архів, — 422 `err.ECR-PRJ-0422.yearArchived`.
  - Порт `IArchiveReadinessStore` (факти готовності, стани аркушів документа, позначки, кандидати автопозначки);
    `IArchivedYearCheck`; реалізація — `ArchiveReadinessStore`. ✎ 15.12 (порція 2, P2): `IArchiveReadinessNotifier` —
    `ArchiveReadinessMailNotifier`, листи `project.archive.notReady` (`notifications.projectArchiveNotReady.*`: причини,
    до 20 аркушів «не подано / подано, не погоджено» з посиланнями) і `project.archive.archived` (`notifications.projectArchived.*`);
    адресати — власник, без нього ролі з `Project.Manage` (перелік переходу року не читається); у переліку — аркуші, які адресат бачить, решта числом
    (`…notShown`); виклик — у транзакції
    позначки. Повтор «не готовий» — лише при зміні відбитка причин або через 7 днів: порт `IArchiveNoticeStore`,
    таблиця `sys_ecr.ArchiveNotice` (`ProjectId`, `Kind`, `BlockersHash binary(32)`, `SentAt`; PK `(ProjectId, Kind)`, FK на
    `doc.Project` з каскадом; поза EF, `08-system-tables.sql`; нового `GRANT` немає). HTTP-контракт не змінюється.
  - ✎ P6 (§10.4): порт `IArchivedCalculationSnapshot` (реалізація `ArchivedCalculationSnapshotStore`, лише читання `arc.*`): зріз таблиці
    періоду з маркером знімка накладає прив'язки й числа знімка; огляд року читає рядки/підписи/формули архіву. Контракт HTTP не змінено.
  - ✎ P6b (§7a #5, безшовне читання архіву): екземпляр таблиці перенесеного року (лише `arc.TableInstance`) резолвиться
    за ідентифікатором (`RowStore.ResolveTableInstancesAsync`, `ArchiveAwareCellReader.ReadArchivedTableInstancesByIdAsync`;
    рішення доступу зрізу — `AccessDecisionService.SliceContextsAsync`). Архівний запит — лише на ідентифікатори, яких немає
    в `doc.TableInstance` (гарячий шлях без змін). `GET …/tables/{instance}` — 200 з рядками й комірками архіву (F-13) і
    числами знімка (`ArchivedTableSliceApiTests`); вивантаження CSV/JSON/xlsx і звуження огляду року для обмежених
    читачів — прив'язки знімка для місяця з маркером. Інші читання, що резолвлять екземпляр (кроки розрахунку, статус
    рядка, обов'язкові входи, історія дозволів, джерело комірки), на резолві більше не 404; їхні власні джерела даних
    для перенесеного року окремо не перевірено.
    Запис у перенесений екземпляр (`PATCH …/cells`; решта записів — тим самим `EditRules`) — наявна відмова `403 ECR-ACCS-0403`,
    `reason = ProjectArchived` (доти — `404 ECR-DOC-0404 document`, бо екземпляр не знаходився). Форма відповідей не змінилася.
    Кеш маркерів знімка (30 с, на процес) скидає `IArchivedCalculationSnapshot.InvalidatePeriodMarkers()`; диригент
    перенесення/повернення (P7/P8) кличе його після зафіксованої транзакції; інші вузли — не пізніше ніж за 30 с.
  - ✎ P6b-fix (§7a #5): записи БЕЗ правки людини за перенесений період. `RecalculationWritePolicy.CheckProject(status,
    isArchiving, periodTransferred)` — перенесення (останній завершений `itg.ArchiveRun` проєкту, що покрив період, —
    `ToArchive`) дає ту саму відмову `ProjectArchived` (нового значення переліку немає). `RecalculationJob`: гейт
    `EnsureNotArchivedAsync` — ДО першого `INSERT calc.CalculationRun` (названий період створював прогін до гейта станів і
    лишав `Failed`-рядок у гарячому `calc.*`); той самий запит, без нового звернення, у `RefusedPeriodsAsync` (розклад
    проєкту/нічний — пропуск документа з журналом, B81) і `HoldMonthAsync`; відмова `ECR-CALC-4221` не тимчасова —
    `JobRetryPolicy` не повторює. `MaterializeCollectedDataJob` (синхронізація з джерела): перевірка тим самим запитом
    стану періоду, піднятим до читання мапінгів, — журнал + покриття `SkippedPeriodClosed`, без винятку.
    Решта шляхів: перерахунок після зміни прив'язки/методології, джерела, реєстру — постановка `RecalculationJob` (гейт
    вище); прохід читача `FormulaRecalculationJob` — `WindowClosed` (вікно архівного проєкту завершене, періоди закриті);
    скрипти методологій — усередині `RecalculationJob`; повторна перевірка — лише після успішного перерахунку;
    перенесення документа — адмінський SQL (`tools/document-move`), не автоматичний шлях. Тести:
    `RecalculationJobClosedPeriodTests.Перенесений_рік_…`, `MaterializeIntegrationActorTests.Синхронізація_перенесеного_…`.
  - ✎ Порція 2, P3 (вікно обслуговування, §10.3): порт `IMaintenanceWindow` (`ReadAsync`, кеш вузла 5 с, `Invalidate`) —
    стан `Maintenance.ArchiveTransfer` у `sys_ecr.SystemSetting` (JSON: `state` `Announced|Paused`, `year`, `startsAtUtc`,
    `expiresAtUtc`; прострочений чи нечитабельний = вікна немає); реалізація — `MaintenanceWindowStore`. На паузі
    `QuartzJobAdapter` не стартує задачу (повторна перевірка щохвилини, спроба та сама, час паузи поза стелею
    `JobDeferral`), `JobWorker` не бере з черги; білий список — атрибут `[RunsDuringMaintenance]` (`ArchiveJob`,
    `OutboxFlushJob`, `PartitionCheckJob`, далі диригент P7). HTTP-контракт не змінюється.
  - ✎ Порція 2, P7a (нічне перенесення, §10.3): порт `IArchiveTransferStore` (проєкти з періодами без відстеження, межі
    `pf_ByPeriodKey`) і `IArchiveTransferNotifier` (листи `archive.transfer.{announced,done,deferred,failed}`, реалізація —
    `ArchiveReadinessMailNotifier`); чистий `ArchiveTransferPlanner` + `ArchiveTransferPlanning`; попередній перегляд —
    `ArchiveTransferPreviewHandler` (`Project.Manage`, без HTTP-маршруту); диригент `ArchiveTransferJob` (cron 03:45,
    `[RunsDuringMaintenance]`, кроки в `itg.MaintenanceRun` з `JobCode = archive-transfer`). Перемикач
    `Projects.Archive.Transfer.Enabled`: рядка немає — увімкнено. HTTP-контракт не змінюється; нових об'єктів БД немає.
  - ✎ Порція 2, P8a (повернення з архіву, §10.5): право `Project.Unarchive` (глобальне, `IsDangerous = 0`, нікому
    автоматично — П7); `UnarchiveProjectHandler` (без HTTP-маршруту до P8b): рік не в архіві — проєкт одразу `Active` з
    новим вікном (≥ сьогодні + 7 днів, П9); рік в архіві — запит у чергу `IArchiveRestoreQueue` (таблиця
    `itg.ArchiveTransferRequest`), стан `PendingRestore`. Диригент `ArchiveTransferJob` під тією ж паузою ПЕРЕД перенесенням
    виконує `arc.usp_RestoreYear` (`ArchiveRestoreExecutor`, `EXECUTE` служби) і `ProjectUnarchiving.CompleteRestoreAsync`;
    кроки `restored`/`unarchived`/`restoreRefused`/`restoreFailed`; листи `archive.transfer.{unarchived,restoreFailed}`.
  - ✎ Порція 2, P8b (2026-12-16, HTTP і клієнт повернення): `POST /projects/{id}/unarchive` — тіло
    `UnarchiveProjectRequest { reason (обов'язкова, ≤ 400), windowOffsetDays: int|null }` → 200 `UnarchiveProjectResult`
    `{ projectId, state: Active|PendingRestore, year, restoreRequestId|null, window: ProjectWindowView }` (`202` не
    вживається: у цьому API він означає задачу з `jobId`). Відмови: 403 без права/гранта/видимості всіх документів
    (`err.ECR-AUTH-0403.archiveNeedsViewAll`); 422 `err.ECR-REQ-0422.unarchiveReasonRequired`, `unarchiveWindowTooShort`
    (`minDate`), `windowOffsetOutOfRange`; 409 `err.ECR-PRD-0409.unarchivePending`, `unarchiveNotArchived`,
    `unarchiveInProgress`, `templateWindowWider`. `GET /projects/{id}/unarchive` → `UnarchiveStateView`
    `{ projectId, pending: { requestId, year, windowOffsetDays, requestedAtUtc } | null }` (`Project.Manage` + грант).
    Споживач — вкладка Lifecycle (`features/projects/archive/UnarchiveDialog.tsx`, `unarchiveApi.ts`): рядок «Return from
    archive…» лише з `Project.Unarchive` для заархівованого проєкту; діалог бере ДАТУ останнього дня вікна (≥ сьогодні + 7,
    пропозиція +30 — П9) і шле зміщення від кінця року; позначка «Return scheduled for tonight». Тексти —
    `seed/features/PROJECTS-unarchive-ui.sql`. ⚠ Виправлено `ArchiveRestoreQueue.FindPendingAsync` (P8a): `Take(1)` без
    `OrderBy` давав попередження EF (у тестах — 500).
  - ✎ Хвости порції 2 (2026-12-16, archive-tails): `GET /settings/project-archive/transfer-preview` →
    `ArchiveTransferPreviewView` `{ transferEnabled, years: [{ year, projects: [{ projectId, code }] }] }` — кандидати плану
    `ArchiveTransferPreviewHandler` (`WouldTransfer`: незалежно від перемикача), глобальне `Project.Manage`, 403 без нього.
    Споживач — розділ «What moves to the archive tonight» діалогу «Archive settings…» (`ArchiveSettingsDialog.tsx`, запит
    лише відкритим діалогом). Тексти — `seed/features/PROJECTS-archive-tails.sql`.
    `DELETE /projects/{id}/unarchive` → 204: чекаючий запит `itg.ArchiveTransferRequest` стає `Cancelled` (новий стан;
    обмеження `CK_ArchiveTransferRequest_Status` перестворюється ідемпотентно в `08-system-tables.sql`, без міграції EF),
    журнал `Project`/`UnarchiveCancelled`, проєкт лишається в архіві. Права — як у `POST`. 409 `err.ECR-PRD-0409.unarchiveNotPending`
    (нічого не поставлено), `unarchiveCancelTooLate` (вікно обслуговування вже оголошено чи пауза); 404 — проєкт невидимий.
    Диригент `ArchiveTransferJob` перед процедурою перечитує запит: скасований після читання черги — крок `restoreSkipped`.
    Споживач — кнопка «Cancel return» біля позначки «Return scheduled for tonight» (вкладка Lifecycle, лише з
    `Project.Unarchive`, з підтвердженням).
    Відмова 403 без видимості всіх документів (і `POST`, і `DELETE`) — власний ключ `err.ECR-AUTH-0403.unarchiveNeedsViewAll`
    (раніше — `archiveNeedsViewAll` з текстом «can archive it»).
  - ✎ Хвости повернення (2026-12-16, restore-tails): `GET /settings/project-archive/transfer-preview` →
    `ArchiveTransferPreviewView` отримує нове обов'язкове поле `blocked: [{ year, projects: [{ projectId, code }], reasonKey }]`
    — роки з чекаючим запитом повернення (`itg.ArchiveTransferRequest`, `Pending`); `reasonKey` =
    `projects.archiveTransferPreview.restorePending` («очікує повернення з архіву»). Такий рік більше не в `years`:
    `ArchiveTransferPlanning` читає чергу повернень, планувальник дає причину `RestorePending` (рік не кандидат і для диригента).
    Споживач — рядок під списком «переїде» в діалозі «Archive settings…». ⚠ DTO змінено — знімок OpenAPI і `schema.d.ts`
    перегенерувати (`schema.d.ts` правлено руками під той самий вигляд). Листи диригента (без зміни HTTP): ніч лише з
    поверненнями теж шле `archive.transfer.restoreAnnounced` (03:45) і, якщо задачі не завершились до 04:30,
    `archive.transfer.restoreDeferred` (запит лишається `Pending`) — тому, хто просив, і власнику проєкту (без нього — ролям з
    керуванням); архів зайнятий іншим сеансом (50025) — один лист `restoreDeferred` на низку ночей із текстом `restoreDeferredHeld.body`, `restoreAnnounced` у цю низку не шлеться; нічне повернення перевіряє вікно ще раз (П9): якщо запитане вікно закінчувалось би раніше за момент
    повернення + 7 днів, зміщення продовжується мінімально (останній день — день повернення + 7), журнал `Project`/`Unarchive`
    — суфікс причини й `windowExtended`/`requestedWindowOffsetDays` у `NewJson`, лист `archive.transfer.unarchivedWindowExtended`
    замість `unarchived`. Нові коди подій — у `OutboxFlushJob.EventCodes` (через `ArchiveReadinessMailNotifier.EventCodes`).
    Тексти — `seed/features/PROJECTS-restore-mails.sql`.
- ✎ Етап 7, друга порція, P1 (2026-12-15) — системні налаштування архіву:
  - `GET /settings/project-archive` → `ProjectArchiveSettingsView` `{ autoMark, transferEnabled }`; `PUT` — тіло
    `{ autoMark: bool|null, transferEnabled: bool|null }` (`null` — не змінювати) → те саме. Ключі `sys_ecr.SystemSetting`:
    `Projects.Archive.AutoMark` (рядка немає — УВІМКНЕНО, рішення власника 15.12; лише `0`/`false` вимикає),
    `Projects.Archive.Transfer.Enabled` (рядка немає — УВІМКНЕНО, рішення власника 15.12, П2). Пишеться лише ключ, значення якого змінюється; зміна — `aud.SecurityEvent`
    `ProjectArchiveSettingsUpdated` (нові й попередні значення). Дія завдань не ставить і `arc.*` не чіпає;
    перемикач перенесення читає диригент (P7a).
- ✎ Етап 7, друга порція, P7b (2026-12-15) — банер вікна обслуговування:
  - `GET /maintenance/window` → `MaintenanceWindowView` `{ window: { state: Announced|Paused, year, startsAtUtc, expiresAtUtc } | null }`
    (`null` — рядка `Maintenance.ArchiveTransfer` немає, він не читається або прострочений). Без права — будь-хто, хто увійшов;
    анонім — 401. Читає `IMaintenanceWindow` (кеш вузла ~5 с), `Cache-Control: no-store`. Споживач — банер в оболонці
    застосунку (`features/maintenance/MaintenanceBanner.tsx`, опитування раз на 60 с лише у видимій вкладці). Правки
    користувачів на паузі сервер не відхиляє (план не передбачає): на кроці 2 процедури вони чекають Sch-M, як і раніше.
- ✎ integ-archive-test-trigger (2026-12-16, рішення власника) — ручний запуск диригента ЛИШЕ ДЛЯ ТЕСТОВИХ СТЕНДІВ:
  - `POST /maintenance/archive-transfer/run-now` (без тіла) → `202` `JobAcceptedResponse` `{ jobId }` (`IArchiveTransferJob-…`).
    Ключі (лише appsettings/змінні оточення стенда; у `appsettings.json` їх свідомо немає): `Testing:ArchiveTransferManualRun`
    (типово `false` — тоді `404` без тіла, як маршруту немає, право не перевіряється), `Testing:ArchiveTransferManualRunAnnounceSeconds`
    (типово 30), `Testing:ArchiveTransferManualRunDrainSeconds` (типово 120). Право `System.RunJob` (небезпечне право системного
    адміністратора) — інакше `403`. `409 ECR-JOB-0409` (`err.ECR-JOB-0409.archiveTransferRunning`) — стан
    `Maintenance.ArchiveTransfer` чинний (оголошено чи пауза) або задача диригента (`…ArchiveTransferJob`) `Queued`/`Running`.
    Задача — той самий `ArchiveTransferJob` (маркер `IArchiveTransferJob`, payload `{ manual: true, requestedBy }`), той самий
    шлях і листи; стиснуто лише час (`ArchiveTransferTiming`). Кроки `itg.MaintenanceRun` (`archive-transfer`) несуть
    `manual: true` і `requestedBy` поруч зі `step`; ручний запуск без роботи теж пише крок `plan`. Подія безпеки
    `ArchiveTransferManualRunRequested` (`jobId`, `announceSeconds`, `drainSeconds`). Задача з `manual: true` на вузлі без
    ключа нічого не робить (журнал служби).

## ✎ 2026-12-14 Сповіщення переходу року (project-window, етап 6, перша порція; DESIGN-PROJECT-WINDOW-2026-12-12 §9)

- Таблиця `sys_ecr.ProjectRolloverRecipient` (поза моделлю EF, `08-system-tables.sql`, без міграції): `Id`, `ProjectId NULL`
  (`NULL` — системні типові; FK на `doc.Project` з каскадом), `UserId NULL` / `RoleId NULL` (рівно одне, `CK_…_Target`;
  FK немає — рядок зниклого користувача/ролі пропускається), `Email bit`, `MyTasks bit`; унікальність
  `(ProjectId, UserId, RoleId)`. Права служби — `db_datareader`/`db_datawriter` (нового `GRANT` немає).
- Порт `IProjectRolloverRecipientStore` (перелік, заміна, копія на наступника, власник, картки, носії ролей у проєкті, ролі
  з правом, шаблони з новішою версією, посилання на проєкт, пошук користувачів).
- Розв'язувач `ProjectRolloverRecipientResolver`: перелік проєкту → (порожній) системні типові → користувачі + прямі
  носії ролей (активні, призначення діє в проєкті), канали одного користувача — «або»; нікого → власник
  (`doc.Project.OwnerUserId`, активний); немає → носії ролей із `Project.Manage`, чиє призначення діє в проєкті.
- `GET /projects/{id}/rollover/recipients` → `ProjectRolloverRecipientsView` `{ projectId, recipients: [{ userId, roleId,
  name, email, myTasks, isActive, hasEmail }], effectiveSource: Project|System|Owner|ManageRole, effective: [{ userId,
  displayName, email, myTasks, hasEmail }], mailConfigured }`. `PUT` — тіло `{ recipients: [{ userId?, roleId?, email,
  myTasks }] }` → те саме; повтори зводяться; журнал `aud.StructureChange` (`Project` / `ChangeRolloverRecipients`).
  Відмови 422: `err.ECR-REQ-0422.rolloverRecipientInvalid`, `…rolloverRecipientNoChannel`, `…rolloverRecipientUnknown`
  (`recipient`), `…rolloverRecipientsTooMany` (`max` = 100).
- `GET/PUT /settings/project-rollover/recipients` — те саме для системних типових (`projectId: null`, `effectiveSource: null`,
  `effective: []`); журнал `aud.SecurityEvent` `ProjectRolloverRecipientsUpdated`.
- `GET /users/search?q=&limit=` → `UserLookupView[]` `{ id, userName, displayName, email, isActive }` (логін, ім'я або адреса
  містить `q`; активні першими; `limit` 0 → 20, поза 1–50 — 422 `err.ECR-REQ-0422.userSearchLimit`).
  ✎ 15.12: викликач без `Security.ManageUsers`, але з `Project.Manage` (глобальне або в проєкті з грантом Manage хоча
  б на один проєкт), отримує `email: null`, і `q` не шукається в адресі; без жодного з прав — 403.
- Листи (`ProjectRolloverNotifier`, черга `itg.NotificationOutbox` з явними адресами, мова адресата, шаблони каталогу):
  `project.rollover.created` (`notifications.projectRolloverCreated.*`; лише чернетка, створена ЗАВДАННЯМ; примітка
  `…newerTemplates` — є новіша опублікована версія шаблону), `project.rollover.reminder`
  (`notifications.projectRolloverReminder.*`), `project.rollover.unowned` (`notifications.projectRolloverUnowned.*`).
  Рядок черги пишеться в ТІЙ САМІЙ транзакції, що й подія: фабрика переходу року / позначка `RemindedAt` (рядок,
  нагаданий раніше, листа не дає) / рядок журналу `itg.MaintenanceRun` завдання. Перелік власних отримувачів
  попередника копіюється на наступника.
- `OutboxFlushJob.EventCodes`: + `sheet.approved` і три коди переходу року; завдання переходу року ставить
  «відправити зараз» (злиттям), якщо щось поставлено.
- `GET/PUT /notifications/smtp` → `SmtpSettingsView` + `queuedMails` (рядків черги `Pending`); пошта не налаштована —
  листи лишаються в черзі.
- Клієнт: `features/projects/rollover/rolloverRecipientsApi.ts`, редактор `RolloverRecipientsEditor.tsx` (ще не вбудований
  у налаштування проєкту), попередження про чергу в `SmtpSettingsPanel`.

## ✎ 2026-12-16 «Мої завдання» — завдання проєктів (project-window, етап 6, §9 п.5; DESIGN-PROJECT-WINDOW-2026-12-12 §14 р. 0.1)

- `GET /api/v1/me/project-tasks?limit=&cursor=` → `ProjectTasksDto { items: ProjectTaskItemDto[], nextCursor: string | null }`.
  Елемент: `kind` (`ActivateProject` | `ArchiveSheets` | `AssignYearSource`), `projectId`, `projectCode`, `year`,
  `returned` / `submittedNotApproved` (лише `ArchiveSheets`, інакше 0; `returned` — з перейменування 16.12, див. нижче),
  `streams` (лише `AssignYearSource`),
  `calcSubjectId` / `calcSubjectCode` (єдиний потік без джерела; кілька чи інший вид — `null`). Порядок — вид, далі
  `projectId`; `limit` 1..200 (50; поза межами стискається), зіпсований `cursor` → `422`
  `err.ECR-REQ-0422.projectTasksCursorInvalid`. Симуляція й профіль інтеграції — порожньо. Таблиці й міграції немає:
  рахується на льоту, тож завдання зникає, щойно умову виконано.
- `ActivateProject`: чернетка з попередником (проєкт наступного року), викликач — отримувач сповіщень переходу року
  попередника з `MyTasks = 1` (`ProjectRolloverRecipientResolver`: перелік → системні → власник → носії `Project.Manage`)
  і може активувати чернетку на вкладці «Lifecycle» (див. правило цілі нижче).
- `ArchiveSheets`: активний проєкт, вікно закрите (резолвер вікна), за `ArchiveReadinessRule` є повернуті на доопрацювання
  (без знятих з очікування) чи подані-непогоджені аркуші; викликач діє на вкладці «Lifecycle» і бачить усі документи проєкту (як
  панель готовності).
- `AssignYearSource`: активний потік, прив'язаний до проєкту (чернетка чи активний, один календарний рік), читає
  документи-джерела (є запис `calc.CalcSubjectSourceProject` на інший рік), а на рік проєкту запису немає; викликач
  може записати рік (див. нижче). `Project.Manage` тут не потрібне.
- ✎ 16.12 Правило цілі: завдання показується, лише якщо сторінку посилання викликач відкриє без 403 і зможе на ній
  діяти. `/projects/{id}/lifecycle` — охорона маршруту `Period.Configure` (глобальне право, як `can` клієнта), перелік і
  календар — `Document.View` у проєкті, кнопки Activate / панель готовності — `Project.Manage` глобально і в проєкті з
  грантом `Manage`. `/admin/external-calculations` — `Calculation.View`; запис року — `Integration.Manage` і
  `Calculation.ManageSourceBinding` (як `CalcSubjectService` і `canWrite` сторінки), проєкт року видимий викликачу.
- Порт `IMyProjectTasksStore` (лише читання: проєкти-кандидати; потоки проєктів без запису джерела на рік); готовність —
  чинний `IArchiveReadinessStore.ReadAsync`, отримувачі — чинний `IProjectRolloverRecipientStore`.
- Межі запиту: проєктів ≤ 2000, перевірок отримувачів ≤ 20, оцінок готовності ≤ 10, рядків потоків ≤ 1000.
- Клієнт: `features/jobs/useProjectTasks.ts`, лінивий блок `ProjectTasksSection.tsx` у шухляді «My tasks», доданок у
  позначку «чекають на вас». Тексти — `seed/features/PROJECTS-my-tasks.sql`.

## ✎ 2026-12-16 Готовність року до архіву — блокують лише подані аркуші (рішення власника 16.12)

- Правило `ArchiveReadinessRule` (єдине джерело для панелі готовності, автопозначки, листа «рік не готовий», завдання
  «Мої завдання» `ArchiveSheets`): рік готовий, коли кожен ПОДАНИЙ аркуш×період погоджений або знятий з очікування.
  Аркуш, який ніколи не подавали, рік не тримає й у переліках не з'являється.
- Сигнал «подавали колись» — `wf.ApprovalState.SubmittedAt IS NOT NULL` (подання ставить, повернення в роботу,
  відкликання й відхилення не стирають) або стан, у який без подання не потрапити (1/2/3). Нове поле
  `SheetPeriodStatus.EverSubmitted` порту `IArchiveReadinessStore` (колонка запиту сховища, без міграції).
- Блокують: подані й не погоджені (`SubmittedNotApproved`, як і раніше — і ручну кнопку) та повернуті на доопрацювання —
  відхилені чи знову в чернетці після подання (перешкода `Returned`, до перейменування — `NotSubmitted`; знімаються з
  очікування, як і раніше).
- Назви полів DTO, перешкоди й маршруту групи перейменовано окремо — див. розділ «Перейменування NotSubmitted → Returned»
  нижче. Ручна архівація й план перенесення архіву (ручні перешкоди) не змінились.
- Тексти: змінені значення наявних ключів (`projects.archiveReadiness.ready`, `…blocker.NotSubmitted`, `…notSubmitted`,
  `…docCount`, `notifications.projectArchiveNotReady.statusNotSubmitted`, `….reason.notSubmitted`, `….body`,
  `notifications.projectArchived.body`) — у джерелах MERGE і рядками `#UiChanged` у
  `Sql/seed/features/PROJECTS-archive-submitted-only.sql`. Ключі з `NotSubmitted`/`notSubmitted` згодом замінено на
  `Returned`/`returned` (див. нижче).

## ✎ 2026-12-16 Перейменування NotSubmitted → Returned (готовність до архіву, «Мої завдання»; лише назви)

- ⚠ BREAKING (DTO і маршрут; клієнт оновлено в тому ж PR, поведінка не змінилась): після рішення власника 16.12 ці
  назви означали «повернуто на доопрацювання» (подавали, нині чернетка чи відхилено) — тепер так і називаються.
  - `GET /projects/{id}/archive-readiness` (`ArchiveReadinessView`): `notSubmittedTotal` → `returnedTotal`,
    `notSubmitted` → `returned`, `notSubmittedDocuments` → `returnedDocuments`; значення перешкоди в `blockers` /
    `manualBlockers` `NotSubmitted` → `Returned` (`ArchiveBlocker.Returned = 4`, число те саме).
  - `ArchivePendingSheet.status`: `NotSubmitted` → `Draft` (повернуто в чернетку); `Rejected` / `Submitted` — як було.
  - Маршрут групи: `GET /projects/{id}/archive-readiness/not-submitted/{documentId}` →
    `GET /projects/{id}/archive-readiness/returned/{documentId}` (відповідь і права ті самі).
  - `GET /me/project-tasks` (`ProjectTaskItemDto`): `notSubmitted` → `returned`.
  - ⚠ Знімок OpenAPI перегенерувати (`schema.d.ts` правлено руками під той самий вигляд).
- Сервер: `ArchiveReadiness.NotSubmitted` → `Returned`; `SheetPeriodStatus.NotSubmittedStatus` → `DraftStatus`,
  `IsNotSubmitted` → `IsDraftOrRejected` (сирий стан, зміст той самий); `ArchiveReadinessMailNotifier.StatusNotSubmittedKey` →
  `StatusReturnedKey`; поле журналу архівації `notSubmittedSheets` → `returnedSheets` (лише нові записи; старі не читаються).
- ⛔ Відбиток причин листа «рік не готовий» (`sys_ecr.ArchiveNotice.BlockersHash`) не змінено: причина `Returned` входить
  у нього давнім словом `NotSubmitted` (`ArchiveReadinessMailNotifier.ReturnedHashToken`), тож перейменування не шле
  позачергових листів.
- Тексти (`Sql/seed/features/PROJECTS-archive-returned-rename.sql`): нові ключі з поточними текстами —
  `projects.archiveReadiness.blocker.Returned`, `projects.archiveReadiness.returned`,
  `notifications.projectArchiveNotReady.statusReturned`, `notifications.projectArchiveNotReady.reason.returned`; давні
  (`…blocker.NotSubmitted`, `…archiveReadiness.notSubmitted`, `…statusNotSubmitted`, `…reason.notSubmitted`) прибрано з
  каталогу й рядками `#UiRemoved` з наявних баз (текст 16.12 і давніший). `myTasks.projectTasks.archiveCounts`:
  заповнювач `{notSubmitted}` → `{returned}` (`#UiChanged` для тексту 16.12 і давнішого «Not submitted: …»).
- Не перейменовано (зміст «аркуш не подано» лишився): календар періодів `notSubmittedSheets`, зведення кампанії
  `NotSubmittedSheets`, `CampaignSummaryStore.NotSubmittedSheetsByPeriodAsync`.
- Клієнт: `features/projects/NotSubmittedByDocument.tsx` → `ReturnedByDocument.tsx`; `data-testid`
  `archive-not-submitted-document|sheet` → `archive-returned-document|sheet` (e2e `projectsDocuments.spec.ts` оновлено).

## ✎ 2026-12-16 Автоматичний повтор нічного повернення з архіву (restore-retry, рішення власника 16.12)

- `GET /api/v1/projects/{id}/unarchive` → `UnarchiveStateView.pending` (`UnarchivePendingView`) отримує нове обов'язкове
  поле `attempts: int` — невдалих (технічний збій) нічних спроб досі; `0` — ще не пробували. ⚠ DTO змінено — знімок
  OpenAPI перегенерувати (`schema.d.ts` правлено руками під той самий вигляд). Споживач — позначка вкладки Lifecycle:
  `attempts > 0` — «Return scheduled for tonight (retry N of 3)» (`projects.unarchiveRetry.pending`, `{attempt}` =
  `attempts + 1`, `{max}` = 3), інакше — як було.
- `itg.ArchiveTransferRequest` (сирий SQL, `08-system-tables.sql`, без міграції EF): новий стовпець
  `Attempts int NOT NULL DEFAULT 0` (ідемпотентний `ALTER … ADD` для наявних баз); наявний `Error` — тепер ОСТАННЯ помилка
  (лишається й після `Done`/`Cancelled`).
- Диригент `ArchiveTransferJob`: технічний збій повернення (`Failed`), поки спроб менше за `ArchiveRestoreRetry.MaxAttempts`
  (3), лишає запит `Pending` (`Attempts` + 1, `Error`) — повтор наступної ночі; решта тієї ночі однаково не робиться. Лист
  `archive.transfer.restoreRetrying` (підстановки `year`, `projects`, `error`, `attempt` — номер наступної спроби,
  `maxAttempts`, `attempts`) — тому, хто просив, і власнику проєкту (без нього — ролям з керуванням). Третій збій —
  `Failed` остаточно, лист `archive.transfer.restoreFailed` (нова підстановка `{attempts}` у тексті). ⛔ Відмова запобіжника
  (`Refused`, 50015) і `Cancelled` не повторюються. Крок журналу `restoreFailed` — нові поля `attempt`, `retryNextNight`.
- `DELETE …/unarchive` скасовує й запит, що чекає повтору; `POST` поки він `Pending` — 409 `unarchivePending`, як і раніше.
- Порт `IArchiveRestoreQueue`: новий `RetryAsync(id, errorCode)`; `ArchiveRestoreRequest.Attempts`; `CompleteAsync` зі
  станом `Failed` додає спробу. Новий код події — у `OutboxFlushJob.EventCodes` (через `ArchiveReadinessMailNotifier.EventCodes`).
  Тексти — `seed/features/PROJECTS-restore-retry.sql` (новий лист і позначка; зміна тексту `restoreFailed.body` наявних баз
  — рядками `#UiChanged`).
- `IArchiveRestoreQueue.IsReturnUnfinishedAsync(year)`: the last return of the year is to be repeated, was given up, or was cancelled after an attempt,
  and none was done after it. `POST …/unarchive` asks it when the year is hot already: then the typed numbers get their marks in the transaction that
  opens the project (`IFieldMapConversionStore.KeepHumanCellsOfReturnedMonthsAsync`), and a job does it (`IUnarchiveProjectJob`).

## ✎ 2026-12-16 «Мої завдання» — проєкт-джерело без наступника (project-window, DESIGN-PROJECT-WINDOW-2026-12-12 §7.7, §9 п.5)

- `GET /api/v1/me/project-tasks`: новий вид `SourceProjectNoSuccessor` (поле `kind` — рядок, форма DTO і знімок
  контракту не змінились). `projectId`/`projectCode` — торішній проєкт-джерело потоку, `year` — новий рік без джерела,
  `streams`/`calcSubjectId`/`calcSubjectCode` — як у `AssignYearSource`. Порядок видів і курсор: `4.<projectId>`.
- Умова: активний потік, ОСТАННІЙ рік із записом `calc.CalcSubjectSourceProject` — поточний чи минулий (`L`), проєкт-
  джерело року `L` не покриває рік `L+1` і не має наступника (`doc.Project.PredecessorProjectId`), і настав новий рік:
  є рядок `doc.ProjectRollover` проєкту-джерела (перехід року відбувся чи пропущений — чернетку видалено, проєкт вручну,
  збій) АБО рік `L+1` уже почався в поясі майданчика проєкту-джерела (перехід вимкнено чи завдання не дійшло до N).
  Завдання зникає, щойно з'являється запис на `L+1` або наступник.
- Наступник є, а запису `L+1` немає (запис року додали після переходу чи прибрали) — потік іде в `AssignYearSource` на
  наступника (раніше — лише якщо потік прив'язаний до проєкту нового року). Потік, уже показаний у `AssignYearSource`
  на той самий рік, удруге не показується.
- Хто бачить: ті самі права, що й `AssignYearSource` (`Calculation.View`, `Integration.Manage`,
  `Calculation.ManageSourceBinding` глобально) плюс видимий проєкт-джерело без заборони; без цих прав сховище не
  питається. Посилання — як у `AssignYearSource` (шторка потоку або перелік «Зовнішні розрахунки»).
- Порт `IMyProjectTasksStore.ListLastYearSourcesAsync` — один запит (останній рік, проєкт-джерело, наступник, рядок
  переходу), ≤ 1000 рядків. Тексти — `seed/features/PROJECTS-my-tasks-source.sql` (`myTasks.projectTasks.noSuccessor`,
  `…noSuccessorStreams`, `…noSuccessorStream`).

## ✎ 2026-12-17 Час фонових задач на екрані (integ-job-windows-screen)

- Ендпоінти `/api/v1/settings/job-windows` (вище); перелік задач — `JobWindowCatalog` (Application), клієнт кодів не знає.
- Порт `IJobWindowStore` — рядки `Jobs.Window.<код>` у `sys_ecr.SystemSetting` (читання, upsert) і останній прогін задачі з
  `itg.MaintenanceRun`; `IJobWindowSettings` — чинне значення з кешем вузла (60 с, `Invalidate`); `IJobWindowRescheduler` —
  переставляє тригери Quartz змінених задач (одразу після збереження і щохвилинною звіркою `RecurringScheduleService`).
- Нових об'єктів БД немає (GRANT без змін).
- ✎ Огляд #1307: `GET` віддає `deploymentWindows` як `DeploymentWindowsView` `{ windows, value, source, configKey, configuredValue,
  modifiedAt, modifiedBy, maxCount }` (було — масив рядків); вікна викладки рахуються з `sys_ecr.SystemSetting`
  `Jobs.DeploymentWindows` → конфігурація `Jobs:DeploymentWindows` → немає (`DeploymentWindowList`), у коді їх немає (сторож
  `DeploymentWindowsNotInCodeTests`). Зміна часу задач і вікон викладки — нове глобальне право `System.ManageJobSchedules`
  (безпечне; з вбудованих ролей — лише `SystemAdministrator` шаблоном `%`); `System.RunJob` вікон більше не змінює. Порт
  `IJobWindowStore` + `GetDeploymentWindowsAsync`/`WriteDeploymentWindowsAsync`, `IJobWindowSettings` + `ConfiguredDeploymentWindows`.

## ✎ 2026-12-23 Прив'язки методології коротко (ms-bindings-summary)

- `GET /api/v1/methodologies/{id}/bindings/summary` → `BindingSummaryDto`: по кожній версії шаблону — скільки таблиць,
  виходів і колонок підключено автоматично, і окремо винятки та проблеми (`BindingState`), однакові в кількох таблицях —
  одним рядком. Поточні версії (опубліковані останніми) — першими. Повного переліку у відповіді немає; кодів у рядку не
  більше 20, лічильники повні.
- `GET /api/v1/methodologies/{id}/bindings/page?search=&state=&templateVersionId=&limit=&cursor=` — перелік сторінками для екрана
  (`PagedResult<BindingRowDto>`, 1..500, типово 100). `GET …/bindings` не змінився: весь перелік масивом, його читають
  скрипти `tools/land` і `tools/hse400`. Невідомий `state` чи зіпсований `cursor` → `422`
  `err.ECR-REQ-0422.bindingListInvalid`.
- «Автоматична» вирішує `ScriptOutputColumns` — те саме правило, за яким публікація методології додає прив'язки
  (`ScriptMaterializer`): таблицю названо в `rows from`, колонка обчислювана, її код — код виходу або `<вихід>_M<мм>`.
  Порівнюється скрипт, чинний сьогодні; немає чинного — найновіша чернетка.
- Кількість команд SQL не залежить від кількості прив'язок. Прив'язки, розрахунок і схема БД не змінилися.

## 2026-12-24 Values of a source that wait for an approved month

An approved month never changes by itself. A value a source has for it is stored in `ext.WaitingCellValue` and written when the month is
reopened, or a person leaves the approved one.

- `IWaitingValueStore`: the stored values. `ReadAsync` (those of the cells of one write), `SaveAsync`/`TouchAsync`/`ReleaseAsync` (what a run
  of a source found; `MarkAsync`/`MarkIfWaitingAsync` give the mark by which a run never deletes a value written after it began),
  `ApprovedAsync` (which months hold back), `LeaveAsync` (the decision of a person, or its withdrawal),
  `EndDecisionsAsync` (with an approval: a decision ends when the approved value is another), `ListAsync` (of a document).
  `WaitingCellOutcome.Ending` is how a cell of the run ended: `Settled`, `Held` or `NotWritten`.
- `IWaitingIssueReader`: the waiting values of a document in the given periods with what a person needs to decide (cell, approved value, value
  of the source, states of the sheets). No rights are applied: `WaitingIssues` does that. An issue in the answer has at most 100 values; `count`
  is the number of all, the screen names both, and a decision is about all of them.

## ✎ 2026-12-24 Newest values of the source (fx-source-refresh-button-and-hold)

- `POST /api/v1/documents/{id}/source-refresh` `{ sheetDefId, periodKey, sheetCopyId? }` → `202` `SourceRefreshStartedDto { jobId, joined }`.
  Allowed with `Document.View` to whoever may edit the sheet or decides about it (`IAccessDecisionService.TakesPartInSheetAsync`); otherwise
  `403` `err.ECR-ACCS-0403.sourceRefreshNotParticipant`, an unseen document `404`. Approved sheet `409` `err.ECR-DOC-0409.sourceRefreshApproved`,
  month not open `409` `…sourceRefreshPeriodNotOpen`, no source `422` `err.ECR-DOC-0422.sourceRefreshNoSources`. The state of the sheet stays; the
  history gets one line with the name of the person (`SourceRefreshed`, `refreshRequested=1`).
- `GET /api/v1/documents/{id}/source-refresh?sheetDefId=&periodKey=&sheetCopyId=` → `SourceRefreshOptionDto { available, deniedKey, lastValuesAt }`,
  asked when the menu opens.
- `GET …/calc-status` has `sourceRefresh: { state, percent, sources, failedAt } | null` (`Waiting`, `Reading`, `Writing`, `Failed`; a failure is
  shown for a day or until a later refresh succeeds).
- `ISourceRefreshStore`: which sources feed the document in the month, the refresh that runs and the last failed one.
- `ISourceRefreshJob`: one job per document and month (`doc{id}-p{period}-source-refresh`). A source is read once per month for everybody
  (`refresh-e{source}-{start}`), and a reading that ended well within `Integration:SourceRefresh:ReuseMinutes` (2) before the press is used
  again. A source read longer than `Integration:SourceRefresh:MaxReadingMinutes` (30, from the start of the reading) counts as not answering. Nobody waits for
  a refresh longer than `Integration:SourceRefresh:MaxHoldMinutes` (120) after the press, whatever became of the job. Until the job ends, submit and approval of the document are refused with `err.ECR-SUB-4221.sourceRefreshPending`
  (`CascadePendingReason.SourceRefresh`); its recalculation holds them after that, as any other. The scheduled collection does not hold.
- No new database objects, no migration.

### Approval of a sheet whose numbers are out of date (fx-approve-outdated)

- The numbers got old after the submission: whoever approves is told and may approve them all the same. The mark and the numbers stay: what the
  sheet reads is compared from the start of the calculation that was confirmed (`calculatedAt`, kept in the history), not from the approval, so a
  later recalculation of the document does not take the mark away. It goes when the values read are the old ones again, or the sheet is returned.
- `GET …/changes-since-submission` has `outOfDate: { hash, state, calculatedAt, changes[], behind[], hiddenSheets } | null` on its first page.
  `state`: `changed`, `neverCalculated`. `changes`: per sheet the last change after the calculation (month, moment, person, cause as in the
  history of the sheet). `behind`: sheets that are read and were not calculated again. Sheets the person may not see are only counted.
  Of a sheet the person sees only a part of (a table or column is closed), `changedAt` and `changedBy` are `null` and it stands at the end; the
  history does the same for its reader.
- `POST …/approve` takes `confirmedOutOfDate`, the `hash` that was shown. Without it: `409 err.ECR-DOC-0409.approvalOutOfDate`; when the facts are
  different by now: `409 err.ECR-DOC-0409.approvalOutOfDateChanged`. Both carry `count` and the present `outOfDate`. When something was
  calculated or written into the month between the check and the lock: `409 err.ECR-DOC-0409.approvalMonthMoved`, without them. This holds for every client.
- The history keeps `outOfDate={json}` as the reason of the approval: whole entries within 1,000 characters, `n` is the total, `h` the hidden
  sheets, the names are those of the moment. A reader of the history gets the entries of the sheets they see, the others are counted. The
  audit journal (`Security.ViewAudit`) is not narrowed.
- `outOfDate.registries`: reference data that the calculation uses and that changed after it (`code`, `name`, `changedAt`). It does not stop a
  submission, but the person who approves is told. In the history it is an entry with `w: "registry"` and `i: 0`.
- A change of another month is named only when the methodologies of the sheet read that column. When no such change is found,
  `periodKey` and `changedBy` are `null`: "another month", nobody is named.
- `IChangedInputStore`: which sheets and registries changed after a calculation. The number of commands is fixed.
- No new database objects, no migration.

### What the shared numbers of a year read, changed since the approval (F61)

- `ISharedReadChanges`: which of the asked columns and formulas of the first month changed since the approval. One command; the journals of values
  and of rows are read for one document and one month from that moment on, at most 2,000 records together.
- `Unknown` means "can't tell": more records than that, a part of the journal is in the archive, or a column of an earlier template version
  has no namesake in the present one. The caller treats it as changed.
- A change in the same millisecond as the moment counts. A value that was changed back is not a change. An added or deleted row changes
  every asked column of its table. What the calculation wrote counts only in the columns asked as calculated; more than 10,000 records of the
  calculation, or more than 1,000 moments of them, are `Unknown`.
- A registry is known as a whole, by the time of its last data change. It is unchanged only if every sheet that takes part was calculated after
  that time in the first month and before the approval: by its submission, by a calculation of the document or of the sheet; or if the document is
  younger. A calculation counts from five minutes earlier than its moment, and a job of it only if it began five minutes before the approval. A
  calculation after the approval replaces that one, so each calculation of the first month hands on in its profile what the last one before the
  approval knew (`numbersBeforeApproval`). A
  formula whose registries are not recorded (`cfg.RegistryUse`) counts as changed.
- A submission calculates its own sheet and reads what the others hold. So another sheet counts only if it was calculated before the sheet that
  holds the number, or by the same calculation; when a formula of that other sheet reads a further sheet, only by the same calculation. A calculated
  number without a month counts as changed by every record since the number itself was calculated, also one that was changed back, if it stands on
  another sheet or another sheet takes part: which of its values was approved isn't recorded.
- A lost job of formulas (`FormulasNotWorkedOut` of the first month) that no such calculation followed makes the answer unknown.
- A header field counts as not changed, because no way of writing the header is open while a month is approved. Another document is not
  asked: such a formula is `Unknown` for the caller.
- No new database objects, no migration.

## Since when an approved sheet holds its numbers (batch 21, F121, F120)

- At the last step of an approval the start of the calculation of the approved numbers is written to `aud.StructureChange`: `EntityType = SheetRecalc`,
  `Operation = ApprovedNumbers`, `EntityId = SheetDefId`, correlation `sheet-approval:{ApprovalState.Id}`, `ChangedAt` = moment of the approval,
  `NewJson = {"since":"yyyy-MM-ddTHH:mm:ss.fff"}` (UTC). Nothing is written if that start isn't known or isn't earlier than the approval,
  nor for a copy of a sheet: methodologies calculate the original only, so the approval of a copy counts from its own moment.
- The mark of an approved month counts what people changed since that start, and what a calculation wrote since the approval: the approval has judged
  the calculations committed before it. An approval without the record (given before the update, or of a copy) counts both since the approval. One
  confirmed with old numbers keeps its own record.
- Archiving a year and giving it back leaves the record alone: it moves neither `wf.ApprovalState` nor `aud.StructureChange`. The records of changes are
  kept 120 months at least (`Retention.AuditMonths`).
- `IRowStore.AddMissingRowsOfYearAsync` takes the row mark of the approval that ended (`approvedRowMark`). The return of the first month of the year
  records in `aud.RowChange` (`Added`) the rows it left out while it was approved; an approved month that read the sheet is marked.
- A script that reads a table of another sheet leaves out the rows added after the approval of that sheet and month (`LateRowRule`), as that sheet does.
  A run asks once per document and month, and only if a script reads another sheet. This holds for a number of the month. An output that fills a column
  without a month in a year document (`TemplateLayout.YearWithMonthColumns`, not on a sheet copy) counts the rows of the whole year, as the page of the
  year shows them: only the calculation of the first month writes it. A `visible var` bound to a column (D-175) counts as an output here. A script that
  fills columns of both kinds goes over such a row twice, and each output is taken from the pass with its own rows; an output bound to columns of both
  kinds counts as a number of the year, and one bound to no column as a number of the month: it stands in the results of that month. A `reject when` that is true in either pass rejects the whole row, with the issue `CategoryRuleRejected`.
- No new database objects, no migration.

## The total under a column can be switched off (batch 22, F193)

- `cfg.ColumnDef.ShowTotal` (migration CT01, nullable; `NULL` or 1 - shown, as before; 0 - switched off). Presentation: `ColumnDef.ShowTotal` in
  `PATCH …/presentation` (`"0"`/`"1"`) is allowed in a draft and in a published version, raises the revision and writes `aud.StructureChange`. A
  withdrawn version refuses it: `409 err.ECR-TMPL-0409.showTotalWithdrawn`. Permission `Template.Edit`.
- `showTotal` in `ColumnDefDto`, `SaveColumnDefRequest`, `SaveColumnBatchItem` (not sent - stays as it is), in `TemplateColumnDto` of the structure and in
  `ColumnDto` of the table.
- Only the page changes: the place under the column is empty; with every total switched off there is no row of totals. `GET …/totals` still returns
  every sum, because the sum of a selected column of a long table is taken from it. Exports, reports, calculations and approvals do not read the setting.
- The package of a template has `showTotal: false` for such a column and no field otherwise. A package without the field shows the total; an older
  build refuses a package that has it.
- The way back of CT01 prints the columns whose total was switched off, then drops the setting: the older build shows every total again.

## One total for each unit (batch 23, E06)

- A column without a unit of its own whose rows have different units shows one total for each unit, in the order the units first appear, and no sum
  over them. Nothing is converted; units are compared by id. Rows without a unit have a total of their own, without a unit. A column with one unit in
  all its rows, or with none known, has one total as before.
- The unit of a number: the cell in the unit column that follows its group of number columns ("amount, amount, unit": both amounts; a text column
  between ends the group; a number column with a unit of its own keeps it; a hidden or denied unit column is not used), else `RowDef.UnitId`.
  `RowUnits` is the only place that knows it. The page gets it as `ColumnDto.unitColumnCode` and `RowDto.unitId` (compact row: `u`).
- `ColumnTotalDto.units: [{ unitId, sum, count }]` in `GET …/totals` and in the totals of `POST …/query`; absent when no row of the column has a unit
  of its own. `sum` and `count` stay over all rows and are not shown.
- The database groups by column and unit: one statement for all unit columns, one more if an unfilled cell has a number by default, one question about
  the archive; nothing for a table without such columns. One line for each column and unit comes back, whatever the number of rows. Measured with
  14,400 rows (F11, SQL Server 2022 Developer, warm, a busy PC): 12 pairs "amount, unit" 128,000 pages and 2.1 s, one statement for each pair took
  1,294,000 pages and 9.3 s; 60 number columns before one unit column 111,000 pages and 3 s, one pair 108,000 pages and 0.7 s, as before: the unit
  is looked up once for each row and unit column, not for each number. A statement may take 3 % of the memory for queries (35 MB there, 14 MB used).
  Each question makes its own plan (11-114 ms): the plan of a table of five rows took 24.6 s for 14,400 rows on 2019 Express, its own 2.4 s.
  Read cell by cell as before: methodology numbers, month columns of another period, columns with row defaults, cells with text, the archive.
- With rows added after the approval of the first month (F13) the late rows are taken off the total of their unit; a unit that had only them is gone.
- The sum and the average of cells or whole columns that a person selects follow the same rule: one for each unit, also when the columns have
  different units of their own; the count is over all. One unit, or none known: one sum, without a name, as before.
- Exports and reports have no totals of columns.

## A project of quarters is not made with month columns (batch 23, F250)

- `MonthColumnFit` (domain): columns for single months fit a project of months or of years; not one of quarters or of periods of its own. Asked by
  `MonthColumnGuard` where a project and a version of a template are put together: `POST /projects`, adding a template to a project, a copy of a project,
  and the move of documents to another version. One command, and only for a project of quarters or of its own periods.
- Refusal: `422 ECR-TMPL-0422`, `messageKey = err.ECR-TMPL-0422.monthColumnsNeedMonths` (`templateCode`, `version`); for a move
  `err.ECR-TMPL-0422.moveBringsMonthColumns` with the same parameters.
- Projects of that kind made before stay open and unchanged. Their next year is made with the versions they have. Their documents may move to the next version if the present one has month columns too.
- The page of a document keeps a copy for every period in such a project (`DocumentSummary.PeriodKind`): the address of the second quarter opens it.
- No new database objects, no migration.

## A library edition and the methodologies that import it (batch 23, F95a, F95b)

- `POST /api/v1/methodologies/{id}/versions/{versionId}/publish` for a library compares its importers before and after the edition: only those that count
  now (the newest published version, and versions that a month not yet approved takes), directly or through other libraries, on the days of this edition.
- Refused only when with this edition an importer would read a retired field that it did not read before:
  `422 ECR-REG-0422`, `messageKey = err.ECR-REG-0422.libraryReadsRetired`, details `library`, `reader`, `fieldCode`, `registryCode`. Until now the refusal
  was `publishReadsRetired`/`publishMayReadRetired` and named any importer of any library.
- Otherwise published, and `warnings` (texts, as before) names an importer that read a retired field already and one that cannot be calculated now, with the
  reason: the first 10, the rest as a number. A methodology is stopped also by a fault of a library that it reaches; the library is then named. The same
  texts are in the record of the publication.
- Names follow the reader's rights: without `Calculation.View`, or when the registry is denied, a remark is only counted and the refusal is
  `err.ECR-REG-0422.libraryReadsRetiredHidden` with `library` alone.
- No new fields in the answer, no migration.

## ✎ 2026-12-26 What has changed since the approval of a month (F12)

- `GET …/calc-status`: `staleMonths[].cause: { dataChanged, versions: [{ methodologyId, code, nameL10n, approvedVersion, version, publishedAt }], versionCount } | null`.
  At most five versions, by code; `versionCount` counts all. `approvedVersion = null` - no version was valid for the month at the approval.
- `null` for a month that is not marked as approved and for a reader without `Calculation.View`.
- Nothing is stored and there is no command more: the names come with the versions that were read before.

## ✎ 2026-12-27 An input kept by month in a period of several months

- `GET .../calculation-issues`: `items[].kind = InputsByMonth` - instead of `MissingInputs` when the run lacked an input that the table keeps by month
  and the period has several months (a quarter, a year). `columns` are the month columns of the period, filled or not. Not stored; no command more.
- ✎ 2026-12-28: it is stored as `MissingInputs`, so the Issues panel hides and counts it by the same rules (a submitted sheet, an empty required cell of
  the row), as the list of documents does. What each kind adds to both numbers: `tests/Ecr.TestKit/Fixtures/issue-kinds.json`; a new kind is written there first.

## ✎ 2026-12-27 Ports of batch 23

- `IApprovedMarkForecast`: which approved months a move to another template version will mark as out of date, told before the person confirms it, and
  whether a calculation is owed whose changes no such list can have. It only reads; the numbers of approved months stay.
- `IApprovalOrder`: which comes first, an approval or what a calculation writes. The approval says that it is being given and asks whether a calculation
  of the document has written something that is not committed yet; it waits for nobody.
- `IThingNameStore`: names of the things a message knows by number (project, documents, source entity, data source). It only reads, one command a call;
  `ReadableNames` decides before the call whether the reader may see the name.

## ✎ 2026-12-28 Permits to renew in "My tasks" (F295)

- `GET /api/v1/me/permit-tasks?limit=&counter=` (1..200, 50 by default) → `PermitTasksDto { items: [{ id, number, typeCode, typeNameL10n, endsOn, endsInDays }], hasMore }`.
- `counter=true` is for the number on the closed button: the places may be up to five minutes old, the rights of the caller never. Without it: exact.
- `endsOn` is the first day the permit is not in force, `endsInDays` counts to it: zero or less - it has ended. The earliest end first; 30 days ahead.
- Asked by who opens permits (`Registry.View`) and may write them: `Registry.EditData`, or a grant to write the registry of the type. With a grant on
  another registry the list is empty; without any it is `403`.
- Used: the permit is the last word of a header field or of a live row in a document whose project is not archived and still has an open period that the
  end concerns. Not used: a closed month, a row deleted or a permit cleared in a later month, a sheet left out of the document, a removed sheet, table,
  column or field. A later row where no permit was chosen yet doesn't count against it.
- Replacement: an active permit of the same type and number that lasts longer than the 30 days, or another permit that follows this one in the same
  place of the document, also after a move that renamed the column. A draft, and a renewal that has ended or ends within the 30 days, is none.
- A place the reader may not see (sheet, table, column, month, the registry in the project) doesn't name its permit: the rule of `GET /permits/{id}/usages`.
- A template of the year layout keeps the permit of a row in the first month: it is the permit of the whole year, also after that month is closed. A copy
  of a sheet counts by itself; a row added after an approval counts like the others.
- `IPermitTaskStore`: the port of this question. It only reads, one command for any number of permits; no database object of its own.

## ✎ 2026-12-31 One catalogue of what the system has (F400, portion 3)

- `GET /api/v1/catalogue?text=&kind=&cursor=&limit=` → `CataloguePageDto { items: [{ address, kind, code, names { en, ru, kz }, ownerNames, grain, time, registryCode, script, dataset }], nextCursor,
  total, notShown, incomplete }`: by address, `limit` 1..500 (50 by default), otherwise `pageSizeOutOfRange`. An unknown `kind` is
  `422 catalogueKindUnknown`, a `text` longer than 200 characters is `422 catalogueTextTooLong`.
- `POST /api/v1/catalogue/describe` `{ addresses }` (1..50, otherwise `422 catalogueAddressCount`) → for each address, in the order asked,
  `{ address, found, item, fields: [{ code, names, dataType, unitCode, isKey, monthNumber, linksTo, role, sourceName, perSubstance }], links: [{ to, many, field }] }`.
  `many` - following the link multiplies the rows.
- Addresses by codes: `template/T/SHEET/TABLE`, `registry/R`, `permit/TYPE`, `permit/TYPE/TABLE`, `gas/flow`, `gas/variant`, `gas/component` (by the role of the
  registry, not by its code), `pi/CALCULATION`, `result/METHODOLOGY`. A registry behind a permit or a gas level is not shown a second time;
  lists of one type of permit and groups of permits are left out, as in `GET /registries`;
  registries behind a type of permit that is not published are neither listed nor counted. `linksTo` is `null` for a field that points to any of these or to an
  inactive registry.
- A table is of the last published version of its template. A result is of the version of the methodology in force today (UTC); with none in force, of the next
  one. `time = inForce` - read as of a date, also for a registry composed into a temporal one (`asOfRequired` of `GET /registries`).
- `time` of a table is `none` when it does not depend on the period (layout `Static`), otherwise `month`.
- Results: `grain = substanceResult` when at least one result is written for each substance, otherwise `result`; `perSubstance` says it of each result. A result
  with `perSubstance = false` has one value for the row and must not be added over substances.
- Use today: `script` and `dataset` are `{ state, insert, reason }`. `state` is `yes`, `join` (a dataset adds its columns to a source) or `notYet` with a `reason`:
  `noReader` (no function reads this kind by its address yet: a permit is read by `registryCode` with the functions of registries), `codeNotSingle` (its template
  has several tables with this code), `noInput` (a PI calculation without a column of the source
  that is neither a key nor a text), `eventEnd` (rows of the calculation are events: `period.End` is 00:00 of the last day, its events would be missed). `yes` has the
  reason `newestOfAnyKey` for PI: without pairs of a key column and its value `STREAMVALUE` reads the newest row of any object. `insert` is text that compiles today: `rows from T.TABLE;`,
  `REGCOUNT("R", true)`, `STREAMVALUE("P", "COLUMN", period.End)`. `period.End` is 00:00 of the last day of the period: a daily or monthly PI row whose time
  lies later on that day is not seen by this text.
- PI: `grain` is `piEvent`, `piDay` or `piMonth`; `isKey` - a key column of the row; `unitCode` - only of results, when one methodology calculates all rows,
  otherwise `null` = not known. `code` is the column of the report view (datasets); `role` is `input`, `result`, `permit` or `service`; `sourceName` is the name
  where the value comes from: `STREAMVALUE` reads an `input` by it and none of the others.
- Rights by kind: tables and PI calculations - either right of the endpoint; results - `Calculation.View`; registries and permits - `Registry.View` and no denial, as in
  `GET /registries` (a grant for one registry opens no list); gas - `GasComposition.View`; a denied registry hides what stands on it and the links to it. Not there and not visible give the same `found = false`.
  `notShown` counts the kinds asked for and does not depend on `text`.
- Definitions only: no values, no entries of registries. `ISystemCatalogueStore` keeps them for 30 seconds without anything of a person, one reading for all who ask at the same moment (changed fields
  are seen within 60: the list they are read by may be 30 seconds old); seven commands for the
  list, four for the details of 1 or 50 addresses.

## F384: a person works in place of the owner of documents

- `IOwnerStandInStore`: the entries (`doc.OwnerStandIn`) for whoever sets, changes and ends them: `EnterAsync` is the one lock of a project for these actions,
  for a change of the owner of a document and for a change of the access mode; it takes the rows that the saves of a person in place hold.
- `IOwnerStandInQuery`: reads only: the lists, the choice of people and documents, and at what times somebody worked in place of the present owner of a document
  (`ListTimesAsync`, for the names in the history of cells; the evidence is the security journal).
