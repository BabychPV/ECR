using Ecr.Application.Documents.Dto;
using Ecr.Application.Ports;
using Ecr.Application.Security;
using Ecr.Application.Workflow;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;

namespace Ecr.Application.Documents;

/// <summary>
/// F13: what the person who has added rows is told about the approved months that do not take them (<see cref="LateRowRule"/>). An approved month
/// does not change by itself, so the rows count there only after it is returned to work.
/// </summary>
internal static class RowsLeftOut
{
    /// <summary>How many rows are named; the true number stands beside them.</summary>
    public const int MaxNamed = 5;

    /// <summary>The answer; asked after the commit and only when an approved month is there.</summary>
    /// <param name="rows">Rows of the table on the screen, for the numbers the rows have there.</param>
    /// <param name="access">Access decisions.</param>
    /// <param name="periods">Periods; <c>null</c> - factories of tests: they are named as months.</param>
    /// <param name="profile">Who has added the rows.</param>
    /// <param name="instance">The table on the screen.</param>
    /// <param name="table">Its definition.</param>
    /// <param name="closed">Months approved before the rows were added.</param>
    /// <param name="keys">The new rows.</param>
    /// <param name="language">Language of the reader.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><c>null</c> - every month takes the rows, or a source has written them. The number of commands does not grow with the rows.</returns>
    public static async Task<RowsLeftOutDto?> ToldAsync(
        IRowStore rows, IAccessDecisionService access, IPeriodStore? periods, AccessProfile profile, TableInstanceRef instance, TableDef table,
        IReadOnlySet<int> closed, IReadOnlyList<string> keys, string? language, CancellationToken ct)
    {
        if (closed.Count == 0 || keys.Count == 0 || profile.IsIntegrationWriter)
        {
            return null;
        }

        List<int> seen = [.. closed.Order()];
        if (DocumentSheetVisibility.HasRestrictions(profile))
        {
            var scope = await access.ReadScopeAsync(profile, instance.DocumentId, ct).ConfigureAwait(false);
            seen = [.. seen.Where(month => NamedMonths.Sheet(scope, month, table.SheetDefId))];
        }

        var months = seen.Count == 0
            ? null
            : await PeriodNames.TextAsync(new PeriodNames(periods, instance.DocumentId), seen, ct).ConfigureAwait(false);
        List<string> named = [.. keys.Take(MaxNamed)];
        var live = await rows.GetRowIdsAsync(instance.TableInstanceId, new PeriodKey(instance.PeriodKey), ct).ConfigureAwait(false);
        var names = RowDisplayNames.Of(live, table.Rows, named, language);
        return new RowsLeftOutDto(
            months, HiddenMonths: seen.Count < closed.Count, [.. named.Select(key => names.GetValueOrDefault(key) ?? key)], keys.Count);
    }
}
