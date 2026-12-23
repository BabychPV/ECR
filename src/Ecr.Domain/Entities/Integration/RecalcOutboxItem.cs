using Ecr.Domain.Abstractions;

namespace Ecr.Domain.Entities.Integration;

/// <summary>
/// integ-recalc-self-heal (E1): a recalculation intent (<c>itg.RecalcOutbox</c>) written in the SAME transaction as the
/// change that needs it; the dispatcher turns it into ordinary coalesced jobs after the commit.
/// </summary>
/// <remarks>
/// ⚠ The row is written and claimed by raw SQL only (<c>RecalcOutbox</c>, Infrastructure): the entity exists for the
/// schema (migration, model snapshot). A committed change either has its intent or did not happen.
/// </remarks>
public sealed class RecalcOutboxItem : Entity<long>
{
    /// <summary>Longest kept text of the last dispatch error.</summary>
    public const int ErrorMaxLength = 400;

    /// <summary>Longest kind name.</summary>
    public const int KindMaxLength = 40;

    /// <summary>Longest merge key.</summary>
    public const int DedupKeyMaxLength = 200;

    private RecalcOutboxItem() { }

    /// <summary>Intent kind (handler name), e.g. <c>MigrationRecalc</c>.</summary>
    public string Kind { get; private set; } = null!;

    /// <summary>Merge key: two pending, unclaimed intents of one kind with the same key are one intent.</summary>
    public string DedupKey { get; private set; } = null!;

    /// <summary>What to recalculate (JSON, kind-specific).</summary>
    public string PayloadJson { get; private set; } = null!;

    /// <summary>When the intent was written.</summary>
    public DateTime CreatedAt { get; private set; }

    /// <summary>Not dispatched before this moment (fast-path grace, retry backoff).</summary>
    public DateTime AvailableAt { get; private set; }

    /// <summary>A dispatcher holds the intent until this moment; <c>null</c> — not claimed.</summary>
    public DateTime? ClaimedUntil { get; private set; }

    /// <summary>Dispatch attempts so far.</summary>
    public int Attempts { get; private set; }

    /// <summary>Last dispatch error (no stack trace).</summary>
    public string? LastError { get; private set; }

    /// <summary>When the jobs were enqueued; <c>null</c> — still pending.</summary>
    public DateTime? DispatchedAt { get; private set; }
}
