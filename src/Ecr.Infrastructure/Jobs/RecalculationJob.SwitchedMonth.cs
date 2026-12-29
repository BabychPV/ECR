// src/Ecr.Infrastructure/Jobs/RecalculationJob.SwitchedMonth.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Application.Recalculation;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// G10: the documents that read a month are told, and its submitted sheets are marked, only after the switch of the runs. A process that ends in between
/// takes both with it, and the next calculation can't see them: it compares with the new run. So the switch stores what is left to do
/// (<see cref="RecalcIntents.MonthSwitched"/>), and the job closes it when it has done it itself.
/// </summary>
/// <remarks>
/// Price: a month of a source, or one with a changed number in a submitted sheet or closed for input, one command in the switch and one at the end; the
/// entries of its sheets are written after one more question, in a transaction of their own. A month of a source also asks in the switch, by key, whether
/// the replaced run has a result. No other month pays.
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>The template of the document of this job, read with the question whether the document exists; <c>null</c> - not known.</summary>
    private int? _documentTemplateId;

    /// <summary>
    /// When the last switch has stored the entry of a sheet for the dispatcher as well, by the correlation of the sheet and its month
    /// (<see cref="SubmittedSheetRecalcLog.WriteEntriesAsync"/>). At most the sheets of the document in the months of the job.
    /// </summary>
    private readonly Dictionary<string, DateTime> _storedEntries = new(StringComparer.Ordinal);

    /// <summary>Whether the document exists. Its template comes with the answer.</summary>
    private async Task<bool> DocumentExistsAsync(long documentId, CancellationToken ct)
    {
        var found = await db.Documents.AsNoTracking()
            .Where(d => d.Id == documentId)
            .Select(d => new
            {
                Template = d.TemplateId ?? db.Projects
                    .Where(p => p.Id == d.ProjectId)
                    .Join(db.TemplateVersions, p => p.TemplateVersionId, v => v.Id, (_, v) => (int?)v.TemplateId)
                    .FirstOrDefault(),
            })
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);
        _documentTemplateId = found?.Template;
        return found is not null;
    }

    /// <summary>
    /// Whether another document may read the one of this job. No command: the links are in the memory of the process (the hook asks for the same ones at
    /// the end of the job).
    /// </summary>
    private async Task<bool> MayBeReadAsync(RecalculationRequest request, CancellationToken ct)
    {
        if (outbox is null || gateCache is null || completionHook is null || request.DocumentId <= 0
            || request.SourceHop >= RegistryImpactRecalculationRequest.MaxHops)
        {
            return false;
        }

        var gate = await gateCache.GetAsync(db, ct).ConfigureAwait(false);
        return gate.Links.Count > 0
            && (_documentTemplateId is not { } template || gate.Links.Any(l => l.SourceTemplateId == template));
    }

    /// <summary>Stores what is left to do after the switch of a month. Within the transaction of the switch, its last statement.</summary>
    /// <param name="request">The job.</param>
    /// <param name="period">The month.</param>
    /// <param name="runId">The run that comes into use.</param>
    /// <param name="replacedRunId">The run it replaces.</param>
    /// <param name="tellReaders">The numbers of a source may have changed.</param>
    /// <param name="results">Submitted sheets with a changed result.</param>
    /// <param name="formulas">What the formulas have written.</param>
    /// <param name="closedOfFormulas">Sheets with a number that the formulas have changed, when the month is closed for input.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>What the job closes when it has done it; empty - nothing is left to do.</returns>
    private async Task<IReadOnlyList<RecalcIntentTicket>> StoreSwitchedMonthAsync(
        RecalculationRequest request, int period, long runId, long? replacedRunId, bool tellReaders, SubmittedSheetChanges results,
        FormulaWriteOutputs? formulas, IReadOnlyList<(int SheetDefId, long? SheetCopyId, bool OnlyYearTotal)> closedOfFormulas, CancellationToken ct)
    {
        if (outbox is null || request.DocumentId <= 0)
        {
            return [];
        }

        // The sheet of the approver of the current step is his own work (M5): no mark, as in the journal of the sheets.
        RecalcIntents.SwitchedSheet[] sheets =
        [
            .. results.Items
                .Where(s => s.DocumentId == request.DocumentId)
                .Select(s => new RecalcIntents.SwitchedSheet(s.SheetDefId, s.SheetCopyId, s.PeriodKey))
                .Concat((formulas?.SubmittedWritten ?? []).Select(s => new RecalcIntents.SwitchedSheet(s.SheetDefId, s.CopyId, period)))
                .Concat((formulas?.SubmittedYearWritten ?? []).Select(s => new RecalcIntents.SwitchedSheet(s.SheetDefId, null, s.PeriodKey)))
                .Where(s => request.ApproverSheets?.Contains(s.SheetDefId) != true)
                .Distinct(),
        ];
        RecalcIntents.ClosedSheet[] closed =
        [
            .. results.InputClosedItems
                .Where(s => s.DocumentId == request.DocumentId)
                .Select(s => new RecalcIntents.ClosedSheet(s.SheetDefId, s.SheetCopyId, s.PeriodKey, s.OnlyYearTotal))
                .Concat(closedOfFormulas.Select(s => new RecalcIntents.ClosedSheet(s.SheetDefId, s.SheetCopyId, period, s.OnlyYearTotal)))
                .GroupBy(s => (s.PeriodKey, s.SheetDefId, s.SheetCopyId))
                .Select(g => g.First() with { OnlyYearTotal = g.All(s => s.OnlyYearTotal) }),
        ];
        if (!tellReaders && sheets.Length == 0 && closed.Length == 0)
        {
            return [];
        }

        var at = clock.UtcNow;
        foreach (var (sheetDefId, copyId, month) in sheets.Concat(
                     closed.Select(s => new RecalcIntents.SwitchedSheet(s.SheetDefId, s.SheetCopyId, s.PeriodKey))))
        {
            _storedEntries[RecalculationSkips.AuditCorrelation(request.DocumentId, sheetDefId, month, copyId)] = at;
        }

        var monthsUnknown = NobodySaysTheMonths(request);
        var replacedHadNoResults = tellReaders && !monthsUnknown && replacedRunId is { } replaced
            && !await db.CalculationResults.AsNoTracking()
                .AnyAsync(r => r.PeriodKey == period && r.DocumentId == request.DocumentId && r.CalculationRunId == replaced, ct)
                .ConfigureAwait(false);
        return await outbox
            .AddForCallerAsync(
                RecalcIntents.MonthSwitched,
                RecalcIntents.ForSwitchedMonth(
                    new RecalcIntents.MonthSwitchedPayload(
                        request.DocumentId, period, runId, replacedRunId, at, tellReaders, request.SourceHop,
                        request.PersonEdit || _coversPersonEdit,
                        [.. (request.SourceMonths ?? []).Where(m => m != SourceDocumentChangeHook.OtherMonths).Distinct().Order()],
                        monthsUnknown, sheets, AllSubmitted: false, request.TriggeredByUserId, closed, replacedHadNoResults)),
                [], ct)
            .ConfigureAwait(false);
    }

    /// <summary>F104: asked for by a write that does not say its months, or merged with one.</summary>
    private static bool NobodySaysTheMonths(RecalculationRequest request)
        => request is { RecalculateSubmitted: true, PeriodKey: not null, SourceHop: 0, SourceMonths: not { Length: > 0 }, TriggeredByUserId: null };

    /// <summary>The readers are told and the sheets are marked: nothing is left for the dispatcher.</summary>
    private Task CloseSwitchedMonthsAsync(IReadOnlyCollection<RecalcIntentTicket> tickets, CancellationToken ct)
        => outbox is null || tickets.Count == 0 ? Task.CompletedTask : outbox.DoneByCallerAsync(tickets, ct);

    /// <summary>The same after an interruption, which is what the job reports: an intent that stays open is only done once more.</summary>
    private async Task CloseAfterInterruptionAsync(IReadOnlyCollection<RecalcIntentTicket> tickets, CancellationToken deadline)
    {
        try
        {
            await CloseSwitchedMonthsAsync(tickets, deadline).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The time for the end of the job is over; the dispatcher finds the intent.
        }
    }
}
