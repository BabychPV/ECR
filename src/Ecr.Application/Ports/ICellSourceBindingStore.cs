// src/Ecr.Application/Ports/ICellSourceBindingStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603: сховище прив'язок комірки місячної колонки до PI (<c>ext.CellSourceBinding</c>) для API налаштування.
/// </summary>
/// <remarks>
/// ⚠ Прив'язки — рівень шаблону: записи крихітні (до 12 на рядок), тож запис іде звичайним EF. Читання — без відстеження
/// і одним запитом на таблицю (<c>IX_CellSourceBinding_Table</c>): зріз і синк читатимуть тим самим індексом.
/// </remarks>
public interface ICellSourceBindingStore
{
    /// <summary>Таблиця шаблону (без відстеження); видалена чи відсутня — <c>null</c>.</summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="ct">Скасування.</param>
    public Task<TableDef?> FindTableAsync(int tableDefId, CancellationToken ct);

    /// <summary>Колонки за ідентифікаторами (без відстеження, без видалених); відсутні в словнику не повертаються.</summary>
    /// <param name="ids">Колонки.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyDictionary<int, ColumnDef>> FindColumnsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// Чинні прив'язки таблиці з кодом і місяцем колонки та сутністю й полем мапінгу — ОДИН запит (без N+1), за
    /// колонкою й рядком.
    /// </summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CellBindingRow>> ListActiveAsync(int tableDefId, CancellationToken ct);

    /// <summary>Одна прив'язка з тими самими даними, що й у переліку; немає — <c>null</c>.</summary>
    /// <param name="id">Прив'язка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CellBindingRow?> FindRowAsync(int id, CancellationToken ct);

    /// <summary>Прив'язка для зміни (відстежувана); немає — <c>null</c>.</summary>
    /// <param name="id">Прив'язка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CellSourceBinding?> FindAsync(int id, CancellationToken ct);

    /// <summary>Колонки з цього переліку, у яких комірку рядка вже займає ЧИННА прив'язка.</summary>
    /// <param name="columnDefIds">Колонки.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> TakenColumnsAsync(IReadOnlyCollection<int> columnDefIds, string rowKey, CancellationToken ct);

    /// <summary>
    /// Колонки з цього переліку, у яких комірку рядка вже адресує мапінг поля (<c>ext.EntityFieldMap</c> з
    /// <c>TargetColumnDefId</c> і <c>TargetRowKey</c>, будь-який стан — пауза теж адресує).
    /// </summary>
    /// <param name="columnDefIds">Колонки.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<int>> LegacyMappedColumnsAsync(IReadOnlyCollection<int> columnDefIds, string rowKey, CancellationToken ct);

    /// <summary>Мапінг пари (сутність, поле) — <c>UQ_EntityFieldMap</c>; немає — <c>null</c>. Без відстеження.</summary>
    /// <param name="sourceEntityId">Сутність джерела.</param>
    /// <param name="sourceField">Поле.</param>
    /// <param name="ct">Скасування.</param>
    public Task<EntityFieldMap?> FindFieldMapAsync(int sourceEntityId, string sourceField, CancellationToken ct);

    /// <summary>
    /// Заводить прив'язки одним збереженням (EF пакує вставки). Програш гонки на <c>UQ_CellSourceBinding_Cell</c> — та
    /// сама відмова <c>409 bindingCellTaken</c>, що й у перевірки обробника.
    /// </summary>
    /// <param name="bindings">Нові прив'язки.</param>
    /// <param name="ct">Скасування.</param>
    public Task AddRangeAsync(IReadOnlyList<CellSourceBinding> bindings, CancellationToken ct);

    /// <summary>Зберігає зміни відстежуваної прив'язки.</summary>
    /// <param name="ct">Скасування.</param>
    public Task SaveAsync(CancellationToken ct);

    /// <summary>
    /// Пояс проєкту з найменшим Id, у документах якого таблиця вже є (екземпляр таблиці); жоден — <c>null</c>.
    /// </summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> ProjectTimeZoneOfTableAsync(int tableDefId, CancellationToken ct);

    /// <summary>
    /// Чи є в шаблоні таблиці рядок з цим ключем (<c>cfg.RowDef</c>, не видалений) — один запит.
    /// </summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> TemplateRowExistsAsync(int tableDefId, string rowKey, CancellationToken ct);

    /// <summary>
    /// Різні пари «пояс, стан» проєктів установки — для поясу майданчика
    /// (<see cref="Ecr.Application.Security.RoleValidityCalendar.SiteZoneOf"/>).
    /// </summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<(string Zone, ProjectStatus Status)>> ProjectZonesAsync(CancellationToken ct);

    /// <summary>
    /// Знімає (<c>IsActive = 0</c>) чинні прив'язки версії, чия комірка зникла зі структури: аркуш, таблиця чи колонка
    /// м'яко видалені, або рядка з цим <c>RowKey</c> (не видаленого) у таблиці немає. ОДИН <c>UPDATE</c> на версію.
    /// </summary>
    /// <remarks>
    /// ✎ D-603: кличуть обробники видалення структури чернетки (аркуш, таблиця, колонка, рядок) у своїй транзакції після
    /// збереження. ⛔ Конвенція — ЗНЯТТЯ, а не відмова (на відміну від прив'язок до дозволів, <c>PermitSheetBindingGuard</c>):
    /// прив'язка — налаштування комірки, яку щойно свідомо прибрали; документів на чернетці немає, значень на її
    /// прив'язках теж, тож зняття нічого не втрачає, а відмова змушувала б спершу знімати прив'язки вручну. Узгоджено з
    /// клоном, що не переносить прив'язку на видалену ціль (<c>TemplateVersionStore.CopyCellBindingsAsync</c>), і з
    /// <c>cfg.CalculationBinding</c>/<c>cfg.MonthInputAlias</c>, які клон теж пропускає. Колонку в обчислювану не
    /// перетворити (тип колонки незмінний — <c>columnDataTypeImmutable</c>), тож цей випадок окремо не потрібен.
    /// </remarks>
    /// <param name="templateVersionId">Версія.</param>
    /// <param name="at">Коли (UTC).</param>
    /// <param name="ct">Скасування.</param>
    /// <returns>Скільки прив'язок знято.</returns>
    public Task<int> DeactivateDetachedAsync(int templateVersionId, DateTime at, CancellationToken ct);
}

/// <summary>Прив'язка з тим, що потрібно відповіді: код і місяць колонки, сутність, поле й стан мапінгу.</summary>
/// <param name="Binding">Прив'язка (без відстеження).</param>
/// <param name="ColumnCode">Код колонки.</param>
/// <param name="MonthNumber">Місяць колонки.</param>
/// <param name="SourceEntityId">Сутність джерела мапінгу.</param>
/// <param name="SourceField">Поле мапінгу.</param>
/// <param name="FieldMapIsActive">Чи мапінг збирає (не на паузі).</param>
public sealed record CellBindingRow(
    CellSourceBinding Binding,
    string ColumnCode,
    byte? MonthNumber,
    int SourceEntityId,
    string SourceField,
    bool FieldMapIsActive);
