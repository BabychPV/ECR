using Ecr.Application.Ports;
using Ecr.Infrastructure.Persistence;
using Ecr.Infrastructure.Reporting;
using Microsoft.Data.SqlClient;
using Xunit.Abstractions;

namespace Ecr.Infrastructure.Tests.Reporting;

/// <summary>The state of the data set views, read as the product reads it, also on a busy server.</summary>
/// <remarks>
/// The product gives the question two seconds (<see cref="ReportDatasetViewGenerator.ViewStateTimeoutSeconds"/>) and is asked again later, so the tests ask
/// again too. ⛔ Five times at most: a question that is always too slow stays red.
/// </remarks>
internal static class DatasetViewStates
{
    /// <summary>The number of a <see cref="SqlException"/> when the client has waited long enough.</summary>
    private const int TimedOut = -2;

    private const int Attempts = 5;

    /// <summary>Reads the states; only a wait that ran out is repeated.</summary>
    /// <param name="db">Context of the reader.</param>
    /// <param name="output">Where a wait that ran out is told.</param>
    public static async Task<IReadOnlyList<DatasetViewState>> ReadAsync(EcrDbContext db, ITestOutputHelper? output = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await new ReportDatasetViewGenerator(db).ViewStatesAsync(CancellationToken.None);
            }
            catch (SqlException e) when (e.Number == TimedOut && attempt < Attempts)
            {
                output?.WriteLine(FormattableString.Invariant($"VIEW-STATE attempt {attempt} timed out"));
            }
        }
    }
}
