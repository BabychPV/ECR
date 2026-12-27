// src/Ecr.Infrastructure/Jobs/RecalculationJob.ReaderMarks.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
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
    /// <param name="switchedColumns">The columns that begin or stop to show a result; asked for as <paramref name="changedResults"/> are.</param>
    /// <param name="year">The year in memory the run is a step of.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The columns whose numbers are written down for the approved months.</returns>
    private async Task<HashSet<int>> MarkReaderMonthsAsync(
        RecalculationRequest request, int period, long runId, IReadOnlyList<SheetGuard> guards,
        HashSet<(int TableDefId, int ColumnDefId)> formulas,
        Func<Task<IReadOnlyList<ChangedResultScope>>> changedResults, Func<Task<IReadOnlyList<MonthNumbers.ResultColumn>>> switchedColumns,
        ReaderMonthMarks.YearInMemory? year, CancellationToken ct)
    {
        if (readerMonths is null || request.DocumentId <= 0 || monthRouter is not { Enabled: true } || !new PeriodKey(period).IsValid
            || await ComputedRoutingOfYearAsync(request.DocumentId, period, ct).ConfigureAwait(false) is not { } document)
        {
            return [];
        }

        // Compared only if somebody reads a result elsewhere: the comparison costs several commands in every month.
        var areRead = await readerMonths.AreResultsReadAsync(request.DocumentId, period, document.TemplateVersionId, ct).ConfigureAwait(false);
        var results = areRead ? await changedResults().ConfigureAwait(false) : [];
        var switched = areRead ? await switchedColumns().ConfigureAwait(false) : [];
        var calculated = await ColumnsOfAsync(period, guards, results, switched, ct).ConfigureAwait(false);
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
            .WriteAsync(
                db, clock.UtcNow, request.DocumentId, document.TemplateVersionId, period, runId, request.TriggeredByUserId, kept,
                TakenOver(guards, request.DocumentId, period), ct)
            .ConfigureAwait(false);
        return [.. kept.Select(c => c.ColumnDefId)];
    }

    /// <summary>
    /// F216: marks the sheets that read the changed formulas of the one sheet the run has calculated (<see cref="ReaderMonthMarks.OnSheetCalculatedAloneAsync"/>).
    /// A run of the document calculates them itself: no question then, and none if no formula has another number.
    /// </summary>
    /// <param name="request">Request of the job, as it was calculated.</param>
    /// <param name="period">Month of the run.</param>
    /// <param name="formulas">Columns whose formulas the run changed.</param>
    /// <param name="chain">The run is a step of a chain of the queue in the database.</param>
    /// <param name="year">The year in memory the run is a step of.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task MarkSheetsBehindAsync(
        RecalculationRequest request, int period, HashSet<(int TableDefId, int ColumnDefId)> formulas, bool chain,
        ReaderMonthMarks.YearInMemory? year, CancellationToken ct)
    {
        if (readerMonths is not null && formulas.Count > 0 && request is { SheetDefId: { } sheet, DocumentId: > 0 })
        {
            await readerMonths
                .OnSheetCalculatedAloneAsync(
                    request.DocumentId, period, sheet, [.. formulas.Select(f => f.ColumnDefId)], laterMonths: !WakesLaterReaders(request, chain), year, ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>The results of a document that the run takes over.</summary>
    private static HashSet<(long Instance, int MethodologyId)> TakenOver(IReadOnlyList<SheetGuard> guards, long documentId, int period)
        => [.. guards.Where(g => g.DocumentId == documentId).SelectMany(g => g.Plan.TakenOver(period))];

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
    /// <param name="switchedColumns">The columns of that document whose binding was changed.</param>
    /// <param name="gone">The results that go with the switch, by document, as far as they are read.</param>
    /// <param name="written">Columns of the document that are written down already (<see cref="MarkReaderMonthsAsync"/>).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <remarks>
    /// Asked only if the run leaves results as they are, that is one command; everything else is paid by a document with an approved sheet in the
    /// month. In every layout: also where the months are apart, their sheets read each other.
    /// </remarks>
    private async Task RecordForApprovedSheetsAsync(
        RecalculationRequest request, int period, long runId, IReadOnlyList<SheetGuard> guards,
        Func<Task<IReadOnlyList<ChangedResultScope>>> changedResults, Func<Task<IReadOnlyList<MonthNumbers.ResultColumn>>> switchedColumns,
        Dictionary<long, List<GoneResult>> gone, HashSet<int> written, CancellationToken ct)
    {
        // Also a document without a calculated methodology: its numbers may be gone.
        var documents = guards.Select(g => g.DocumentId).Where(d => d > 0).Distinct().ToList();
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
                : await StepResultChangesAsync(runId, period, own, gone, ct).ConfigureAwait(false);
            var switched = ofDocument.Key == request.DocumentId
                ? await switchedColumns().ConfigureAwait(false)
                : await SwitchedColumnsAsync(ofDocument.Key, period, own, ct).ConfigureAwait(false);
            var read = new List<MonthNumbers.ResultColumn>();
            foreach (var column in await ColumnsOfAsync(period, own, results, switched, ct).ConfigureAwait(false))
            {
                if (ofDocument.Key == request.DocumentId && written.Contains(column.ColumnDefId))
                {
                    continue;
                }

                _otherSheets ??= new ApprovedReadsMark.OtherSheets(db, monthCodes ?? Domain.Services.MonthColumnCodes.Default);
                foreach (var sheet in ofDocument)
                {
                    if (await _otherSheets.ReadsAsync(
                                sheet.TemplateVersionId, sheet.SheetDefId, period, column.TableDefId, column.ColumnDefId, ct)
                            .ConfigureAwait(false))
                    {
                        read.Add(column);
                        break;
                    }
                }
            }

            await MonthNumbers
                .WriteAsync(
                    db, clock.UtcNow, ofDocument.Key, ofDocument.First().TemplateVersionId, period, runId, request.TriggeredByUserId, read,
                    TakenOver(own, ofDocument.Key, period), ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>A step of a year in memory: what it marks in the months that have not had their turn.</summary>
    private static ReaderMonthMarks.YearInMemory? YearInMemoryOf(InProcessChainScope? chain, RecalculationRequest request, int period)
        => chain is null ? null : new(chain.StartedAt, new HashSet<int>(request.ChainDone ?? []) { period });

    /// <summary>The columns that show the changed results, and those that begin or stop to show one.</summary>
    private async Task<List<MonthNumbers.ResultColumn>> ColumnsOfAsync(
        int period, IReadOnlyList<SheetGuard> guards, IReadOnlyList<ChangedResultScope> changed,
        IReadOnlyList<MonthNumbers.ResultColumn> switched, CancellationToken ct)
        =>
        [
            .. switched,
            .. (await ColumnsOfAsync(period, guards, changed, ct).ConfigureAwait(false))
                .Where(c => !switched.Any(s => s.ColumnDefId == c.ColumnDefId && s.MethodologyId == c.MethodologyId
                                               && (c.OutputCode is null || string.Equals(s.OutputCode, c.OutputCode, StringComparison.OrdinalIgnoreCase)))),
        ];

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
                    (i, b) => new { i.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(b => (b.Id, b.MethodologyId));

        // Nothing works out these any more, so no active binding tells their columns.
        var calculated = guards.SelectMany(g => g.Bindings).Select(b => b.MethodologyId).ToHashSet();
        var gone = await ColumnsOfGoneAsync(
                period, [.. asked.Where(a => a.OutputCode is not null && !calculated.Contains(a.MethodologyId))], ct)
            .ConfigureAwait(false);

        // An output that is not told may be in any column of its methodology.
        return
        [
            .. gone,
            .. asked
                .SelectMany(a => columns[(a.Instance, a.MethodologyId)]
                    .Where(b => a.OutputCode is null || string.Equals(b.OutputCode, a.OutputCode, StringComparison.OrdinalIgnoreCase)))
                .Select(b => new MonthNumbers.ResultColumn(b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, Condition: b.MatchJson))
                .Distinct(),
        ];
    }

    /// <summary>
    /// The columns whose binding was switched on or off or has another condition since the present run of the month. The results may be the same,
    /// because the methodology fills another column too, and with another condition they always are: no comparison of results finds these columns.
    /// </summary>
    /// <remarks>
    /// One command. The changes of bindings are few and found by the index of the journal; what an approval holds is still shown.
    /// The state before the first change is compared with the one of now: switched off and on again is no change, and a record of it would keep
    /// an approved month out of date for ever. For the same reason a switch is told once: a run that calculates only a part of a sheet does not
    /// move the moment of the sheet on, so what <see cref="MonthNumbers"/> has written down since the switch is asked too.
    /// ⛔ The moment that the run has recorded for the sheet comes first: a run of the document leaves an approved sheet as it was, and its start says
    /// nothing of that sheet. By the start, a switch made while the sheet was approved is never told after its return.
    /// Whether a condition alters a row is seen when the numbers are written down. One of more than 4,000 characters is not compared.
    /// </remarks>
    private async Task<IReadOnlyList<MonthNumbers.ResultColumn>> SwitchedColumnsAsync(
        long documentId, int period, IReadOnlyList<SheetGuard> guards, CancellationToken ct)
    {
        var present = await PresentRunsAsync(documentId, period, ct).ConfigureAwait(false);
        if (present.Count == 0)
        {
            return [];
        }

        var runsNow = JsonSerializer.Serialize(present);
        var columns = await db.Database
            .SqlQuery<SwitchedColumn>(FormattableStringFactory.Create(
                $$"""
                SELECT f.Instance, f.TableDefId, f.ColumnDefId, f.MethodologyId, f.OutputCode, f.IsActive, f.WasActive, f.MatchJson, f.MatchBefore
                  FROM (
                SELECT i.Id AS Instance, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.IsActive, b.MatchJson,
                       CAST(CASE WHEN JSON_VALUE(sc.OldJson, '$.isActive') = 'true' THEN 1 ELSE 0 END AS bit) AS WasActive,
                       JSON_VALUE(sc.OldJson, '$.matchJson') AS MatchBefore,
                       ROW_NUMBER() OVER (PARTITION BY i.Id, b.Id ORDER BY sc.ChangedAt, sc.Id) AS N,
                       MAX(sc.ChangedAt) OVER (PARTITION BY i.Id, b.Id) AS LastAt
                  FROM aud.StructureChange AS sc
                  JOIN cfg.CalculationBinding AS b ON b.Id = sc.EntityId
                  JOIN cfg.ColumnDef AS c ON c.Id = b.ColumnDefId AND c.IsDeleted = 0
                  JOIN cfg.TableDef AS t ON t.Id = b.TableDefId
                  JOIN doc.TableInstance AS i ON i.PeriodKey = {0} AND i.DocumentId = {1} AND i.TableDefId = b.TableDefId
                       AND i.SheetCopyId IS NULL -- No methodology calculates a copy.
                 WHERE sc.EntityType = {2}
                   AND EXISTS (SELECT 1 FROM calc.CalculationRun AS r
                                WHERE r.Id IN (SELECT CAST(j.[value] AS bigint) FROM OPENJSON({3}) AS j)
                                  AND sc.ChangedAt >= COALESCE(
                                      {{FullCalculation.RecordedOfSheet("r", "t.SheetDefId")}}, {{FullCalculation.SinceOfSheet("r", "t.SheetDefId")}},
                                      {{FullCalculation.SinceOrAssumed("r")}}))
                   AND NOT (c.IsMonthColumn = 1 AND c.Code = b.OutputCode)) AS f
                 WHERE f.N = 1
                   AND (f.WasActive <> f.IsActive
                        OR (f.IsActive = 1 AND f.MatchBefore COLLATE Latin1_General_BIN2 <> f.MatchJson COLLATE Latin1_General_BIN2))
                   AND NOT EXISTS (SELECT 1 FROM aud.StructureChange AS told
                                    WHERE told.EntityType = {4} AND told.Operation = {5}
                                      AND told.CorrelationId = CONCAT({6}, {0}, N':', f.ColumnDefId) AND told.ChangedAt >= f.LastAt
                                      AND (f.WasActive = f.IsActive OR CASE WHEN told.NewJson IS NULL THEN 0 ELSE 1 END = f.IsActive))
                OPTION (RECOMPILE)
                """,
                period, documentId, CalculationBindingChange.BindingEntityType, runsNow, RecalculationSkips.AuditEntityType,
                MonthNumbers.Operation, MonthNumbers.Head(documentId)))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var plans = guards.Where(g => g.DocumentId == documentId).Select(g => g.Plan).ToList();
        return
        [
            .. columns
                .Where(c => c.WasActive != c.IsActive || !BindingPredicate.AreEquivalent(c.MatchBefore ?? c.MatchJson, c.MatchJson))
                .Where(c => !plans.Exists(p => p.CarriesOver(period, c.Instance, c.MethodologyId)))
                .Select(c => new MonthNumbers.ResultColumn(
                    c.TableDefId, c.ColumnDefId, c.MethodologyId, c.OutputCode, c.WasActive == c.IsActive ? null : c.IsActive, c.MatchJson,
                    c.MatchBefore))
                .Distinct(),
        ];
    }

    private sealed record SwitchedColumn(
        long Instance, int TableDefId, int ColumnDefId, int MethodologyId, string OutputCode, bool IsActive, bool WasActive, string MatchJson,
        string? MatchBefore);

    /// <summary>The columns that showed results nothing works out any more (<see cref="ColumnsOfGone"/>).</summary>
    private async Task<IReadOnlyList<MonthNumbers.ResultColumn>> ColumnsOfGoneAsync(
        int period, IReadOnlyList<(long Instance, int MethodologyId, string? OutputCode)> asked, CancellationToken ct)
    {
        if (asked.Count == 0)
        {
            return [];
        }

        var instances = asked.Select(a => a.Instance).Distinct().ToList();
        var tableOf = await db.TableInstances
            .AsNoTracking()
            .Where(i => i.PeriodKeyValue == period && instances.Contains(i.Id))
            .ToDictionaryAsync(i => i.Id, i => i.TableDefId, ct)
            .ConfigureAwait(false);
        var tables = tableOf.Values.Distinct().ToList();
        var bindings = await BindingsOfTablesAsync(tables, ct).ConfigureAwait(false);
        var columns = (await db.ColumnDefs
                .AsNoTracking()
                .Where(c => tables.Contains(c.TableDefId) && !c.IsDeleted
                            && (c.DataType == CellDataType.Calculated || c.DataType == CellDataType.Formula))
                .Select(c => new { c.TableDefId, c.Id, c.DataType })
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(c => c.TableDefId, c => (c.Id, c.DataType));
        return
        [
            .. asked
                .Where(a => tableOf.ContainsKey(a.Instance))
                .Select(a => (Table: tableOf[a.Instance], a.MethodologyId, Output: a.OutputCode!))
                .Distinct()
                .SelectMany(
                    a => ColumnsOfGone([.. bindings[a.Table]], columns[a.Table], a.MethodologyId, a.Output),
                    (a, column) => new MonthNumbers.ResultColumn(a.Table, column, a.MethodologyId, a.Output)),
        ];
    }
}
