// src/Ecr.Infrastructure/Jobs/RecalculationJob.ReaderMarks.cs
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Jobs;

/// <summary>
/// fx-missed-month-looks-current: the months that read the changed numbers of a month are marked in the switch of its run
/// (<see cref="ReaderMonthMarks.OnRunChangedAsync"/>). Their passes are queued after the switch, and a pass may be lost, or never be queued.
/// </summary>
public sealed partial class RecalculationJob
{
    /// <summary>
    /// Marks the months that read what the run of <paramref name="period"/> changed, by column: an output that no column of the month shows
    /// cannot be read from another month, and neither can a stored copy of a number that another month owns.
    /// </summary>
    /// <param name="request">Request of the job.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="runId">The run.</param>
    /// <param name="guards">What the run calculated.</param>
    /// <param name="formulas">Columns whose formulas the run changed.</param>
    /// <param name="changedResults">The changed results; asked for only if other months can read a calculated column.</param>
    /// <param name="year">The year in memory the run is a step of.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The columns whose numbers are written down for the approved months.</returns>
    private async Task<HashSet<int>> MarkReaderMonthsAsync(
        RecalculationRequest request, int period, long runId, IReadOnlyList<SheetGuard> guards,
        HashSet<(int TableDefId, int ColumnDefId)> formulas,
        Func<Task<IReadOnlyList<ChangedResultScope>>> changedResults, ReaderMonthMarks.YearInMemory? year, CancellationToken ct)
    {
        if (readerMonths is null || request.DocumentId <= 0 || monthRouter is not { Enabled: true } || !new PeriodKey(period).IsValid
            || await ComputedRoutingOfYearAsync(request.DocumentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return [];
        }

        // Compared only if somebody reads a result elsewhere: the comparison costs several commands in every month.
        var results = await readerMonths.AreResultsReadAsync(request.DocumentId, period, document.TemplateVersionId, ct).ConfigureAwait(false)
            ? await changedResults().ConfigureAwait(false)
            : [];
        var calculated = await ColumnsOfAsync(period, guards, results, ct).ConfigureAwait(false);
        HashSet<(int TableDefId, int ColumnDefId)> changed =
            [.. formulas, .. calculated.Select(c => (c.TableDefId, c.ColumnDefId))];
        if (changed.Count == 0)
        {
            return [];
        }

        var tables = (await VersionTablesAsync(document.TemplateVersionId, ct).ConfigureAwait(false)).ToDictionary(t => t.Id);
        var own = new HashSet<int>();
        foreach (var ofTable in changed.GroupBy(c => c.TableDefId, c => c.ColumnDefId))
        {
            if (!tables.TryGetValue(ofTable.Key, out var table) || !monthRouter.AppliesToTable(table))
            {
                continue; // Its months are apart: no other month reads it.
            }

            var elsewhere = (await monthRouter.ForeignColumnsAsync(document, table, new PeriodKey(period), ct).ConfigureAwait(false))
                .Select(f => f.Column.Id)
                .ToHashSet();
            own.UnionWith(ofTable.Where(c => !elsewhere.Contains(c)));
        }

        var read = await readerMonths.OnRunChangedAsync(request.DocumentId, period, own, lease?.Current?.JobId, year, ct).ConfigureAwait(false);

        // An approved month among the readers gets no entry: it compares the numbers of its approval with those of today.
        List<MonthNumbers.ResultColumn> kept = [.. calculated.Where(c => read.Contains(c.ColumnDefId))];
        await MonthNumbers
            .WriteAsync(db, clock.UtcNow, request.DocumentId, document.TemplateVersionId, period, runId, request.TriggeredByUserId, kept, ct)
            .ConfigureAwait(false);
        return [.. kept.Select(c => c.ColumnDefId)];
    }

    /// <summary>What the approved sheets read of the others; kept for the months of one job.</summary>
    private ApprovedReadsMark.OtherSheets? _otherSheets;

    /// <summary>
    /// fx-missing-marks: writes down the changed numbers that an approved sheet of the SAME month reads from another sheet. The run calculates every
    /// open sheet of the month and leaves the approved one, and no journal has the numbers of methodologies: nothing else tells the approved sheet.
    /// </summary>
    /// <param name="request">Request of the job.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="runId">The run.</param>
    /// <param name="guards">What the run calculated.</param>
    /// <param name="changedResults">The changed results of the document of the request; a run of several documents compares each on its own.</param>
    /// <param name="written">Columns of the document that are written down already (<see cref="MarkReaderMonthsAsync"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Asked only if the run leaves results as they are, that is one command; everything else is paid by a document with an approved sheet in the
    /// month. In every layout: also where the months are apart, their sheets read each other.
    /// </remarks>
    private async Task RecordForApprovedSheetsAsync(
        RecalculationRequest request, int period, long runId, IReadOnlyList<SheetGuard> guards,
        Func<Task<IReadOnlyList<ChangedResultScope>>> changedResults, HashSet<int> written, CancellationToken ct)
    {
        var documents = guards.Where(g => g.Bindings.Count > 0).Select(g => g.DocumentId).Distinct().ToList();
        if (documents.Count == 0)
        {
            return;
        }

        var approved = await db.ApprovalStates
            .AsNoTracking()
            .ExceptWorkflowNone(db)
            .Where(a => a.PeriodKey == period && a.Status == Domain.Enums.DocumentStatus.Approved && documents.Contains(a.DocumentId))
            .Join(db.SheetDefs, a => a.SheetDefId, s => s.Id, (a, s) => new { a.DocumentId, a.SheetDefId, s.TemplateVersionId })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        foreach (var ofDocument in approved.GroupBy(a => a.DocumentId))
        {
            var own = guards.Where(g => g.DocumentId == ofDocument.Key).ToList();
            var results = ofDocument.Key == request.DocumentId
                ? await changedResults().ConfigureAwait(false)
                : await StepResultChangesAsync(runId, own, ct).ConfigureAwait(false);
            var read = new List<MonthNumbers.ResultColumn>();
            foreach (var column in await ColumnsOfAsync(period, own, results, ct).ConfigureAwait(false))
            {
                if (ofDocument.Key == request.DocumentId && written.Contains(column.ColumnDefId))
                {
                    continue;
                }

                _otherSheets ??= new ApprovedReadsMark.OtherSheets(db, monthCodes ?? Domain.Services.MonthColumnCodes.Default);
                foreach (var sheet in ofDocument)
                {
                    if (await _otherSheets.ReadsAsync(sheet.TemplateVersionId, sheet.SheetDefId, column.TableDefId, column.ColumnDefId, ct)
                            .ConfigureAwait(false))
                    {
                        read.Add(column);
                        break;
                    }
                }
            }

            await MonthNumbers
                .WriteAsync(
                    db, clock.UtcNow, ofDocument.Key, ofDocument.First().TemplateVersionId, period, runId, request.TriggeredByUserId, read, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>A step of a year in memory: what it marks in the months that have not had their turn.</summary>
    private static ReaderMonthMarks.YearInMemory? YearInMemoryOf(InProcessChainScope? chain, RecalculationRequest request, int period)
        => chain is null ? null : new(chain.StartedAt, new HashSet<int>(request.ChainDone ?? []) { period });

    /// <summary>The columns that show the changed results.</summary>
    private async Task<List<MonthNumbers.ResultColumn>> ColumnsOfAsync(
        int period, IReadOnlyList<SheetGuard> guards, IReadOnlyList<ChangedResultScope> changed, CancellationToken ct)
    {
        if (changed.Count == 0)
        {
            return [];
        }

        // A result without a table belongs to every table its methodology is bound to, as in ResultChangesAsync.
        var instancesOf = guards.SelectMany(g => g.Bindings).ToLookup(b => b.MethodologyId, b => b.TableInstanceId);
        var asked = changed
            .SelectMany(
                c => c.TableInstanceId is { } one ? [one] : instancesOf[c.MethodologyId],
                (c, instance) => (Instance: instance, c.MethodologyId, c.OutputCode))
            .Distinct()
            .ToList();
        var instances = asked.Select(a => a.Instance).Distinct().ToList();
        var methodologies = asked.Select(a => a.MethodologyId).Distinct().ToList();
        var columns = (await db.TableInstances
                .AsNoTracking()
                .Where(i => i.PeriodKeyValue == period && instances.Contains(i.Id))
                .Join(
                    db.CalculationBindings.Where(b => b.IsActive && methodologies.Contains(b.MethodologyId)),
                    i => i.TableDefId, b => b.TableDefId,
                    (i, b) => new { i.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(b => (b.Id, b.MethodologyId));

        // An output that is not told may be in any column of its methodology.
        return
        [
            .. asked
                .SelectMany(a => columns[(a.Instance, a.MethodologyId)]
                    .Where(b => a.OutputCode is null || string.Equals(b.OutputCode, a.OutputCode, StringComparison.OrdinalIgnoreCase)))
                .Select(b => new MonthNumbers.ResultColumn(b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode))
                .Distinct(),
        ];
    }
}
