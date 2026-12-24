namespace Ecr.Domain.Entities.Calculations;

/// <summary>✎ integ-calc-pi-1: слот розпакування потоку — ім'я й тип значення за порядковим номером (DESIGN §2).</summary>
public sealed class CalcSubjectSlot
{
    /// <summary>Найдовше ім'я.</summary>
    public const int MaxNameLength = 128;

    private CalcSubjectSlot() { }

    /// <summary>Створює слот.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="ordinal">Номер слота, з 0.</param>
    /// <param name="name">Ім'я колонки розпакованого рядка.</param>
    /// <param name="dataType">Тип: <c>Text</c>, <c>Number</c>, <c>Date</c>.</param>
    public CalcSubjectSlot(int calcSubjectId, short ordinal, string name, string dataType)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfNegative(ordinal);
        CalcSubjectId = calcSubjectId;
        Ordinal = ordinal;
        Name = name.Trim();
        DataType = CalcSubjectValueTypes.Normalize(dataType);
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Номер слота, з 0.</summary>
    public short Ordinal { get; private set; }

    /// <summary>Ім'я.</summary>
    public string Name { get; private set; } = null!;

    /// <summary>Тип значення.</summary>
    public string DataType { get; private set; } = null!;
}

/// <summary>✎ integ-calc-pi-1: правило вибору методології рядка — перше, що збіглося (DESIGN §2).</summary>
public sealed class CalcSubjectMethodologyRule
{
    private CalcSubjectMethodologyRule() { }

    /// <summary>Створює правило.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="ordinal">Порядок перевірки.</param>
    /// <param name="column">Колонка рядка.</param>
    /// <param name="op">Операція.</param>
    /// <param name="value">Значення порівняння.</param>
    /// <param name="methodologyId">Методологія рядка.</param>
    public CalcSubjectMethodologyRule(int calcSubjectId, short ordinal, string column, CalcSubjectRuleOp op, string? value, int methodologyId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        CalcSubjectRules.Require(op, value);
        CalcSubjectId = calcSubjectId;
        Ordinal = ordinal;
        Column = column.Trim();
        Op = op;
        Value = value;
        MethodologyId = methodologyId;
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Порядок.</summary>
    public short Ordinal { get; private set; }

    /// <summary>Колонка.</summary>
    public string Column { get; private set; } = null!;

    /// <summary>Операція.</summary>
    public CalcSubjectRuleOp Op { get; private set; }

    /// <summary>Значення.</summary>
    public string? Value { get; private set; }

    /// <summary>Методологія.</summary>
    public int MethodologyId { get; private set; }
}

/// <summary>✎ integ-calc-pi-1: правило дозволу — значення колонки форми → поле-прапорець шапки дозволу (DESIGN §2, §4).</summary>
public sealed class CalcSubjectPermitRule
{
    private CalcSubjectPermitRule() { }

    /// <summary>Створює правило.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="ordinal">Порядок.</param>
    /// <param name="op">Операція над значенням <c>PermitFormColumn</c>.</param>
    /// <param name="value">Значення.</param>
    /// <param name="permitFlagField">Bool-поле шапки дозволу.</param>
    public CalcSubjectPermitRule(int calcSubjectId, short ordinal, CalcSubjectRuleOp op, string? value, string permitFlagField)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permitFlagField);
        CalcSubjectRules.Require(op, value);
        CalcSubjectId = calcSubjectId;
        Ordinal = ordinal;
        Op = op;
        Value = value;
        PermitFlagField = permitFlagField.Trim();
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Порядок.</summary>
    public short Ordinal { get; private set; }

    /// <summary>Операція.</summary>
    public CalcSubjectRuleOp Op { get; private set; }

    /// <summary>Значення.</summary>
    public string? Value { get; private set; }

    /// <summary>Поле-прапорець.</summary>
    public string PermitFlagField { get; private set; } = null!;
}

/// <summary>✎ integ-calc-pi-1: колонка широкого вигляду потоку <c>rpt.cs_&lt;Code&gt;</c> (DESIGN §2, §5).</summary>
public sealed class CalcSubjectViewColumn
{
    private CalcSubjectViewColumn() { }

    /// <summary>Створює колонку.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="ordinal">Порядок.</param>
    /// <param name="kind">Вид.</param>
    /// <param name="sourceName">Звідки: колонка рядка, код виходу чи поле дозволу.</param>
    /// <param name="columnName">Ім'я колонки вигляду.</param>
    /// <param name="dataType">Тип.</param>
    /// <param name="isVisible">Показувати.</param>
    public CalcSubjectViewColumn(
        int calcSubjectId, short ordinal, CalcSubjectViewColumnKind kind, string sourceName, string columnName, string dataType, bool isVisible)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(columnName);
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Невідомий вид колонки.");
        }

        CalcSubjectId = calcSubjectId;
        Ordinal = ordinal;
        Kind = kind;
        SourceName = sourceName.Trim();
        ColumnName = columnName.Trim();
        DataType = CalcSubjectValueTypes.Normalize(dataType);
        IsVisible = isVisible;
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Порядок.</summary>
    public short Ordinal { get; private set; }

    /// <summary>Вид.</summary>
    public CalcSubjectViewColumnKind Kind { get; private set; }

    /// <summary>Джерело значення.</summary>
    public string SourceName { get; private set; } = null!;

    /// <summary>Ім'я колонки.</summary>
    public string ColumnName { get; private set; } = null!;

    /// <summary>Тип.</summary>
    public string DataType { get; private set; } = null!;

    /// <summary>Показувати.</summary>
    public bool IsVisible { get; private set; }
}

/// <summary>
/// ✎ integ-calc-pi-1: вхідний рядок потоку — поточний стан рядка джерела (DESIGN §2–3). Ключ — (потік, ключ рядка).
/// </summary>
public sealed class CalcSubjectSourceRow
{
    /// <summary>Найдовший ключ рядка.</summary>
    public const int MaxRowKeyLength = 400;

    /// <summary>Найдовший ID події.</summary>
    public const int MaxEventIdLength = 128;

    private CalcSubjectSourceRow() { }

    /// <summary>Створює рядок.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    public CalcSubjectSourceRow(int calcSubjectId, string rowKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rowKey);
        CalcSubjectId = calcSubjectId;
        RowKey = rowKey;
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Ключ рядка.</summary>
    public string RowKey { get; private set; } = null!;

    /// <summary>ID події джерела (ID-звірка).</summary>
    public string EventId { get; private set; } = null!;

    /// <summary>Час події в джерелі (колонка діапазону), UTC.</summary>
    public DateTime SourceTime { get; private set; }

    /// <summary>Період РРРРММ.</summary>
    public int PeriodKey { get; private set; }

    /// <summary>Дата рядка (версія методології).</summary>
    public DateTime? RowDate { get; private set; }

    /// <summary>Час зміни в джерелі.</summary>
    public DateTime? ModifiedAt { get; private set; }

    /// <summary>Значення рядка (JSON-об'єкт «колонка → значення»).</summary>
    public string ValuesJson { get; private set; } = null!;

    /// <summary>SHA-256 значень (64 hex).</summary>
    public string ValuesHash { get; private set; } = null!;

    /// <summary>Коли записано.</summary>
    public DateTime SyncedAt { get; private set; }

    /// <summary>
    /// ✎ PERF-2 (аудит calc-perf): час рядка для «станом на» — <c>COALESCE(RowDate, SourceTime)</c>, обчислювана колонка БД
    /// (не зберігається, індекс <c>IX_CalcSubjectSourceRow_AsOf</c>). Застосунок її не пише; у новому рядку до збереження — 0.
    /// </summary>
    public DateTime AsOfTime { get; private set; }

    /// <summary>
    /// ✎ calc-pi-2b (огляд #1112 №4): місцевий день рядка — <see cref="RowDate"/>, а без неї день <see cref="SourceTime"/> у поясі
    /// проєкту (той, за яким синк обрав період); за ним зіставляється вікно дозволу. <c>null</c> — записано до цієї колонки.
    /// </summary>
    public DateTime? LocalDate { get; private set; }

    /// <summary>Записує стан рядка.</summary>
    /// <param name="eventId">ID події.</param>
    /// <param name="sourceTime">Час події.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="rowDate">Дата рядка.</param>
    /// <param name="modifiedAt">Час зміни.</param>
    /// <param name="valuesJson">Значення.</param>
    /// <param name="valuesHash">Хеш значень.</param>
    /// <param name="utcNow">Момент.</param>
    /// <param name="localDate">✎ calc-pi-2b: місцевий день рядка (<see cref="LocalDate"/>).</param>
    public void Set(
        string eventId, DateTime sourceTime, int periodKey, DateTime? rowDate, DateTime? modifiedAt, string valuesJson,
        string valuesHash, DateTime utcNow, DateTime? localDate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(eventId);
        ArgumentNullException.ThrowIfNull(valuesJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(valuesHash);
        EventId = eventId;
        SourceTime = sourceTime;
        PeriodKey = periodKey;
        RowDate = rowDate;
        ModifiedAt = modifiedAt;
        ValuesJson = valuesJson;
        ValuesHash = valuesHash;
        SyncedAt = utcNow;
        LocalDate = localDate?.Date;
    }
}

/// <summary>
/// ✎ integ-calc-pi-1: стан синку потоку (людина 10.12: дані один раз на потік; діапазон — обʼєднання періодів привʼязаних
/// проєктів). Інший діапазон (підпис) — водяний знак скидається (повний перечит).
/// </summary>
public sealed class CalcSubjectSyncState
{
    /// <summary>Найдовше повідомлення.</summary>
    public const int MaxMessageLength = 2000;

    /// <summary>Найдовший підпис діапазону.</summary>
    public const int MaxRangeSignatureLength = 2000;

    /// <summary>Найдовший перелік періодів (<c>yyyyMM,…</c>).</summary>
    public const int MaxPeriodsLength = 4000;

    private CalcSubjectSyncState() { }

    /// <summary>Створює стан.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    public CalcSubjectSyncState(int calcSubjectId)
    {
        CalcSubjectId = calcSubjectId;
        LastStatus = "Never";
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Підпис діапазону — інтервали UTC <c>від..до;…</c>; <c>null</c> — ще не синкався.</summary>
    public string? RangeSignature { get; private set; }

    /// <summary>Водяний знак — найбільший час зміни, уже записаний.</summary>
    public DateTime? WatermarkModified { get; private set; }

    /// <summary>Остання ID-звірка.</summary>
    public DateTime? LastReconcileAt { get; private set; }

    /// <summary>Останній синк.</summary>
    public DateTime? LastSyncAt { get; private set; }

    /// <summary>Стан останнього синку: Never, Succeeded, Failed.</summary>
    public string LastStatus { get; private set; } = null!;

    /// <summary>Рядків потоку в діапазоні.</summary>
    public int SourceRows { get; private set; }

    /// <summary>Видалено рядків останньою звіркою.</summary>
    public int DeletedRows { get; private set; }

    /// <summary>Пропущено видалень запобіжником (накопичувально).</summary>
    public int SkippedDeletes { get; private set; }

    /// <summary>Відкинуто слотів без роздільника останнім синком.</summary>
    public int DroppedSlots { get; private set; }

    /// <summary>Змін у погоджених періодах (B69 — лише issue) останнім синком.</summary>
    public int ApprovedConflicts { get; private set; }

    /// <summary>Повідомлення.</summary>
    public string? Message { get; private set; }

    /// <summary>
    /// review MED-1: «брудні» відкриті періоди (<c>yyyyMM,…</c>) — змінені синком, прогін ще не поставлено. Пишуться в
    /// транзакції рядків; знімаються лише після успішної постановки прогону.
    /// </summary>
    public string? DirtyPeriods { get; private set; }

    /// <summary>
    /// review MED-4: відкладені періоди (<c>yyyyMM,…</c>) — зміни джерела в погодженому періоді (лише issue, водяний знак їх
    /// пройшов); після повторного відкриття періоду синк перечитує діапазон повністю.
    /// </summary>
    public string? DeferredPeriods { get; private set; }

    /// <summary>Брудні періоди.</summary>
    public IReadOnlyList<int> Dirty() => Parse(DirtyPeriods);

    /// <summary>Відкладені періоди.</summary>
    public IReadOnlyList<int> Deferred() => Parse(DeferredPeriods);

    /// <summary>Задає брудні й відкладені періоди (у транзакції запису синку).</summary>
    /// <param name="dirty">Брудні.</param>
    /// <param name="deferred">Відкладені.</param>
    public void SetPeriods(IEnumerable<int> dirty, IEnumerable<int> deferred)
    {
        DirtyPeriods = Format(dirty);
        DeferredPeriods = Format(deferred);
    }

    /// <summary>
    /// Puts a month on the dirty list whose change nobody calculates now (its run was refused). A month already there is written a
    /// second time, never a third: the sync that has just queued it still takes one entry off, and the change must outlive that.
    /// Readers see each month once (<see cref="Dirty"/>).
    /// </summary>
    /// <param name="periodKey">Month YYYYMM.</param>
    public void MarkDirty(int periodKey)
    {
        var entries = Entries(DirtyPeriods);
        if (entries.Count(p => p == periodKey) < 2)
        {
            DirtyPeriods = Join(entries.Append(periodKey));
        }
    }

    /// <summary>Знімає з брудних періоди, для яких прогін поставлено: по одному запису місяця (<see cref="MarkDirty"/>).</summary>
    /// <param name="enqueued">Поставлені.</param>
    public void ClearDirty(IEnumerable<int> enqueued)
    {
        ArgumentNullException.ThrowIfNull(enqueued);
        var entries = Entries(DirtyPeriods);
        foreach (var period in enqueued.Distinct())
        {
            entries.Remove(period);
        }

        DirtyPeriods = Join(entries);
    }

    /// <summary>Розбирає перелік періодів.</summary>
    /// <param name="text">Текст <c>yyyyMM,…</c>.</param>
    public static IReadOnlyList<int> Parse(string? text)
        => [.. Entries(text).Distinct()];

    /// <summary>Every entry of the list, ascending.</summary>
    private static List<int> Entries(string? text)
        => string.IsNullOrWhiteSpace(text)
            ? []
            : [.. text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => int.Parse(x, System.Globalization.CultureInfo.InvariantCulture))
                .Order()];

    private static string? Format(IEnumerable<int> periods)
    {
        ArgumentNullException.ThrowIfNull(periods);
        return Join(periods.Distinct());
    }

    private static string? Join(IEnumerable<int> entries)
    {
        var text = string.Join(',', entries.Order().Select(p => p.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        if (text.Length > MaxPeriodsLength)
        {
            throw new InvalidOperationException($"Перелік періодів довший за {MaxPeriodsLength} символів.");
        }

        return text.Length == 0 ? null : text;
    }

    /// <summary>Успішний синк — пишеться в тій самій транзакції, що й рядки.</summary>
    /// <param name="rangeSignature">Підпис діапазону.</param>
    /// <param name="watermark">Новий водяний знак.</param>
    /// <param name="reconciled">Звірку виконано (не пропущено).</param>
    /// <param name="sourceRows">Рядків у діапазоні.</param>
    /// <param name="deletedRows">Видалено.</param>
    /// <param name="skippedDeletes">Пропущено видалень цим синком.</param>
    /// <param name="droppedSlots">Відкинуто слотів.</param>
    /// <param name="approvedConflicts">Змін у погоджених періодах.</param>
    /// <param name="message">Повідомлення.</param>
    /// <param name="utcNow">Момент.</param>
    public void Succeeded(
        string rangeSignature, DateTime? watermark, bool reconciled, int sourceRows, int deletedRows,
        int skippedDeletes, int droppedSlots, int approvedConflicts, string? message, DateTime utcNow)
    {
        RangeSignature = rangeSignature;
        WatermarkModified = watermark;
        if (reconciled)
        {
            LastReconcileAt = utcNow;
        }

        LastSyncAt = utcNow;
        LastStatus = "Succeeded";
        SourceRows = sourceRows;
        DeletedRows = deletedRows;
        SkippedDeletes += skippedDeletes;
        DroppedSlots = droppedSlots;
        ApprovedConflicts = approvedConflicts;
        Message = Trim(message);
    }

    /// <summary>Невдалий синк: водяний знак і діапазон не рухаються.</summary>
    /// <param name="message">Причина.</param>
    /// <param name="utcNow">Момент.</param>
    public void Failed(string message, DateTime utcNow)
    {
        LastSyncAt = utcNow;
        LastStatus = "Failed";
        Message = Trim(message);
    }

    private static string? Trim(string? message)
        => message is null ? null : message.Length <= MaxMessageLength ? message : message[..MaxMessageLength];
}

/// <summary>Типи значень слотів і колонок потоку.</summary>
public static class CalcSubjectValueTypes
{
    /// <summary>Текст.</summary>
    public const string Text = "Text";

    /// <summary>Число.</summary>
    public const string Number = "Number";

    /// <summary>Дата/час.</summary>
    public const string Date = "Date";

    /// <summary>Канонічне ім'я типу; невідоме — відмова.</summary>
    /// <param name="dataType">Тип.</param>
    public static string Normalize(string? dataType)
        => dataType?.Trim() switch
        {
            null or "" => Text,
            var t when t.Equals(Text, StringComparison.OrdinalIgnoreCase) => Text,
            var t when t.Equals(Number, StringComparison.OrdinalIgnoreCase) => Number,
            var t when t.Equals(Date, StringComparison.OrdinalIgnoreCase) => Date,
            _ => throw new ArgumentOutOfRangeException(nameof(dataType), dataType, "Тип — Text, Number або Date."),
        };
}

/// <summary>Перевірки правил потоку.</summary>
public static class CalcSubjectRules
{
    /// <summary>Найдовше значення правила.</summary>
    public const int MaxValueLength = 200;

    /// <summary>Операція відома; значення є там, де потрібне.</summary>
    /// <param name="op">Операція.</param>
    /// <param name="value">Значення.</param>
    public static void Require(CalcSubjectRuleOp op, string? value)
    {
        if (!Enum.IsDefined(op))
        {
            throw new ArgumentOutOfRangeException(nameof(op), op, "Невідома операція правила.");
        }

        if (op is CalcSubjectRuleOp.Equals or CalcSubjectRuleOp.StartsWith or CalcSubjectRuleOp.Contains
            && string.IsNullOrEmpty(value))
        {
            throw new ArgumentException($"Операція {op} потребує значення.", nameof(value));
        }

        if (value is { Length: > MaxValueLength })
        {
            throw new ArgumentException($"Значення правила довше за {MaxValueLength}.", nameof(value));
        }
    }
}

/// <summary>
/// ✎ integ-calc-pi-1 (людина 10.12, ПОСТІЙНО): звʼязок потоку з проєктом — дані зберігаються один раз на потік, проєкт бачить
/// рядки свого періоду, що проходять його фільтр. Період проєкту (розширений <c>YearGraceOffsetDays</c> і зміщеннями звʼязку)
/// входить в обʼєднаний діапазон синку.
/// </summary>
public sealed class CalcSubjectProject
{
    /// <summary>Найбільше зміщення звʼязку, днів.</summary>
    public const short MaxOffsetDays = 366;

    private CalcSubjectProject() { }

    /// <summary>Створює звʼязок.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="offsetBeforeDays">Днів до початку періоду проєкту.</param>
    /// <param name="offsetAfterDays">Днів після кінця (понад пільговий строк проєкту).</param>
    public CalcSubjectProject(int calcSubjectId, int projectId, short offsetBeforeDays, short offsetAfterDays)
    {
        if (offsetBeforeDays is < 0 or > MaxOffsetDays || offsetAfterDays is < 0 or > MaxOffsetDays)
        {
            throw new ArgumentOutOfRangeException(nameof(offsetBeforeDays), $"Зміщення звʼязку — від 0 до {MaxOffsetDays} днів.");
        }

        CalcSubjectId = calcSubjectId;
        ProjectId = projectId;
        OffsetBeforeDays = offsetBeforeDays;
        OffsetAfterDays = offsetAfterDays;
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Проєкт.</summary>
    public int ProjectId { get; private set; }

    /// <summary>Днів до початку періоду проєкту.</summary>
    public short OffsetBeforeDays { get; private set; }

    /// <summary>Днів після кінця періоду (понад пільговий строк).</summary>
    public short OffsetAfterDays { get; private set; }
}

/// <summary>
/// ✎ integ-calc-pi-1: правило фільтра обʼєкта звʼязку потоку з проєктом (форма правил дозволу: колонка, операція,
/// значення). Рядок належить проєкту, лише коли проходить УСІ його правила; правил немає — усі рядки.
/// </summary>
public sealed class CalcSubjectProjectFilter
{
    private CalcSubjectProjectFilter() { }

    /// <summary>Створює правило.</summary>
    /// <param name="calcSubjectId">Потік.</param>
    /// <param name="projectId">Проєкт.</param>
    /// <param name="ordinal">Порядок.</param>
    /// <param name="column">Колонка рядка.</param>
    /// <param name="op">Операція.</param>
    /// <param name="value">Значення.</param>
    public CalcSubjectProjectFilter(int calcSubjectId, int projectId, short ordinal, string column, CalcSubjectRuleOp op, string? value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(column);
        CalcSubjectRules.Require(op, value);
        CalcSubjectId = calcSubjectId;
        ProjectId = projectId;
        Ordinal = ordinal;
        Column = column.Trim();
        Op = op;
        Value = value;
    }

    /// <summary>Потік.</summary>
    public int CalcSubjectId { get; private set; }

    /// <summary>Проєкт.</summary>
    public int ProjectId { get; private set; }

    /// <summary>Порядок.</summary>
    public short Ordinal { get; private set; }

    /// <summary>Колонка.</summary>
    public string Column { get; private set; } = null!;

    /// <summary>Операція.</summary>
    public CalcSubjectRuleOp Op { get; private set; }

    /// <summary>Значення.</summary>
    public string? Value { get; private set; }
}