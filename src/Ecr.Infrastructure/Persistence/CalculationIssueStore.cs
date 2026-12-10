// src/Ecr.Infrastructure/Persistence/CalculationIssueStore.cs
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Реалізація <see cref="ICalculationIssueStore"/> над <see cref="EcrDbContext"/> (AN-69).</summary>
/// <remarks>
/// ⛔ Заміна — «видалити попередні рядки проходу, додати поточні»: таблиця тримає лише останній стан (рішення людини
/// 28.10). Видалення виконується одразу (у транзакції викликача), нові рядки лише додаються в контекст — їх
/// зберігає викликач тим самим <c>SaveChanges</c>, що й перемикання актуальності прогону.
/// </remarks>
public sealed class CalculationIssueStore(EcrDbContext db, IClock clock) : ICalculationIssueStore
{
    /// <inheritdoc />
    public async Task<int> ReplaceAsync(
        long calculationRunId,
        IReadOnlyCollection<long> evaluatedTableInstanceIds,
        IReadOnlyCollection<CalculationIssueInput> issues,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(evaluatedTableInstanceIds);
        ArgumentNullException.ThrowIfNull(issues);

        // Період — ключ проходу; прогін без періоду (рік без екземплярів) нічого не перераховував.
        var run = await db.CalculationRuns
            .AsNoTracking()
            .Where(r => r.Id == calculationRunId)
            .Select(r => new { Period = r.PeriodKey ?? 0, r.DocumentId })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        var period = run?.Period ?? 0;
        if (period == 0)
        {
            return 0;
        }

        // AN-160: самолікування - проблеми таблиць без жодної активної прив'язки методики (прив'язки зняли, а прохід цю
        // таблицю вже не відвідує) прибираються на кожному проході того самого документа й періоду.
        _ = await DeleteForUnboundTablesAsync(run!.DocumentId, period, null, ct).ConfigureAwait(false);

        if (evaluatedTableInstanceIds.Count == 0)
        {
            return 0;
        }

        var ids = evaluatedTableInstanceIds.Distinct().ToList();
        var instances = await db.TableInstances
            .AsNoTracking()
            .Where(t => t.PeriodKeyValue == period && ids.Contains(t.Id))
            .Select(t => new { t.Id, t.DocumentId, t.TableDefId, t.SheetCopyId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // 1. Попередні проблеми цих (документ × таблиця × копія) - геть, навіть якщо поточних немає.
        foreach (var scope in instances.GroupBy(i => (i.DocumentId, i.SheetCopyId)))
        {
            var documentId = scope.Key.DocumentId;
            var copyId = scope.Key.SheetCopyId;
            var tableDefIds = scope.Select(i => i.TableDefId).Distinct().ToList();

            await (copyId is { } copy
                    ? db.CalculationIssues.Where(x => x.DocumentId == documentId && x.PeriodKey == period
                        && x.SheetCopyId == copy && x.TableDefId != null && tableDefIds.Contains(x.TableDefId.Value))
                    : db.CalculationIssues.Where(x => x.DocumentId == documentId && x.PeriodKey == period
                        && x.SheetCopyId == null && x.TableDefId != null && tableDefIds.Contains(x.TableDefId.Value)))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        // 2. Поточні - до стелі на таблицю, за номером рядка.
        var byInstance = instances.ToDictionary(i => i.Id);
        var now = clock.UtcNow;
        var dropped = 0;
        foreach (var table in issues.Where(i => byInstance.ContainsKey(i.TableInstanceId)).GroupBy(i => i.TableInstanceId))
        {
            var instance = byInstance[table.Key];
            // B66: підсумок RowInactive (один на таблицю) — поза стелею: відсікти його рядками з меншими номерами означало б
            // знову мовчати про причину нуля.
            var summaries = table.Where(i => i.Kind == ICalculationIssueStore.RowInactive).ToList();
            var ordered = table.Where(i => i.Kind != ICalculationIssueStore.RowInactive).OrderBy(i => i.RowNumber).ToList();
            dropped += Math.Max(0, ordered.Count - ICalculationIssueStore.MaxPerTable);

            foreach (var issue in summaries.Concat(ordered.Take(ICalculationIssueStore.MaxPerTable)))
            {
                db.CalculationIssues.Add(new CalculationIssue(
                    instance.DocumentId, period, instance.TableDefId, instance.SheetCopyId,
                    issue.RowKey, issue.RowNumber, issue.MethodologyId, calculationRunId, now, issue.Kind,
                    issue.StepCode, issue.ErrorCode, issue.AffectedCount));
            }
        }

        return dropped;
    }

    /// <inheritdoc />
    public async Task<int> DeleteForUnboundTablesAsync(
        long? documentId, int? periodKey, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        if (tableDefIds is { Count: 0 })
        {
            return 0;
        }

        // Набір - один ExecuteDelete з NOT EXISTS по активних прив'язках; історії й аудиту тут немає (лише поточні рядки).
        var query = db.CalculationIssues
            .Where(i => !db.CalculationBindings.Any(b => b.TableDefId == i.TableDefId && b.IsActive));
        if (documentId is { } doc)
        {
            query = query.Where(i => i.DocumentId == doc);
        }

        if (periodKey is { } period)
        {
            query = query.Where(i => i.PeriodKey == period);
        }

        if (tableDefIds is not null)
        {
            var ids = tableDefIds.Distinct().ToList();
            query = query.Where(i => i.TableDefId != null && ids.Contains(i.TableDefId.Value));
        }

        return await query.ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Скільки ключів в одному <c>IN</c> (стеля параметрів SQL Server — 2100).</summary>
    private const int CarryOverChunkSize = 1_000;

    /// <inheritdoc />
    /// <remarks>
    /// ⚠ Спершу ключі проблем (читання без замків під RCSI, seek <c>IX_CalculationIssue_Run</c>), далі UPDATE лише за
    /// ключами: ціль UPDATE під RCSI читається замками, і предикат прогону з <c>EXISTS</c> по екземплярах міг би пройти й
    /// чужі рядки під замком перемикання іншого документа (той самий клас 1205, що й у <c>SwitchCurrentRunAsync</c>).
    /// </remarks>
    public async Task<int> CarryOverAsync(
        long calculationRunId, IReadOnlyCollection<long> supersededRunIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(supersededRunIds);
        var runIds = supersededRunIds.Where(id => id != calculationRunId).Distinct().ToList();
        if (runIds.Count == 0)
        {
            return 0;
        }

        var carried = new List<long>();
        foreach (var chunk in runIds.Chunk(CarryOverChunkSize))
        {
            carried.AddRange(await db.CalculationIssues
                .AsNoTracking()
                .Where(i => chunk.Contains(i.CalculationRunId)
                            && db.TableInstances.Any(t => t.DocumentId == i.DocumentId
                                                          && t.TableDefId == i.TableDefId
                                                          && t.PeriodKeyValue == i.PeriodKey
                                                          && (t.SheetCopyId == i.SheetCopyId
                                                              || (t.SheetCopyId == null && i.SheetCopyId == null))))
                .Select(i => i.Id)
                .ToListAsync(ct)
                .ConfigureAwait(false));
        }

        var total = 0;
        foreach (var chunk in carried.Chunk(CarryOverChunkSize))
        {
            total += await db.CalculationIssues
                .Where(i => chunk.Contains(i.Id))
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.CalculationRunId, calculationRunId), ct)
                .ConfigureAwait(false);
        }

        return total;
    }

    /// <inheritdoc />
    /// <remarks>
    /// ✎ b29 required-inputs-server (P-1202-REQUIRED-SUBMITTED-NO-MARKS): «бракує входів» (<c>MissingInputs</c>, Warn) аркуша,
    /// ПОДАНОГО чи ЗАТВЕРДЖЕНОГО за цей період, не віддається — рівно за станом <c>wf.ApprovalState</c> цього ж аркуша й копії.
    /// Рядок у базі лишається: повернення в чернетку (чи відхилення) повертає його. Один фільтр на читання для будь-якої
    /// розкладки (місячний шаблон і річна — де кожен місяць читається окремо за своїм періодом).
    /// </remarks>
    public async Task<IReadOnlyList<CalculationIssueRow>> ListAsync(
        long documentId, int periodKey, long? sheetCopyId, CancellationToken ct)
        => await (
                from i in db.CalculationIssues.AsNoTracking()
                where i.DocumentId == documentId && i.PeriodKey == periodKey && i.SheetCopyId == sheetCopyId
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals (int?)t.Id
                where i.Kind != ICalculationIssueStore.MissingInputs
                      || !db.ApprovalStates.Any(a => a.DocumentId == documentId && a.PeriodKey == periodKey
                                                     && a.SheetDefId == t.SheetDefId && a.SheetCopyId == sheetCopyId
                                                     && (a.Status == DocumentStatus.Submitted || a.Status == DocumentStatus.Approved))
                join m in db.Methodologies.AsNoTracking() on i.MethodologyId equals (int?)m.Id into methods
                from m in methods.DefaultIfEmpty()
                orderby t.Id, i.RowNumber
                select new CalculationIssueRow(
                    t.Id, t.Code, i.SheetCopyId, i.RowNumber, i.RowKey, i.Kind,
                    m == null ? null : m.Code, i.DetectedAt, i.MethodologyId, i.StepCode, i.ErrorCode, i.AffectedCount,
                    i.CalculationRunId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

    /// <inheritdoc />
    /// <remarks>
    /// ⚡ b31 issues-sql: той самий запит і фільтр «поданий/затверджений аркуш не віддає MissingInputs» (за періодом КОЖНОГО
    /// рядка), але на всі періоди разом; порядок у періоді — той самий (таблиця, номер рядка).
    /// </remarks>
    public async Task<IReadOnlyDictionary<int, IReadOnlyList<CalculationIssueRow>>> ListForPeriodsAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, long? sheetCopyId, CancellationToken ct)
    {
        var keys = periodKeys.Distinct().ToList();
        var result = keys.ToDictionary(k => k, _ => (IReadOnlyList<CalculationIssueRow>)[]);
        if (keys.Count == 0)
        {
            return result;
        }

        var rows = await (
                from i in db.CalculationIssues.AsNoTracking()
                where i.DocumentId == documentId && keys.Contains(i.PeriodKey) && i.SheetCopyId == sheetCopyId
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals (int?)t.Id
                where i.Kind != ICalculationIssueStore.MissingInputs
                      || !db.ApprovalStates.Any(a => a.DocumentId == documentId && a.PeriodKey == i.PeriodKey
                                                     && a.SheetDefId == t.SheetDefId && a.SheetCopyId == sheetCopyId
                                                     && (a.Status == DocumentStatus.Submitted || a.Status == DocumentStatus.Approved))
                join m in db.Methodologies.AsNoTracking() on i.MethodologyId equals (int?)m.Id into methods
                from m in methods.DefaultIfEmpty()
                orderby i.PeriodKey, t.Id, i.RowNumber
                select new
                {
                    i.PeriodKey,
                    Row = new CalculationIssueRow(
                        t.Id, t.Code, i.SheetCopyId, i.RowNumber, i.RowKey, i.Kind,
                        m == null ? null : m.Code, i.DetectedAt, i.MethodologyId, i.StepCode, i.ErrorCode, i.AffectedCount,
                        i.CalculationRunId),
                })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var group in rows.GroupBy(r => r.PeriodKey))
        {
            result[group.Key] = [.. group.Select(r => r.Row)];
        }

        return result;
    }
}
