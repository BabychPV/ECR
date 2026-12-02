// src/Ecr.Application/Documents/CalculationReasonsReadCache.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// ⚡ b27 (issues-year-batch): читання, спільні для місяців ОДНОГО запиту «проблеми за рік» — рядки й комірки періодів-власників,
/// екземпляри таблиці за рік, скомпільовані правила версій. Місячне читання (<c>year=true</c>) раніше повторювало їх для
/// кожного з 12 місяців: на doc 96 це ~5400 звернень до бази замість сотень.
/// </summary>
/// <remarks>
/// ⛔ Лише дані, не права: кеш нічого не фільтрує — межі читання (<c>CanReadColumn</c>, <c>InPeriod(owner)</c>) застосовує
/// код ДО звернення до кешу й ПІСЛЯ нього, як і раніше; кеш живе одну відповідь (не спільний між запитами, не між
/// користувачами) і викликається послідовно (без паралельних await).
/// </remarks>
internal sealed class CalculationReasonsReadCache
{
    private readonly Dictionary<(long TableInstanceId, int Period), IReadOnlyDictionary<string, long>> rowIds = [];
    private readonly Dictionary<(long DocumentId, int TableDefId, int Year), IReadOnlyList<TableInstanceRef>> instances = [];
    private readonly Dictionary<CellAddress, CellValueData> cells = [];
    private readonly HashSet<CellAddress> requested = [];

    /// <summary>Скомпільовані правила версії методології для версії шаблону (ключ — як у <c>BuildAsync</c>).</summary>
    public Dictionary<(int Version, int TemplateVersion), IReadOnlyList<CompiledMethodologyRule>> Rules { get; } = [];

    /// <summary>Ключі живих рядків екземпляра в періоді (один запит на пару за всю відповідь).</summary>
    public async Task<IReadOnlyDictionary<string, long>> RowIdsAsync(
        IRowStore rowStore, long tableInstanceId, PeriodKey period, CancellationToken ct)
    {
        var key = (tableInstanceId, period.Value);
        if (!rowIds.TryGetValue(key, out var found))
        {
            found = await rowStore.GetRowIdsAsync(tableInstanceId, period, ct).ConfigureAwait(false);
            rowIds[key] = found;
        }

        return found;
    }

    /// <summary>Екземпляри таблиці в місяцях року (один запит на таблицю за всю відповідь).</summary>
    public async Task<IReadOnlyList<TableInstanceRef>> InstancesOfTableInYearAsync(
        IRowStore rowStore, long documentId, int tableDefId, int year, CancellationToken ct)
    {
        var key = (documentId, tableDefId, year);
        if (!instances.TryGetValue(key, out var found))
        {
            found = await rowStore.GetTableInstancesOfTableInYearAsync(documentId, tableDefId, year, ct).ConfigureAwait(false);
            instances[key] = found;
        }

        return found;
    }

    /// <summary>
    /// Комірки за адресами: те, що вже читали, береться з пам'яті; решта — одним пакетним <c>ReadCellsAsync</c>. Немає адреси
    /// у відповіді — «комірки немає» (як у сховища; «порожня» і «немає» різні стани, тут вони теж не склеюються).
    /// </summary>
    public async Task<IReadOnlyDictionary<CellAddress, CellValueData>> ReadCellsAsync(
        ICellStore cellStore, IReadOnlyCollection<CellAddress> addresses, CancellationToken ct)
    {
        var missing = addresses.Where(a => !requested.Contains(a)).Distinct().ToList();
        if (missing.Count > 0)
        {
            var read = await cellStore.ReadCellsAsync(missing, ct).ConfigureAwait(false);
            foreach (var address in missing)
            {
                requested.Add(address);
                if (read.TryGetValue(address, out var value))
                {
                    cells[address] = value;
                }
            }
        }

        var result = new Dictionary<CellAddress, CellValueData>();
        foreach (var address in addresses)
        {
            if (cells.TryGetValue(address, out var value))
            {
                result[address] = value;
            }
        }

        return result;
    }
}
