using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Ecr.Application.Documents.Paging;

/// <summary>
/// doc-server-paging (PR 1): the grid order of a table instance's live rows and its <c>rowsetToken</c>.
/// </summary>
/// <remarks>
/// The order is the one the slice has always used: <c>RowDef.Ordinal</c> from the metadata snapshot (a row without a
/// template row goes last), then <c>TableRow.Id</c>. It is rebuilt from the index-only read of all live rows
/// (<c>IX_TableRow_Live</c>: Id + RowKey) on every page request: O(rows) in memory, a fixed number of SQL commands.
/// The token is a hash of the ordered row ids: the same set in the same order gives the same token, any insert,
/// delete or reorder gives another one, so a page fetched with a stale token is flagged <c>rowsetChanged</c>.
/// </remarks>
public static class TableRowOrder
{
    /// <summary>One live row in grid order.</summary>
    /// <param name="RowKey">Row key.</param>
    /// <param name="Id"><c>TableRow.Id</c>.</param>
    /// <param name="Order">Grid order key.</param>
    public readonly record struct Entry(string RowKey, long Id, TableSliceCursor.Key Order);

    /// <summary>All live rows in grid order.</summary>
    /// <param name="rowIds">Live rows: row key to row id.</param>
    /// <param name="table">Table structure from the metadata snapshot.</param>
    /// <returns>The rows, ordered.</returns>
    public static List<Entry> Of(
        IReadOnlyDictionary<string, long> rowIds, Domain.Entities.Configuration.TableDef table)
    {
        ArgumentNullException.ThrowIfNull(rowIds);
        ArgumentNullException.ThrowIfNull(table);

        var ordinals = table.Rows.Where(r => !r.IsDeleted)
            .GroupBy(r => r.RowKeyValue, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Ordinal, StringComparer.Ordinal);

        var ordered = rowIds
            .Select(kv => new Entry(kv.Key, kv.Value, new TableSliceCursor.Key(
                ordinals.TryGetValue(kv.Key, out var o) ? o : int.MaxValue, kv.Value)))
            .ToList();
        ordered.Sort((a, b) => a.Order.CompareTo(b.Order));
        return ordered;
    }

    /// <summary>The <c>rowsetToken</c> of an ordered row list: base64url of the first 16 bytes of SHA-256 over the ids.</summary>
    /// <param name="ordered">Rows in grid order (<see cref="Of"/>).</param>
    /// <returns>An opaque token of 22 characters.</returns>
    public static string Token(IReadOnlyList<Entry> ordered)
    {
        ArgumentNullException.ThrowIfNull(ordered);

        var buffer = new byte[ordered.Count * sizeof(long)];
        for (var i = 0; i < ordered.Count; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(i * sizeof(long)), ordered[i].Id);
        }

        var hash = SHA256.HashData(buffer);
        return Convert.ToBase64String(hash, 0, 16).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }
}
