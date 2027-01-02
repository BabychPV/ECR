using Ecr.Domain.ValueObjects;

namespace Ecr.Domain.Entities.ReportDatasets;

/// <summary>Стан редакції звітного набору.</summary>
public enum ReportDatasetRevisionStatus : byte
{
    /// <summary>Чернетка — єдина на набір, редагується.</summary>
    Draft = 0,

    /// <summary>Опублікована й діюча: за нею зібрано вʼюху <c>rpt.ds_&lt;Код&gt;</c>.</summary>
    Published = 1,

    /// <summary>Опублікована раніше, замінена новішою.</summary>
    Superseded = 2,
}

/// <summary>Тип колонки набору — тип, до якого вʼюха явно приводить значення кожного джерела.</summary>
public enum ReportDatasetColumnKind : byte
{
    /// <summary>Текст (<c>nvarchar(max)</c>).</summary>
    Text = 0,

    /// <summary>Число (<c>decimal(34,16)</c>).</summary>
    Number = 1,

    /// <summary>Дата (<c>datetime2(3)</c>).</summary>
    Date = 2,

    /// <summary>Так/ні (<c>bit</c>).</summary>
    Bool = 3,

    /// <summary>Ціле (<c>bigint</c>) — супутник <c>&lt;Код&gt;_Id</c> довідника чи одиниці.</summary>
    Key = 4,

    /// <summary>
    /// Широке число (<c>decimal(38,12)</c>) — тип чисел вʼюхи потоку <c>rpt.cs_&lt;Код&gt;</c> (integ-calc-pi-3): набір над
    /// потоком бере його без приведення; звуження до <see cref="Number"/> перевірка позначає попередженням.
    /// </summary>
    WideNumber = 5,
}

/// <summary>Форма джерела: яку зі стабільних вʼюх таблиці читає гілка.</summary>
public enum ReportDatasetSourceShape : byte
{
    /// <summary>Широка стабільна вʼюха <c>rpt.v_&lt;Шаблон&gt;_&lt;Аркуш&gt;_&lt;Таблиця&gt;</c>.</summary>
    Wide = 0,

    /// <summary>Вʼюха «місяць — рядок» (<c>…_m</c>).</summary>
    MonthRows = 1,

    /// <summary>
    /// «Факт за дозволом» (<c>…_p</c>): рядок на числову комірку й дозвіл, якому зараховано її значення; місяць, поділений
    /// між дозволами, — рядок на частину (<c>rpt.v_DocumentCellsByPermit</c>).
    /// </summary>
    PermitFact = 2,

    /// <summary>
    /// «Зовнішній розрахунок» (integ-calc-pi-3, DESIGN §6): широка вʼюха потоку <c>rpt.cs_&lt;Код потоку&gt;</c> — вхід із
    /// джерела, виходи методології й дозвіл рядка (<c>_PermitId</c>). Таблиці шаблону немає: коди шаблону, аркуша й таблиці
    /// порожні, джерело задає <see cref="ReportDatasetSource.CalcSubjectCode"/>.
    /// </summary>
    CalcSubject = 3,

    /// <summary>F399: one row is one permit (<c>rpt.pt_&lt;Type&gt;</c>). For this shape and the next ones <see cref="ReportDatasetSource.BaseJson"/> says what it starts from.</summary>
    Permit = 4,

    /// <summary>One row is one row of a table of a permit type (<c>rpt.pt_&lt;Type&gt;_&lt;Table&gt;</c>), with the fields of its permit.</summary>
    PermitTable = 5,

    /// <summary>One row is one entry of a registry (<c>rpt.reg_&lt;Registry&gt;</c>).</summary>
    Registry = 6,

    /// <summary>One row is one flow, variant or component of the gas composition; the registries are found by their roles.</summary>
    GasComposition = 7,
}

/// <summary>
/// Вид приєднання джерела набору: довідкова вʼюха, з якої гілка бере додаткові колонки (PLAN.md, розд. 14). Числа —
/// частина збереженого опису (<c>cfg.ReportDatasetSource.JoinsJson</c>) і контракту <c>rpt.fn_DatasetJoinView</c>.
/// </summary>
public enum ReportDatasetJoinKind : byte
{
    /// <summary>Шапка дозволу типу: <c>rpt.pt_&lt;Тип&gt;</c>.</summary>
    PermitHeader = 0,

    /// <summary>Таблиця типу дозволу: <c>rpt.pt_&lt;Тип&gt;_&lt;Таблиця&gt;</c>.</summary>
    PermitTable = 1,

    /// <summary>Реєстр: <c>rpt.reg_&lt;Код&gt;</c>.</summary>
    Registry = 2,

    /// <summary>
    /// Інша таблиця того самого шаблону: її стабільна вʼюха за тим самим документом і періодом; ключі — у межах документа.
    /// </summary>
    TemplateTable = 3,
}

/// <summary>Вид відповідності «джерело × колонка набору». Закритий перелік, не мова виразів.</summary>
public enum ReportDatasetMapKind : byte
{
    /// <summary>Колонка джерела.</summary>
    Column = 0,

    /// <summary>Стале значення для всіх рядків джерела.</summary>
    Constant = 1,

    /// <summary><c>NULL</c> типу колонки набору.</summary>
    Empty = 2,

    /// <summary>Перша непорожня з кількох колонок джерела (етап 2).</summary>
    FirstNonEmpty = 3,

    /// <summary>Службове значення рядка як колонка набору (етап 2).</summary>
    Service = 4,
}

/// <summary>
/// Звітний набір: стабільний контракт для зовнішнього звіту (SSRS), зібраний із таблиць шаблону, структура яких
/// змінюється між версіями. Набір — це вʼюха <c>rpt.ds_&lt;Код&gt;</c>, рядків він не зберігає.
/// </summary>
/// <remarks>Не видаляється: вʼюха — зовнішній контракт (D-53). Виведений з ужитку набір гасять <see cref="Deactivate"/>.</remarks>
public sealed class ReportDataset
{
    /// <summary>Найбільша довжина коду набору.</summary>
    public const int MaxCodeLength = 100;

    private ReportDataset() { }

    /// <summary>Створює набір.</summary>
    /// <param name="code">Код: латиниця, цифри, підкреслення; стає частиною імені вʼюхи.</param>
    /// <param name="name">Назва мовами.</param>
    public ReportDataset(string code, LocalizedText name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code);
        ArgumentNullException.ThrowIfNull(name);
        if (!IsValidCode(code))
        {
            throw new ArgumentException("Код набору: латиниця, цифри, підкреслення; до 100 символів.", nameof(code));
        }

        Code = code;
        NameL10n = name;
        IsActive = true;
    }

    /// <summary>Ідентифікатор.</summary>
    public int Id { get; private set; }

    /// <summary>Код — унікальний, незмінний.</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Назва мовами.</summary>
    public LocalizedText NameL10n { get; private set; } = null!;

    /// <summary>Опис мовами.</summary>
    public LocalizedText? DescriptionL10n { get; private set; }

    /// <summary>Хто читає набір (назва звіту) — вільний текст.</summary>
    public string? Consumer { get; private set; }

    /// <summary>Чи діє набір.</summary>
    public bool IsActive { get; private set; }

    /// <summary>Змінює назву, опис і споживача. Код і контракт вʼюхи не зачіпає.</summary>
    public void Describe(LocalizedText name, LocalizedText? description, string? consumer)
    {
        ArgumentNullException.ThrowIfNull(name);
        NameL10n = name;
        DescriptionL10n = description;
        Consumer = string.IsNullOrWhiteSpace(consumer) ? null : consumer.Trim();
    }

    /// <summary>Виводить набір з ужитку. Вʼюха лишається.</summary>
    public void Deactivate() => IsActive = false;

    /// <summary>Чи годиться рядок як код набору, колонки набору чи іншого імені, що потрапляє в текст вʼюхи.</summary>
    public static bool IsValidCode(string? code)
    {
        if (string.IsNullOrEmpty(code) || code.Length > MaxCodeLength)
        {
            return false;
        }

        foreach (var c in code)
        {
            var ok = c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>Редакція опису набору. Опублікована незмінна (застосунок і тригер); діє остання опублікована.</summary>
public sealed class ReportDatasetRevision
{
    private ReportDatasetRevision() { }

    /// <summary>Створює чернетку.</summary>
    public ReportDatasetRevision(int datasetId, int revision)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(revision);
        DatasetId = datasetId;
        Revision = revision;
        Status = ReportDatasetRevisionStatus.Draft;
    }

    /// <summary>Ідентифікатор.</summary>
    public int Id { get; private set; }

    /// <summary>Набір.</summary>
    public int DatasetId { get; private set; }

    /// <summary>Номер редакції в межах набору, з 1.</summary>
    public int Revision { get; private set; }

    /// <summary>Стан.</summary>
    public ReportDatasetRevisionStatus Status { get; private set; }

    /// <summary>Коли опубліковано (UTC).</summary>
    public DateTime? PublishedAt { get; private set; }

    /// <summary>Хто опублікував.</summary>
    public int? PublishedByUserId { get; private set; }

    /// <summary>Причина публікації.</summary>
    public string? PublishReason { get; private set; }

    /// <summary>Відмітка для оптимістичної конкурентності чернетки.</summary>
    public byte[] RowVersion { get; private set; } = [];

    /// <summary>Позначає чернетку зміненою: дочірні рядки переписано, відмітка має зрушити.</summary>
    public DateTime? DraftSavedAt { get; private set; }

    /// <summary>Фіксує збереження чернетки (зсуває <see cref="RowVersion"/>).</summary>
    public void TouchDraft(DateTime utcNow)
    {
        EnsureDraft();
        DraftSavedAt = utcNow;
    }

    /// <summary>Публікує чернетку.</summary>
    public void Publish(int userId, string reason, DateTime utcNow)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        EnsureDraft();
        Status = ReportDatasetRevisionStatus.Published;
        PublishedAt = utcNow;
        PublishedByUserId = userId;
        PublishReason = reason.Trim();
    }

    /// <summary>Позначає опубліковану редакцію заміненою.</summary>
    public void Supersede()
    {
        if (Status != ReportDatasetRevisionStatus.Published)
        {
            throw new InvalidOperationException("Замінити можна лише опубліковану редакцію.");
        }

        Status = ReportDatasetRevisionStatus.Superseded;
    }

    private void EnsureDraft()
    {
        if (Status != ReportDatasetRevisionStatus.Draft)
        {
            throw new InvalidOperationException("Редакція вже опублікована й незмінна.");
        }
    }
}

/// <summary>Колонка набору.</summary>
public sealed class ReportDatasetColumn
{
    private ReportDatasetColumn() { }

    /// <summary>Створює колонку.</summary>
    public ReportDatasetColumn(int revisionId, int ordinal, string code, ReportDatasetColumnKind kind, LocalizedText? name, string? note)
    {
        if (!ReportDataset.IsValidCode(code))
        {
            throw new ArgumentException("Код колонки: латиниця, цифри, підкреслення; до 100 символів.", nameof(code));
        }

        RevisionId = revisionId;
        Ordinal = ordinal;
        Code = code;
        Kind = kind;
        NameL10n = name;
        Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }

    /// <summary>Ідентифікатор.</summary>
    public int Id { get; private set; }

    /// <summary>Редакція.</summary>
    public int RevisionId { get; private set; }

    /// <summary>Порядок у вʼюсі.</summary>
    public int Ordinal { get; private set; }

    /// <summary>Код — імʼя колонки вʼюхи.</summary>
    public string Code { get; private set; } = null!;

    /// <summary>Тип.</summary>
    public ReportDatasetColumnKind Kind { get; private set; }

    /// <summary>Назва мовами (підпис у звіті).</summary>
    public LocalizedText? NameL10n { get; private set; }

    /// <summary>Примітка автора набору.</summary>
    public string? Note { get; private set; }

    /// <summary>Відповідності цієї колонки по джерелах.</summary>
    public ICollection<ReportDatasetMap> Maps { get; private set; } = [];
}

/// <summary>Джерело набору: таблиця шаблону (кодами) і межа періодів, у якій вона діє.</summary>
public sealed class ReportDatasetSource
{
    private ReportDatasetSource() { }

    /// <summary>Створює джерело.</summary>
    public ReportDatasetSource(
        int revisionId,
        int ordinal,
        string templateCode,
        string sheetCode,
        string tableCode,
        ReportDatasetSourceShape shape,
        int? fromYearMonth,
        int? toYearMonth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(templateCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(sheetCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(tableCode);
        if (shape == ReportDatasetSourceShape.CalcSubject)
        {
            throw new ArgumentException("Джерело «зовнішній розрахунок» створюється через ForCalcSubject.", nameof(shape));
        }

        if (HasBase(shape))
        {
            throw new ArgumentException("A source with a base of its own is made by ForBase.", nameof(shape));
        }

        RevisionId = revisionId;
        Ordinal = ordinal;
        TemplateCode = templateCode;
        SheetCode = sheetCode;
        TableCode = tableCode;
        Shape = shape;
        FromYearMonth = fromYearMonth;
        ToYearMonth = toYearMonth;
    }

    /// <summary>
    /// Джерело «зовнішній розрахунок»: широка вʼюха потоку <c>rpt.cs_&lt;Код&gt;</c>. Коди шаблону, аркуша й таблиці порожні
    /// (так тримає і перевірка бази <c>CK_ReportDatasetSource_CalcSubject</c>).
    /// </summary>
    /// <param name="revisionId">Редакція.</param>
    /// <param name="ordinal">Номер гілки, з 1.</param>
    /// <param name="calcSubjectCode">Код потоку розрахунку (<c>calc.CalcSubject.Code</c>).</param>
    /// <param name="fromYearMonth">Перший місяць межі.</param>
    /// <param name="toYearMonth">Останній місяць межі.</param>
    public static ReportDatasetSource ForCalcSubject(int revisionId, int ordinal, string calcSubjectCode, int? fromYearMonth, int? toYearMonth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(calcSubjectCode);
        calcSubjectCode = calcSubjectCode.Trim();
        if (calcSubjectCode.Length > MaxCalcSubjectCodeLength)
        {
            throw new ArgumentException("Код потоку розрахунку — до 100 символів.", nameof(calcSubjectCode));
        }

        return new ReportDatasetSource
        {
            RevisionId = revisionId,
            Ordinal = ordinal,
            TemplateCode = string.Empty,
            SheetCode = string.Empty,
            TableCode = string.Empty,
            Shape = ReportDatasetSourceShape.CalcSubject,
            CalcSubjectCode = calcSubjectCode,
            FromYearMonth = fromYearMonth,
            ToYearMonth = toYearMonth,
        };
    }

    /// <summary>
    /// F399: a source that starts from a permit, a table of a permit, a registry or the gas composition. The codes of the template are empty
    /// (<c>CK_ReportDatasetSource_Base</c> holds the same).
    /// </summary>
    /// <param name="revisionId">The revision.</param>
    /// <param name="ordinal">Number of the branch, from 1.</param>
    /// <param name="shape">One of the shapes with a base (<see cref="HasBase"/>).</param>
    /// <param name="baseJson">What it starts from, by codes, and the answers of the author.</param>
    /// <param name="fromYearMonth">First month; only for one row a month.</param>
    /// <param name="toYearMonth">Last month; only for one row a month.</param>
    public static ReportDatasetSource ForBase(
        int revisionId, int ordinal, ReportDatasetSourceShape shape, string baseJson, int? fromYearMonth, int? toYearMonth)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseJson);
        if (!HasBase(shape))
        {
            throw new ArgumentException("The shape reads a template table or a calculation.", nameof(shape));
        }

        return new ReportDatasetSource
        {
            RevisionId = revisionId,
            Ordinal = ordinal,
            TemplateCode = string.Empty,
            SheetCode = string.Empty,
            TableCode = string.Empty,
            Shape = shape,
            BaseJson = baseJson,
            FromYearMonth = fromYearMonth,
            ToYearMonth = toYearMonth,
        };
    }

    /// <summary>Whether a source of the shape starts from a permit, a registry or the gas composition, not from a document or a calculation.</summary>
    /// <param name="shape">The shape.</param>
    public static bool HasBase(ReportDatasetSourceShape shape)
        => shape is ReportDatasetSourceShape.Permit or ReportDatasetSourceShape.PermitTable
            or ReportDatasetSourceShape.Registry or ReportDatasetSourceShape.GasComposition;

    /// <summary>Найбільша довжина коду потоку розрахунку в джерелі.</summary>
    public const int MaxCalcSubjectCodeLength = 100;

    /// <summary>Ідентифікатор.</summary>
    public int Id { get; private set; }

    /// <summary>Редакція.</summary>
    public int RevisionId { get; private set; }

    /// <summary>Код потоку розрахунку для <see cref="ReportDatasetSourceShape.CalcSubject"/>; для решти форм — <c>null</c>.</summary>
    public string? CalcSubjectCode { get; private set; }

    /// <summary>What a source of a shape with a base starts from (JSON: codes, the answers of the author, the form of time); <c>null</c> for the others.</summary>
    public string? BaseJson { get; private set; }

    /// <summary>Номер гілки вʼюхи (<c>_SourceOrdinal</c>), з 1.</summary>
    public int Ordinal { get; private set; }

    /// <summary>Підпис джерела для автора набору.</summary>
    public string? Label { get; private set; }

    /// <summary>Код шаблону.</summary>
    public string TemplateCode { get; private set; } = null!;

    /// <summary>Код аркуша.</summary>
    public string SheetCode { get; private set; } = null!;

    /// <summary>Код таблиці.</summary>
    public string TableCode { get; private set; } = null!;

    /// <summary>Форма.</summary>
    public ReportDatasetSourceShape Shape { get; private set; }

    /// <summary>Перший місяць межі, <c>yyyymm</c>, включно; <c>null</c> — без нижньої межі.</summary>
    public int? FromYearMonth { get; private set; }

    /// <summary>Останній місяць межі, <c>yyyymm</c>, включно; <c>null</c> — без верхньої межі.</summary>
    public int? ToYearMonth { get; private set; }

    /// <summary>Необовʼязковий перелік версій шаблону (JSON-масив номерів).</summary>
    public string? TemplateVersionsJson { get; private set; }

    /// <summary>Відбір рядків (JSON; етап 2).</summary>
    public string? RowFilterJson { get; private set; }

    /// <summary>«Наступниця джерела N»: для перевірки дірок і перетинів меж.</summary>
    public int? SucceedsSourceOrdinal { get; private set; }

    /// <summary>
    /// Приєднання джерела (JSON-масив): довідкові вʼюхи, з яких гілка бере додаткові колонки — шапка дозволу, таблиця
    /// дозволу, реєстр (docs/design/report-datasets/PLAN.md, розд. 14). Рядків не додають.
    /// </summary>
    public string? JoinsJson { get; private set; }

    /// <summary>Відповідності цього джерела по колонках набору.</summary>
    public ICollection<ReportDatasetMap> Maps { get; private set; } = [];

    /// <summary>Задає необовʼязкові властивості джерела.</summary>
    public void SetOptions(string? label, string? templateVersionsJson, string? rowFilterJson, int? succeedsSourceOrdinal)
    {
        Label = string.IsNullOrWhiteSpace(label) ? null : label.Trim();
        TemplateVersionsJson = templateVersionsJson;
        RowFilterJson = rowFilterJson;
        SucceedsSourceOrdinal = succeedsSourceOrdinal;
    }

    /// <summary>Задає приєднання джерела.</summary>
    public void SetJoins(string? joinsJson) => JoinsJson = string.IsNullOrWhiteSpace(joinsJson) ? null : joinsJson;
}

/// <summary>Відповідність «джерело × колонка набору»: звідки гілка джерела бере значення колонки.</summary>
public sealed class ReportDatasetMap
{
    private ReportDatasetMap() { }

    /// <summary>Створює відповідність.</summary>
    public ReportDatasetMap(int revisionId, ReportDatasetSource source, ReportDatasetColumn column, ReportDatasetMapKind kind, string? argsJson)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(column);
        RevisionId = revisionId;
        Source = source;
        Column = column;
        Kind = kind;
        ArgsJson = argsJson;
    }

    /// <summary>Джерело.</summary>
    public int SourceId { get; private set; }

    /// <summary>Колонка набору.</summary>
    public int ColumnId { get; private set; }

    /// <summary>Редакція — повторена тут, щоб тригер незмінності не робив зʼєднань.</summary>
    public int RevisionId { get; private set; }

    /// <summary>Вид.</summary>
    public ReportDatasetMapKind Kind { get; private set; }

    /// <summary>Аргументи виду: <c>{"column":"Volume"}</c>, <c>{"value":"t"}</c>, <c>{"columns":["A","B"]}</c>.</summary>
    public string? ArgsJson { get; private set; }

    /// <summary>Джерело (навігація).</summary>
    public ReportDatasetSource Source { get; private set; } = null!;

    /// <summary>Колонка (навігація).</summary>
    public ReportDatasetColumn Column { get; private set; } = null!;
}
