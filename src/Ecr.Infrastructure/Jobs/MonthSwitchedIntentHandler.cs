// src/Ecr.Infrastructure/Jobs/MonthSwitchedIntentHandler.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// G10: a calculation has put a new run into use and could not finish. What it had left to do (<see cref="RecalcIntents.MonthSwitched"/>): tell the
/// documents that read the month, mark the submitted sheets whose numbers have changed, and note the changed drafts of a month closed for input. The month
/// itself is not calculated again.
/// </summary>
/// <remarks>
/// Both may be done twice: the jobs of the readers are coalesced, and a sheet with a mark from after the switch gets no second one. A sheet approved in
/// between keeps its numbers and gets the entry in the journal only; one submitted again shows the new numbers already and gets none.
/// </remarks>
public sealed class MonthSwitchedIntentHandler(EcrDbContext db, IRecalculationCompletionHook hook, IAuditWriter audit, IClock clock)
    : IRecalcIntentHandler
{
    /// <inheritdoc />
    public string Kind => RecalcIntents.MonthSwitched;

    /// <inheritdoc />
    public async Task<RecalcIntentOutcome> DispatchAsync(string payloadJson, CancellationToken ct)
    {
        var p = RecalcIntents.Read<RecalcIntents.MonthSwitchedPayload>(payloadJson);
        var project = db.Documents.Where(d => d.Id == p.DocumentId).Join(db.Projects, d => d.ProjectId, x => x.Id, (_, x) => x);
        var target = await RecalcIntentTarget
            .OfProjectAsync(db, project, $"Document {p.DocumentId}", [p.PeriodKey], ct).ConfigureAwait(false);
        if (target.ClosedReason is { } reason)
        {
            return RecalcIntentOutcome.Closed(reason);
        }

        if (p.TellReaders)
        {
            await hook.OnSucceededAsync(await SwitchedAsync(p, ct).ConfigureAwait(false), p.SourceHop, ct).ConfigureAwait(false);
            if (hook.QueueingFailed)
            {
                return new RecalcIntentOutcome(false);
            }
        }

        await MarkAsync(p, ct).ConfigureAwait(false);
        await NoteClosedAsync(p, ct).ConfigureAwait(false);
        return new RecalcIntentOutcome(true);
    }

    /// <summary>What the hook would have been told. Months the job had not proven stay unproven: the page adds the ones it holds.</summary>
    private async Task<ChangedPeriodsDictionary> SwitchedAsync(RecalcIntents.MonthSwitchedPayload p, CancellationToken ct)
    {
        // Cleaned up meanwhile: nobody can say any more which months it had. A run that had none at the switch has not lost any.
        var gone = !p.ReplacedHadNoResults && p.ReplacedRunId is { } replaced
            && !await db.CalculationResults.AsNoTracking()
                .AnyAsync(r => r.PeriodKey == p.PeriodKey && r.DocumentId == p.DocumentId && r.CalculationRunId == replaced, ct)
                .ConfigureAwait(false);
        return new ChangedPeriodsDictionary
        {
            [p.DocumentId] = [p.PeriodKey],
            PersonEdit = p.PersonEdit,
            SomeSourceMonths = gone || p.SourceMonths.Count == 0
                ? null
                : new Dictionary<int, IReadOnlySet<int>> { [p.PeriodKey] = p.SourceMonths.ToHashSet() },
            SourceMonthsUnknown = gone || p.SourceMonthsUnknown,
            ReplacedRuns = p.ReplacedRunId is { } run ? [new SupersededRun(run, p.PeriodKey, p.DocumentId)] : [],
        };
    }

    private async Task MarkAsync(RecalcIntents.MonthSwitchedPayload p, CancellationToken ct)
    {
        if (p.Sheets.Count == 0 && !p.AllSubmitted)
        {
            return;
        }

        // Submitted when the numbers changed, and no mark since. One seek by the document and its months.
        int[] months = p.AllSubmitted ? [p.PeriodKey / 100 * 100, (p.PeriodKey / 100 * 100) + 99] : [.. p.Sheets.Select(s => s.PeriodKey)];
        var (from, to) = (months.Min(), months.Max());
        var separator = SheetCopyNaming.StateKeySeparator.ToString();
        var unmarked = await db.Database
            .SqlQuery<UnmarkedSheet>($"""
                SELECT a.SheetDefId, a.SheetCopyId, a.PeriodKey
                  FROM wf.ApprovalState AS a
                 WHERE a.DocumentId = {p.DocumentId} AND a.PeriodKey BETWEEN {from} AND {to} AND a.Status IN (1, 2) AND a.SubmittedAt <= {p.At}
                   AND NOT EXISTS (SELECT 1
                                     FROM aud.StructureChange AS c
                                    WHERE c.EntityType = {RecalculationSkips.AuditEntityType}
                                      AND c.Operation = {RecalculationSkips.AuditRecalculatedAfterSubmission} AND c.ChangedAt >= {p.At}
                                      AND c.CorrelationId = CONCAT({RecalculationSkips.AuditCorrelationPrefix}, CAST(a.DocumentId AS nvarchar(20)), N':',
                                          CAST(a.SheetDefId AS nvarchar(12)),
                                          CASE WHEN a.SheetCopyId IS NULL THEN N'' ELSE CONCAT({separator}, CAST(a.SheetCopyId AS nvarchar(20))) END,
                                          N':', CAST(a.PeriodKey AS nvarchar(12))))
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var changed = p.Sheets.ToHashSet();
        foreach (var month in unmarked
                     .Where(s => p.AllSubmitted || changed.Contains(new RecalcIntents.SwitchedSheet(s.SheetDefId, s.SheetCopyId, s.PeriodKey)))
                     .GroupBy(s => s.PeriodKey)
                     .OrderBy(g => g.Key))
        {
            await SubmittedSheetRecalcLog
                .WriteAsync(
                    db, audit, clock, p.DocumentId, month.Key, [.. month.Select(s => (s.SheetDefId, s.SheetCopyId))], ct,
                    changedByUserId: p.UserId ?? 0, source: "interruptedRun",
                    stored: Stored(p, month.Select(s => (s.SheetDefId, s.SheetCopyId, s.PeriodKey))))
                .ConfigureAwait(false);
        }
    }

    /// <summary>Drafts of a month closed for input; a sheet submitted or approved in between gets no entry of this kind, as when the job writes it.</summary>
    private async Task NoteClosedAsync(RecalcIntents.MonthSwitchedPayload p, CancellationToken ct)
    {
        foreach (var month in (p.ClosedSheets ?? []).GroupBy(s => s.PeriodKey).OrderBy(g => g.Key))
        {
            await SubmittedSheetRecalcLog
                .WriteInputClosedSheetsAsync(
                    db, audit, clock, p.DocumentId, month.Key, [.. month.Select(s => (s.SheetDefId, s.SheetCopyId, s.OnlyYearTotal))], ct,
                    changedByUserId: p.UserId ?? 0, source: "interruptedRun",
                    stored: Stored(p, month.Select(s => (s.SheetDefId, s.SheetCopyId, s.PeriodKey))))
                .ConfigureAwait(false);
        }
    }

    private static Dictionary<string, DateTime> Stored(
        RecalcIntents.MonthSwitchedPayload p, IEnumerable<(int SheetDefId, long? SheetCopyId, int PeriodKey)> sheets)
        => sheets.ToDictionary(
            s => RecalculationSkips.AuditCorrelation(p.DocumentId, s.SheetDefId, s.PeriodKey, s.SheetCopyId), _ => p.At, StringComparer.Ordinal);

    private sealed record UnmarkedSheet(int SheetDefId, long? SheetCopyId, int PeriodKey);
}
