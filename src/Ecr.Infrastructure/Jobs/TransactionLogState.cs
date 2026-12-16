// src/Ecr.Infrastructure/Jobs/TransactionLogState.cs
using System.Data.Common;
using System.Globalization;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// ✎ debts-1216: стан журналу транзакцій ПОТОЧНОЇ бази для нічних прибирань (<see cref="SupersededResultsSweepJob"/>,
/// <see cref="SubmissionSnapshotRetentionJob"/>) — одне джерело замість копій. Жодних імен баз: лише <c>DB_ID()</c> і
/// <c>sys.database_files</c> своєї бази (доступні користувачу бази без VIEW SERVER STATE).
/// </summary>
internal static class TransactionLogState
{
    /// <summary><c>log_reuse_wait_desc</c>: журнал звільнить лише резервна копія журналу.</summary>
    public const string LogBackupWait = "LOG_BACKUP";

    /// <summary>Скільки відсотків журналу використано; <c>null</c> — не прочитано (прибирання тоді зупиняється).</summary>
    /// <param name="db">Контекст із відкритим або закритим з'єднанням.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<double?> UsedPercentAsync(EcrDbContext db, CancellationToken ct)
    {
        // ✎ H2: `sys.database_files` + FILEPROPERTY — доступні користувачу бази (db_datareader); `sys.dm_db_log_space_usage`
        // вимагає VIEW SERVER STATE і для служби давав збій → null → прохід продовжував наосліп.
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = """
                SELECT CAST(SUM(CAST(FILEPROPERTY(name, 'SpaceUsed') AS bigint)) AS float) * 100.0
                       / NULLIF(SUM(CAST(size AS bigint)), 0)
                  FROM sys.database_files
                 WHERE type = 1;
                """;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is null or DBNull ? null : Convert.ToDouble(value, CultureInfo.InvariantCulture);
        }
        catch (DbException)
        {
            return null;
        }
    }

    /// <summary>
    /// Що тримає журнал поточної бази (<c>sys.databases.log_reuse_wait_desc</c>); <c>null</c> — не прочитано. Рядок своєї
    /// бази в <c>sys.databases</c> видно користувачу бази без VIEW SERVER STATE.
    /// </summary>
    /// <param name="db">Контекст.</param>
    /// <param name="ct">Скасування.</param>
    public static async Task<string?> ReuseWaitAsync(EcrDbContext db, CancellationToken ct)
    {
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SELECT log_reuse_wait_desc FROM sys.databases WHERE database_id = DB_ID();";
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value as string;
        }
        catch (DbException)
        {
            return null;
        }
    }
}
