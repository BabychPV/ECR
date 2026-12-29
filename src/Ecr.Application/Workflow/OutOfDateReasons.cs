using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Workflow;

/// <summary>
/// The reasons of the history rows for one reader (<see cref="OutOfDateRecord.ForReader"/>): a sheet is asked as what it is in the version of the template that
/// the month stands on (<see cref="SheetsOfOtherMonths"/>), as when the reason was written.
/// </summary>
/// <param name="documents">Documents.</param>
/// <param name="timeline">Versions by month.</param>
/// <param name="columnPaths">Lineage of the tables.</param>
public sealed class OutOfDateReasons(IDocumentStore documents, IProjectVersionTimeline timeline, IColumnPathMapper columnPaths)
{
    /// <summary>The months in which the reader sees a sheet as what it is in the version of each of them.</summary>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="scope">Limits of the reader in the document, for no month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="sheetDefId">Sheet.</param>
    /// <param name="months">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<IReadOnlyList<int>> MonthsOfSheetAsync(
        AccessProfile profile, DocumentReadScope scope, long documentId, int sheetDefId, IReadOnlyCollection<int> months, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var asked = await SheetsOfOtherMonths
            .OfTextAsync(profile, scope, documentId, [.. months.Select(m => (sheetDefId, string.Empty, (int?)m))], documents, timeline, columnPaths, ct)
            .ConfigureAwait(false);
        return [.. months.Where(m => asked(sheetDefId, m)?.All(scope.InPeriod(new PeriodKey(m)).CanReadSheet) == true)];
    }

    /// <summary>Reads what is needed for all the rows at once; nothing when no reason names a sheet or the reader has no limits.</summary>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="scope">Limits of the reader in the document, for no month.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="rows">Reasons with the months of their rows.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Reason and month of its row → what the reader is told.</returns>
    public async Task<Func<string?, int, string?>> ForReaderAsync(
        AccessProfile profile, DocumentReadScope scope, long documentId, IReadOnlyCollection<(string? Reason, int PeriodKey)> rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(rows);
        var named = new HashSet<(int SheetDefId, string Code, int? PeriodKey)>();
        foreach (var (reason, periodKey) in rows)
        {
            foreach (var (sheet, code, month, anyMonth) in OutOfDateRecord.SheetsOf(reason))
            {
                named.Add((sheet, code, periodKey));
                if (month is not null || anyMonth)
                {
                    named.Add((sheet, code, month));
                }
            }
        }

        if (named.Count == 0)
        {
            return (reason, _) => reason;
        }

        var asked = await SheetsOfOtherMonths.OfTextAsync(profile, scope, documentId, named, documents, timeline, columnPaths, ct).ConfigureAwait(false);
        bool InAll(int sheet, int? month, Func<int, bool> sees) => asked(sheet, month)?.All(sees) == true;
        return (reason, periodKey) =>
        {
            var readable = scope.InPeriod(new PeriodKey(periodKey));
            return OutOfDateRecord.ForReader(
                reason,
                (sheet, month) => InAll(sheet, periodKey, readable.CanReadSheet)
                                  && (month is not { } m || InAll(sheet, m, scope.InPeriod(new PeriodKey(m)).CanReadSheet)),
                (sheet, month) => InAll(sheet, periodKey, readable.SeesWholeSheet) && InAll(sheet, month, id => readable.SeesWholeSheet(id, month)));
        };
    }
}
