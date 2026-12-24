// src/Ecr.Infrastructure/Persistence/HeldStepCarryOver.cs
using System.Text.Json;
using Ecr.Application.Calculations;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-year-result-held-binding: a number that stays because an approved month shows it is written into every new run, and the run that
/// worked it out is removed. Its calculation step goes along, so the origin of the approved number stays readable.
/// </summary>
internal static class HeldStepCarryOver
{
    /// <summary>Copies the steps of the held numbers from the present runs into the new one; inside the transaction of the switch.</summary>
    /// <param name="db">Context.</param>
    /// <param name="runId">New run, its results are written.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="presentRunIds">The runs that are the present ones until the switch.</param>
    /// <param name="held">Held results.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// One command for all rows and columns. The step of a result names it (<c>ResultId</c>); the same result in the new run is found by
    /// table, row, version, output and substance. A methodology that keeps no steps has none to copy. The list names the versions of the
    /// numbers that stay: another methodology of the table may have the same output code, and its steps are those of the new run.
    /// </remarks>
    public static Task<int> CopyAsync(
        EcrDbContext db, long runId, long documentId, int period, IReadOnlyCollection<long> presentRunIds,
        IReadOnlyCollection<HeldYearResults> held, CancellationToken ct)
    {
        var runs = JsonSerializer.Serialize(presentRunIds);
        var outputs = JsonSerializer.Serialize(held
            .SelectMany(h => h.Kept
                .Where(k => h.Columns.ContainsKey(k.Value.OutputCode))
                .Select(k => new { t = h.TableInstanceId, v = k.Value.MethodologyVersionId, o = k.Value.OutputCode.ToUpperInvariant() }))
            .Distinct());
        var free = JsonSerializer.Serialize(held
            .SelectMany(h => h.FreeRows.Select(row => new { t = h.TableInstanceId, r = row }))
            .Distinct());
        return db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO calc.CalculationStep
                   (PeriodKey, Id, CalculationRunId, ResultId, StepOrder, StepCode, Expression, Value, TraceJson, TraceJsonGz, MaskedZero,
                    DocumentId, SourceRowKey, SubstanceEntryId, TableInstanceId)
            SELECT s.PeriodKey, NEXT VALUE FOR calc.CalculationResultSeq OVER (ORDER BY s.Id), {runId}, n.Id, s.StepOrder, s.StepCode,
                   s.Expression, s.Value, s.TraceJson, s.TraceJsonGz, s.MaskedZero, s.DocumentId, s.SourceRowKey, s.SubstanceEntryId,
                   s.TableInstanceId
            FROM   calc.CalculationStep AS s
            JOIN   calc.CalculationResult AS r ON r.PeriodKey = s.PeriodKey AND r.Id = s.ResultId
            JOIN   calc.CalculationResult AS n
              ON   n.PeriodKey = r.PeriodKey AND n.CalculationRunId = {runId} AND n.DocumentId = r.DocumentId
             AND   n.TableInstanceId = r.TableInstanceId AND n.MethodologyVersionId = r.MethodologyVersionId AND n.OutputCode = r.OutputCode
             AND   (n.SourceRowKey = r.SourceRowKey OR (n.SourceRowKey IS NULL AND r.SourceRowKey IS NULL))
             AND   (n.SubstanceEntryId = r.SubstanceEntryId OR (n.SubstanceEntryId IS NULL AND r.SubstanceEntryId IS NULL))
            WHERE  s.PeriodKey = {period} AND s.DocumentId = {documentId}
              AND  s.CalculationRunId IN (SELECT CAST(o.[value] AS bigint) FROM OPENJSON({runs}) AS o)
              AND  EXISTS (SELECT 1 FROM OPENJSON({outputs}) WITH (t bigint, v int, o nvarchar(64)) AS h
                           WHERE h.t = r.TableInstanceId AND h.v = r.MethodologyVersionId AND h.o = UPPER(r.OutputCode))
              AND  NOT EXISTS (SELECT 1 FROM OPENJSON({free}) WITH (t bigint, r nvarchar(100)) AS f
                               WHERE f.t = r.TableInstanceId AND f.r = r.SourceRowKey);
            """,
            ct);
    }
}
