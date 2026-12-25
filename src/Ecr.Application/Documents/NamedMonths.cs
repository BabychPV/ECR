using System.Globalization;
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
    public static Func<long, int, CancellationToken, Task<bool>> For(IAccessDecisionService access, AccessProfile profile)
    {
        var scopes = new Dictionary<long, DocumentReadScope>();
        return async (documentId, periodKey, ct) =>
        {
            if (!DocumentSheetVisibility.HasRestrictions(profile))
            {
                return true;
            }

            if (!scopes.TryGetValue(documentId, out var scope))
            {
                scopes[documentId] = scope = await access.ReadScopeAsync(profile, documentId, ct).ConfigureAwait(false);
            }

            return DocumentSheetVisibility.SeesMonth(scope, periodKey);
        };
    }

    /// <summary>The months as a text names them.</summary>
    /// <param name="documentId">Document the months belong to.</param>
    /// <param name="periodKeys">Months.</param>
    /// <param name="sees">The question of <see cref="For"/>; <c>null</c> - nobody can say, so nothing is seen.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns><c>2026-01, 2026-02</c>; <c>null</c> - the reader may not see one of them: the caller takes the text without months.</returns>
    public static async Task<string?> TextAsync(
        long documentId, IReadOnlyCollection<int> periodKeys, Func<long, int, CancellationToken, Task<bool>>? sees, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(periodKeys);
        foreach (var month in periodKeys)
        {
            if (sees is null || !await sees(documentId, month, ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        return string.Join(", ", periodKeys.Select(p => string.Create(CultureInfo.InvariantCulture, $"{p / 100:D4}-{p % 100:D2}")));
    }

    /// <summary>What stands for the months the reader may not see.</summary>
    public const string Hidden = "…";

    /// <summary>The months that may be named, with <see cref="Hidden"/> for the others.</summary>
    /// <param name="named">Text of the months that may be named; <c>null</c> - none.</param>
    /// <param name="anyHidden">There are others.</param>
    public static string WithHidden(string? named, bool anyHidden)
        => string.IsNullOrEmpty(named) ? Hidden : anyHidden ? $"{named}, {Hidden}" : named;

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
