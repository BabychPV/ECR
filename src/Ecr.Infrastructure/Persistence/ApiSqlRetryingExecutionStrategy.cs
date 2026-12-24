using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// PSS-12: EF retry strategy for the Api process — the standard <see cref="SqlServerRetryingExecutionStrategy"/>,
/// but WITHOUT retries on the query memory-grant wait timeout (<c>8645</c>), the command timeout (<c>-2</c>) and <see cref="TimeoutException"/>.
/// </summary>
/// <remarks>
/// ⚠ A clarification of the audit premise (verified on EF 10.0.13): the standard strategy does NOT retry <c>-2</c> itself —
/// it retries <c>8645</c> (the server did not wait for the memory grant) and a bare <see cref="TimeoutException"/>. A GET that
/// queued for a grant would execute up to 4 times and ask for a grant again each time — pressing on the same shortage.
/// For an interactive request it is better to return 503 at once (<c>Retry-After</c>, <c>ExceptionHandlingMiddleware</c>).
/// <c>-2</c> is kept in the forbidden list as protection against a change of provider behaviour. Deadlock (1205) and connection
/// drops are retried as before. The worker keeps the standard strategy (<see cref="DependencyInjection"/>).
/// </remarks>
public sealed class ApiSqlRetryingExecutionStrategy : SqlServerRetryingExecutionStrategy
{
    /// <summary>Client command timeout (SqlClient).</summary>
    public const int CommandTimeoutNumber = -2;

    /// <summary>Query memory wait timeout (memory grant).</summary>
    public const int MemoryGrantTimeoutNumber = 8645;

    /// <summary>Creates the strategy.</summary>
    /// <param name="dependencies">The strategy's EF dependencies.</param>
    /// <param name="maxRetryCount">Maximum retries.</param>
    /// <param name="maxRetryDelay">Maximum delay between retries.</param>
    public ApiSqlRetryingExecutionStrategy(
        ExecutionStrategyDependencies dependencies, int maxRetryCount, TimeSpan maxRetryDelay)
        : base(dependencies, maxRetryCount, maxRetryDelay, errorNumbersToAdd: [SqlStallClassifier.JobTargetNotLockedNumber])
    {
    }

    /// <summary>Whether to retry on this exception (open for tests).</summary>
    /// <param name="exception">The execution exception.</param>
    /// <returns><c>true</c> — retry.</returns>
    public bool Retries(Exception exception) => ShouldRetryOn(exception);

    /// <inheritdoc />
    protected override bool ShouldRetryOn(Exception exception)
    {
        if (exception is SqlException sql)
        {
            foreach (SqlError error in sql.Errors)
            {
                if (error.Number is CommandTimeoutNumber or MemoryGrantTimeoutNumber)
                {
                    return false;
                }
            }
        }

        // ⚠ A bare TimeoutException is also retried by the standard strategy; here it is the timeout itself, not a network drop.
        if (exception is TimeoutException)
        {
            return false;
        }

        return base.ShouldRetryOn(exception);
    }
}
