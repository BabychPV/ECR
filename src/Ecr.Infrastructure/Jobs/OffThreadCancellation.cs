// src/Ecr.Infrastructure/Jobs/OffThreadCancellation.cs
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// The token of a job, cancelled without holding the thread that cancels it: the stop of the service, the renewal of the lease.
/// </summary>
/// <remarks>
/// ⛔ Not a linked source: its callbacks run on the thread that cancels, and <c>SqlCommand.Cancel</c> waits for a statement that is being
/// read. That thread stops the host, and the other jobs would get their cancellation only after it. Whatever a job gives to the database
/// while the service may stop takes this token, not the one of the host or of Quartz.
/// </remarks>
internal sealed partial class OffThreadCancellation : IDisposable
{
    private readonly ILogger logger;
    private readonly string jobId;
    private readonly CancellationTokenRegistration registration;

    /// <summary>Follows a token.</summary>
    /// <param name="jobId">The job, for the log.</param>
    /// <param name="logger">Log.</param>
    /// <param name="followed">The token of the host or of Quartz.</param>
    public OffThreadCancellation(string jobId, ILogger logger, CancellationToken followed)
    {
        this.logger = logger;
        this.jobId = jobId;
        registration = followed.UnsafeRegister(static self => _ = ((OffThreadCancellation)self!).CancelLoggedAsync(), this);
    }

    /// <summary>The source, for what cancels the job on its own.</summary>
    public CancellationTokenSource Source { get; } = new();

    /// <summary>The token for the work.</summary>
    public CancellationToken Token => Source.Token;

    /// <summary>Cancels the job without waiting for the callbacks: they last as long as the statement being run.</summary>
    public void Cancel() => _ = CancelLoggedAsync();

    /// <inheritdoc />
    public void Dispose()
    {
        registration.Dispose();
        Source.Dispose();
    }

    private async Task CancelLoggedAsync()
    {
        try
        {
            // The token is cancelled at once, only its callbacks run elsewhere.
            await Source.CancelAsync().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Nobody waits for this task: the log is the only place where a fault of a callback is seen.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogCallbackFailed(logger, jobId, ex);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Job {JobId}: a callback of its cancellation failed.")]
    private static partial void LogCallbackFailed(ILogger logger, string jobId, Exception exception);
}
