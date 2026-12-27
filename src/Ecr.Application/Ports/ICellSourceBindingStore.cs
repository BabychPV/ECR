// src/Ecr.Application/Ports/ICellSourceBindingStore.cs
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Entities.External;
using Ecr.Domain.Enums;

namespace Ecr.Application.Ports;

/// <summary>
/// ✎ D-603: store of bindings of a monthly column cell to PI (<c>ext.CellSourceBinding</c>) for the configuration API.
/// </summary>
/// <remarks>
/// ⚠ Bindings are template-level: records are tiny (up to 12 per row), so writing uses plain EF. Reads are untracked
/// and one query per table (<c>IX_CellSourceBinding_Table</c>): the slice and the sync will read through the same index.
/// </remarks>
public interface ICellSourceBindingStore
{
    /// <summary>Таблиця шаблону (без відстеження); видалена чи відсутня — <c>null</c>.</summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="ct">Скасування.</param>
    public Task<TableDef?> FindTableAsync(int tableDefId, CancellationToken ct);

    /// <summary>Columns by identifiers (untracked, without deleted); missing ones are not returned in the dictionary.</summary>
    /// <param name="ids">Columns.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<IReadOnlyDictionary<int, ColumnDef>> FindColumnsAsync(IReadOnlyCollection<int> ids, CancellationToken ct);

    /// <summary>
    /// Active bindings of a table with the column code and month and the mapping entity and field — ONE query (no N+1), ordered by
    /// column and row.
    /// </summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<CellBindingRow>> ListActiveAsync(int tableDefId, CancellationToken ct);

    /// <summary>Одна прив'язка з тими самими даними, що й у переліку; немає — <c>null</c>.</summary>
    /// <param name="id">Прив'язка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<CellBindingRow?> FindRowAsync(int id, CancellationToken ct);

    /// <summary>Binding for modification (tracked); none — <c>null</c>.</summary>
    /// <param name="id">Binding.</param>
    /// <param name="ct">Cancellation.</param>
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

    /// <summary>Mapping of a (entity, field) pair — <c>UQ_EntityFieldMap</c>; none — <c>null</c>. Untracked.</summary>
    /// <param name="sourceEntityId">Source entity.</param>
    /// <param name="sourceField">Field.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<EntityFieldMap?> FindFieldMapAsync(int sourceEntityId, string sourceField, CancellationToken ct);

    /// <summary>
    /// Creates bindings with one save (EF batches the inserts). Losing the race on <c>UQ_CellSourceBinding_Cell</c> gives the
    /// same <c>409 bindingCellTaken</c> refusal as the handler's check.
    /// </summary>
    /// <param name="bindings">New bindings.</param>
    /// <param name="ct">Cancellation.</param>
    public Task AddRangeAsync(IReadOnlyList<CellSourceBinding> bindings, CancellationToken ct);

    /// <summary>Saves changes to a tracked binding.</summary>
    /// <param name="ct">Cancellation.</param>
    public Task SaveAsync(CancellationToken ct);

    /// <summary>
    /// Time zone of the project with the smallest Id in whose documents the table already exists (a table instance); none — <c>null</c>.
    /// </summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="ct">Скасування.</param>
    public Task<string?> ProjectTimeZoneOfTableAsync(int tableDefId, CancellationToken ct);

    /// <summary>
    /// Whether the template table has a row with this key (<c>cfg.RowDef</c>, not deleted) — one query.
    /// </summary>
    /// <param name="tableDefId">Таблиця.</param>
    /// <param name="rowKey">Ключ рядка.</param>
    /// <param name="ct">Скасування.</param>
    public Task<bool> TemplateRowExistsAsync(int tableDefId, string rowKey, CancellationToken ct);

    /// <summary>Unit of a template row (<c>cfg.RowDef.UnitId</c>); <c>null</c> - the row has none. One query.</summary>
    /// <param name="tableDefId">Table of the template.</param>
    /// <param name="rowKey">Row key.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<int?> FindRowUnitIdAsync(int tableDefId, string rowKey, CancellationToken ct);

    /// <summary>Whether a mapping fills cells through active bindings. One query.</summary>
    /// <param name="fieldMapId">Mapping of the field.</param>
    /// <param name="ct">Cancellation.</param>
    public Task<bool> FieldMapHasBindingsAsync(int fieldMapId, CancellationToken ct);

    /// <summary>
    /// Різні пари «пояс, стан» проєктів установки — для поясу майданчика
    /// (<see cref="Ecr.Application.Security.RoleValidityCalendar.SiteZoneOf"/>).
    /// </summary>
    /// <param name="ct">Скасування.</param>
    public Task<IReadOnlyList<(string Zone, ProjectStatus Status)>> ProjectZonesAsync(CancellationToken ct);

    /// <summary>
    /// Deactivates (<c>IsActive = 0</c>) active bindings of a version whose cell disappeared from the structure: the sheet, table or column
    /// were soft-deleted, or there is no (non-deleted) row with this <c>RowKey</c> in the table. ONE <c>UPDATE</c> per version.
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
