// src/Ecr.Application/Documents/PatchCellsHandler.IntegrationLocks.cs
using Ecr.Application.Errors;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.Enums;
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
            await sheetGate
                .EnterStructureForPeriodAsync(documentId, exclusive: false, ofDocument.Min(i => i.Context.Instance.PeriodKey), ct)
                .ConfigureAwait(false);

            var steps = new SortedDictionary<(int SheetDefId, long CopyId, int Period), bool>();
            foreach (var context in ofDocument.Select(i => i.Context))
            {
                await PrepareRowMirrorAsync(context, ct).ConfigureAwait(false);
                context.MirrorIsPrepared = true;
                foreach (var step in LockPlanOf(context))
                {
                    var key = (step.SheetDefId, step.CopyId ?? 0, step.Period);
                    steps[key] = steps.GetValueOrDefault(key) || (!step.Reader && NeedsRowLock(context, step.Period));
                }
            }

            // An exclusive lock is taken in its place; what lies between two of them goes in one call.
            var all = steps.Keys.Select(k => new SheetPeriod(k.SheetDefId, k.CopyId == 0 ? null : k.CopyId, k.Period)).ToList();
            IReadOnlyList<DocumentStatus> statuses = [];
            var shared = new List<SheetPeriod>();
            foreach (var (key, exclusive) in steps)
            {
                long? copy = key.CopyId == 0 ? null : key.CopyId;
                if (!exclusive)
                {
                    shared.Add(new SheetPeriod(key.SheetDefId, copy, key.Period));
                    continue;
                }

                await EnterSharedAsync().ConfigureAwait(false);
                await RowWriteLock
                    .EnterAsync(sheetGate, documentId, key.SheetDefId, new PeriodKey(key.Period), ct, copy)
                    .ConfigureAwait(false);
            }

            await EnterSharedAsync().ConfigureAwait(false);

            // The states are read after the last lock. In several calls the first ones were read too early: ask again, the locks are held.
            if (steps.ContainsValue(true))
            {
                statuses = await sheetGate.EnterSheetsAsync(documentId, all, ct).ConfigureAwait(false);
            }

            var locked = all.Zip(statuses).ToDictionary(s => s.First, s => s.Second);
            foreach (var item in ofDocument)
            {
                item.Context.LockedStatuses = locked;
            }

            async Task EnterSharedAsync()
            {
                if (shared.Count > 0)
                {
                    statuses = await sheetGate.EnterSheetsAsync(documentId, shared, ct).ConfigureAwait(false);
                    shared = [];
                }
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
