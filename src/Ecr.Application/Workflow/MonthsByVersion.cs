using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;
using NamedMonths = Ecr.Application.Documents.NamedMonths;

namespace Ecr.Application.Workflow;

/// <summary>
/// Whether a text may name months of a document whose sheets are read by the checked one. A month may stand on another version of the template than the sheets of
/// the document: a sheet is asked there as what it is in that version (<see cref="SheetsOfOtherMonths"/>).
/// </summary>
/// <param name="documents">Documents and their sheets.</param>
/// <param name="timeline">Versions by month.</param>
/// <param name="columnPaths">Lineage of the tables.</param>
public sealed class MonthsByVersion(IDocumentStore documents, IProjectVersionTimeline timeline, IColumnPathMapper columnPaths)
{
    /// <summary>
    /// What was read in this request, without the limits of the reader: the sheets of a check mostly name the same months.
    /// </summary>
    private readonly Dictionary<(long DocumentId, string Months), (IReadOnlyCollection<int> Sheets, Func<int, int?, IReadOnlyList<int>?> There)> _read = [];

    /// <summary>Whether the reader sees something of the document in every one of the months.</summary>
    /// <param name="months">This service; <c>null</c> - factories of tests: with several versions in the project nothing is seen.</param>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<bool> SeesAllAsync(
        MonthsByVersion? months, IAccessDecisionService access, AccessProfile profile, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(periodKeys);
        if (!DocumentSheetVisibility.HasRestrictions(profile))
        {
            return true;
        }

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        if (scope.Snapshot.Sheets.Select(s => s.TemplateVersionId).Distinct().Count() < 2)
        {
            var sheets = await NamedMonths.SheetsAsync(months?.Documents, documentId, ct).ConfigureAwait(false);
            return periodKeys.All(m => NamedMonths.MonthOfSheets(scope, m, sheets));
        }

        if (months is null)
        {
            return false;
        }

        var (ofDocument, there) = await months.ReadAsync(profile, scope, documentId, periodKeys, ct).ConfigureAwait(false);
        return periodKeys.All(m => new PeriodKey(m).IsValid
                                   && ofDocument.Any(s => there(s, m)?.All(scope.InPeriod(new PeriodKey(m)).CanReadSheet) == true));
    }

    private IDocumentStore Documents => documents;

    private async Task<(IReadOnlyCollection<int> Sheets, Func<int, int?, IReadOnlyList<int>?> There)> ReadAsync(
        AccessProfile profile, DocumentReadScope scope, long documentId, IReadOnlyCollection<int> periodKeys, CancellationToken ct)
    {
        var key = (documentId, string.Join(',', periodKeys.Order()));
        if (!_read.TryGetValue(key, out var read))
        {
            var sheets = await NamedMonths.SheetsAsync(documents, documentId, ct).ConfigureAwait(false) ?? [.. scope.Snapshot.Sheets.Select(s => s.Id)];
            var named = sheets.SelectMany(_ => periodKeys, (sheet, month) => (sheet, string.Empty, (int?)month)).ToList();
            _read[key] = read = (
                sheets,
                await SheetsOfOtherMonths.OfTextAsync(profile, scope, documentId, named, documents, timeline, columnPaths, ct).ConfigureAwait(false));
        }

        return read;
    }
}
