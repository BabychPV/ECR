using System.Globalization;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.TestKit;

/// <summary>The pages a call reads, without those the server reads to compile it.</summary>
/// <remarks>
/// The counter of the session holds both, and a plan is compiled again whenever the server had to drop it: about 455 pages more for one question about a
/// document, also right after a call that was to warm it up. So the call is made several times and the smallest number counts: a compile is in one of
/// them, a slow statement is slow in all.
/// <para>For a call that writes, or remembers its answer, it does not fit: use <see cref="PlanRecorder"/> and <see cref="PlanStep"/>.</para>
/// </remarks>
public static class PagesOf
{
    /// <summary>The smallest number of pages of several calls.</summary>
    /// <param name="db">Context the call reads through; what it reads on other connections is not counted.</param>
    /// <param name="call">The call: the same question each time, asked of the database each time.</param>
    /// <param name="calls">How often it is made.</param>
    /// <returns>The pages, and the answer of the last call.</returns>
    public static async Task<(long Pages, T Answer)> SmallestAsync<T>(DbContext db, Func<Task<T>> call, int calls = 4)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentOutOfRangeException.ThrowIfLessThan(calls, 2);
        await db.Database.OpenConnectionAsync().ConfigureAwait(false);
        try
        {
            var pages = new long[calls];
            T answer = default!;
            for (var i = 0; i < calls; i++)
            {
                var before = await SoFarAsync(db).ConfigureAwait(false);
                answer = await call().ConfigureAwait(false);
                pages[i] = await SoFarAsync(db).ConfigureAwait(false) - before;
            }

            if (pages[0] > 0 && pages.Contains(0))
            {
                throw new InvalidOperationException(string.Create(
                    CultureInfo.InvariantCulture,
                    $"A later call read nothing ({string.Join(", ", pages)} pages): it remembers its answer. Count the steps of its plans: PlanRecorder, PlanStep."));
            }

            return (pages.Min(), answer);
        }
        finally
        {
            await db.Database.CloseConnectionAsync().ConfigureAwait(false);
        }
    }

    /// <summary>The question itself reads no page, and no interceptor of the context sees it.</summary>
    private static async Task<long> SoFarAsync(DbContext db)
    {
        await using var command = new SqlCommand(
            "SELECT logical_reads FROM sys.dm_exec_sessions WHERE session_id = @@SPID",
            (SqlConnection)db.Database.GetDbConnection(),
            (SqlTransaction?)db.Database.CurrentTransaction?.GetDbTransaction());
        return Convert.ToInt64(await command.ExecuteScalarAsync().ConfigureAwait(false), CultureInfo.InvariantCulture);
    }
}
