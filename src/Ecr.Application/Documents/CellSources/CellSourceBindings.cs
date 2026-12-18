using Ecr.Domain.Entities.External;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents.CellSources;

/// <summary>✎ D-603: діюча прив'язка комірки до PI — те, що з неї потрібно доступу, запису й зрізу.</summary>
/// <param name="Id">Ідентифікатор прив'язки (<c>ext.CellSourceBinding.Id</c>).</param>
/// <param name="TableDefId">Таблиця шаблону.</param>
/// <param name="ColumnDefId">Місячна колонка.</param>
/// <param name="RowKey">Ключ рядка.</param>
/// <param name="Aggregation">Згортка.</param>
/// <param name="IsStep">Ступінчаста інтерполяція.</param>
/// <param name="Window">Вікно комірки.</param>
/// <param name="AllowManualOverride">Чи прив'язка ЗАРАЗ дозволяє ручне значення.</param>
public sealed record CellSourceBindingFact(
    int Id,
    int TableDefId,
    int ColumnDefId,
    string RowKey,
    AggregationKind Aggregation,
    bool IsStep,
    CellWindowSpec Window,
    bool AllowManualOverride);

/// <summary>
/// ✎ D-603: діючі прив'язки комірок до PI однієї версії шаблону, згруповані за таблицею. Незмінні за побудовою — значення
/// спільне між запитами (кеш похідних версії, <c>IMetadataCache.GetDerivedAsync</c>).
/// </summary>
public sealed class CellSourceBindingSet
{
    private static readonly IReadOnlyDictionary<(string RowKey, int ColumnDefId), CellSourceBindingFact> NoCells =
        new Dictionary<(string, int), CellSourceBindingFact>();

    /// <summary>Прив'язок у версії немає (більшість версій).</summary>
    public static readonly CellSourceBindingSet None = new([]);

    private readonly Dictionary<int, IReadOnlyDictionary<(string RowKey, int ColumnDefId), CellSourceBindingFact>> _byTable;

    /// <summary>Будує набір із діючих прив'язок версії.</summary>
    /// <param name="bindings">Діючі прив'язки (<c>IsActive = 1</c>).</param>
    public CellSourceBindingSet(IEnumerable<CellSourceBindingFact> bindings)
    {
        ArgumentNullException.ThrowIfNull(bindings);

        _byTable = bindings
            .GroupBy(b => b.TableDefId)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyDictionary<(string, int), CellSourceBindingFact>)g
                    .GroupBy(b => (b.RowKey, b.ColumnDefId))
                    .ToDictionary(c => c.Key, c => c.First()));
    }

    /// <summary>Чи є в таблиці хоч одна діюча прив'язка (без цього зріз і доступ не платять нічого).</summary>
    public bool HasAny(int tableDefId) => _byTable.ContainsKey(tableDefId);

    /// <summary>Прив'язки таблиці: <c>(RowKey, ColumnDefId)</c> → прив'язка; порожньо — немає.</summary>
    public IReadOnlyDictionary<(string RowKey, int ColumnDefId), CellSourceBindingFact> ForTable(int tableDefId)
        => _byTable.TryGetValue(tableDefId, out var cells) ? cells : NoCells;
}

/// <summary>✎ D-603: останнє згорнуте значення PI комірки (<c>ext.CellSourceValue</c>) в екземплярі таблиці за період.</summary>
/// <param name="BindingId">Прив'язка.</param>
/// <param name="Value">Значення; <c>null</c> — точок у вікні не було.</param>
/// <param name="PercentGood">Покриття, %.</param>
/// <param name="WindowStartUtc">Початок вікна (UTC, включно).</param>
/// <param name="WindowEndUtc">Кінець вікна (UTC, виключно).</param>
/// <param name="FoldedAt">Коли згорнуто (UTC).</param>
public sealed record CellSourceValueFact(
    int BindingId,
    decimal? Value,
    decimal? PercentGood,
    DateTime WindowStartUtc,
    DateTime WindowEndUtc,
    DateTime FoldedAt);
