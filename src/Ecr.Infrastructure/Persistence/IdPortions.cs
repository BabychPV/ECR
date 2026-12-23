using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>Reads by a list of ids that may be long.</summary>
/// <remarks>
/// ⛔ A list of some thousand ids in one <c>Contains</c> goes to the server as JSON; the server expects fifty ids in it and may
/// unpack the whole list again for every row of the table: 10,001 ids against 10,001 rows did not end in 30 seconds. A portion
/// is a plain list of parameters, so every one is read by the key. Up to <see cref="Size"/> ids it is one command, as before.
/// </remarks>
internal static class IdPortions
{
    /// <summary>Ids in one command; below the 2,100 parameters a command can have.</summary>
    internal const int Size = 1_000;

    /// <summary>The rows of all portions, in the order of the ids and, inside a portion, of the query.</summary>
    /// <param name="ids">Ids, each once.</param>
    /// <param name="query">The query for one portion; it must filter by the ids it is given.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<List<TRow>> ReadAsync<TId, TRow>(
        IEnumerable<TId> ids, Func<List<TId>, IQueryable<TRow>> query, CancellationToken ct)
    {
        var rows = new List<TRow>();
        foreach (var portion in ids.Chunk(Size))
        {
            rows.AddRange(await query([.. portion]).ToListAsync(ct).ConfigureAwait(false));
        }

        return rows;
    }
}
