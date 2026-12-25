using Ecr.Application.Ports;

namespace Ecr.Application.Documents.Issues;

/// <summary>What the sheets of a document are asked for in several months of one request: once for all of them, on the first question.</summary>
/// <remarks>
/// ⛔ Of one request that only reads: the answers are those of the first question. It holds one answer for each set of tables, so at most one for a sheet.
/// </remarks>
/// <param name="methodologies">Methodologies.</param>
/// <param name="access">Access decisions.</param>
/// <param name="documentId">Document.</param>
/// <param name="months">The months whose sheets are asked; any other month is asked by itself.</param>
public sealed class SheetsOfYear(
    IMethodologyStore methodologies, Security.IAccessDecisionService access, long documentId, IReadOnlyCollection<int> months)
{
    private readonly Dictionary<string, IReadOnlyDictionary<int, CalculationFreshness>> _byTables = new(StringComparer.Ordinal);
    private (int? Id, bool Asked) _project;

    /// <summary>
    /// The project of the document, for the text of a refusal: whether the person is told to recalculate. The right to see the document and its month is
    /// not decided by it, that is asked anew each time.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    public async Task<int?> ProjectIdAsync(CancellationToken ct)
    {
        if (!_project.Asked)
        {
            _project = (await access.DocumentProjectIdAsync(documentId, ct).ConfigureAwait(false), true);
        }

        return _project.Id;
    }

    /// <summary><see cref="SheetMonthState.FreshnessAsync"/> of the month.</summary>
    /// <param name="periodKey">Month.</param>
    /// <param name="tableDefIds">The tables the sheet depends on; <c>null</c> - the whole document.</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<CalculationFreshness> FreshnessAsync(int periodKey, IReadOnlyCollection<int>? tableDefIds, CancellationToken ct)
    {
        if (months.Count < 2 || !months.Contains(periodKey))
        {
            return await AloneAsync().ConfigureAwait(false);
        }

        var key = tableDefIds is null ? "document" : string.Join(',', tableDefIds.Order());
        if (!_byTables.TryGetValue(key, out var ofMonths))
        {
            ofMonths = await SheetMonthState.FreshnessManyAsync(methodologies, documentId, months, tableDefIds, ct).ConfigureAwait(false);
            _byTables.Add(key, ofMonths);
        }

        return ofMonths.GetValueOrDefault(periodKey) ?? await AloneAsync().ConfigureAwait(false);

        Task<CalculationFreshness> AloneAsync() => SheetMonthState.FreshnessAsync(methodologies, documentId, periodKey, tableDefIds, ct);
    }
}
