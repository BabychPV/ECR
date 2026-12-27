// src/Ecr.Infrastructure/Jobs/SharedMonthColumns.cs
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// Which columns are kept once a year, so that a change of one concerns other months too. The one rule for the marks of an edit
/// (<see cref="ReaderMonthMarks"/>) and for the months that are calculated after it (<see cref="EditAutoRecalculation"/>).
/// </summary>
/// <remarks>
/// A version with the year layout keeps every column so. F180: with <c>Collection:MonthColumnRouting</c> every other version keeps the columns of its
/// tables with months in columns so too, in a project that goes by months, except the computed ones (<see cref="IMonthColumnRouter.OwnerPeriodAsync"/>).
/// The same rule in SQL is <see cref="YearSharedTables"/>: a change of one belongs into the other.
/// </remarks>
internal static class SharedMonthColumns
{
    /// <summary>Whether any document may have such a column; if none may, nothing is asked.</summary>
    /// <param name="layouts">Versions with the year layout.</param>
    /// <param name="router">Router of the columns.</param>
    public static bool Any(ITemplateLayoutRegistry? layouts, IMonthColumnRouter? router)
        => layouts is { HasAny: true } || router is { AllVersions: true };

    /// <summary>The documents the setting applies to: none while it is off, and then nothing is asked.</summary>
    /// <param name="router">Router of the columns.</param>
    /// <param name="documentIds">Documents, without repetition.</param>
    /// <param name="ct">Cancellation token.</param>
    public static async Task<HashSet<long>> RoutedAsync(IMonthColumnRouter? router, List<long> documentIds, CancellationToken ct)
    {
        var routed = new HashSet<long>();
        if (router is not { AllVersions: true })
        {
            return routed;
        }

        await router.PrimeDocumentsAsync(documentIds, ct).ConfigureAwait(false);
        foreach (var id in documentIds)
        {
            if (await router.GetDocumentAsync(id, ct).ConfigureAwait(false) is not null)
            {
                routed.Add(id);
            }
        }

        return routed;
    }

    /// <summary>Whether a change of the column concerns other months.</summary>
    /// <param name="router">Router of the columns.</param>
    /// <param name="ofYearVersion">The version has the year layout.</param>
    /// <param name="routed">The document is one of <see cref="RoutedAsync"/>.</param>
    /// <param name="snapshot">Version of the column.</param>
    /// <param name="column">Column.</param>
    public static bool IsShared(
        IMonthColumnRouter? router, bool ofYearVersion, bool routed, TemplateVersionSnapshot snapshot, ColumnDef column)
        => ofYearVersion
           || (routed && !column.IsComputed
               && snapshot.Sheets.SelectMany(s => s.Tables).FirstOrDefault(t => t.Id == column.TableDefId) is { } table
               && router?.AppliesToTable(table) == true);
}
