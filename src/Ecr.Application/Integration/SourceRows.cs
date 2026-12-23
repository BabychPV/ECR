using System.Data.Common;

namespace Ecr.Application.Integration;

/// <summary>Rows of an external source, for every adapter that reads through a <see cref="DbDataReader"/>.</summary>
public static class SourceRows
{
    /// <summary>
    /// The next row. "No more rows" of a cancelled read is an error, not the end: a driver may end the rows of a cancelled command
    /// quietly, and a part of a table would be taken for the whole one - missing events would be deleted here.
    /// </summary>
    /// <param name="reader">Result of the source.</param>
    /// <param name="ct">Cancellation of the read.</param>
    /// <returns><c>false</c> - all rows have been read.</returns>
    /// <exception cref="OperationCanceledException">The read was cancelled.</exception>
    public static async Task<bool> ReadRowAsync(this DbDataReader reader, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);

        var more = await reader.ReadAsync(ct).ConfigureAwait(false);
        if (!more)
        {
            ct.ThrowIfCancellationRequested();
        }

        return more;
    }
}
