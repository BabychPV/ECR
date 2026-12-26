using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Ecr.Application.Calculations;
using Ecr.Domain.Entities.Integration;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// integ-recalc-self-heal: a recalculation of the whole document settles the waiting parts of a methodology publish
/// (<see cref="RecalcIntents.MethodologyDocument"/>), so a part that cannot be queued does not hold its year for ever: a person
/// recalculates the document, and submit is free again.
/// </summary>
/// <remarks>
/// <para>
/// ⛔ A part is closed only when the numbers of ALL its months are of the published version: the run covered the whole document (no single
/// sheet), it began after the part was written, and the month was switched. "Began after" needs no clocks: the parts are read before the
/// run reads its first input, and a part is written after its publish is committed - who sees the part, sees the version. A later publish
/// changes the payload of the waiting part (<c>changedAt</c>), and the update below then finds nothing.
/// </para>
/// <para>
/// Every month is switched in its own transaction, so every month is written into the part in that transaction
/// (<see cref="PublishRecalculationPart.SettledPeriodKeys"/>), and the last one closes it. Months which no recalculation may write now
/// (closed outside the window of the project, completely approved, not opened yet) are not waited for: the job of the part leaves them
/// out too. A part that the dispatcher holds at this moment is passed over (<c>READPAST</c>, <c>ClaimedUntil</c>), and the dispatcher does
/// not see a closed one.
/// </para>
/// <para>Cost: one seek per execution when nothing waits; per switched month one update by key and one look for a newer run otherwise.</para>
/// </remarks>
public sealed partial class RecalculationJob
{
    private const string WaitingPartsSql = """
        /* ecr:recalc-waiting-parts */
        SELECT o.Id, o.PayloadJson
        FROM itg.RecalcOutbox AS o WITH (FORCESEEK(UX_RecalcOutbox_Dedup(Kind, DedupKey)))
        WHERE o.Kind = @kind AND o.DedupKey LIKE @like AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL
        """;

    private const string SettlePartSql = """
        UPDATE o SET PayloadJson = @payload,
                     DispatchedAt = CASE WHEN @reason IS NULL THEN NULL ELSE @now END,
                     LastError = COALESCE(@reason, o.LastError)
        FROM itg.RecalcOutbox AS o WITH (READPAST, UPDLOCK, ROWLOCK)
        WHERE o.Id = @id AND o.DispatchedAt IS NULL AND o.ClaimedUntil IS NULL AND o.PayloadJson = @seen;
        """;

    /// <summary>Parts this execution may settle, as it read them; a part it settled, or that changed, leaves the list.</summary>
    private List<WaitingPart> _waitingParts = [];

    /// <summary>Months of those parts which no recalculation may write now; read once, when a part waits.</summary>
    private IReadOnlySet<int>? _unwritableMonths;

    /// <summary>Reads the parts that wait for the document; call it before the execution reads any input.</summary>
    private async Task ReadWaitingPartsAsync(RecalculationRequest request, CancellationToken ct)
    {
        _waitingParts = [];
        _unwritableMonths = null;
        if (request.DocumentId <= 0 || request.SheetDefId is not null || request.ForeignOwnerPass)
        {
            return;
        }

        var start = (request.PeriodKey / 100 ?? request.Year) is { } year
            ? RecalcIntents.MethodologyDocumentKeyStart(request.DocumentId, year)
            : string.Create(CultureInfo.InvariantCulture, $"doc{request.DocumentId}:");
        var rows = await db.Database
            .SqlQueryRaw<WaitingRow>(
                WaitingPartsSql,
                new SqlParameter("@kind", System.Data.SqlDbType.VarChar, RecalcOutboxItem.KindMaxLength)
                    { Value = RecalcIntents.MethodologyDocument },
                new SqlParameter("@like", System.Data.SqlDbType.NVarChar, RecalcOutboxItem.DedupKeyMaxLength) { Value = start + "%" })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var row in rows)
        {
            try
            {
                _waitingParts.Add(new WaitingPart(row.Id, row.PayloadJson, RecalcIntents.Read<PublishRecalculationPart>(row.PayloadJson)));
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or NotSupportedException)
            {
                // Nobody knows its months: it stays, and the dispatcher reports it on every attempt.
            }
        }
    }

    /// <summary>
    /// Writes a month that is being switched into the parts that wait for it, in the transaction of the switch.
    /// </summary>
    /// <param name="request">Request of the step.</param>
    /// <param name="projectId">Project of the document.</param>
    /// <param name="period">The month.</param>
    /// <param name="runId">Its run.</param>
    /// <param name="leftRunId">The run that is there after the commit: H20, a run that changed nothing is not kept.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The parts as they are after the commit; the caller keeps them only when the transaction committed.</returns>
    private async Task<List<WaitingPart>> SettleWaitingPartsAsync(
        RecalculationRequest request, int projectId, int period, long runId, long leftRunId, CancellationToken ct)
    {
        // The switch of a superseded run changes nothing: the newer run settles what it has seen.
        if (!_waitingParts.Exists(p => p.Part.PeriodKeys.Contains(period))
            || await NewerCurrentRunAsync(projectId, request.DocumentId, period, runId, ct).ConfigureAwait(false))
        {
            return _waitingParts;
        }

        var after = new List<WaitingPart>();
        foreach (var waiting in _waitingParts)
        {
            if (!waiting.Part.PeriodKeys.Contains(period))
            {
                after.Add(waiting);
                continue;
            }

            int[] settled = [.. (waiting.Part.SettledPeriodKeys ?? []).Append(period).Distinct().Order()];
            var complete = waiting.Part.PeriodKeys.All(p => settled.Contains(p) || _unwritableMonths?.Contains(p) == true);
            var json = JsonNode.Parse(waiting.Json)!.AsObject();
            json["settledPeriodKeys"] = new JsonArray([.. settled.Select(p => (JsonNode)p)]);
            var payload = json.ToJsonString();
            var updated = await db.Database
                .ExecuteSqlRawAsync(
                    SettlePartSql,
                    [
                        new SqlParameter("@id", waiting.Id), new SqlParameter("@now", clock.UtcNow),
                        new SqlParameter("@seen", System.Data.SqlDbType.NVarChar, -1) { Value = waiting.Json },
                        new SqlParameter("@payload", System.Data.SqlDbType.NVarChar, -1) { Value = payload },
                        new SqlParameter("@reason", System.Data.SqlDbType.NVarChar, RecalcOutboxItem.ErrorMaxLength)
                        {
                            Value = complete
                                ? string.Create(CultureInfo.InvariantCulture, $"Settled by run {leftRunId}: the document was recalculated after the publish.")
                                : DBNull.Value,
                        },
                    ],
                    ct)
                .ConfigureAwait(false);
            if (updated == 1 && !complete)
            {
                after.Add(new WaitingPart(waiting.Id, payload, waiting.Part with { SettledPeriodKeys = settled }));
            }
        }

        return after;
    }

    /// <summary>Which months of the waiting parts cannot be written now, by the rule of the recalculation itself.</summary>
    private async Task ReadUnwritableMonthsAsync(RecalculationRequest request, CancellationToken ct)
    {
        if (_waitingParts.Count == 0 || _unwritableMonths is not null)
        {
            return;
        }

        // The question clears the reasons that the summary of this job still needs.
        var reasons = _refusalReasons.ToArray();
        _unwritableMonths = await RefusedPeriodsAsync(
                new RecalculationRequest(request.ProjectId, request.DocumentId, PeriodKey: null, TriggeredByUserId: null), ct)
            .ConfigureAwait(false);
        _refusalReasons.Clear();
        foreach (var (month, reason) in reasons)
        {
            _refusalReasons[month] = reason;
        }
    }

    /// <summary>Row of the statement.</summary>
    private sealed record WaitingRow(long Id, string PayloadJson);

    /// <summary>A waiting part with the payload exactly as it was read: the update compares it.</summary>
    private sealed record WaitingPart(long Id, string Json, PublishRecalculationPart Part);
}
