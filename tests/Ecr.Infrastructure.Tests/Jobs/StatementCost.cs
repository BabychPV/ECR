using System.Data.Common;
using System.Globalization;
using System.Text.RegularExpressions;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>Commands and logical reads of what a context executes.</summary>
internal sealed partial class StatementCost : DbCommandInterceptor
{
    public int Commands { get; private set; }

    public long Reads { get; private set; }

    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"commands {Commands}, logical reads {Reads}");

    /// <summary>A context whose statements are counted.</summary>
    public EcrDbContext Context(string connectionString)
    {
        var connection = new SqlConnection(connectionString);
        connection.InfoMessage += (_, e) => Reads += LogicalReads().Matches(e.Message)
            .Sum(m => long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture));
        connection.Open();
        using var statistics = connection.CreateCommand();
        statistics.CommandText = "SET LANGUAGE us_english; SET STATISTICS IO ON;";
        statistics.ExecuteNonQuery();
        return new EcrDbContext(new DbContextOptionsBuilder<EcrDbContext>()
            .UseSqlServer(connection, contextOwnsConnection: true).AddInterceptors(this).Options);
    }

    public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Commands++;
        return new ValueTask<InterceptionResult<int>>(result);
    }

    public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        Commands++;
        return new ValueTask<InterceptionResult<DbDataReader>>(result);
    }

    [GeneratedRegex(@"(?<!lob )logical reads (\d+)")]
    private static partial Regex LogicalReads();
}
