using System.Data.Common;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>
/// Lets <c>ArchiveRestoreExecutor</c> return one month of the shared database. The product returns whole years only (F329), and another test may
/// have left another month of the same year in the archive.
/// </summary>
internal sealed class PartOfYearInterceptor : DbCommandInterceptor
{
    /// <summary>A context for the executor.</summary>
    /// <param name="connectionString">The test database.</param>
    public static EcrDbContext Context(string connectionString)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(connectionString).AddInterceptors(new PartOfYearInterceptor()).Options);

    /// <inheritdoc />
    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CommandText.StartsWith("EXEC arc.usp_RestoreYear ", StringComparison.Ordinal))
        {
            command.CommandText += ", @PartOfYear = 1";
        }

        return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
    }
}
