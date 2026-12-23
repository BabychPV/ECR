// src/Ecr.Infrastructure/Persistence/ApprovedContentStore.cs
using Ecr.Application.Ports;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary><see cref="IApprovedContentStore"/> over <see cref="EcrDbContext"/>.</summary>
/// <param name="db">Context.</param>
public sealed class ApprovedContentStore(EcrDbContext db) : IApprovedContentStore
{
    /// <inheritdoc />
    public async Task<ApprovedContent> CaptureAsync(int sheetDefId, CancellationToken ct)
    {
        // Outside a transaction the range lock would end with its statement, and the set would outlive a refused approval.
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("The content of an approval is stored only inside the transaction of the approval.");
        }

        var rows = await db.Database
            .SqlQueryRaw<ApprovedContent>(ApprovedBindingSetSql.Capture, new SqlParameter("@sheetDefId", sheetDefId))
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
