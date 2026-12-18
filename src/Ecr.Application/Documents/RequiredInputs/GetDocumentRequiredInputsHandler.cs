// src/Ecr.Application/Documents/RequiredInputs/GetDocumentRequiredInputsHandler.cs
using Ecr.Application.Common;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Application.Documents.RequiredInputs;

/// <summary>
/// ✎ perf-missing-inputs-panel: <c>GET /documents/{id}/required-inputs?periodKey=</c> — порожні обов'язкові входи методологій
/// УСІХ видимих таблиць документа за період одним запитом (панель «бракує даних», лічильник «Submit», F8).
/// </summary>
/// <remarks>
/// ⛔ Ціна не росте з кількістю таблиць і рядків (1000 одночасних користувачів): екземпляри — одним запитом, план — пакетом
/// на версію шаблону (<see cref="RequiredInputsScanner.PlanManyAsync"/>: прив'язки одним зверненням, методології спільні),
/// рядки й зрізи таблиць з планом — двома пакетними запитами; оцінка — у пам'яті тим самим сканером, що й таблиця
/// (<see cref="RequiredInputsScanner.Scan(RequiredInputPlan, TableDef, IReadOnlyDictionary{int, ColumnDef}, IReadOnlyList{CellRecord}, IReadOnlyDictionary{string, long}, string?)"/>).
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
    RequiredInputsScanner scanner)
{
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
        var readable = (await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false)).InPeriod(period);
        var instances = (await rowStore.GetTableInstancesAsync(documentId, period, ct).ConfigureAwait(false))
            .Where(i => readable.CanReadTable(i.TableDefId))
            .ToList();
        if (instances.Count == 0)
        {
            return new DocumentRequiredInputsDto(periodKey, []);
        }

        // План — пакетом на версію шаблону (у документі за період версія, як правило, одна).
        var planned = new List<(TableInstanceRef Instance, TableDef Table, TemplateVersionSnapshot Snapshot, RequiredInputPlan Plan)>();
        var empty = new List<long>();
        foreach (var byVersion in instances.GroupBy(i => i.TemplateVersionId))
        {
            var snapshot = await metadata.GetAsync(byVersion.Key, ct).ConfigureAwait(false);
            var tablesById = snapshot.Sheets.SelectMany(s => s.Tables).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.First());
            var versionTables = byVersion.Select(i => tablesById.GetValueOrDefault(i.TableDefId)).OfType<TableDef>().Distinct().ToList();
            var plans = await scanner
                .PlanManyAsync(documentId, periodKey, byVersion.Key, versionTables, ct, snapshot)
                .ConfigureAwait(false);
            foreach (var instance in byVersion)
            {
                if (plans.TryGetValue(instance.TableDefId, out var plan))
                {
                    planned.Add((instance, tablesById[instance.TableDefId], snapshot, plan));
                }
                else
                {
                    empty.Add(instance.TableInstanceId);
                }
            }
        }

        // Рядки й зрізи — лише таблиць з планом, двома пакетними запитами (логічний зріз, як у сітці, Q-17).
        var ids = planned.Select(p => p.Instance.TableInstanceId).ToList();
        IReadOnlyDictionary<long, IReadOnlyList<CellRecord>> cells = ids.Count == 0
            ? new Dictionary<long, IReadOnlyList<CellRecord>>()
            : await cellStore.ReadSlicesAsync(ids, period, ct).ConfigureAwait(false);
        IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> rows = ids.Count == 0
            ? new Dictionary<long, IReadOnlyDictionary<string, long>>()
            : await rowStore.GetRowIdsBatchAsync(ids, period, ct).ConfigureAwait(false);

        var byInstance = new Dictionary<long, RequiredInputsDto>();
        foreach (var (instance, table, snapshot, plan) in planned)
        {
            var id = instance.TableInstanceId;
            var scanned = RequiredInputsScanner.Scan(
                plan, table, snapshot.ColumnsById,
                cells.GetValueOrDefault(id) ?? [],
                rows.GetValueOrDefault(id) ?? new Dictionary<string, long>(StringComparer.Ordinal),
                currentUser.Language);
            byInstance[id] = GetRequiredInputsHandler.ToDto(id, scanned, plan, table, readable);
        }

        foreach (var id in empty)
        {
            byInstance[id] = new RequiredInputsDto(id, [], 0, Truncated: false);
        }

        // Порядок — як екземпляри документа (оригінали першими, далі копії).
        return new DocumentRequiredInputsDto(periodKey, [.. instances.Select(i => byInstance[i.TableInstanceId])]);
    }
}

/// <summary>✎ perf-missing-inputs-panel: порожні обов'язкові входи всіх видимих таблиць документа за період.</summary>
/// <param name="PeriodKey">Період.</param>
/// <param name="Tables">Перелік кожної видимої таблиці (і без знахідок — тоді <c>Cells</c> порожній).</param>
public sealed record DocumentRequiredInputsDto(int PeriodKey, IReadOnlyList<RequiredInputsDto> Tables);
