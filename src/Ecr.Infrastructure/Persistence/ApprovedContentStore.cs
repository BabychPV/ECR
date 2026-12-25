// src/Ecr.Infrastructure/Persistence/ApprovedContentStore.cs
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IApprovedContentStore"/> over <see cref="EcrDbContext"/>.</summary>
/// <param name="db">Context.</param>
public sealed class ApprovedContentStore(EcrDbContext db) : IApprovedContentStore
{
    /// <summary>The same for a sheet whose document has no approved month in the year yet, or a sheet copy: the active bindings alone.</summary>
    /// <param name="sheetDefId">The approved sheet.</param>
    /// <param name="ct">Cancellation token.</param>
    public Task<ApprovedContent> CaptureAsync(int sheetDefId, CancellationToken ct) => CaptureAsync(sheetDefId, 0, 0, null, ct);

    /// <inheritdoc />
    public async Task<ApprovedContent> CaptureAsync(
        int sheetDefId, long documentId, int periodKey, long? sheetCopyId, CancellationToken ct)
    {
        // Outside a transaction the range lock would end with its statement, and the set would outlive a refused approval.
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The content of an approval is stored only inside the transaction of the approval.");
        }

        var rows = await db.Database
            .SqlQueryRaw<ApprovedContent>(
                ApprovedBindingSetSql.Capture,
                new SqlParameter("@sheetDefId", sheetDefId),
                new SqlParameter("@documentId", sheetCopyId is null ? documentId : 0L),
                new SqlParameter("@year", periodKey / 100))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows.Single();
    }

    /// <inheritdoc />
    public async Task<int> CountMissingAsync(CancellationToken ct)
        => (await db.Database.SqlQueryRaw<int>(ApprovedBindingSetSql.CountMissing).ToListAsync(ct).ConfigureAwait(false)).Single();

    /// <inheritdoc />
    public async Task<int> CountWithoutRowMarkAsync(CancellationToken ct)
        => (await db.Database.SqlQueryRaw<int>(ApprovedBindingSetSql.CountWithoutRowMark).ToListAsync(ct).ConfigureAwait(false)).Single();
}
