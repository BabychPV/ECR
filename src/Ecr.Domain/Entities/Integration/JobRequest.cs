namespace Ecr.Domain.Entities.Integration;

/// <summary>A person asked for this job: with a button, with F9 or from a menu (<c>itg.JobRequest</c>, F390).</summary>
/// <remarks>
/// <see cref="JobProgress.CreatedByUserId"/> does not say it: a save queues a job in the name of the editor too, and a request that joins a
/// job already waiting leaves its first author. One job may be asked for by several persons.
/// The clean-up that removes the job removes the row.
/// </remarks>
public sealed class JobRequest
{
    private JobRequest() { }

    /// <summary>Who asked.</summary>
    public int UserId { get; private set; }

    /// <summary>The job that does it.</summary>
    public string JobId { get; private set; } = null!;

    /// <summary>When it was first asked for, UTC.</summary>
    public DateTime RequestedAt { get; private set; }
}
