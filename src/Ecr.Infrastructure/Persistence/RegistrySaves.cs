// src/Ecr.Infrastructure/Persistence/RegistrySaves.cs
using System.Data;
using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// The saves of registries under way, seen by the row lock of <c>cfg.RegistryDef</c> that each of them takes with its first statement. Only registries
/// that a formula or a methodology reads: nobody waits for any other.
/// </summary>
/// <param name="db">Context.</param>
/// <param name="clock">Clock.</param>
public sealed class RegistrySaves(EcrDbContext db, IClock clock) : IRegistrySaves
{
    /// <inheritdoc />
    /// <remarks>
    /// A registry checked by itself says nothing about the ones checked before it, so all are held together, shared, for as long as the moment is taken:
    /// a change commits before it and is read, or begins after it and marks the month (its moment is taken under the lock of its registry).
    /// ⛔ Without any wait: whoever holds one lock and waits for another can meet a save with two registries in a deadlock.
    /// </remarks>
    public async Task<DateTime?> FreeAtAsync(CancellationToken ct) => (await FreeAsync(ct).ConfigureAwait(false))?.At;

    /// <summary>As <see cref="FreeAtAsync"/>, with the last change of these registries that is committed at that moment, <c>null</c> - none; the same command.</summary>
    /// <param name="ct">Cancellation token.</param>
    internal async Task<(DateTime At, DateTime? ChangedAt)?> FreeAsync(CancellationToken ct)
        => !db.Database.IsSqlServer()
            ? (clock.UtcNow, null)
            : await db.Database.CreateExecutionStrategy()
                .ExecuteAsync(
                    async token =>
                    {
                        await using var hold = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, token).ConfigureAwait(false);
                        var (free, changedAt) = await ReadAsync("REPEATABLEREAD", 0, token).ConfigureAwait(false);
                        (DateTime At, DateTime? ChangedAt)? moment = free ? (clock.UtcNow, changedAt) : null;
                        await hold.CommitAsync(token).ConfigureAwait(false);
                        return moment;
                    },
                    ct)
                .ConfigureAwait(false);

    /// <summary>
    /// Waits until every registry was free once, each by itself; <c>false</c> - one was not in time. ⛔ The connection has to be open: the limit of the
    /// wait is a setting of the session.
    /// </summary>
    /// <param name="waitMs">How long, milliseconds.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>Inside the strategy as well: by itself EF would repeat a wait that ran out and make it as many times longer.</remarks>
    internal async Task<bool> EachWrittenAsync(int waitMs, CancellationToken ct)
        => (await db.Database.CreateExecutionStrategy().ExecuteAsync(token => ReadAsync("READCOMMITTEDLOCK", waitMs, token), ct).ConfigureAwait(false)).Free;

    private async Task<(bool Free, DateTime? ChangedAt)> ReadAsync(string locks, int waitMs, CancellationToken ct)
    {
        try
        {
            // LOCK_TIMEOUT takes no variable. Everything written into the text is a constant of the program or a number. Each registry is asked once,
            // however many formulas read it.
            // The question is a text of its own: it is compiled after the limit is set, and compiling waits for locks too.
            var text = string.Create(
                CultureInfo.InvariantCulture,
                $"""
                SET LOCK_TIMEOUT {waitMs};
                EXEC sys.sp_executesql N'
                SELECT MAX(rd.DataChangedAt) AS Value
                FROM (SELECT DISTINCT RegistryDefId
                      FROM cfg.RegistryUse
                      WHERE SourceKind IN ({RegistryUse.TemplateFormulaSource}, {RegistryUse.MethodologyVersionSource})) AS u
                JOIN cfg.RegistryDef AS rd WITH ({locks}, FORCESEEK) ON rd.Id = u.RegistryDefId;';
                SET LOCK_TIMEOUT -1;
                """);
            var changed = await db.Database
                .SqlQueryRaw<DateTime?>(text)
                .ToListAsync(ct)
                .ConfigureAwait(false);
            return (true, changed.Count > 0 ? changed[0] : null);
        }
        catch (Exception ex)
        {
            await WithoutLimitAsync().ConfigureAwait(false);

            // A lock on the rows ends the reading and arrives as it is. A lock on the definition of a table ends the opening of the reader, and there
            // EF wraps the error.
            if (LockWaitGuard.FindLockWaitTimeout(ex) is not null)
            {
                return (false, null);
            }

            throw;
        }
    }

    /// <summary>Takes the limit back after a failure; a connection that cannot be put in order serves nobody any more.</summary>
    private async Task WithoutLimitAsync()
    {
        try
        {
            await db.Database.ExecuteSqlRawAsync("SET LOCK_TIMEOUT -1;", CancellationToken.None).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The caller has to see why the question failed, not that putting things in order did.
        catch (Exception)
#pragma warning restore CA1031
        {
            if (db.Database.GetDbConnection() is SqlConnection connection)
            {
                SqlConnection.ClearPool(connection);
                await connection.CloseAsync().ConfigureAwait(false);
            }
        }
    }
}
