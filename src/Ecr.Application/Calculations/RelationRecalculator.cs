// src/Ecr.Application/Calculations/RelationRecalculator.cs
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Ecr.Application.Templates;
using Ecr.Application.Validation;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Microsoft.Extensions.Logging;

namespace Ecr.Application.Calculations;

/// <summary>Активний зв'язок Rollup зі схемами, розібраними заздалегідь.</summary>
/// <param name="Code">Код зв'язку.</param>
/// <param name="SourceTableDefId">Таблиця-джерело.</param>
/// <param name="TargetTableDefId">Таблиця-приймач.</param>
/// <param name="Match">Зіставлення рядків.</param>
/// <param name="Rollup">Налаштування Rollup.</param>
/// <param name="TargetScale">Scale колонки приймача.</param>
public sealed record RollupRelation(
    string Code, int SourceTableDefId, int TargetTableDefId,
    RelationMatchSpec Match, RollupSpec Rollup, byte? TargetScale);

/// <summary>Запис у комірку приймача від зв'язку.</summary>
/// <param name="RelationCode">Код зв'язку.</param>
/// <param name="TargetTableDefId">Таблиця-приймач.</param>
/// <param name="Write">Що записати.</param>
public sealed record RelationWrite(string RelationCode, int TargetTableDefId, RollupWrite Write);

/// <summary>Вхід хука зв'язків у перерахунок.</summary>
/// <param name="Snapshot">Знімок структури версії.</param>
/// <param name="TemplateVersionId">Версія шаблону.</param>
/// <param name="PeriodKey">Період прогону.</param>
/// <param name="Instances">Екземпляри таблиць документа за період (уже прочитані).</param>
/// <param name="RowIdsByInstance">Рядки екземплярів: ключ рядка → id (уже прочитані).</param>
/// <param name="Pending">Результати формул цього прогону, іще не записані: адреса → запис (Rollup іде ПІСЛЯ формул).</param>
public sealed record RelationRunInput(
    TemplateVersionSnapshot Snapshot, int TemplateVersionId, PeriodKey PeriodKey,
    IReadOnlyList<TableInstanceRef> Instances,
    IReadOnlyDictionary<long, IReadOnlyDictionary<string, long>> RowIdsByInstance,
    IReadOnlyDictionary<CellAddress, CellRecord> Pending)
{
    /// <summary>F216: what the cells of approved sheets would be today. They are not written, so only a target that is not written either reads them.</summary>
    public IReadOnlyDictionary<CellAddress, CellRecord> PendingApproved { get; init; } = new Dictionary<CellAddress, CellRecord>();

    /// <summary>Whether a column of a table is of an approved sheet and is not written; <c>null</c> - none is.</summary>
    public Func<int, int, bool>? Keeps { get; init; }

    /// <summary>F13: rows added after the approval of their sheet (<c>LateRowRule</c>): no sum takes them; as targets they get their own numbers.</summary>
    public IReadOnlySet<long> LateRows { get; init; } = new HashSet<long>();
}

/// <summary>Запис Rollup у комірку приймача (рівень комірки, готовий для <c>byInstance</c> перерахунку).</summary>
/// <param name="TargetInstanceId">Екземпляр таблиці-приймача.</param>
/// <param name="Record">Комірка й значення.</param>
/// <param name="Unchanged">
/// Значення збігається зі збереженим у базі: запису не потрібно, а раніше накопичений запис формули в цю
/// комірку знімається.
/// </param>
/// <param name="Rollup">What the number is made of; <c>null</c> - not told.</param>
public sealed record RelationCellWrite(long TargetInstanceId, CellRecord Record, bool Unchanged, RollupRelation? Rollup = null)
{
    /// <summary>The cell has a stored number. The recalculation itself may not have read it: no formula has to read the cell.</summary>
    public bool HadNumber { get; init; }
}

/// <summary>
/// ТОЧКА ІНТЕГРАЦІЇ зв'язків у перерахунок документа (D-230): <c>RecalculationService.RunAsync</c> кличе її
/// після циклу формул і до формування пакета запису.
/// </summary>
public interface IRelationRecalculator
{
    /// <summary>Обчислює записи приймачів для зв'язків Rollup (чиста функція над уже завантаженими рядками).</summary>
    /// <param name="relations">Активні зв'язки Rollup (порожній список — одразу порожній результат).</param>
    /// <param name="rowsByTable">Рядки таблиць документа: <c>TableDefId</c> → рядки.</param>
    /// <returns>Записи; один прохід (ланцюжки Rollup → Rollup не підтримуються).</returns>
    public IReadOnlyList<RelationWrite> ComputeRollups(
        IReadOnlyList<RollupRelation> relations,
        IReadOnlyDictionary<int, IReadOnlyList<RelationRow>> rowsByTable);

    /// <summary>
    /// Хук перерахунку: активні Rollup версії → записи в комірки приймачів. Читає зв'язки й зрізи
    /// джерела/приймача ЛИШЕ коли <c>Snapshot.HasActiveRollupOrCheck</c>; без прапора — порожньо й без
    /// жодного звернення до бази.
    /// </summary>
    /// <param name="input">Знімок, екземпляри документо-періоду, їхні рядки й іще не записані результати формул.</param>
    /// <param name="ct">Токен скасування.</param>
    /// <returns>Записи для <c>byInstance</c> (той самий шлях запису, що й результати формул).</returns>
    public Task<IReadOnlyList<RelationCellWrite>> ComputeForDocumentAsync(RelationRunInput input, CancellationToken ct);
}

/// <summary>Реалізація за замовчуванням: <see cref="RollupEvaluator"/> по кожному зв'язку.</summary>
/// <remarks>
/// Параметри конструктора необов'язкові: чиста частина (<see cref="ComputeRollups"/>) не потребує бази, а
/// <see cref="ComputeForDocumentAsync"/> без них нічого не робить.
/// </remarks>
public sealed partial class RelationRecalculator(
    ITemplateVersionStore? store = null,
    ICellStore? cellStore = null,
    ILogger<RelationRecalculator>? logger = null,
    ColumnDefaultValues? defaults = null) : IRelationRecalculator
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<RelationCellWrite>> ComputeForDocumentAsync(RelationRunInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);

        // Без прапора (і без залежностей) — жодного звернення до бази: шлях без Rollup не дорожчає.
        if (!input.Snapshot.HasActiveRollupOrCheck || store is null || cellStore is null)
        {
            return [];
        }

        var columns = input.Snapshot.ColumnsById.Values.Where(c => !c.IsDeleted).ToList();
        var relations = new List<RollupRelation>();
        foreach (var relation in await store.ListTableRelationsAsync(input.TemplateVersionId, ct).ConfigureAwait(false))
        {
            if (!relation.IsActive || relation.RelationKind != TableRelationKind.Rollup)
            {
                continue;
            }

            // Зв'язок із хибною схемою (збережений до перевірки при PUT) мовчки пропускається, а не валить перерахунок.
            var match = RelationSpecParser.ParseMatch(relation.MatchJson);
            var spec = RelationSpecParser.ParseRollup(relation.MapJson);
            if (!match.IsOk || !spec.IsOk)
            {
                continue;
            }

            var target = columns.FirstOrDefault(c => c.TableDefId == relation.TargetTableDefId
                && string.Equals(c.Code, spec.Value!.TargetColumn, StringComparison.Ordinal));
            relations.Add(new RollupRelation(
                relation.Code, relation.SourceTableDefId, relation.TargetTableDefId, match.Value!, spec.Value!, target?.Scale));
        }

        if (relations.Count == 0)
        {
            return [];
        }

        var tableIds = relations.SelectMany(r => new[] { r.SourceTableDefId, r.TargetTableDefId }).ToHashSet();
        var wanted = input.Instances.Where(i => tableIds.Contains(i.TableDefId)).ToList();
        if (wanted.Count == 0)
        {
            return [];
        }

        var slices = await cellStore
            .ReadSlicesAsync([.. wanted.Select(i => i.TableInstanceId)], input.PeriodKey, ct)
            .ConfigureAwait(false);

        var rowsByTable = new Dictionary<int, List<RelationRow>>();
        var rowsOfToday = new Dictionary<int, List<RelationRow>>();
        IReadOnlyDictionary<CellAddress, CellRecord>? today = input.PendingApproved.Count == 0
            ? null
            : input.Pending.Concat(input.PendingApproved).ToDictionary(p => p.Key, p => p.Value);
        var stored = new Dictionary<CellAddress, CellValueData>();
        var instanceOfRow = new Dictionary<(int TableDefId, string RowKey), (long InstanceId, long RowId)>();
        var lateRows = new HashSet<(int TableDefId, string RowKey)>();

        // ✎ C-5 (рішення PO 11.11, 02b §6.3): агрегат Rollup бачить дефолт незаповненої комірки джерела й приймача.
        var defaultSet = defaults is null
            ? ColumnDefaultSet.Empty
            : await defaults.ForVersionAsync(input.TemplateVersionId, ct).ConfigureAwait(false);

        foreach (var instance in wanted)
        {
            var rowIds = input.RowIdsByInstance.TryGetValue(instance.TableInstanceId, out var found)
                ? found
                : new Dictionary<string, long>(StringComparer.Ordinal);
            var rowIdSet = rowIds.Values.ToHashSet();
            var cells = slices.TryGetValue(instance.TableInstanceId, out var sliceCells) ? sliceCells : [];

            foreach (var cell in cells)
            {
                stored[cell.Address] = cell.Value;
            }

            // Значення ПІСЛЯ формул документа: ще не записані результати перекривають збережені.
            void AddRows(Dictionary<int, List<RelationRow>> into, IReadOnlyDictionary<CellAddress, CellRecord> pending)
            {
                IReadOnlyList<CellRecord> effective = cells.Where(c => !pending.ContainsKey(c.Address))
                    .Concat(pending.Values.Where(p => rowIdSet.Contains(p.Address.TableRowId)))
                    .ToList();
                effective = defaultSet.Complete(effective, instance.TableDefId, rowIds, input.PeriodKey);

                if (!into.TryGetValue(instance.TableDefId, out var list))
                {
                    into[instance.TableDefId] = list = [];
                }

                list.AddRange(RelationCheckRunner.BuildRows(input.Snapshot, effective, rowIds));
            }

            AddRows(rowsByTable, input.Pending);
            if (today is not null)
            {
                AddRows(rowsOfToday, today);
            }

            foreach (var (rowKey, rowId) in rowIds)
            {
                instanceOfRow[(instance.TableDefId, rowKey)] = (instance.TableInstanceId, rowId);
                if (input.LateRows.Contains(rowId))
                {
                    lateRows.Add((instance.TableDefId, rowKey));
                }
            }
        }

        IReadOnlyList<RelationWrite> Rollups(IReadOnlyList<RollupRelation> of, Dictionary<int, List<RelationRow>> rows)
            => lateRows.Count == 0
                ? ComputeRollups(of, rows.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<RelationRow>)kv.Value))
                : [.. of.OrderBy(r => r.Code, StringComparer.Ordinal).SelectMany(r => ComputeRollups([r], WithoutLateSources(r, rows)))];

        Dictionary<int, IReadOnlyList<RelationRow>> WithoutLateSources(RollupRelation relation, Dictionary<int, List<RelationRow>> rows)
        {
            var result = rows.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<RelationRow>)kv.Value);
            if (rows.TryGetValue(relation.SourceTableDefId, out var source))
            {
                result[relation.SourceTableDefId] = [.. source.Where(r => !lateRows.Contains((relation.SourceTableDefId, r.RowKey)))];
            }

            return result;
        }

        bool IsKept(RollupRelation relation)
            => input.Keeps is { } keeps
               && columns.Exists(c => c.TableDefId == relation.TargetTableDefId
                                      && string.Equals(c.Code, relation.Rollup.TargetColumn, StringComparison.Ordinal)
                                      && keeps(c.TableDefId, c.Id));

        var writes = today is null
            ? Rollups(relations, rowsByTable)
            : [.. Rollups([.. relations.Where(r => !IsKept(r))], rowsByTable), .. Rollups([.. relations.Where(IsKept)], rowsOfToday)];

        var result = new Dictionary<CellAddress, RelationCellWrite>();
        foreach (var relationWrite in writes)
        {
            var write = relationWrite.Write;
            var column = columns.FirstOrDefault(c => c.TableDefId == relationWrite.TargetTableDefId
                && string.Equals(c.Code, write.TargetColumn, StringComparison.Ordinal));
            if (column is null
                || !instanceOfRow.TryGetValue((relationWrite.TargetTableDefId, write.TargetRowKey), out var where))
            {
                continue;
            }

            var address = new CellAddress(input.PeriodKey, where.RowId, column.Id);
            var data = write.Value is { } number
                ? new CellValueData { ValueNumeric = number, IsCalculated = true }
                : CellValueData.Empty;

            stored.TryGetValue(address, out var current);

            // Порожнє джерело над коміркою, якої немає, нічого не міняє; над заповненою — очищає її.
            var unchanged = write.Value is null
                ? current is null || current.IsEmpty
                : CellValueComparison.AreEqual(current, data);

            result[address] = new RelationCellWrite(
                where.InstanceId, new CellRecord(address, relationWrite.TargetTableDefId, data), unchanged,
                relations.Find(r => r.Code == relationWrite.RelationCode))
            {
                HadNumber = current is { IsEmpty: false },
            };
        }

        return [.. result.Values];
    }

    /// <inheritdoc />
    public IReadOnlyList<RelationWrite> ComputeRollups(
        IReadOnlyList<RollupRelation> relations,
        IReadOnlyDictionary<int, IReadOnlyList<RelationRow>> rowsByTable)
    {
        ArgumentNullException.ThrowIfNull(relations);
        ArgumentNullException.ThrowIfNull(rowsByTable);

        var result = new List<RelationWrite>();
        foreach (var relation in relations.OrderBy(r => r.Code, StringComparer.Ordinal))
        {
            // Таблиці немає в документі (інший аркуш/період) — зв'язок мовчки пропускається: ні
            // джерело, ні приймач вигадувати не можна.
            if (!rowsByTable.TryGetValue(relation.SourceTableDefId, out var source)
                || !rowsByTable.TryGetValue(relation.TargetTableDefId, out var target))
            {
                continue;
            }

            var rollup = RollupEvaluator.Evaluate(relation.Match, relation.Rollup, source, target, relation.TargetScale);
            foreach (var overflow in rollup.Writes.Where(w => w.Overflow))
            {
                // ⚠ Порожній приймач тут — не «даних немає», а переповнення decimal; без журналу це
                // читалося б як брак даних (рев'ю AN-38, P2-1).
                if (logger is not null)
                {
                    LogRollupOverflow(logger, relation.Code, relation.Rollup.Aggregate, overflow.TargetRowKey, overflow.TargetColumn);
                }
            }

            result.AddRange(rollup.Writes.Select(w => new RelationWrite(relation.Code, relation.TargetTableDefId, w)));
        }

        return result;
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Rollup {RelationCode}: агрегат {Aggregate} для рядка {TargetRowKey} колонки {TargetColumn} вийшов за межі decimal; приймач лишено порожнім.")]
    private static partial void LogRollupOverflow(
        ILogger log, string relationCode, RollupAggregate aggregate, string targetRowKey, string targetColumn);
}
