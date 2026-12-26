// src/Ecr.Application/Documents/PatchCellsHandler.IntegrationLocks.cs
using System.Globalization;
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
using Ecr.Domain.Errors;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// fx-permit-rows-year-locks: a batch of an integration writes several tables of one document, and in a year sheet each of them needs
/// the locks of many months. They are taken in one pass for the document, in the order of all writers: table after table, the second
/// one would come back to a lower sheet or month and could wait for a writer that waits for the first one.
/// </summary>
public sealed partial class PatchCellsHandler
{
    /// <summary>An integration writes here what several months show.</summary>
    private static bool LocksMonthsOfTheYear(RequestContext context)
        => context.IntegrationSharedMonths.Count > 0 || context.IntegrationOwnerMonths.Count > 0 || context.IntegrationNewRowMonths.Count > 0;

    /// <summary>The documents of the batch whose locks are taken in one pass.</summary>
    private static HashSet<long> DocumentsLockedAtOnce(IEnumerable<PatchItem> items)
        => [.. items.Where(i => LocksMonthsOfTheYear(i.Context)).Select(i => i.Context.Instance.DocumentId)];

    /// <summary>All locks of the document: the structure, then the sheets and months of all its tables, ascending.</summary>
    /// <param name="ofDocument">Tables of one document.</param>
    /// <param name="isolate">A refusal takes only these tables out of the batch.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task EnterDocumentAtOnceAsync(List<PatchItem> ofDocument, bool isolate, CancellationToken ct)
    {
        try
        {
            var documentId = ofDocument[0].Context.Instance.DocumentId;
            var version = await sheetGate
                .EnterStructureForPeriodAsync(documentId, exclusive: false, ofDocument.Min(i => i.Context.Instance.PeriodKey), ct)
                .ConfigureAwait(false);

            foreach (var context in ofDocument.Select(i => i.Context))
            {
                await PrepareRowMirrorAsync(context, ct).ConfigureAwait(false);
                context.MirrorIsPrepared = true;
            }

            var (all, exclusive) = LocksOf(ofDocument.Select(i => i.Context));
            var statuses = await RowWriteLock
                .ForRowsAsync(() => sheetGate.EnterSheetsWithRowsAsync(documentId, all, exclusive, ct))
                .ConfigureAwait(false);
            var held = new HeldLocks(version, all.Zip(statuses).ToDictionary(s => s.First, s => s.Second));
            foreach (var item in ofDocument)
            {
                item.Context.Held = held;
            }
        }
        catch (EcrException ex) when (isolate)
        {
            foreach (var item in ofDocument)
            {
                item.TxFailure = ex;
            }
        }
    }

    /// <summary>All sheets and months of several tables, in the order of all writers: sheet, copy, month.</summary>
    /// <param name="contexts">Tables of one document; their mirrored rows are prepared.</param>
    /// <returns>All of them, and those that get new rows and are locked exclusively.</returns>
    private static (List<SheetPeriod> All, HashSet<SheetPeriod> Exclusive) LocksOf(IEnumerable<RequestContext> contexts)
    {
        var steps = new SortedDictionary<(int SheetDefId, long CopyId, int Period), bool>();
        foreach (var context in contexts)
        {
            foreach (var step in LockPlanOf(context))
            {
                var key = (step.SheetDefId, step.CopyId ?? 0, step.Period);
                steps[key] = steps.GetValueOrDefault(key) || (!step.Reader && NeedsRowLock(context, step.Period));
            }
        }

        return ([.. steps.Keys.Select(Of)], [.. steps.Where(s => s.Value).Select(s => Of(s.Key))]);
    }

    /// <summary>
    /// All sheets of a workbook with the sheets that read them, locked in one call. The structure of the document is locked already.
    /// </summary>
    /// <param name="active">Tables of the workbook; their mirrored rows are prepared.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The states of the sheets, read under the locks.</returns>
    /// <remarks>
    /// Only the first sheet is waited for, while nothing is held (X6-02): a workbook that waited with sheets in hand would stop their
    /// submissions, and behind these everybody who types there. A busy one refuses the workbook (<c>sheetBeingSubmitted</c>), and the
    /// browser and the background job repeat it. New rows are the exception: any open save keeps the exclusive lock away, so they wait;
    /// an import never brings any (<c>ExcelImporter.BaseRowVersion</c>).
    /// </remarks>
    private async Task<Dictionary<SheetPeriod, DocumentStatus>> EnterSheetsOfWorkbookAsync(
        List<WorkbookItem> active, long documentId, CancellationToken ct)
    {
        var (locks, exclusive) = LocksOf(active.Select(i => i.Context));

        // A value of another month may open that month, and the rows of a permit then lock the whole year of the sheet (`EnterMonthsAsync`).
        // The months are taken here, in the same call: afterwards that would go back to an earlier one.
        var years = active
            .Select(i => i.Context)
            .Where(c => (c.ColumnPeriods.Count > 0 || c.AnnualPeriods.Count > 0)
                        && monthRouter is { Enabled: true } && monthRouter.AppliesToTable(c.Table))
            .SelectMany(c => Enumerable.Range(1, 12)
                .Select(m => new SheetPeriod(c.Table.SheetDefId, c.Instance.SheetCopyId, (c.PeriodKey.Year * 100) + m)));
        List<SheetPeriod> all =
        [
            .. locks.Concat(years).Distinct().OrderBy(s => s.SheetDefId).ThenBy(s => s.SheetCopyId ?? 0).ThenBy(s => s.PeriodKey),
        ];
        try
        {
            var statuses = exclusive.Count == 0
                ? await sheetGate.EnterSheetsWaitingForFirstAsync(documentId, all, holdsAny: false, ct).ConfigureAwait(false)
                : await RowWriteLock
                    .ForRowsAsync(() => sheetGate.EnterSheetsWithRowsAsync(documentId, all, exclusive, ct))
                    .ConfigureAwait(false);
            return all.Zip(statuses).ToDictionary(s => s.First, s => s.Second);
        }
        catch (EcrException busy) when (Blame(busy, TableAt(active, busy)) is { } named)
        {
            throw named;
        }
    }

    /// <summary>The table of the workbook that needs the sheet the refusal names; the first one, when it names none.</summary>
    private static long TableAt(List<WorkbookItem> active, EcrException busy)
        => (active.Find(i => LockPlanOf(i.Context).Any(s => string.Equals(
                s.SheetDefId.ToString(CultureInfo.InvariantCulture), busy.Details?.GetValueOrDefault("sheetDefId") as string,
                StringComparison.Ordinal))) ?? active[0]).Id;

    /// <summary>
    /// The state of a sheet read under the locks of the workbook. One that is not among them is never locked afterwards, that would go
    /// back in the order: the workbook is refused as busy, nothing is saved.
    /// </summary>
    private static DocumentStatus StateOf(Dictionary<SheetPeriod, DocumentStatus> held, SheetPeriod sheet)
        => held.TryGetValue(sheet, out var status)
            ? status
            : throw new ConcurrencyConflictException(
                ErrorCodes.SheetBusy,
                $"Sheet {sheet.SheetDefId} of month {sheet.PeriodKey} is not among the sheets the workbook has locked.",
                new Dictionary<string, object?> { ["messageKey"] = RowWriteLock.BusyKey });

    /// <summary>The version of the structure and the states of the sheets, read under the locks of the document.</summary>
    private sealed record HeldLocks(int? StructureVersion, IReadOnlyDictionary<SheetPeriod, DocumentStatus> Statuses);

    private static SheetPeriod Of((int SheetDefId, long CopyId, int Period) key)
        => new(key.SheetDefId, key.CopyId == 0 ? null : key.CopyId, key.Period);

    /// <summary>The locks of the sheets of one table: its own months and the sheets that read its columns.</summary>
    private static IReadOnlyList<DependentReaderLocks.Step> LockPlanOf(RequestContext context)
        => DependentReaderLocks.Plan(
            context.Table.SheetDefId, context.Instance.SheetCopyId, AllInvolvedPeriods(context), context.DependentReaderSheets,
            context.AnnualPeriods.Concat(context.IntegrationSharedMonths).Concat(context.IntegrationNewRowMonths));

    /// <summary>New rows need the exclusive lock of this month: a limit of rows, or a mirrored row in it.</summary>
    private static bool NeedsRowLock(RequestContext context, int period)
        => (period == context.PeriodKey.Value && CreatesRowsUnderCeiling(context))
           || context.MirrorInstances?.Exists(i => i.PeriodKey == period) == true;
}
