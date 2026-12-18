// src/Ecr.Infrastructure/Persistence/CalculationRowStatusStore.cs
using System.Text.Json;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="ICalculationRowStatusStore"/> over <c>calc.CalculationRowStatus</c> (R3 F2, AC-8/AC-9).</summary>
/// <remarks>
/// ⛔ Cost: the rows of a run go in set-based INSERT … SELECT from a JSON parameter in the switch transaction (never row by
/// row; ✎ CALC-ENGINE-PERF step 2 — not SqlBulkCopy, see <see cref="BulkInsertAsync"/>); carry-over is one set-based UPDATE
/// per superseded run. No triggers or audit on the table.
/// </remarks>
public sealed class CalculationRowStatusStore(EcrDbContext db) : ICalculationRowStatusStore
{
    /// <inheritdoc />
    public async Task<(int Written, int Carried)> WriteAsync(
        long calculationRunId,
        IReadOnlyCollection<RowStatusInput> rows,
        IReadOnlyCollection<long> evaluatedTableInstanceIds,
        IReadOnlyCollection<long> supersededRunIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        ArgumentNullException.ThrowIfNull(evaluatedTableInstanceIds);
        ArgumentNullException.ThrowIfNull(supersededRunIds);

        var period = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.Id == calculationRunId)
            .Select(r => r.PeriodKey)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (period is not { } periodKey || periodKey == 0)
        {
            // A run without a period (year without instances) evaluated no rows — nothing to store, as for issues.
            return (0, 0);
        }

        // One row per (instance, row, methodology): two bindings of one methodology on a table count the row once,
        // and «counted» wins over «excluded» (the row was calculated by that methodology).
        var distinct = rows
            .GroupBy(r => (r.TableInstanceId, r.RowKey, r.MethodologyId))
            .Select(g => g.OrderBy(r => r.Reason).First())
            .ToList();

        // A repeated switch of the same run is idempotent (as for issues): its own rows of these tables are replaced.
        foreach (var chunk in evaluatedTableInstanceIds.Concat(distinct.Select(r => r.TableInstanceId)).Distinct().Chunk(1_000))
        {
            await db.CalculationRowStatuses
                .Where(s => s.CalculationRunId == calculationRunId && chunk.Contains(s.TableInstanceId))
                .ExecuteDeleteAsync(ct)
                .ConfigureAwait(false);
        }

        var written = 0;
        if (distinct.Count > 0)
        {
            if (db.Database.IsSqlServer() && db.Database.CurrentTransaction is not null)
            {
                await BulkInsertAsync(calculationRunId, periodKey, distinct, ct).ConfigureAwait(false);
            }
            else
            {
                db.CalculationRowStatuses.AddRange(distinct.Select(r => new CalculationRowStatus(
                    calculationRunId, r.TableInstanceId, r.RowKey, r.MethodologyId, r.DocumentId, periodKey, r.Reason)));
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            written = distinct.Count;
        }

        // ⛔ Carried: only tables this run did not evaluate, that are still in the document, and only (table, methodology) pairs
        // that are still bound — a status of a methodology nobody counts any more must not live on (cf. CalculationIssueStore).
        // One statement for all superseded runs; the newest one wins a key (PK).
        var carried = 0;
        var superseded = supersededRunIds.Where(id => id != calculationRunId).Distinct().ToList();
        if (superseded.Count > 0)
        {
            var evaluated = JsonSerializer.Serialize(evaluatedTableInstanceIds.Distinct());
            var old = JsonSerializer.Serialize(superseded);
            carried = await db.Database.ExecuteSqlAsync(
                    $"""
                    WITH c AS
                    (
                        SELECT s.CalculationRunId,
                               ROW_NUMBER() OVER (PARTITION BY s.TableInstanceId, s.RowKey, s.MethodologyId
                                                  ORDER BY s.CalculationRunId DESC) AS n
                        FROM   calc.CalculationRowStatus AS s
                        JOIN   doc.TableInstance AS t ON t.PeriodKey = s.PeriodKey AND t.Id = s.TableInstanceId
                        WHERE  s.CalculationRunId IN (SELECT CAST(o.[value] AS bigint) FROM OPENJSON({old}) AS o)
                          AND  s.TableInstanceId NOT IN (SELECT CAST(v.[value] AS bigint) FROM OPENJSON({evaluated}) AS v)
                          AND  EXISTS (SELECT 1 FROM cfg.CalculationBinding AS b
                                       WHERE b.TableDefId = t.TableDefId AND b.MethodologyId = s.MethodologyId AND b.IsActive = 1)
                          AND  NOT EXISTS (SELECT 1 FROM calc.CalculationRowStatus AS x
                                           WHERE x.CalculationRunId = {calculationRunId} AND x.TableInstanceId = s.TableInstanceId
                                             AND x.RowKey = s.RowKey AND x.MethodologyId = s.MethodologyId)
                    )
                    UPDATE c SET CalculationRunId = {calculationRunId} WHERE n = 1;
                    """,
                    ct)
                .ConfigureAwait(false);
        }

        return (written, carried);
    }

    /// <inheritdoc />
    public Task<int> DeleteUnboundAsync(int tableDefId, int methodologyId, CancellationToken ct)
        => db.Database.ExecuteSqlAsync(
            $"""
            DELETE s
            FROM   calc.CalculationRun AS run
            JOIN   calc.CalculationRowStatus AS s ON s.CalculationRunId = run.Id
            JOIN   doc.TableInstance AS t ON t.PeriodKey = s.PeriodKey AND t.Id = s.TableInstanceId
            WHERE  run.Status = N'Current' AND s.MethodologyId = {methodologyId} AND t.TableDefId = {tableDefId}
              AND  NOT EXISTS (SELECT 1 FROM cfg.CalculationBinding AS b
                               WHERE b.TableDefId = {tableDefId} AND b.MethodologyId = {methodologyId} AND b.IsActive = 1);
            """,
            ct);

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowStatusRow>> ReadCurrentAsync(
        long documentId, int periodKey, long? tableInstanceId, string? rowKey, CancellationToken ct)
    {
        var projectId = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId).Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (projectId is null)
        {
            return [];
        }

        // Same «what is current» as results: the document's own current run wins over the project run.
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.Status == CalculationRun.CurrentStatus && r.PeriodKey == periodKey
                        && (r.DocumentId == documentId || (r.DocumentId == null && r.ProjectId == projectId)))
            .Select(r => new { r.Id, r.DocumentId })
            .ToListAsync(ct).ConfigureAwait(false);
        var own = runs.Where(r => r.DocumentId == documentId).Select(r => r.Id).ToList();
        var runIds = own.Count > 0 ? own : runs.Select(r => r.Id).ToList();
        if (runIds.Count == 0)
        {
            return [];
        }

        var query = db.CalculationRowStatuses.AsNoTracking()
            .Where(s => runIds.Contains(s.CalculationRunId));
        if (tableInstanceId is { } instance)
        {
            // ⛔ A year document shows the ANCHOR instance in every month, while a month's run stores rows under that month's
            // own instance: the address is «same document, table and sheet copy in the asked period».
            query = query.Where(s => db.TableInstances.Any(own =>
                own.PeriodKeyValue == periodKey && own.Id == s.TableInstanceId && own.DocumentId == documentId
                && db.TableInstances.Any(shown =>
                    shown.Id == instance && shown.DocumentId == documentId && shown.TableDefId == own.TableDefId
                    && (shown.SheetCopyId == own.SheetCopyId || (shown.SheetCopyId == null && own.SheetCopyId == null)))));
        }

        if (rowKey is not null)
        {
            query = query.Where(s => s.RowKey == rowKey);
        }

        return await (
                from s in query
                where s.DocumentId == documentId
                join m in db.Methodologies.AsNoTracking() on s.MethodologyId equals m.Id
                orderby s.TableInstanceId, s.RowKey, m.Code
                select new RowStatusRow(s.TableInstanceId, s.RowKey, s.MethodologyId, m.Code, s.Reason, s.CalculationRunId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RowStatusYearLine>> ReadYearAsync(long documentId, int year, CancellationToken ct)
    {
        var projectId = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId).Select(d => (int?)d.ProjectId)
            .FirstOrDefaultAsync(ct).ConfigureAwait(false);
        if (projectId is null)
        {
            return [];
        }

        int from = (year * 100) + 1, to = (year * 100) + 12;
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.Status == CalculationRun.CurrentStatus && r.PeriodKey >= from && r.PeriodKey <= to
                        && (r.DocumentId == documentId || (r.DocumentId == null && r.ProjectId == projectId)))
            .Select(r => new { r.Id, r.DocumentId, r.PeriodKey })
            .ToListAsync(ct).ConfigureAwait(false);

        // Per month: the document's own current run wins over the project run (as ReadCurrentAsync).
        var runIds = runs
            .GroupBy(r => r.PeriodKey)
            .SelectMany(g => g.Any(r => r.DocumentId == documentId) ? g.Where(r => r.DocumentId == documentId) : g)
            .Select(r => r.Id)
            .ToList();
        if (runIds.Count == 0)
        {
            return [];
        }

        var ids = JsonSerializer.Serialize(runIds);
        var raw = await db.Database
            .SqlQuery<YearRaw>($"""
                SELECT s.PeriodKey, ti.TableDefId, ti.SheetCopyId, sd.TemplateVersionId, sd.Id AS SheetDefId, sd.Code AS SheetCode, td.Code AS TableCode, s.RowKey,
                       m.Code AS MethodologyCode, s.Reason
                FROM   calc.CalculationRowStatus AS s
                JOIN   doc.TableInstance AS ti ON ti.PeriodKey = s.PeriodKey AND ti.Id = s.TableInstanceId
                JOIN   cfg.TableDef      AS td ON td.Id = ti.TableDefId
                JOIN   cfg.SheetDef      AS sd ON sd.Id = td.SheetDefId
                JOIN   calc.Methodology  AS m  ON m.Id = s.MethodologyId
                where  s.CalculationRunId IN (SELECT CAST([value] AS bigint) FROM OPENJSON({ids}))
                  AND  s.DocumentId = {documentId}
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return [.. raw
            .OrderBy(r => r.SheetCode, StringComparer.Ordinal).ThenBy(r => r.TableCode, StringComparer.Ordinal)
            .ThenBy(r => r.SheetCopyId).ThenBy(r => r.RowKey, StringComparer.Ordinal).ThenBy(r => r.PeriodKey)
            .ThenBy(r => r.MethodologyCode, StringComparer.Ordinal)
            .Select(r => new RowStatusYearLine(
                r.PeriodKey, r.TableDefId, r.SheetCopyId, r.SheetCode, r.TableCode, r.RowKey, r.MethodologyCode,
                (RowCalculationReason)r.Reason, r.TemplateVersionId, r.SheetDefId))];
    }

    /// <summary>Raw row of <see cref="ReadYearAsync"/>.</summary>
    internal sealed class YearRaw
    {
        public int PeriodKey { get; set; }
        public int TableDefId { get; set; }
        public long? SheetCopyId { get; set; }
        public int TemplateVersionId { get; set; }
        public int SheetDefId { get; set; }
        public string SheetCode { get; set; } = "";
        public string TableCode { get; set; } = "";
        public string RowKey { get; set; } = "";
        public string MethodologyCode { get; set; } = "";
        public byte Reason { get; set; }
    }

    /// <summary>Рядків в одному операторі вставки статусів (JSON-параметр, без межі 2 100 параметрів).</summary>
    internal const int InsertChunkRows = 5_000;

    /// <summary>
    /// ✎ CALC-ENGINE-PERF 18.12 (крок 2): статуси рядків — <c>INSERT … SELECT</c> з JSON-параметра, а не <c>SqlBulkCopy</c>.
    /// </summary>
    /// <remarks>
    /// ⛔ <c>insert bulk</c> з <c>CheckConstraints</c> перевіряв <c>FK_CRowStatus_Run</c> злиттям зі сканом
    /// <c>PK_CalculationRun</c>: під RCSI така перевірка бере S-блокування й на ЧУЖИХ рядках прогонів, а кожна транзакція
    /// завершення тримає X на своєму рядку <c>calc.CalculationRun</c> (перемикання актуальності). Дві одночасні
    /// транзакції завершення чекали одна одну — аудит 18.12, сценарій A3: 42 взаємоблокування на 250 прогонів, 60/60 графів
    /// саме тут. Тепер прогін у вставці — один параметр, перевірка FK — пошук одного ключа (власного рядка, X якого тримає
    /// ця ж транзакція), <c>LOOP JOIN</c> не дає оптимізатору вибрати скан навіть на великих пачках.
    /// </remarks>
    private async Task BulkInsertAsync(long runId, int periodKey, List<RowStatusInput> rows, CancellationToken ct)
    {
        foreach (var chunk in rows.Chunk(InsertChunkRows))
        {
            var json = JsonSerializer.Serialize(chunk.Select(r => new RowJson(r.TableInstanceId, r.RowKey, r.MethodologyId, r.DocumentId, (byte)r.Reason)));
            await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO calc.CalculationRowStatus (CalculationRunId, TableInstanceId, RowKey, MethodologyId, DocumentId, PeriodKey, Reason)
                    SELECT {runId}, j.i, j.k, j.m, j.d, {periodKey}, j.r
                    FROM   OPENJSON({json}) WITH (i bigint '$.i', k nvarchar(100) '$.k', m int '$.m', d bigint '$.d', r tinyint '$.r') AS j
                    OPTION (LOOP JOIN);
                    """,
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>Рядок статусу в JSON-параметрі вставки (короткі імена — менший параметр).</summary>
    private sealed record RowJson(
        [property: System.Text.Json.Serialization.JsonPropertyName("i")] long TableInstanceId,
        [property: System.Text.Json.Serialization.JsonPropertyName("k")] string RowKey,
        [property: System.Text.Json.Serialization.JsonPropertyName("m")] int MethodologyId,
        [property: System.Text.Json.Serialization.JsonPropertyName("d")] long DocumentId,
        [property: System.Text.Json.Serialization.JsonPropertyName("r")] byte Reason);
}
