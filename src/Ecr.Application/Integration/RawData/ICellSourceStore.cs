// src/Ecr.Application/Integration/RawData/ICellSourceStore.cs
namespace Ecr.Application.Integration.RawData;

/// <summary>
/// Звідки комірка отримує значення з PI (<c>D-463</c>): мапінги, що цілять у пару «колонка + рядок»,
/// межі періоду документа і події журналу покриття сутності за період.
/// </summary>
/// <remarks>
/// ⛔ Порт нічого не вирішує про доступ: його кличе <see cref="CellSourceHandler"/> лише ПІСЛЯ того,
/// як довів, що користувач читає саме цю комірку (документ, проєкт, Deny, колонка, Q-17).
/// </remarks>
public interface ICellSourceStore
{
    /// <summary>
    /// Мапінги збору, що цілять у колонку <paramref name="columnDefId"/> і рядок <paramref name="rowKey"/>
    /// (діючі й призупинені), за ідентифікатором.
    /// </summary>
    /// <param name="columnDefId">Колонка версії шаблону екземпляра.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="max">Стеля.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CellSourceMap>> MapsAsync(int columnDefId, string rowKey, int max, CancellationToken ct);

    /// <summary>Межі періоду документа і пояс його проєкту; <c>null</c> — періоду немає.</summary>
    public Task<CellPeriodWindow?> PeriodAsync(long documentId, int periodKey, CancellationToken ct);

    /// <summary>
    /// Events of the coverage journal about the data of this tag in the period, the newest first. The tag is asked for in the query: cut first and
    /// filtered later, the events of other tags of the source would push those of this one out.
    /// </summary>
    /// <param name="map">The mapping: its source, its number and its tag.</param>
    /// <param name="periodKey">Період.</param>
    /// <param name="take">Стеля.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CellSourceEvent>> PeriodEventsAsync(
        CellSourceMap map, int periodKey, int take, CancellationToken ct);

    /// <summary>
    /// Значення за правилом згортки мапінгу над точками вікна — ТИМ САМИМ кодом, що пише матеріалізація
    /// (<c>CollectedFold</c>: якість, межові точки, змішані одиниці, <c>PeriodFold</c>, конверсія після згортки).
    /// </summary>
    /// <param name="map">Мапінг комірки.</param>
    /// <param name="window">Вікно згортки (<c>Period.FoldBounds</c>).</param>
    /// <param name="maxPoints">Стеля точок у пам'яті; понад неї — <see cref="CellFoldState.TooManyPoints"/>, а не часткове число.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CellFold> FoldAsync(CellSourceMap map, RawSeriesKey window, int maxPoints, CancellationToken ct);

    /// <summary>
    /// The journal entry that wrote what the cell (row and column) of the document holds; <c>null</c> - none is recorded, or it is in the archive.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The last of the periods keeps the number. Its entry counts when it is a number; otherwise the entry of the latest of the others that has one, as long
    /// as the cell holds a number.
    /// </para>
    /// <para>
    /// The parameter <c>sheetCopyId</c> is the copy of the sheet, <c>null</c> - the original. The same (table, row, column) are other cells in a copy, so
    /// the journal of a copy does not mix with that of the original.
    /// </para>
    /// </remarks>
    public Task<CellLastWrite?> LastWriteAsync(
        long documentId, int tableDefId, string rowKey, int columnDefId, IReadOnlyList<int> periodKeys, CancellationToken ct,
        long? sheetCopyId = null);

    /// <summary>
    /// ✎ D-603: активна прив'язка комірки до PI (<c>ext.CellSourceBinding</c>) з мапінгом-якорем, останнє значення PI
    /// екземпляра (<c>ext.CellSourceValue</c>), значення комірки й позначка ручного значення замість PI
    /// (<c>doc.CellFormulaOverride</c>, вид PI) — ОДНИМ запитом; <c>null</c> — прив'язки немає.
    /// </summary>
    /// <param name="tableInstanceId">Екземпляр таблиці (оригінал, не копія аркуша).</param>
    /// <param name="periodKey">Період екземпляра.</param>
    /// <param name="tableDefId">Таблиця шаблону екземпляра.</param>
    /// <param name="columnDefId">Колонка.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CellBindingState?> BindingAsync(
        long tableInstanceId, int periodKey, int tableDefId, int columnDefId, string rowKey, CancellationToken ct);

    /// <summary>The original table instance of the document in a month that keeps a cell of another month; <c>null</c> - there is none yet.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="tableDefId">Table of the template.</param>
    /// <param name="periodKey">The month that keeps the cell.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<long?> OwnerInstanceAsync(long documentId, int tableDefId, int periodKey, CancellationToken ct);

    /// <summary>The last reading of the time window of the row for this cell, by a mapping and a source that are on; none - <c>null</c>.</summary>
    /// <param name="tableInstanceId">Table.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="columnDefId">Column.</param>
    /// <param name="rowKey">Row.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<CellWindowRead?> WindowReadAsync(
        long tableInstanceId, int periodKey, int columnDefId, string rowKey, CancellationToken ct);
}

/// <summary>✎ D-603: прив'язка комірки до PI з її станом у документі.</summary>
/// <param name="BindingId">Прив'язка.</param>
/// <param name="Aggregation">Згортка вікна.</param>
/// <param name="IsStep">Ряд ступінчастий.</param>
/// <param name="WindowKind">Вид вікна.</param>
/// <param name="StartMonthOffset">Зсув місяця початку.</param>
/// <param name="StartDay">День початку.</param>
/// <param name="StartHour">Година початку.</param>
/// <param name="EndMonthOffset">Зсув місяця кінця.</param>
/// <param name="EndDay">День кінця (виключно).</param>
/// <param name="EndHour">Година кінця (виключно).</param>
/// <param name="AllowManualOverride">Чи можна замінити значення PI ручним.</param>
/// <param name="Map">Мапінг-якір збору як джерело комірки — зі згорткою ПРИВ'ЯЗКИ.</param>
/// <param name="Value">Останнє значення PI екземпляра; <c>null</c> — синк ще не згортав.</param>
/// <param name="CellValue">Число в комірці; <c>null</c> — порожньо.</param>
/// <param name="Override">Позначка ручного значення замість PI; <c>null</c> — немає.</param>
public sealed record CellBindingState(
    int BindingId,
    Ecr.Domain.Entities.External.AggregationKind Aggregation,
    bool IsStep,
    Ecr.Domain.ValueObjects.CellWindowKind WindowKind,
    int StartMonthOffset,
    int StartDay,
    int StartHour,
    int EndMonthOffset,
    int EndDay,
    int EndHour,
    bool AllowManualOverride,
    CellSourceMap Map,
    CellSourceValueState? Value,
    decimal? CellValue,
    CellPiOverrideView? Override);

/// <summary>✎ D-603: останнє значення PI комірки (<c>ext.CellSourceValue</c>).</summary>
/// <param name="Value">Згорнуте значення; <c>null</c> — придатних точок немає.</param>
/// <param name="PercentGood">Покриття, %.</param>
/// <param name="PointCount">Скільки точок увійшло.</param>
/// <param name="WindowStartUtc">Початок вікна, яким згорнуто (UTC).</param>
/// <param name="WindowEndUtc">Кінець вікна (UTC, виключно).</param>
/// <param name="FoldedAt">Коли згорнуто (UTC).</param>
public sealed record CellSourceValueState(
    decimal? Value, decimal? PercentGood, int PointCount, DateTime WindowStartUtc, DateTime WindowEndUtc, DateTime FoldedAt);

/// <summary>Стан згортки для комірки.</summary>
public enum CellFoldState
{
    /// <summary>Є значення.</summary>
    Value,

    /// <summary>Придатних точок немає — матеріалізація комірку не чіпає.</summary>
    NoData,

    /// <summary>У вікні не лишилося сирих точок — матеріалізація комірку очищує.</summary>
    Cleared,

    /// <summary>У вікні точки різних одиниць джерела — не згортається (X3-02).</summary>
    MixedUnits,

    /// <summary>Згорнуте не переводиться в одиницю документа.</summary>
    UnitFailure,

    /// <summary>Точок у вікні більше за стелю перегляду — не обчислено (а не часткове число).</summary>
    TooManyPoints,

    /// <summary>Мапінг не називає згортки — не матеріалізується.</summary>
    NoAggregation,
}

/// <summary>Згортка мапінгу за вікно комірки.</summary>
/// <param name="State">Стан.</param>
/// <param name="Value">Значення в одиниці ДОКУМЕНТА, до масштабу сховища (лише <see cref="CellFoldState.Value"/>).</param>
/// <param name="PercentGood">Частка придатних точок / покритого часу, якщо згортка її дала.</param>
public sealed record CellFold(CellFoldState State, decimal? Value, decimal? PercentGood);

/// <summary>Останній запис журналу змін комірки.</summary>
/// <param name="Origin">Походження (<c>CellChangeOrigins</c>).</param>
/// <param name="NewValue">Записане значення (канонічний рядок).</param>
/// <param name="ChangedAt">Коли (UTC).</param>
public sealed record CellLastWrite(string Origin, string? NewValue, DateTime ChangedAt);

/// <summary>Мапінг, що живить комірку.</summary>
/// <param name="MapId">Ідентифікатор мапінгу.</param>
/// <param name="SourceEntityId">Сутність збору.</param>
/// <param name="SourceEntityCode">Код сутності в джерелі.</param>
/// <param name="SourceEntityName">Підпис сутності; <c>null</c> — не задано.</param>
/// <param name="SourcePath">Тег — шлях атрибута в джерелі.</param>
/// <param name="Aggregation">Згортка точок періоду (<c>Sum</c>, <c>Avg</c>, <c>Last</c>, …).</param>
/// <param name="SourceUnitCode">Одиниця джерела.</param>
/// <param name="TargetUnitCode">Одиниця, в якій значення лягає в документ.</param>
/// <param name="IsActive">Мапінг діє; <c>false</c> — призупинений: нові точки в комірку не пишуться.</param>
/// <param name="Kind">Згортка як перелік (для обчислення); <c>null</c> — не задана.</param>
/// <param name="IsStep">Ряд ступінчастий (HSE301 §4.1).</param>
/// <param name="SourceUnitId">Одиниця джерела.</param>
/// <param name="TargetUnitId">Одиниця документа.</param>
public sealed record CellSourceMap(
    int MapId,
    int SourceEntityId,
    string SourceEntityCode,
    string? SourceEntityName,
    string SourcePath,
    string? Aggregation,
    string? SourceUnitCode,
    string? TargetUnitCode,
    bool IsActive,
    Ecr.Domain.Entities.External.AggregationKind? Kind = null,
    bool IsStep = false,
    int? SourceUnitId = null,
    int? TargetUnitId = null)
{
    /// <summary>The source is on, itself and its connection; when it is off, nobody asks it for a number.</summary>
    public bool SourceIsActive { get; init; } = true;
}

/// <summary>A reading of the time window of a row.</summary>
/// <param name="RetrievedAt">When the source was asked (UTC).</param>
/// <param name="Failed">The source did not answer.</param>
/// <param name="NoData">The source answered that it has no data.</param>
public sealed record CellWindowRead(DateTime RetrievedAt, bool Failed, bool NoData = false);

/// <summary>Період документа.</summary>
/// <param name="PeriodStart">Перший день.</param>
/// <param name="PeriodEnd">Останній день, включно.</param>
/// <param name="TimeZoneId">Пояс проєкту (IANA/Windows); <c>null</c> — типовий.</param>
public sealed record CellPeriodWindow(DateOnly PeriodStart, DateOnly PeriodEnd, string? TimeZoneId);

/// <summary>Подія журналу покриття.</summary>
/// <param name="Id">Ідентифікатор рядка.</param>
/// <param name="Status">Статус (<c>CollectionCoverage.KnownStatuses</c>).</param>
/// <param name="Details">Конверт <c>{"k":…,"p":{…}}</c> або старий текст.</param>
/// <param name="At">Коли записано (UTC).</param>
public sealed record CellSourceEvent(long Id, string Status, string? Details, DateTime At);
