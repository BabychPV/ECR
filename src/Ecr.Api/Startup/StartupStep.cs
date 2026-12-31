using Ecr.Api.Errors;
using Ecr.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Api.Startup;

/// <summary>
/// F347: the one rule for a step of the start that meets a database which does not answer. The service can serve without the step - it is left out with
/// a warning (<see cref="TryAsync"/>). It cannot - the step waits for the database and runs again (<see cref="NeedAsync"/>).
/// </summary>
/// <remarks>A list of exceptions beside each step let one through: EF gives up with its own exception, not with a <c>SqlException</c>.</remarks>
public static partial class StartupStep
{
    /// <summary>Runs a step the service can serve without. No failure stops the start.</summary>
    /// <param name="logger">Log of the start.</param>
    /// <param name="step">What the step does, for the log.</param>
    /// <param name="without">What it means that it was left out, and who does it later.</param>
    /// <param name="action">The step.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> - the step was left out.</returns>
    public static async Task<bool> TryAsync(ILogger logger, string step, string without, Func<Task> action, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(action);
        try
        {
            await action().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            LogLeftOut(logger, step, ex.GetType().Name, (ex.InnerException ?? ex).Message, without);
            return false;
        }
    }

    /// <summary>
    /// Runs a step the service cannot serve without. While the database does not answer, the step waits for it and runs again from the beginning,
    /// <see cref="StartupSequence.DatabaseRetries"/> times at most; any other failure stops the start at once.
    /// </summary>
    /// <param name="db">Context of the start.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="step">What the step does, for the log.</param>
    /// <param name="action">The step; it must be safe to run again after a part of it.</param>
    /// <param name="pause">How to wait; <c>null</c> - by the clock.</param>
    /// <returns>A task.</returns>
    public static async Task NeedAsync(EcrDbContext db, ILogger logger, string step, Func<Task> action, Func<TimeSpan, Task>? pause = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(action);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (attempt < StartupSequence.DatabaseRetries && IsDatabaseAway(ex))
            {
                LogAgain(logger, step, attempt, StartupSequence.DatabaseRetries, (ex.InnerException ?? ex).Message);

                // A connection that is still open would say that the database is there.
                await db.Database.GetDbConnection().CloseAsync().ConfigureAwait(false);
                await (pause ?? Task.Delay)(StartupSequence.RetryDelay).ConfigureAwait(false);
                await StartupSequence.WaitForDatabaseAsync(db, logger, pause).ConfigureAwait(false);
            }
        }
    }

    private static bool IsDatabaseAway(Exception error)
    {
        if (ExceptionHandlingMiddleware.IsTransientDatabaseFailure(error))
        {
            return true;
        }

        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is SqlException { Class: >= 20 }) // the connection is broken
            {
                return true;
            }
        }

        return false;
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup: left out - {Step} ({Reason}: {Error}). The start goes on. {Without}")]
    private static partial void LogLeftOut(ILogger logger, string step, string reason, string error, string without);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Startup: the database went away during '{Step}' (attempt {Attempt} of {Total}): {Error}. The step runs again.")]
    private static partial void LogAgain(ILogger logger, string step, int attempt, int total, string error);
}
