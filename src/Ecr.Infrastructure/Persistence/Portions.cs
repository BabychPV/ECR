using System.Data;
using System.Text.Json;
using Ecr.Domain.Entities.External;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Changes of many rows in portions.</summary>
/// <remarks>
/// F436. A statement that takes about 5,000 locks replaces them with a lock of the whole table, and everybody who writes there waits until the
/// transaction ends. The portions stay in the transaction of the caller, so all of them are saved or none.
/// </remarks>
internal static class Portions
{
    /// <summary>Rows of one statement: well below the threshold.</summary>
    public const int Rows = 2_000;

    private const string TakeOffSql = """
        SET NOCOUNT ON;
        SELECT j.p AS PeriodKey, j.i AS Id INTO #waiting FROM OPENJSON(@records) WITH (p int, i bigint) AS j;
        CREATE TABLE #portion (PeriodKey int NOT NULL, Id bigint NOT NULL);
        WHILE 1 = 1
        BEGIN
            TRUNCATE TABLE #portion;
            DELETE TOP (2000) w OUTPUT deleted.PeriodKey, deleted.Id INTO #portion FROM #waiting AS w;
            IF @@ROWCOUNT = 0 BREAK;
            UPDATE v SET IsCurrent = 0
              FROM #portion AS o
             INNER LOOP JOIN ext.RowWindowValue AS v WITH (FORCESEEK (PK_RowWindowValue (PeriodKey, Id))) ON v.PeriodKey = o.PeriodKey AND v.Id = o.Id
             WHERE v.IsCurrent = 1;
        END;
        """;

    /// <summary>The values of the row windows stop being the current ones.</summary>
    /// <param name="db">Context.</param>
    /// <param name="values">Values; those that are not current are left alone.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>How many there were.</returns>
    public static async Task<int> TakeOffAsync(EcrDbContext db, IQueryable<RowWindowValue> values, CancellationToken ct)
    {
        var keys = await values.AsNoTracking().Where(v => v.IsCurrent).OrderBy(v => v.PeriodKey).ThenBy(v => v.Id)
            .Select(v => new { v.PeriodKey, v.Id }).ToListAsync(ct).ConfigureAwait(false);
        await TakeOffAsync(db, [.. keys.Select(k => (k.PeriodKey, k.Id))], ct).ConfigureAwait(false);
        return keys.Count;
    }

    /// <summary>The same by the keys.</summary>
    /// <param name="db">Context.</param>
    /// <param name="keys">Month and number of each value.</param>
    /// <param name="ct">Cancellation token.</param>
    public static Task TakeOffAsync(EcrDbContext db, IReadOnlyCollection<(int PeriodKey, long Id)> keys, CancellationToken ct)
        => keys.Count == 0
            ? Task.CompletedTask
            : db.Database.ExecuteSqlRawAsync(
                TakeOffSql,
                [new SqlParameter("@records", SqlDbType.NVarChar, -1) { Value = JsonSerializer.Serialize(keys.Select(k => new { p = k.PeriodKey, i = k.Id })) }],
                ct);
}
