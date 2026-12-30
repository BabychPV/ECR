using Ecr.Domain.Abstractions;
using Ecr.Infrastructure.Persistence;

namespace Ecr.Api.Startup;

/// <summary>Whether <see cref="ReadersStartupStep.AddAsync"/> has to be repeated, and when.</summary>
public sealed class ReadersAddedStatus : StartupRetryStatus;

/// <summary>Whether <see cref="ReadersStartupStep.QueueCompletionAsync"/> has to be repeated, and when.</summary>
public sealed class ReadersCompletionStatus : StartupRetryStatus;

/// <summary>
/// Which registries and source documents the published versions read, for versions published before that was recorded. Until it is, a change of such a
/// registry leaves the results of the version as they are, and nothing says that they are old.
/// </summary>
/// <remarks>
/// F374: never stops the start. What was not done is repeated by the sweep of <see cref="RecurringScheduleService"/>, not only by the next start: the
/// service may run for weeks.
/// </remarks>
public static class ReadersStartupStep
{
    /// <summary>Adds what is missing at once. A step that fails does not keep the other one back.</summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> - not all of it is done.</returns>
    public static async Task<bool> AddAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        var registries = await TryAsync(
                services, logger, "the registries that published methodologies read", db => new MethodologyRegistryUseBackfill(db, logger).RunAsync(ct), ct)
            .ConfigureAwait(false);
        var documents = await TryAsync(
                services, logger, "the source documents that published versions read", db => new SourceReadEdgesBackfill(db, logger).RunAsync(ct), ct)
            .ConfigureAwait(false);
        return Remember<ReadersAddedStatus>(services, registries && documents);
    }

    /// <summary>Queues the long rest of the work as a job, if there is any.</summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="logger">Log of the start.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>false</c> - it is not known whether there is any, or it could not be queued.</returns>
    public static async Task<bool> QueueCompletionAsync(IServiceProvider services, ILogger logger, CancellationToken ct)
        => Remember<ReadersCompletionStatus>(
            services,
            await StartupStep.TryAsync(
                    logger, "the job that completes the registries that published versions read", Later,
                    () => RegistryUseCompletionBackfill.QueueAtStartAsync(services, logger, ct), ct)
                .ConfigureAwait(false));

    /// <summary>Repeats what a start could not do, once its pause is over; nothing to do otherwise.</summary>
    /// <param name="services">Services of the host.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    public static async Task RetryAsync(IServiceProvider services, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(services);
        if (Due<ReadersAddedStatus>(services))
        {
            await AddAsync(services, Logger(services), ct).ConfigureAwait(false);
        }

        if (Due<ReadersCompletionStatus>(services))
        {
            await QueueCompletionAsync(services, Logger(services), ct).ConfigureAwait(false);
        }
    }

    private const string Later = "Results that depend on them may be old without a mark until then; the service tries again by itself.";

    private static Task<bool> TryAsync(IServiceProvider services, ILogger logger, string step, Func<EcrDbContext, Task> action, CancellationToken ct)
        => StartupStep.TryAsync(
            logger, step, Later,
            async () =>
            {
                await using var scope = services.CreateAsyncScope();
                await action(scope.ServiceProvider.GetRequiredService<EcrDbContext>()).ConfigureAwait(false);
            },
            ct);

    private static ILogger Logger(IServiceProvider services)
        => services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ReadersStartupStep));

    private static bool Due<TStatus>(IServiceProvider services)
        where TStatus : StartupRetryStatus
        => services.GetService<TStatus>() is { } status && status.Due(services.GetRequiredService<IClock>().UtcNow);

    private static bool Remember<TStatus>(IServiceProvider services, bool done)
        where TStatus : StartupRetryStatus
    {
        services.GetService<TStatus>()?.Set(!done, services.GetRequiredService<IClock>().UtcNow);
        return done;
    }
}
