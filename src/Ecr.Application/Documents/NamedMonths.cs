using System.Globalization;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// One rule for every refusal and mark that names months, or sheets with their months, of a document: only what the reader may see, by the
/// limits of that very document (a source document has its own). One hidden month - no month is named, and the text says so.
/// </summary>
public static class NamedMonths
{
    /// <summary>
    /// The question "does the reader see this month of this document" (<see cref="DocumentSheetVisibility.SeesMonth"/>). It does not ask whether
    /// the document may be opened: <see cref="SourceDocumentNames"/> does. The limits of a document are read once, so it is for one request.
    /// </summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="documents">Where the sheets of a document are read (<see cref="SheetsAsync"/>).</param>
    /// <param name="inEveryVersion">
    /// A sheet counts when it is seen in every version of the template that the project uses: the month may stand on another one than the sheets that are read.
    /// </param>
    public static Func<long, int, CancellationToken, Task<bool>> For(
        IAccessDecisionService access, AccessProfile profile, IDocumentStore? documents, bool inEveryVersion = false)
    {
        var read = new Dictionary<long, (DocumentReadScope Scope, IReadOnlyCollection<int>? Sheets)>();
        return async (documentId, periodKey, ct) =>
        {
            if (!DocumentSheetVisibility.HasRestrictions(profile))
            {
                return true;
            }

            if (!read.TryGetValue(documentId, out var limits))
            {
                read[documentId] = limits = (
                    await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false),
                    await SheetsAsync(documents, documentId, ct).ConfigureAwait(false));
            }

            return inEveryVersion && limits.Sheets is { } sheets
                ? sheets.Any(s => limits.Scope.InOtherVersions(s).Append(s).All(id => Sheet(limits.Scope, periodKey, id)))
                : MonthOfSheets(limits.Scope, periodKey, limits.Sheets);
        };
    }

    /// <summary>
    /// The sheets the document has. A role may open a month for a sheet of the template that this document was made without: the grid of
    /// that month shows nothing then, and the month is not named.
    /// </summary>
    /// <param name="documents">Documents; <c>null</c> - factories of tests: every sheet of the template counts.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>null</c> - not known, every sheet of the template counts.</returns>
    public static async Task<IReadOnlyCollection<int>?> SheetsAsync(IDocumentStore? documents, long documentId, CancellationToken ct)
        => documents is not null
           && await documents.GetIncludedSheetIdsAsync(documentId, ct).ConfigureAwait(false) is { Count: > 0 } sheets ? sheets : null;

    /// <summary>Whether the reader sees one of these sheets in the month.</summary>
    /// <param name="scope">Limits of the reader in the document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetDefIds">Sheets of the document (<see cref="SheetsAsync"/>); <c>null</c> - not known, any sheet of the template.</param>
    public static bool MonthOfSheets(DocumentReadScope scope, int periodKey, IReadOnlyCollection<int>? sheetDefIds)
        => sheetDefIds is null
            ? DocumentSheetVisibility.SeesMonth(scope, periodKey, sheetCodes: null)
            : sheetDefIds.Any(sheet => Sheet(scope, periodKey, sheet));

    /// <summary>Whether the reader sees the sheet in the month; the limits of the document are read already.</summary>
    /// <param name="scope">Limits of the reader in the document.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetDefId">Sheet.</param>
    public static bool Sheet(DocumentReadScope scope, int periodKey, int sheetDefId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return new PeriodKey(periodKey).IsValid && scope.InPeriod(new PeriodKey(periodKey)).CanReadSheet(sheetDefId);
    }

    /// <summary>Whether the reader sees something of the document in the month; the limits of the document are read already.</summary>
    /// <param name="scope">Limits of the reader in the document; <c>null</c> - he has none.</param>
    /// <param name="periodKey">Month.</param>
    /// <param name="sheetCodes">Sheets of the document; <c>null</c> - not known, any sheet of the template.</param>
    public static bool Month(DocumentReadScope? scope, int periodKey, IReadOnlyCollection<string>? sheetCodes)
        => scope is null || DocumentSheetVisibility.SeesMonth(scope, periodKey, sheetCodes);

    /// <summary>The months as a text names them.</summary>
    /// <param name="documentId">Document the months belong to.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="sees">The question of <see cref="For"/>; <c>null</c> - nobody can say, so nothing is seen.</param>
    /// <param name="ct">Cancellation.</param>
    /// <param name="names">Names of the periods; <c>null</c> - they are written as months.</param>
    /// <returns><c>2026-01, 2026-02</c>; <c>null</c> - the reader may not see one of them: the caller takes the text without months.</returns>
    public static async Task<string?> TextAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, Func<long, int, CancellationToken, Task<bool>>? sees, CancellationToken ct,
        Workflow.PeriodNames? names = null)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        foreach (var month in periodKeys)
        {
            if (sees is null || !await sees(documentId, month, ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        return await Workflow.PeriodNames.TextAsync(names, periodKeys, ct).ConfigureAwait(false);
    }

    /// <summary>What stands for the months the reader may not see.</summary>
    public const string Hidden = "…";

    /// <summary>The months that may be named, with <see cref="Hidden"/> for the others.</summary>
    /// <param name="named">Text of the months that may be named; <c>null</c> - none.</param>
    /// <param name="anyHidden">There are others.</param>
    public static string WithHidden(string? named, bool anyHidden)
        => string.IsNullOrEmpty(named) ? (anyHidden ? Hidden : string.Empty) : anyHidden ? $"{named}, {Hidden}" : named;

    /// <summary>The same in every language of the text.</summary>
    /// <param name="named">Text of the months that may be named.</param>
    /// <param name="anyHidden">There are others.</param>
    public static LocalizedText WithHidden(LocalizedText named, bool anyHidden)
    {
        ArgumentNullException.ThrowIfNull(named);
        return anyHidden ? new LocalizedText(named.Values.ToDictionary(v => v.Key, v => WithHidden(v.Value, anyHidden))) : named;
    }

    /// <summary>The sheet of a copy: <c>GAS (2)</c> is a copy of <c>GAS</c> and has its limits.</summary>
    /// <param name="named">Code or name of the sheet, with the number of the copy or without.</param>
    public static string SheetCodeOf(string named)
    {
        ArgumentNullException.ThrowIfNull(named);
        var end = named.EndsWith(')') ? named.LastIndexOf(" (", StringComparison.Ordinal) : -1;
        return end > 0 && int.TryParse(named.AsSpan(end + 2, named.Length - end - 3), NumberStyles.None, CultureInfo.InvariantCulture, out _)
            ? named[..end]
            : named;
    }

    /// <summary>Of sheets with their months, those the reader sees: the sheet in that very month, not in another one.</summary>
    /// <param name="access">Access decisions.</param>
    /// <param name="profile">Rights of the reader.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="items">Sheet code and month.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The seen ones in their order; <c>AnyHidden</c> - there are others, and the text has to say it without naming them.</returns>
    public static async Task<(IReadOnlyList<(string SheetCode, int PeriodKey)> Seen, bool AnyHidden)> SeenSheetsAsync(
        IAccessDecisionService access, AccessProfile profile, long documentId, IReadOnlyCollection<(string SheetCode, int PeriodKey)> items,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0 || !DocumentSheetVisibility.HasRestrictions(profile))
        {
            return ([.. items], false);
        }

        var scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
        var months = items.Select(i => i.PeriodKey).Distinct().Where(p => new PeriodKey(p).IsValid)
            .ToDictionary(p => p, p => scope.InPeriod(new PeriodKey(p)));
        IReadOnlyList<(string SheetCode, int PeriodKey)> seen =
            [.. items.Where(i => months.TryGetValue(i.PeriodKey, out var month) && month.CanReadSheetCode(i.SheetCode))];
        return (seen, seen.Count < items.Count);
    }
}
