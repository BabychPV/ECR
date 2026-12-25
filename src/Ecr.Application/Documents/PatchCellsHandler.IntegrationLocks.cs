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
            var version = await sheetGate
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

            var all = steps.Keys.Select(Of).ToList();
            var exclusive = steps.Where(s => s.Value).Select(s => Of(s.Key)).ToHashSet();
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
