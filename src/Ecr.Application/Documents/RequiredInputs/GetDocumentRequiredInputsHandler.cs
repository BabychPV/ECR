// src/Ecr.Application/Documents/RequiredInputs/GetDocumentRequiredInputsHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;
using Microsoft.Extensions.Caching.Memory;

namespace Ecr.Application.Documents.RequiredInputs;

/// <summary>
/// ✎ perf-missing-inputs-panel: <c>GET /documents/{id}/required-inputs?periodKey=</c> — порожні обов'язкові входи методологій
/// УСІХ видимих таблиць документа за період одним запитом (панель «бракує даних», лічильник «Submit», F8).
/// </summary>
/// <remarks>
/// ⛔ Ціна не росте з кількістю таблиць і рядків (1000 одночасних користувачів): екземпляри — одним запитом, план — пакетом
/// на версію шаблону (<see cref="RequiredInputsScanner.PlanManyAsync"/>: прив'язки одним зверненням, методології спільні),
/// рядки — одним пакетним запитом, зрізи — лише таблиць, яких немає в спільній з таблицею пам'яті (<see cref="GetRequiredInputsHandler.CacheKey"/>),
/// порціями по <see cref="SliceChunkTables"/>; відповідь — до <see cref="MaxDocumentCells"/> комірок; оцінка — у пам'яті тим самим сканером, що й таблиця
/// (<see cref="RequiredInputsScanner.Scan(RequiredInputPlan, TableDef, IReadOnlyDictionary{int, ColumnDef}, IReadOnlyList{CellRecord}, IReadOnlyDictionary{string, long}, string?, IReadOnlySet{int}?)"/>).
/// До цього клієнт ходив по таблиці (<c>GET …/tables/{id}/required-inputs</c>): doc 96 — ~83 запити на період, 996 на рік.
/// <para>
/// Доступ — як у таблиці: <c>Document.View</c>, документ видимий у періоді (інакше 404); таблиці, яких читач не бачить, —
/// відсутні в переліку; комірки схованих колонок — теж (<see cref="GetRequiredInputsHandler.ToDto"/>).
/// </para>
/// </remarks>
public sealed class GetDocumentRequiredInputsHandler(
    IAccessDecisionService access,
    ICurrentUser currentUser,
    IRowStore rowStore,
    ICellStore cellStore,
    IMetadataCache metadata,
    RequiredInputsScanner scanner,
    // ✎ perf-missing-inputs-panel (огляд L, M2): та сама пам'ять переліків, що й у таблиці; без неї (тести) — щоразу зріз.
    IMemoryCache? memory = null,
    IMonthColumnRouter? monthRouter = null)
{
    /// <summary>Скільки таблиць читається одним запитом зрізу (і тримається в пам'яті разом).</summary>
    public const int SliceChunkTables = 32;

    /// <summary>Стеля комірок у відповіді документа разом (кожна таблиця — ще й до <see cref="GetRequiredInputsHandler.MaxCells"/>).</summary>
    public const int MaxDocumentCells = 20_000;

    /// <summary>Перелік за всіма видимими таблицями документа в періоді.</summary>
    /// <param name="documentId">Документ.</param>
    /// <param name="periodKey">Період (той самий, що в <c>GET …/tables</c>).</param>
    /// <param name="ct">Токен скасування.</param>
    public async Task<DocumentRequiredInputsDto> HandleAsync(long documentId, int periodKey, CancellationToken ct)
    {
        var profile = await PermissionCheck
            .RequireInAnyProjectAsync(access, currentUser, "Document.View", ct)
            .ConfigureAwait(false);
        await DocumentVisibility
            .RequireVisibleInPeriodAsync(access, profile, documentId, periodKey, "Document.View", ct)
            .ConfigureAwait(false);

        var period = new Domain.ValueObjects.PeriodKey(periodKey);
        var readable = await MonthOwnerReadScope
            .InPeriodAsync(
                monthRouter, metadata, documentId, period, await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        var instances = (await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false))
            .Where(i => readable.CanReadTable(i.TableDefId))
            .ToList();
        if (instances.Count == 0)
        {
            return new DocumentRequiredInputsDto(periodKey, []);
        }

        // План — пакетом на версію шаблону (у документі за період версія, як правило, одна).
        var planned = new List<(TableInstanceRef Instance, TableDef Table, TemplateVersionSnapshot Snapshot, RequiredInputPlan Plan)>();
        foreach (var byVersion in instances.GroupBy(i => i.TemplateVersionId))
        {
            var snapshot = await metadata.GetAsync(byVersion.Key, ct).ConfigureAwait(false);
            var tablesById = snapshot.Sheets.SelectMany(s => s.Tables).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
            var versionTables = byVersion
                .Where(i => tablesById.ContainsKey(i.TableDefId))
                .Select(i => (tablesById[i.TableDefId], i.SheetCopyId))
                .ToList();
            var plans = await scanner
                .PlanManyAsync(documentId, periodKey, byVersion.Key, versionTables, ct, snapshot)
                .ConfigureAwait(false);
            foreach (var instance in byVersion)
            {
                if (plans.TryGetValue((instance.TableDefId, instance.SheetCopyId), out var plan))
                {
                    planned.Add((instance, tablesById[instance.TableDefId], snapshot, plan));
                }
            }
        }

        // Рядки (ключі, Id, версії) таблиць з планом — ОДНИМ запитом: з версій — ключ спільної з таблицею пам'яті переліку.
        var ids = planned.Select(p => p.Instance.TableInstanceId).ToList();
        IReadOnlyDictionary<long, IReadOnlyList<RowState>> rowsByInstance = ids.Count == 0
            ? new Dictionary<long, IReadOnlyList<RowState>>()
            : await rowStore.GetRowsBatchAsync(ids, period, ct).ConfigureAwait(false);
        // R4: without the rows added after the approval of the month; their tables do not go by the memory, which knows no approvals.
        // Nor is the month asked for the columns the template got after it.
        var late = await rowStore.GetLateRowIdsAsync(ids, period, Security.LateRowsOf.Month, ct).ConfigureAwait(false);
        var lateColumns = (await rowStore.GetLateColumnsAsync(ids, period, Security.LateRowsOf.Month, ct).ConfigureAwait(false))
            .ToLookup(c => c.TableInstanceId);

        var scannedById = new Dictionary<long, List<Validation.ValidationMessage>>();
        var misses = new List<(TableInstanceRef Instance, TableDef Table, TemplateVersionSnapshot Snapshot, RequiredInputPlan Plan, IReadOnlyList<RowState> Rows, string? Key)>();
        foreach (var (instance, table, snapshot, plan) in planned)
        {
            var id = instance.TableInstanceId;
            var rows = rowsByInstance.GetValueOrDefault(id) ?? [];
            var hasLate = late.Count > 0 && rows.Any(r => late.Contains(r.Id));
            var key = memory is null || hasLate || lateColumns.Contains(id) ? null : GetRequiredInputsHandler.CacheKey(id, rows.Select(r => r.RowVersion), currentUser.Language);
            if (key is not null && memory!.TryGetValue(key, out List<Validation.ValidationMessage>? cached) && cached is not null)
            {
                scannedById[id] = cached;
            }
            else
            {
                misses.Add((instance, table, snapshot, plan, hasLate ? [.. rows.Where(r => !late.Contains(r.Id))] : rows, key));
            }
        }

        // Зрізи — лише таблиць, яких немає в пам'яті (змінились рядки або минув час), порціями по SliceChunkTables: у пам'яті
        // одночасно комірки лише однієї порції, а не всього документа.
        foreach (var chunk in misses.Chunk(SliceChunkTables))
        {
            var cells = await cellStore
                .ReadSlicesAsync([.. chunk.Select(m => m.Instance.TableInstanceId)], period, ct)
                .ConfigureAwait(false);
            foreach (var (instance, table, snapshot, plan, rows, key) in chunk)
            {
                var id = instance.TableInstanceId;
                var rowIds = rows.ToDictionary(r => r.RowKey, r => r.Id, StringComparer.Ordinal);
                var lateCells = Security.LateCells.Of(table, period, [.. lateColumns[id]]);
                var scanned = RequiredInputsScanner.Scan(
                    plan, table, snapshot.ColumnsById,
                    lateCells.Empty(Security.LateRows.Without(cells.GetValueOrDefault(id) ?? [], late), rowIds), rowIds,
                    currentUser.Language, lateCells.LeftOut);
                scannedById[id] = scanned;
                if (key is not null)
                {
                    GetRequiredInputsHandler.Remember(memory!, key, scanned);
                }
            }
        }

        // Порядок — як екземпляри документа (оригінали першими, далі копії); таблиця без плану — порожній перелік.
        var plannedById = planned.ToDictionary(p => p.Instance.TableInstanceId);
        return new DocumentRequiredInputsDto(
            periodKey,
            WithinBudget(
                instances.Select(i => i.TableInstanceId).Select(Func<int, RequiredInputsDto> (id) =>
                    plannedById.TryGetValue(id, out var p)
                        ? maxCells => GetRequiredInputsHandler.ToDto(id, scannedById[id], p.Plan, p.Table, readable, maxCells)
                        : _ => new RequiredInputsDto(id, [], 0, Truncated: false)),
                MaxDocumentCells));
    }

    /// <summary>
    /// Стеля документа: комірок у відповіді не більше <paramref name="budget"/> разом (кожна таблиця — ще й до
    /// <see cref="GetRequiredInputsHandler.MaxCells"/>); таблиця, якій місця не лишилось, — з ознакою <c>Truncated</c> (клієнт уже
    /// читає її як «перевірено не до кінця»), <c>Total</c> — повний.
    /// </summary>
    /// <param name="tables">Відповідь кожної таблиці за її стелею комірок — у порядку документа.</param>
    /// <param name="budget">Стеля документа.</param>
    internal static List<RequiredInputsDto> WithinBudget(IEnumerable<Func<int, RequiredInputsDto>> tables, int budget)
    {
        var result = new List<RequiredInputsDto>();
        var remaining = budget;
        foreach (var table in tables)
        {
            var dto = table(Math.Max(0, Math.Min(GetRequiredInputsHandler.MaxCells, remaining)));
            remaining -= dto.Cells.Count;
            result.Add(dto);
        }

        return result;
    }
}
/// <summary>✎ perf-missing-inputs-panel: порожні обов'язкові входи всіх видимих таблиць документа за період.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Tables">Перелік кожної видимої таблиці (і без знахідок — тоді <c>Cells</c> порожній).</param>
public sealed record DocumentRequiredInputsDto(int PeriodKey, IReadOnlyList<RequiredInputsDto> Tables);
