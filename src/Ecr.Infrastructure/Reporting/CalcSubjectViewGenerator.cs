// src/Ecr.Infrastructure/Reporting/CalcSubjectViewGenerator.cs
using System.Data;
using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Reporting;

/// <summary>
/// ✎ calc-pi-2b (AC-4): викликає <c>rpt.usp_GenerateCalcSubjectViews</c> і читає <c>rpt.v_CalcSubjectRow</c> для кроку «Дозвіл»
/// ланцюга потоку. DDL робить процедура від імені власника (D-66); службі — EXECUTE (<c>ServiceAccountGrants</c>).
/// </summary>
public sealed class CalcSubjectViewGenerator(EcrDbContext db) : ICalcSubjectViewGenerator
{
    /// <summary>Стеля команди генерації, секунди.</summary>
    public const int CommandTimeoutSeconds = 120;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectViewResult>> GenerateAsync(int? calcSubjectId, CancellationToken ct)
    {
        var connection = (SqlConnection)db.Database.GetDbConnection();
        var opened = connection.State != ConnectionState.Open;
        if (opened)
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }

        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "rpt.usp_GenerateCalcSubjectViews";
            command.CommandType = CommandType.StoredProcedure;
            command.CommandTimeout = CommandTimeoutSeconds;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction() as SqlTransaction;
            command.Parameters.Add(new SqlParameter("@CalcSubjectId", SqlDbType.Int) { Value = (object?)calcSubjectId ?? DBNull.Value });
            var results = new List<CalcSubjectViewResult>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                results.Add(new CalcSubjectViewResult(
                    reader.IsDBNull(0) ? null : reader.GetInt32(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3)));
            }

            return results;
        }
        finally
        {
            if (opened)
            {
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public async Task<string?> ExistingViewAsync(int calcSubjectId, CancellationToken ct)
        => (await db.Database
                .SqlQuery<string>($"""
                    SELECT v.name AS Value
                      FROM sys.views AS v
                      JOIN calc.CalcSubject AS s ON v.name = rpt.fn_SafeViewName(N'cs_' + s.Code)
                     WHERE v.schema_id = SCHEMA_ID(N'rpt') AND s.Id = {calcSubjectId}
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .FirstOrDefault();

    /// <inheritdoc />
    public async Task<IReadOnlyList<CalcSubjectPermitCount>> PermitCountsAsync(int calcSubjectId, CancellationToken ct)
        => await db.Database
            .SqlQuery<CalcSubjectPermitCount>($"""
                SELECT r.PermitFlagField,
                       SUM(CASE WHEN r.PermitUnknown = 0 THEN 1 ELSE 0 END) AS Matched,
                       SUM(CASE WHEN r.PermitUnknown = 1 THEN 1 ELSE 0 END) AS Unknown
                  FROM rpt.v_CalcSubjectRow AS r
                 WHERE r.CalcSubjectId = {calcSubjectId}
                 GROUP BY r.PermitFlagField
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
}
