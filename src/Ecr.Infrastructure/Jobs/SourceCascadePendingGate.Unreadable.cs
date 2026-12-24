using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal: a stored recalculation whose payload cannot be read. One of changed rows holds every document of its project,
/// because nobody knows which documents it names; a part of a publish holds its document. Both only for <see cref="HoldMinutesKey"/>: it never becomes a job by itself. After that "Validate" warns
/// (<see cref="CascadePendingReason.NotQueuedOverdue"/>), and the nightly check names the record until a person has dealt with it.
/// </summary>
public sealed partial class SourceCascadePendingGate
{
    /// <summary>Configuration key: how long a stored recalculation that cannot be read holds submit and approve, minutes.</summary>
    public const string HoldMinutesKey = "Jobs:RecalcOutbox:SubmitHoldMinutes";

    /// <summary>Default of <see cref="HoldMinutesKey"/>.</summary>
    public const int DefaultHoldMinutes = 5;

    /// <summary>Whether the payload of the intent <c>o</c> of changed rows names no documents. Never fails, whatever the text is.</summary>
    internal const string Unreadable =
        "(ISJSON(o.PayloadJson) = 0 OR JSON_QUERY(CASE WHEN ISJSON(o.PayloadJson) = 1 THEN o.PayloadJson END, '$.documents') IS NULL)";

    // Kind X: State - when the intent was stored. The project is in the key. A property: the order of static fields of two files is not defined.
    private static string UnreadableIntentsSql => $"""
        SELECT N'X', o.DedupKey, CONVERT(nvarchar(30), o.CreatedAt, 126), NULL, NULL, NULL, NULL, NULL, NULL, NULL, o.Id, o.Attempts, o.AvailableAt
          FROM doc.Document AS d
          JOIN itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind, DedupKey)))
            ON o.Kind = '{RecalcIntents.DocumentPeriods}' AND o.DedupKey LIKE CONCAT(N'project', d.ProjectId, N':%')
         WHERE d.Id = @doc AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL AND {Unreadable}
        """;

    /// <summary>The oldest intent of the last question that cannot be read, so <see cref="GetWaitingAsync"/> needs no second read.</summary>
    private (long DocumentId, int PeriodKey, long IntentId, DateTime Since)? _unreadable;

    /// <inheritdoc />
    public async Task<bool> IsPendingAsync(long documentId, int periodKey, CancellationToken ct)
        => await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false)
            is not (CascadePendingReason.None or CascadePendingReason.NotQueuedOverdue);

    /// <inheritdoc />
    public async Task<CascadePendingReason> GetPendingReasonAsync(long documentId, int periodKey, CancellationToken ct)
    {
        _unreadable = null;
        var reason = await FindReasonAsync(documentId, periodKey, ct).ConfigureAwait(false);
        return reason != CascadePendingReason.None || Waiting(documentId, periodKey) is not { } waiting
            ? reason
            : waiting.HeldMinutes > 0 ? CascadePendingReason.NotQueued : CascadePendingReason.NotQueuedOverdue;
    }

    /// <inheritdoc />
    public async Task<WaitingRecalculation?> GetWaitingAsync(long documentId, int periodKey, CancellationToken ct)
    {
        if (_asked != (documentId, periodKey))
        {
            await GetPendingReasonAsync(documentId, periodKey, ct).ConfigureAwait(false);
        }

        return Waiting(documentId, periodKey);
    }

    /// <summary>The oldest one: an intent of the project (kind X) or a part of a publish for this document (kind D).</summary>
    private void RememberUnreadable(long documentId, int periodKey, List<GateRow> unreadable)
    {
        if (unreadable.Where(r => r.State is not null).MinBy(r => r.IntentId) is { IntentId: { } id, State: { } stored }
            && !(_unreadable is { } known && known.DocumentId == documentId && known.PeriodKey == periodKey && known.IntentId <= id))
        {
            _unreadable = (documentId, periodKey, id, DateTime.Parse(
                stored, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal));
        }
    }

    /// <summary>Without a clock (tests) the intent counts as just stored, so it holds.</summary>
    private WaitingRecalculation? Waiting(long documentId, int periodKey)
    {
        if (_unreadable is not { } known || known.DocumentId != documentId || known.PeriodKey != periodKey)
        {
            return null;
        }

        var limit = TimeSpan.FromMinutes(
            int.TryParse(configuration?[HoldMinutesKey], NumberStyles.None, CultureInfo.InvariantCulture, out var set) && set > 0
                ? set
                : DefaultHoldMinutes);
        var age = clock is null ? TimeSpan.Zero : clock.UtcNow - known.Since;
        return new WaitingRecalculation(
            known.IntentId, Math.Max(0, (int)age.TotalMinutes), age < limit ? (int)Math.Ceiling((limit - age).TotalMinutes) : 0);
    }
}
