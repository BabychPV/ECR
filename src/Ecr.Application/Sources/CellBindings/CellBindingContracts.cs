// src/Ecr.Application/Sources/CellBindings/CellBindingContracts.cs
using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Sources.CellBindings;

/// <summary>Вікно комірки в запиті й відповіді (<c>D-603</c>): межа = (зсув місяця, день, година), кінець виключно.</summary>
/// <param name="Kind">Вид вікна; <c>CalendarMonth</c> — решта полів ігнорується.</param>
/// <param name="StartMonthOffset">Зсув місяця початку від місяця колонки (−12…12).</param>
/// <param name="StartDay">День початку (1…31; 0 — останній день місяця; −27…−1 — за стільки днів до останнього).</param>
/// <param name="StartHour">Година початку (0…23) у поясі проєкту.</param>
/// <param name="EndMonthOffset">Зсув місяця кінця (−12…12).</param>
/// <param name="EndDay">День кінця, виключно (1…31; 0 — останній день місяця; −27…−1 — за стільки днів до останнього).</param>
/// <param name="EndHour">Година кінця, виключно (0…23).</param>
public sealed record CellWindowDto(
    CellWindowKind Kind,
    int StartMonthOffset,
    int StartDay,
    int StartHour,
    int EndMonthOffset,
    int EndDay,
    int EndHour)
{
    /// <summary>Те саме вікно у відповіді.</summary>
    /// <param name="spec">Перевірене вікно.</param>
    public static CellWindowDto From(CellWindowSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);

        return new(spec.Kind, spec.StartMonthOffset, spec.StartDay, spec.StartHour, spec.EndMonthOffset, spec.EndDay, spec.EndHour);
    }
}

/// <summary>Прив'язка комірки до PI у відповіді (<c>D-603</c>).</summary>
/// <param name="Id">Ідентифікатор <c>ext.CellSourceBinding</c>; у пробному запуску (<c>dryRun</c>) — <c>0</c>.</param>
/// <param name="TableDefId">Таблиця шаблону.</param>
/// <param name="ColumnDefId">Місячна колонка.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="MonthNumber">Місяць колонки (1…12).</param>
/// <param name="RowKey">Ключ рядка шаблону.</param>
/// <param name="EntityFieldMapId">Мапінг, що збирає тег; у пробному запуску з новим мапінгом — <c>0</c>.</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourceField">Поле (тег/атрибут) у джерелі.</param>
/// <param name="Aggregation">Згортка точок вікна.</param>
/// <param name="IsStep">Ряд ступінчастий.</param>
/// <param name="Window">Вікно комірки.</param>
/// <param name="AllowManualOverride">Чи можна замінити значення PI ручним.</param>
/// <param name="IsActive">Чи діє прив'язка.</param>
/// <param name="RowVersion">Версія для оптимістичного блокування (hex); у пробному запуску — порожньо.</param>
public sealed record CellBindingDto(
    int Id,
    int TableDefId,
    int ColumnDefId,
    string ColumnCode,
    int? MonthNumber,
    string RowKey,
    int EntityFieldMapId,
    int SourceEntityId,
    string SourceField,
    AggregationKind Aggregation,
    bool IsStep,
    CellWindowDto Window,
    bool AllowManualOverride,
    bool IsActive,
    string RowVersion);

/// <summary>Мапінг, що збирає тег прив'язок (якір збору).</summary>
/// <param name="Id">Ідентифікатор <c>ext.EntityFieldMap</c>; у пробному запуску з новим мапінгом — <c>null</c>.</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourceField">Поле в джерелі.</param>
/// <param name="Created">
/// <c>true</c> — мапінгу пари не було, заведено «сирий» (без адресата, <c>D-118</c>); <c>false</c> — використано наявний.
/// </param>
/// <param name="IsActive">Чи мапінг збирає; на паузі — прив'язки значень не отримають, доки його не відновлять.</param>
public sealed record CellBindingFieldMapDto(int? Id, int SourceEntityId, string SourceField, bool Created, bool IsActive);

/// <summary>Межі вікна одного місяця року.</summary>
/// <param name="Month">Місяць колонки (1…12).</param>
/// <param name="LocalFrom">Початок у поясі проєкту, включно (<c>yyyy-MM-ddTHH:mm</c>, без зони).</param>
/// <param name="LocalTo">Кінець у поясі проєкту, виключно (<c>yyyy-MM-ddTHH:mm</c>, без зони).</param>
/// <param name="FromUtc">Початок, UTC.</param>
/// <param name="ToUtc">Кінець, UTC (виключно).</param>
public sealed record CellWindowMonthDto(int Month, string LocalFrom, string LocalTo, DateTime FromUtc, DateTime ToUtc);

/// <summary>Межі вікна для 12 місяців року — те саме правило, що в синку (<c>CellWindowRule</c>).</summary>
/// <param name="Year">Рік.</param>
/// <param name="TimeZoneId">Пояс (IANA), у якому пораховано межі.</param>
/// <param name="Months">12 місяців по порядку.</param>
public sealed record CellWindowPreviewDto(int Year, string TimeZoneId, IReadOnlyList<CellWindowMonthDto> Months);

/// <summary>Прив'язка кількох місячних колонок одного рядка до одного тега.</summary>
/// <param name="RowKey">Ключ рядка шаблону.</param>
/// <param name="ColumnDefIds">Місячні колонки однієї таблиці (головний сценарій — M1..M12 рядка).</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourceField">Поле (тег/атрибут) у джерелі.</param>
/// <param name="Aggregation">Згортка точок вікна (8 видів).</param>
/// <param name="IsStep">Ряд ступінчастий.</param>
/// <param name="Window">Вікно; <c>null</c> — календарний місяць.</param>
/// <param name="AllowManualOverride">Чи можна замінити значення PI ручним; <c>null</c> — так (<c>D-603</c>, відповідь 3).</param>
/// <param name="DryRun">
/// <c>true</c> — лише перевірити й показати, що вийшло б, нічого не записуючи; відмови про колонки — усі, по колонці
/// (<c>columns</c> відповіді), а не перша.
/// </param>
public sealed record CreateCellBindingsCommand(
    string RowKey,
    IReadOnlyList<int> ColumnDefIds,
    int SourceEntityId,
    string SourceField,
    AggregationKind Aggregation,
    bool IsStep,
    CellWindowDto? Window,
    bool? AllowManualOverride,
    bool DryRun);

/// <summary>Підсумок перевірки однієї колонки запиту (<c>D-603</c>).</summary>
/// <param name="ColumnDefId">Колонка.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="MonthNumber">Місяць колонки (1…12); не місячна — <c>null</c>.</param>
/// <param name="Ok"><c>true</c> — колонку буде прив'язано.</param>
/// <param name="ErrorCode">Код відмови (<c>ECR-INT-0409</c>/<c>ECR-INT-0422</c>); пройшла — <c>null</c>.</param>
/// <param name="MessageKey">Ключ каталогу відмови; пройшла — <c>null</c>.</param>
/// <param name="Params">Параметри тексту відмови (<c>column</c>, <c>rowKey</c>); пройшла — <c>null</c>.</param>
public sealed record CellBindingColumnCheckDto(
    int ColumnDefId,
    string ColumnCode,
    int? MonthNumber,
    bool Ok,
    string? ErrorCode,
    string? MessageKey,
    IReadOnlyDictionary<string, string>? Params);

/// <summary>Результат прив'язки рядка.</summary>
/// <param name="DryRun">Пробний запуск: нічого не записано.</param>
/// <param name="FieldMap">Мапінг-якір збору.</param>
/// <param name="Bindings">Прив'язки за колонками в порядку запиту; у пробному запуску — лише колонки, що пройшли.</param>
/// <param name="WindowPreview">Межі вікна на рік першого проєкту таблиці (поточний рік у поясі проєкту).</param>
/// <param name="Columns">
/// Підсумок КОЖНОЇ колонки запиту в його порядку: пробний запуск не зупиняється на першій відмові про колонку (формула,
/// не місячна, не числова, мапінг поля, зайнята комірка), а збирає всі. Запис — усе або нічого, тож тут усі «ok».
/// </param>
/// <param name="ManualCells">
/// Cells of these columns in all documents that hold a number a person entered, approved and closed months too. The numbers stay and are marked
/// as manual; a trial run counts them, a write marks them.
/// </param>
public sealed record CreateCellBindingsResult(
    bool DryRun,
    CellBindingFieldMapDto FieldMap,
    IReadOnlyList<CellBindingDto> Bindings,
    CellWindowPreviewDto WindowPreview,
    IReadOnlyList<CellBindingColumnCheckDto> Columns,
    int ManualCells);

/// <summary>Зміна прив'язки; комірка (колонка, рядок) і тег — її ключ і не змінюються.</summary>
/// <param name="Aggregation">Згортка.</param>
/// <param name="IsStep">Ряд ступінчастий.</param>
/// <param name="Window">Вікно; <c>null</c> — календарний місяць.</param>
/// <param name="AllowManualOverride">Чи можна замінити значення PI ручним.</param>
/// <param name="RowVersion">Версія, яку бачив клієнт; інша — <c>409</c>; <c>null</c> — без перевірки.</param>
public sealed record UpdateCellBindingCommand(
    AggregationKind Aggregation,
    bool IsStep,
    CellWindowDto? Window,
    bool AllowManualOverride,
    string? RowVersion);

/// <summary>Запит меж вікна на рік.</summary>
/// <param name="Year">Рік (2000…2100).</param>
/// <param name="Window">Вікно; <c>null</c> — календарний місяць.</param>
/// <param name="TableDefId">Таблиця, за проєктом якої брати пояс; <c>null</c> — пояс майданчика за замовчуванням.</param>
public sealed record CellWindowPreviewRequest(int Year, CellWindowDto? Window, int? TableDefId);
