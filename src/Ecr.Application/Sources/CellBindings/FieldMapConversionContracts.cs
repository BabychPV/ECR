// src/Ecr.Application/Sources/CellBindings/FieldMapConversionContracts.cs
using Ecr.Domain.Entities.External;

namespace Ecr.Application.Sources.CellBindings;

/// <summary>
/// ✎ D-603 крок 10: «Перевести на прив'язку» — мапінги поля на одну комірку в межах сутності, таблиці або версії шаблону
/// (рівно одне з трьох).
/// </summary>
/// <param name="SourceEntityId">Усі мапінги сутності джерела.</param>
/// <param name="TableDefId">Усі мапінги на колонки таблиці шаблону.</param>
/// <param name="TemplateVersionId">Усі мапінги на колонки таблиць версії шаблону.</param>
/// <param name="FieldMapIds">
/// Лише ці мапінги з меж (людина зняла позначку з частини рядків пробного запуску); <c>null</c> чи порожньо — усі.
/// </param>
/// <param name="DryRun"><c>true</c> — лише показати, що вийшло б, нічого не записуючи.</param>
public sealed record ConvertLegacyMapsCommand(
    int? SourceEntityId,
    int? TableDefId,
    int? TemplateVersionId,
    IReadOnlyList<int>? FieldMapIds,
    bool DryRun);

/// <summary>Підсумок одного мапінгу: його прив'язка або відмова з ключем каталогу.</summary>
/// <param name="FieldMapId">Мапінг.</param>
/// <param name="SourceEntityId">Сутність джерела.</param>
/// <param name="SourceField">Поле (тег/атрибут).</param>
/// <param name="FieldMapIsActive">Чи мапінг збирає (на паузі — прив'язка теж чекатиме відновлення).</param>
/// <param name="TableDefId">Таблиця шаблону.</param>
/// <param name="TableCode">Код таблиці.</param>
/// <param name="ColumnDefId">Колонка-ціль.</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="MonthNumber">Місяць колонки (1…12); не місячна — <c>null</c>.</param>
/// <param name="RowKey">Ключ рядка-адресата.</param>
/// <param name="Aggregation">Згортка мапінгу; невідома — <c>null</c> (рядок відмовлено).</param>
/// <param name="IsStep">Ряд ступінчастий.</param>
/// <param name="Ok"><c>true</c> — мапінг переводиться (у пробному запуску — переведеться).</param>
/// <param name="ErrorCode">Код відмови; пройшов — <c>null</c>.</param>
/// <param name="MessageKey">Ключ каталогу відмови; пройшов — <c>null</c>.</param>
/// <param name="Params">Параметри тексту відмови; пройшов — <c>null</c>.</param>
/// <param name="ManualCells">
/// Скільки комірок документів зараз несуть значення людини: вони лишаться як «ручне значення замість PI».
/// </param>
/// <param name="BindingId">Заведена прив'язка (після застосування); у пробному запуску — <c>null</c>.</param>
public sealed record FieldMapConversionRowDto(
    int FieldMapId,
    int SourceEntityId,
    string SourceField,
    bool FieldMapIsActive,
    int TableDefId,
    string TableCode,
    int ColumnDefId,
    string ColumnCode,
    int? MonthNumber,
    string RowKey,
    AggregationKind? Aggregation,
    bool IsStep,
    bool Ok,
    string? ErrorCode,
    string? MessageKey,
    IReadOnlyDictionary<string, string>? Params,
    int ManualCells,
    int? BindingId);

/// <summary>Підсумок переводу.</summary>
/// <param name="DryRun">Пробний запуск: нічого не записано.</param>
/// <param name="Convertible">Скільки мапінгів проходять (у пробному запуску — переведуться).</param>
/// <param name="Converted">Скільки переведено (у пробному запуску — <c>0</c>).</param>
/// <param name="ManualCellsKept">Скільки комірок лишилися (лишаться) ручними значеннями замість PI.</param>
/// <param name="Rows">Кожен мапінг меж, і ті, що пройшли, і відмовлені; повтор після переводу — порожньо.</param>
public sealed record ConvertLegacyMapsResult(
    bool DryRun,
    int Convertible,
    int Converted,
    int ManualCellsKept,
    IReadOnlyList<FieldMapConversionRowDto> Rows);
