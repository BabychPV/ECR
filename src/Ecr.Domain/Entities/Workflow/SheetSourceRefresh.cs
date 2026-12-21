// src/Ecr.Domain/Entities/Workflow/SheetSourceRefresh.cs
using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Workflow;

/// <summary>State of a "refresh from PI" chain (collection, materialization, recalculation) of a document period.</summary>
public enum SheetSourceRefreshStatus : byte
{
    /// <summary>Requested; the collection job is queued.</summary>
    Queued = 1,

    /// <summary>Collection or materialization is running.</summary>
    Running = 2,

    /// <summary>Materialization finished (the recalculation it requested follows the usual trigger).</summary>
    Completed = 3,

    /// <summary>The chain failed; the job log has the reason.</summary>
    Failed = 4,

    /// <summary>The sheet was approved before the values arrived: nothing was written (an approved sheet stays frozen).</summary>
    SkippedApproved = 5,
}

/// <summary>
/// A person's request to refresh a submitted document period from its PI sources
/// (integ-submitted-sheet-receives-pi, DESIGN §3).
/// </summary>
/// <remarks>
/// ⛔ The row is the state of the chain the client polls and the approve gate reads (<c>sourceRefreshPending</c>,
/// DESIGN §5): while a row of the document period is <see cref="SheetSourceRefreshStatus.Queued"/> or
/// <see cref="SheetSourceRefreshStatus.Running"/>, approving the period is refused. The sheet state itself is not changed:
/// a submitted sheet stays submitted (human decision 21.12).
/// </remarks>
public sealed class SheetSourceRefresh : Entity<long>
{
    private SheetSourceRefresh() { }

    /// <summary>Creates a queued request.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKey">Period of the sheet.</param>
    /// <param name="jobId">Collection job the client polls.</param>
    /// <param name="requestedByUserId">Who asked; <c>null</c> - the schedule.</param>
    /// <param name="requestedAt">When, UTC.</param>
    public SheetSourceRefresh(long documentId, int periodKey, string jobId, int? requestedByUserId, DateTime requestedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);

        DocumentId = documentId;
        PeriodKey = periodKey;
        JobId = jobId;
        RequestedByUserId = requestedByUserId;
        RequestedAt = requestedAt;
        Status = SheetSourceRefreshStatus.Queued;
    }

    public long DocumentId { get; private set; }

    public int PeriodKey { get; private set; }

    /// <summary>Job id of the chain (the collection job; the client polls <c>/jobs/{id}</c>).</summary>
    public string JobId { get; private set; } = string.Empty;

    public SheetSourceRefreshStatus Status { get; private set; }

    /// <summary>Who asked; <c>null</c> - the schedule.</summary>
    public int? RequestedByUserId { get; private set; }

    public DateTime RequestedAt { get; private set; }

    public DateTime? CompletedAt { get; private set; }

    /// <summary>Cells written into submitted sheets of the period by the chain.</summary>
    public int ChangedCells { get; private set; }

    /// <summary>The chain is still running: approving the period waits.</summary>
    public bool IsPending => Status is SheetSourceRefreshStatus.Queued or SheetSourceRefreshStatus.Running;

    /// <summary>Collection or materialization started.</summary>
    public void MarkRunning()
    {
        if (IsPending)
        {
            Status = SheetSourceRefreshStatus.Running;
        }
    }

    /// <summary>Terminal state of the chain.</summary>
    /// <param name="status">Completed, Failed or SkippedApproved.</param>
    /// <param name="changedCells">Cells written into submitted sheets.</param>
    /// <param name="at">When, UTC.</param>
    public void Finish(SheetSourceRefreshStatus status, int changedCells, DateTime at)
    {
        if (status is SheetSourceRefreshStatus.Queued or SheetSourceRefreshStatus.Running)
        {
            throw new ArgumentOutOfRangeException(nameof(status), status, "A finished refresh has a terminal status.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(changedCells);

        Status = status;
        ChangedCells = changedCells;
        CompletedAt = at;
    }
}
