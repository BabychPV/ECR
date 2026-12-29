// src/Ecr.Infrastructure/Persistence/CalculationResultStore.WithoutInstance.cs
using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// The numbers of an approved sheet that were calculated before the results kept their table instance. The page shows such a number in the row with its key
/// where the instance has none of its own, so it is carried over the same way, and from then on it has its instance.
/// </content>
public sealed partial class CalculationResultStore
{
    /// <summary>Results without an instance, once for each of the instances that shows them.</summary>
    /// <remarks>
    /// Not kept apart by methodology: a key that stands in two tables gives its number to both, and the page takes those of its bindings. An instance with
    /// a number of its own for the row and output shows that one.
    /// </remarks>
    private const string WithoutInstanceFrom = """
          FROM calc.CalculationResult AS r
         CROSS JOIN OPENJSON(@instances) WITH (Id bigint '$') AS ti
          JOIN doc.TableRow AS tr ON tr.PeriodKey = r.PeriodKey AND tr.TableInstanceId = ti.Id AND tr.RowKey = r.SourceRowKey
         WHERE r.PeriodKey = @period AND r.DocumentId = @document AND r.TableInstanceId IS NULL
           AND r.CalculationRunId IN (SELECT CAST(o.[value] AS bigint) FROM OPENJSON(@runs) AS o)
           AND r.MethodologyVersionId IN (SELECT CAST(v.[value] AS int) FROM OPENJSON(@versions) AS v)
           AND NOT EXISTS (SELECT 1 FROM calc.CalculationResult AS own
                            WHERE own.PeriodKey = r.PeriodKey AND own.DocumentId = r.DocumentId AND own.CalculationRunId = r.CalculationRunId
                              AND own.MethodologyVersionId = r.MethodologyVersionId AND own.TableInstanceId = ti.Id
                              AND own.SourceRowKey = r.SourceRowKey AND own.OutputCode = r.OutputCode)
        OPTION (LOOP JOIN);
        """;

    private const string CountWithoutInstanceSql = $"""
        SELECT COUNT(*) AS [Value]
        {WithoutInstanceFrom}
        """;

    private const string CopyWithoutInstanceSql = $"""
        INSERT INTO calc.CalculationResult
               (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, OutputCode, Value, UnitId, SubstanceEntryId, Kind,
                TableInstanceId)
        SELECT r.PeriodKey, @firstId - 1 + ROW_NUMBER() OVER (ORDER BY r.Id, ti.Id), @run, r.MethodologyVersionId, r.DocumentId, r.SourceRowKey,
               r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.Kind, ti.Id
        {WithoutInstanceFrom}
        """;

    private async Task<int> CountWithoutInstanceAsync(Func<SqlParameter[]> source, CancellationToken ct)
        => (await db.Database.SqlQueryRaw<int>(CountWithoutInstanceSql, [.. source()]).ToListAsync(ct).ConfigureAwait(false)).Single();

    private Task<int> CopyWithoutInstanceAsync(Func<SqlParameter[]> source, long calculationRunId, long firstId, CancellationToken ct)
        => db.Database.ExecuteSqlRawAsync(
            CopyWithoutInstanceSql, [.. source(), new SqlParameter("@run", calculationRunId), new SqlParameter("@firstId", firstId)], ct);

    /// <summary>The parameters of <see cref="WithoutInstanceFrom"/>, new ones for each command.</summary>
    private static SqlParameter[] WithoutInstanceSource(
        int periodKey, long documentId, List<long> runs, List<int> versions, List<long> instances)
    {
        static SqlParameter Json(string name, string value) => new(name, SqlDbType.NVarChar, -1) { Value = value };
        return
        [
            new SqlParameter("@period", periodKey), new SqlParameter("@document", documentId), Json("@runs", JsonSerializer.Serialize(runs)),
            Json("@versions", JsonSerializer.Serialize(versions)), Json("@instances", JsonSerializer.Serialize(instances)),
        ];
    }
}
