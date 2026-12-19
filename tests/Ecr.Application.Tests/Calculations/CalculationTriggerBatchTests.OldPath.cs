// tests/Ecr.Application.Tests/Calculations/CalculationTriggerBatchTests.OldPath.cs
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Workflow;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Tests.Calculations;

public sealed partial class CalculationTriggerBatchTests
{
    /// <summary>
    /// ⛔ СТАРИЙ поштучний шлях — дослівна копія <c>CalculationTrigger.RequestAsync</c> / <c>WritableAsync</c> /
    /// <c>AllApprovedAsync</c> / <c>EnqueueSubmittedAsync</c> з origin/main 99930f519 (до пакета). Не правити: це еталон рівності.
    /// </summary>
    private sealed class OldPath(
        IBackgroundJobScheduler jobs,
        IPeriodStore periods,
        IWorkflowStore workflow,
        IDocumentStore documents,
        IDocumentSheetCopyStore sheetCopies)
    {
        public async Task<string?> RequestAsync(long documentId, PeriodKey periodKey, CancellationToken ct)
        {
            if (!await WritableAsync(documentId, periodKey, ct).ConfigureAwait(false))
            {
                return null;
            }

            return await EnqueueSubmittedAsync(CalculationTrigger.AutoTargetOf(documentId, periodKey), documentId, periodKey, ct)
                .ConfigureAwait(false);
        }

        private async Task<bool> WritableAsync(
            long documentId, PeriodKey periodKey, CancellationToken ct, bool ignoreAllApproved = false, DocumentWritability? document = null,
            bool adminClosed = false)
        {
            var state = document?.States is { } states && states.TryGetValue(periodKey.Value, out var known)
                ? known
                : await periods.FindPeriodStateAsync(documentId, periodKey.Value, ct).ConfigureAwait(false);
            if (state is not { } periodState || periodState == PeriodState.Scheduled)
            {
                return false;
            }

            // ✎ recalc-window: вікно — після стану (з пам'яті сховища, без нового запиту); раз на документ пакета.
            if (!adminClosed)
            {
                var window = document?.Window
                             ?? await periods.FindRecalculationWindowAsync(documentId, ct).ConfigureAwait(false);
                if (document is not null)
                {
                    document.Window = window;
                }

                if (RecalculationWritePolicy.Check(window, periodState, hasSubmittedSheets: false) != RecalculationWriteDenial.None)
                {
                    return false;
                }
            }

            var archived = document?.Archived
                           ?? await periods.IsDocumentProjectArchivedOrArchivingAsync(documentId, ct).ConfigureAwait(false);
            if (document is not null)
            {
                document.Archived = archived;
            }

            if (archived)
            {
                return false;
            }

            if (ignoreAllApproved)
            {
                return true;
            }

            var sheets = document?.Sheets is { } byPeriod && byPeriod.TryGetValue(periodKey.Value, out var prefetched)
                ? prefetched
                : await workflow.GetSheetsAsync(documentId, periodKey, ct).ConfigureAwait(false);
            return !await AllApprovedAsync(documentId, sheets, ct, document).ConfigureAwait(false);
        }

        private async Task<bool> AllApprovedAsync(
            long documentId, IReadOnlyList<ApprovalState> sheets, CancellationToken ct,
            DocumentWritability? document = null)
        {
            bool Approved(int sheetId, long? copyId) => sheets.Any(s =>
                s.SheetDefId == sheetId && s.SheetCopyId == copyId && s.Status == DocumentStatus.Approved);

            var included = document?.Included ?? await documents.GetIncludedSheetIdsAsync(documentId, ct).ConfigureAwait(false);
            if (document is not null)
            {
                document.Included = included;
            }

            if (included.Count == 0)
            {
                return sheets.Count > 0 && sheets.All(s => s.Status == DocumentStatus.Approved);
            }

            var copiesBySheet = document?.CopiesBySheet
                                ?? (await sheetCopies.ListGroupsAsync(documentId, ct).ConfigureAwait(false))
                                    .ToDictionary(g => g.SheetDefId, g => g.Copies);
            if (document is not null)
            {
                document.CopiesBySheet = copiesBySheet;
            }

            return included.All(sheetId => Approved(sheetId, null)
                && (copiesBySheet.GetValueOrDefault(sheetId) ?? []).All(c => Approved(sheetId, c.SheetCopyId)));
        }

        private Task<string> EnqueueSubmittedAsync(
            string target, long documentId, PeriodKey periodKey, CancellationToken ct)
        {
            var payload = new
            {
                DocumentId = documentId,
                PeriodKey = periodKey.Value,
                TriggeredByUserId = (int?)null,
                SheetDefId = (int?)null,
                RecalculateSubmitted = true,
            };

            return jobs.EnqueueCoalescedAsync<IRecalculationJob>(target, payload, ct, createdByUserId: null);
        }

        private sealed class DocumentWritability
        {
            public IReadOnlyDictionary<int, PeriodState?>? States { get; set; }

            public IReadOnlyDictionary<int, IReadOnlyList<ApprovalState>>? Sheets { get; set; }

            public bool? Archived { get; set; }

            public RecalculationWindowState? Window { get; set; }

            public IReadOnlyList<int>? Included { get; set; }

            public Dictionary<int, IReadOnlyList<SheetCopyOrdinal>>? CopiesBySheet { get; set; }
        }
    }
}
