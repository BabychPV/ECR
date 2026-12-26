// src/Ecr.Infrastructure/Jobs/RecalculationJob.WatchLaterMonths.cs
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <content>
/// perf-chain-only-months-that-read-changes, <see cref="UnreadChanges.Watch"/>: the plan is as before; for every month that
/// <see cref="UnreadChanges.Skip"/> might leave out, the same decision is made and compared with what the run then did.
/// </content>
/// <remarks>
/// ⛔ The decision uses the code of <see cref="UnreadChanges.Skip"/> itself, in all three places where that changes the plan: a cascade, a
/// press that calculates only what has changed, a pass of the scripts that read another month's results. Everything here runs after the
/// month's switch has been committed, except for a month whose present run stays (H20): its row says what it said before only until then. A fault
/// is one warning and touches neither the month nor the job, unless the server has ended the transaction of the switch with it.
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>Asks the plan about one month as it was before its new run.</summary>
    /// <param name="Period">Month.</param>
    /// <param name="RunId">The run that was current then.</param>
    /// <param name="SeenUpTo">The cell journal when the new run started; what is above it, that run may have written itself.</param>
    /// <param name="OwnChangesOnly">Only the month's own inputs, not what it reads from other months.</param>
    private sealed record MonthProbe(int Period, long RunId, long SeenUpTo, bool OwnChangesOnly)
    {
        /// <summary>The month is needed because it reads a change of another one.</summary>
        public bool ReadsAChange { get; set; }
    }

    // Verdicts kept in the job from step to step ("202604:right"), for one line at the end of the chain.
    private const string NeededRead = "read";
    private const string NeededOther = "other";
    private const string LeftOutRight = "right";
    private const string LeftOutUnknown = "unknown";
    private const string LeftOutWrong = "wrong";

    /// <summary>Tests only: called with the month before it is judged.</summary>
    internal Action<int>? BeforeWatching { get; init; }

    /// <summary>Compares, for a month that is calculated only because of others, the decision to leave it out with what its run changed.</summary>
    /// <param name="request">The job.</param>
    /// <param name="period">Month; its new run is current and committed, or its present run stays and the switch is not committed yet.</param>
    /// <param name="change">What the run changed.</param>
    /// <param name="open">Open months of the chain.</param>
    /// <param name="chain">The run is a step of a chain.</param>
    /// <param name="seenUpTo">The cell journal when the run started; <c>null</c> - not known, and neither is the decision.</param>
    /// <param name="verdicts">Verdicts of the chain; one is added.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task WatchLaterMonthAsync(
        RecalculationRequest request, int period, MonthChange change, IReadOnlyList<int> open, bool chain, long? seenUpTo,
        List<string> verdicts, CancellationToken ct)
    {
        if (!MightBeLeftOut(request, period, chain))
        {
            return;
        }

        string verdict;
        try
        {
            BeforeWatching?.Invoke(period);
            verdict = change.Failed || seenUpTo is not { } seen
                ? LeftOutUnknown
                : await NeededBecauseAsync(request, period, change.Previous, open, chain, seen, ct).ConfigureAwait(false)
                  ?? change.Columns switch
                  {
                      null => LeftOutUnknown,
                      { Count: 0 } => LeftOutRight,
                      _ => LeftOutWrong,
                  };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Inside the switch: with its transaction gone (a deadlock) the switch fails here and is repeated, as for any other statement in it.
            if (db.Database.CurrentTransaction is not null && !await TransactionStandsAsync(ct).ConfigureAwait(false))
            {
                throw;
            }

            verdict = LeftOutUnknown;
            if (logger is not null)
            {
                LogLaterMonthNotJudged(logger, ex, request.DocumentId, period);
            }
        }

        verdicts.Add(string.Create(CultureInfo.InvariantCulture, $"{period}:{verdict}"));
        if (verdict == LeftOutWrong && logger is not null)
        {
            var columns = string.Join(',', change.Columns!.Order());
            LogMonthLeftOutWrong(logger, request.DocumentId, period, columns, change.Columns!.Count);
        }
    }

    /// <summary>Whether the month is one of those <see cref="UnreadChanges.Skip"/> decides about: not asked for by itself.</summary>
    private static bool MightBeLeftOut(RecalculationRequest request, int period, bool chain)
    {
        if (request.DocumentId <= 0 || request.ForceFull)
        {
            return false;
        }

        if (!chain)
        {
            return request.ForeignOwnerPass && request.PeriodKey == period;
        }

        if (request.CascadeAppend?.Contains(period) == true)
        {
            return false;
        }

        return request.CascadePeriods is { } own
            ? !own.Contains(period) && request.CascadeSeeds is null or { Length: 0 }
            : request.SkipUnchanged && request.ScreenPeriods?.Contains(period) != true;
    }

    /// <summary>Why the month would be calculated all the same; <c>null</c> - it would be left out.</summary>
    /// <remarks>
    /// "Another reason" - the month's own value, row, registry or source changed, or a month this chain has not calculated: its numbers
    /// may well change now, but leaving it out of this chain takes nothing from it, the other change has a job of its own.
    /// </remarks>
    private async Task<string?> NeededBecauseAsync(
        RecalculationRequest request, int period, MonthRun? previous, IReadOnlyList<int> open, bool chain, long seenUpTo,
        CancellationToken ct)
    {
        if (previous is null)
        {
            return NeededOther;
        }

        var reads = await CrossReadsAsync(request.DocumentId, ct).ConfigureAwait(false);
        if (chain && request.CascadePeriods is null)
        {
            var press = new MonthProbe(period, previous.Id, seenUpTo, OwnChangesOnly: false);
            var planned = await ChangedMonthsCoreAsync(
                    request, [period], open.Count > 0 ? open : [period], [], reads, ct, press)
                .ConfigureAwait(false);
            return !planned.Contains(period) ? null : press.ReadsAChange ? NeededRead : NeededOther;
        }

        var year = period / 100;
        var months = await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == request.DocumentId && i.PeriodKeyValue > year * 100 && i.PeriodKeyValue <= (year * 100) + 99
                        && i.PeriodKeyValue != period)
            .Select(i => i.PeriodKeyValue).Distinct().ToListAsync(ct).ConfigureAwait(false);
        var owners = (await CurrentMonthRunsAsync(request.DocumentId, months, ct).ConfigureAwait(false)).Values
            .OrderBy(r => r.Period).ToList();
        var otherMonth = false;
        if (!chain)
        {
            // The pass is asked for by any month, an earlier or a later one, and only for what the scripts read.
            foreach (var owner in owners.Where(r => r.LastCalculation > previous.LastCalculation))
            {
                if (owner.History?.ChangedAfter(previous.LastCalculation) is not { } changed
                    || (changed.Count > 0 && await ScriptsReadAsync(request.DocumentId, owner.Period, period, changed, ct).ConfigureAwait(false)))
                {
                    return NeededRead;
                }
            }
        }
        else
        {
            var calculated = (request.ChainDone ?? []).Concat(request.CascadePeriods!).ToHashSet();
            foreach (var owner in owners.Where(r => r.Period < period))
            {
                if (await ReadsAChangeAsync(request.DocumentId, owner, previous, period, reads, ct).ConfigureAwait(false))
                {
                    if (calculated.Contains(owner.Period))
                    {
                        return NeededRead;
                    }

                    otherMonth = true;
                }
            }
        }

        if (otherMonth)
        {
            return NeededOther;
        }

        // A mark of the month is a change it reads: leaving months out keeps it in the plan (MarkedByOtherMonthsAsync).
        var own = new MonthProbe(period, previous.Id, seenUpTo, OwnChangesOnly: true);
        var itself = await ChangedMonthsCoreAsync(request, [period], [period], [], reads, ct, own).ConfigureAwait(false);
        return !itself.Contains(period) ? null : own.ReadsAChange ? NeededRead : NeededOther;
    }

    /// <summary>
    /// Keeps the verdicts of a finished chain in the row of its job (<c>itg.JobProgress.Payload</c>, key <c>chainLaterMonths</c>): rows of jobs
    /// stay, old runs are removed. One SELECT then counts a night (operations runbook, "Later months"). A fault is one warning.
    /// </summary>
    private async Task KeepLaterMonthsAsync(long documentId, List<string> verdicts, CancellationToken ct)
    {
        if (verdicts.Count == 0 || lease?.Current?.JobId is not { } jobId)
        {
            return;
        }

        try
        {
            var kept = System.Text.Json.JsonSerializer.Serialize(verdicts);
            await db.Database
                .ExecuteSqlAsync(
                    $"""
                     UPDATE itg.JobProgress SET Payload = JSON_MODIFY(Payload, '$.chainLaterMonths', JSON_QUERY({kept}))
                      WHERE JobId = {jobId} AND ISJSON(Payload) = 1
                     """,
                    ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (logger is not null)
            {
                LogLaterMonthsNotKept(logger, ex, documentId);
            }
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Later months: document {DocumentId}: what leaving out would have done could not be kept in the job. The calculation is not affected.")]
    private static partial void LogLaterMonthsNotKept(ILogger logger, Exception exception, long documentId);

    /// <summary>The one line of a chain: what leaving out would have done.</summary>
    private void ReportLaterMonths(long documentId, List<string> verdicts)
    {
        if (logger is null || verdicts.Count == 0)
        {
            return;
        }

        string Of(string verdict)
        {
            var months = string.Join(
                ',',
                verdicts.Where(v => v.EndsWith(":" + verdict, StringComparison.Ordinal))
                    .Select(v => v[..v.IndexOf(':', StringComparison.Ordinal)]));
            return months.Length == 0 ? "-" : months;
        }

        var (right, unknown, wrong) = (Of(LeftOutRight), Of(LeftOutUnknown), Of(LeftOutWrong));
        var (read, other) = (Of(NeededRead), Of(NeededOther));
        if (unknown != "-" || wrong != "-")
        {
            LogLaterMonthsDoubtful(logger, documentId, right, unknown, wrong, read, other);
        }
        else
        {
            LogLaterMonths(logger, documentId, right, read, other);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Later months: document {DocumentId}: would be left out, numbers did not change: {Right}; needed, they read a change: {Read}; needed for another reason: {Other}.")]
    private static partial void LogLaterMonths(ILogger logger, long documentId, string right, string read, string other);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Later months: document {DocumentId}: would be left out, numbers did not change: {Right}; not known whether they changed: {Unknown}; CHANGED: {Wrong}; needed, they read a change: {Read}; needed for another reason: {Other}. Do not switch the skipping on.")]
    private static partial void LogLaterMonthsDoubtful(
        ILogger logger, long documentId, string right, string unknown, string wrong, string read, string other);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Later months: document {DocumentId}, month {Period} would be left out WRONGLY: its numbers changed in columns {Columns} ({Count} in all). Do not switch the skipping on.")]
    private static partial void LogMonthLeftOutWrong(ILogger logger, long documentId, int period, string columns, int count);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Later months: document {DocumentId}, month {Period}: whether it could be left out was not decided. Its calculation is not affected.")]
    private static partial void LogLaterMonthNotJudged(ILogger logger, Exception exception, long documentId, int period);
}
