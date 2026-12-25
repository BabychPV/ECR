// src/Ecr.Infrastructure/Jobs/RecalculationJob.ShownResults.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-held-year-submitted-false-mark: every month of a year stores all results of its methodologies, but a column shows the result of the
/// month it belongs to: a month column its own month, a column of the whole year the first one. A stored number that no column of the
/// month shows says nothing about the sheet that was submitted.
/// </summary>
/// <remarks>
/// Only for "recalculated after submission". A draft of a month that is closed for input keeps its mark for every stored number: the run of
/// the first month tells submitted and approved months only.
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>
    /// The outputs whose every column shows the result of another month (<see cref="IMonthColumnRouter"/>, the rule of the grid). An output
    /// without a column stays a change: nothing says where it is shown.
    /// </summary>
    /// <param name="period">Month of the run.</param>
    /// <param name="changed">Table instances with changed results: document, instance, table.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Instance, methodology and output in capitals.</returns>
    /// <remarks>One command for the bindings of all documents; none when no document of the run is a year with month columns.</remarks>
    private async Task<HashSet<(long TableInstanceId, int MethodologyId, string Output)>> ShownByOtherMonthsAsync(
        int period, IReadOnlyCollection<(long DocumentId, long TableInstanceId, int TableDefId)> changed, CancellationToken ct)
    {
        var month = new PeriodKey(period);
        if (monthRouter is not { Enabled: true } || !month.IsValid)
        {
            return [];
        }

        var foreign = new Dictionary<long, (int TableDefId, HashSet<int> Columns)>();
        foreach (var ofDocument in changed.GroupBy(c => c.DocumentId))
        {
            if (await monthRouter.GetDocumentAsync(ofDocument.Key, month, ct).ConfigureAwait(false) is not { } document
                || !monthRouter.RoutesComputedVersion(document.TemplateVersionId))
            {
                continue;
            }

            var tables = (await VersionTablesAsync(document.TemplateVersionId, ct).ConfigureAwait(false)).ToDictionary(t => t.Id);
            foreach (var (_, instance, tableDefId) in ofDocument)
            {
                if (!tables.TryGetValue(tableDefId, out var table) || !monthRouter.AppliesToTable(table))
                {
                    continue;
                }

                var columns = await monthRouter.ForeignColumnsAsync(document, table, month, ct).ConfigureAwait(false);
                if (columns.Count > 0)
                {
                    foreign[instance] = (tableDefId, [.. columns.Select(c => c.Column.Id)]);
                }
            }
        }

        if (foreign.Count == 0)
        {
            return [];
        }

        var ids = foreign.Values.Select(f => f.TableDefId).Distinct().ToList();
        var bindings = (await db.CalculationBindings
                .AsNoTracking()
                .Where(b => b.IsActive && ids.Contains(b.TableDefId))
                .Select(b => new { b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(b => b.TableDefId);

        return
        [
            .. foreign.SelectMany(f => bindings[f.Value.TableDefId]
                .GroupBy(b => (b.MethodologyId, Output: b.OutputCode.ToUpperInvariant()))
                .Where(o => o.All(b => f.Value.Columns.Contains(b.ColumnDefId)))
                .Select(o => (f.Key, o.Key.MethodologyId, o.Key.Output))),
        ];
    }
}
