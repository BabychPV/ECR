// src/Ecr.Infrastructure/Persistence/CalculationResultStore.Unchanged.cs
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Ecr.Infrastructure.Persistence;

/// <content>
/// H20: a recalculation that gives the same numbers writes no results and no inputs. Its rows are compared in memory with those of the present run
/// of the month; if all are the same, the present run keeps them and takes the moments of the new one, which leaves no row of its own.
/// </content>
/// <remarks>
/// ⛔ The present run is left alone wherever anything stands on it: a sheet of the month is submitted or approved, a decision was made since its
/// last calculation, or another run of the month was made since. Then everything is written as without the comparison. The last rule also keeps
/// "the greater number is the later calculation" true for the runs of one month: whoever compares two of them needs to know nothing of this.
/// Months are compared with each other by <see cref="ModuleProfile.LastCalculationOf"/>.
/// </remarks>
public sealed partial class CalculationResultStore
{
    /// <summary>
    /// How many results and inputs of a month are compared; a month with more is written as without the comparison. The limit is for the memory of
    /// a server that calculates several documents at once: a kept row takes less than 100 bytes, its text only while it is read, so a month of
    /// this size takes about 10 MB, and 20 MB more for the moment of the reading.
    /// </summary>
    internal const int DefaultMaxComparedRows = 100_000;

    /// <summary>See <see cref="DefaultMaxComparedRows"/>; a test lowers it.</summary>
    internal int MaxComparedRows { get; init; } = DefaultMaxComparedRows;

    /// <summary>
    /// How many calculations of the project that ended since the last one of the present run are looked through for a failed one of the month. No index
    /// finds it by the document, and a project makes thousands of them a night: with 240,000 since then the search read 78,000 pages, with this limit
    /// it reads 335. It is more than a pass over 1,000 documents and 12 months. Beyond it the month is written once as without the comparison, and the
    /// run it gets is a new one again.
    /// </summary>
    internal const int DefaultMaxRunsSince = 20_000;

    /// <summary>See <see cref="DefaultMaxRunsSince"/>; a test lowers it.</summary>
    internal int MaxRunsSince { get; init; } = DefaultMaxRunsSince;

    /// <summary>The clocks of the hosts may differ by this much; more only means that the month is written as without the comparison.</summary>
    private const int DecisionSkewSeconds = 120;

    /// <summary>How the present run may be treated (<see cref="MayStayAsync"/>).</summary>
    private const int MayNotStay = 0;

    private const int MayStayWithSameSource = 2;

    /// <summary>What the branches of a run share: each methodology is written through a store of its own.</summary>
    private sealed class PresentComparison
    {
        private int _wrote;

        /// <summary>The present run; <c>null</c> - nothing is compared.</summary>
        public long? PresentRunId { get; set; }

        /// <summary>Its rows; <c>null</c> - nobody has asked yet.</summary>
        public PresentRows? Rows { get; set; }

        /// <summary>The present run stays in place of the new one.</summary>
        public bool PresentStays { get; set; }

        /// <summary>The rows that were not written have been copied.</summary>
        public bool Settled { get; set; }

        /// <summary>The new run has rows of its own.</summary>
        public bool Wrote => Volatile.Read(ref _wrote) != 0;

        public void MarkWritten() => Volatile.Write(ref _wrote, 1);
    }

    /// <summary>The comparison of a run; without a job around it there is none.</summary>
    private static async Task<PresentComparison?> ComparisonOfAsync(long calculationRunId, CancellationToken ct)
        => CalculationJobCache.Current is { } job
            ? await job.GetOrAddAsync($"present-run:{calculationRunId}", () => Task.FromResult(new PresentComparison()), ct).ConfigureAwait(false)
            : null;

    /// <inheritdoc />
    public async Task CompareWithPresentAsync(long calculationRunId, long presentRunId, CancellationToken ct)
    {
        if (await ComparisonOfAsync(calculationRunId, ct).ConfigureAwait(false) is { } comparison
            && await MayStayAsync(calculationRunId, presentRunId, ct).ConfigureAwait(false) != MayNotStay)
        {
            comparison.PresentRunId = presentRunId;
        }
    }

    /// <inheritdoc />
    public async Task<bool> KeepUnchangedAsync(
        long calculationRunId, IReadOnlyList<CalculationOutput> outputs, TraceLevel traceLevel, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(outputs);
        if (await ComparisonOfAsync(calculationRunId, ct).ConfigureAwait(false) is not { PresentRunId: { } presentRunId } comparison)
        {
            return false;
        }

        // The steps of a trace are not compared; a present run with steps is not compared at all (MayStayAsync).
        if (traceLevel == TraceLevel.Off || outputs.All(o => o.Trace.Count == 0))
        {
            // The rows are read once for all branches.
            var rows = comparison.Rows ??= await CalculationJobCache
                .SharedReadAsync($"present-rows:{calculationRunId}", () => ReadPresentRowsAsync(calculationRunId, presentRunId, ct), ct)
                .ConfigureAwait(false);
            using var hash = new RowHash();
            var results = outputs.SelectMany(o => o.Values.Select(v => hash.OfResult(o, v))).ToList();
            List<UInt128> inputs = traceLevel == TraceLevel.Off ? [] : [.. WrittenInputs(outputs).Select(i => hash.OfInput(i.Output, i.Argument))];
            if (rows.TryKeep(results, inputs))
            {
                return true;
            }
        }

        comparison.MarkWritten();
        return false;
    }

    /// <inheritdoc />
    /// <exception cref="JobDeferredException">The present run was replaced meanwhile, and with it may go what was not written.</exception>
    public async Task<bool> SettleUnchangedAsync(
        long calculationRunId, Func<CancellationToken, Task<bool>> mayStay, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(mayStay);
        if (await ComparisonOfAsync(calculationRunId, ct).ConfigureAwait(false) is not { PresentRunId: { } presentRunId } comparison)
        {
            return false;
        }

        // A repeated attempt of the switch begins here again: nothing of the one before was committed.
        comparison.PresentStays = false;
        comparison.Settled = false;
        if (comparison.Rows is not { } rows || rows.Kept() is not { Count: > 0 } kept)
        {
            return false;
        }

        // Held until the commit: neither another switch nor a cleanup takes the rows away while they are copied.
        var held = await db.Database
            .SqlQuery<long>(
                $"SELECT Id AS Value FROM calc.CalculationRun WITH (UPDLOCK, ROWLOCK) WHERE Id = {presentRunId} AND Status = {CalculationRun.CurrentStatus}")
            .SingleOrDefaultAsync(ct)
            .ConfigureAwait(false);
        if (held == 0)
        {
            throw new JobDeferredException(
                RecalculationDocumentLock.DeferDelay,
                $"Run {presentRunId} was replaced while run {calculationRunId} compared its results with it. The recalculation is put off and starts again.");
        }

        if (!comparison.Wrote && rows.AllKept
            && await MayStayAsync(calculationRunId, presentRunId, ct).ConfigureAwait(false) == MayStayWithSameSource
            && await mayStay(ct).ConfigureAwait(false))
        {
            comparison.PresentStays = true;
            return true;
        }

        await CopyKeptAsync(calculationRunId, presentRunId, kept, ct).ConfigureAwait(false);
        comparison.Settled = true;
        return false;
    }

    /// <inheritdoc />
    public async Task<long?> PresentRunOfAsync(long calculationRunId, CancellationToken ct)
        => await ComparisonOfAsync(calculationRunId, ct).ConfigureAwait(false) is { PresentStays: true } comparison
            ? comparison.PresentRunId
            : null;

    /// <summary>
    /// Whether the present run may be given the moments of the new one. One command by keys; the failed runs of the month are looked for only
    /// among those of the project that ended after the last calculation of the present one, up to <see cref="MaxRunsSince"/>.
    /// </summary>
    /// <remarks>
    /// Superseded runs are not looked for: one with a greater number of the same document and month gave way to a still newer current one, and then
    /// the present run is not current; one of the whole project gave way to a current run of the whole project, which is asked for.
    /// </remarks>
    /// <returns>
    /// <see cref="MayNotStay"/>; 1 - it may, but the recorded state of the sources differs: a kept check of the document tells by the number of
    /// the run whether it is older than the source; <see cref="MayStayWithSameSource"/> - it may.
    /// </returns>
    private Task<int> MayStayAsync(long calculationRunId, long presentRunId, CancellationToken ct)
        => db.Database
                .SqlQuery<int>(
                    $"""
                     SELECT CASE WHEN r.SourceStateJson COLLATE Latin1_General_BIN2 = n.SourceStateJson COLLATE Latin1_General_BIN2
                                      OR (r.SourceStateJson IS NULL AND n.SourceStateJson IS NULL) THEN 2 ELSE 1 END AS Value
                       FROM calc.CalculationRun AS r
                       JOIN calc.CalculationRun AS n ON n.Id = {calculationRunId}
                      WHERE r.Id = {presentRunId} AND r.Status = N'Current'
                        AND r.ProjectId = n.ProjectId AND r.PeriodKey = n.PeriodKey AND r.DocumentId = n.DocumentId
                        AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS a
                                         WHERE a.DocumentId = r.DocumentId AND a.PeriodKey = r.PeriodKey
                                           AND a.Status IN ({(byte)DocumentStatus.Submitted}, {(byte)DocumentStatus.Approved}))
                        AND NOT EXISTS (SELECT 1 FROM wf.ApprovalEvent AS e
                                         WHERE e.DocumentId = r.DocumentId AND e.PeriodKey = r.PeriodKey
                                           AND e.At >= DATEADD(second, -{DecisionSkewSeconds}, r.StartedAt))
                        AND NOT EXISTS (SELECT 1 FROM calc.CalculationStep AS s
                                         WHERE s.PeriodKey = r.PeriodKey AND s.CalculationRunId = r.Id)
                        AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS x WITH (FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey, DocumentId)))
                                         WHERE x.ProjectId = r.ProjectId AND x.PeriodKey = r.PeriodKey AND x.Status = N'Current'
                                           AND x.DocumentId IS NULL AND x.Id > r.Id)
                        AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS x WITH (FORCESEEK (IX_CalculationRun_Running (StartedAt)))
                                         WHERE x.Status = N'Running' AND x.StartedAt >= '19000101' AND x.ProjectId = r.ProjectId AND x.PeriodKey = r.PeriodKey
                                           AND (x.DocumentId = r.DocumentId OR x.DocumentId IS NULL) AND x.Id > r.Id AND x.Id <> n.Id)
                        -- Two conditions: joined by OR, every run of the project since was looked up for its document, not the failed ones alone.
                        AND (SELECT COUNT(*)
                               FROM (SELECT TOP ({MaxRunsSince + 1}) 1 AS One
                                       FROM calc.CalculationRun AS x WITH (FORCESEEK (IX_CalculationRun_Project_FinishedAt (ProjectId, FinishedAt)))
                                      WHERE x.ProjectId = r.ProjectId AND x.FinishedAt >= DATEADD(second, -{DecisionSkewSeconds}, r.StartedAt)) AS s) <= {MaxRunsSince}
                        AND NOT EXISTS (SELECT 1
                                          FROM (SELECT TOP ({MaxRunsSince + 1}) x.Id, x.PeriodKey, x.Status
                                                  FROM calc.CalculationRun AS x WITH (FORCESEEK (IX_CalculationRun_Project_FinishedAt (ProjectId, FinishedAt)))
                                                 WHERE x.ProjectId = r.ProjectId AND x.FinishedAt >= DATEADD(second, -{DecisionSkewSeconds}, r.StartedAt)
                                                 ORDER BY x.FinishedAt) AS s
                                          JOIN calc.CalculationRun AS f WITH (FORCESEEK) ON f.Id = s.Id
                                         WHERE s.Status = N'Failed' AND s.PeriodKey = r.PeriodKey AND s.Id > r.Id
                                           AND (f.DocumentId = r.DocumentId OR f.DocumentId IS NULL))
                     """)
                .SingleOrDefaultAsync(ct);

    /// <summary>The inputs of a row as <see cref="WriteTraceAsync"/> writes them.</summary>
    private static IEnumerable<(CalculationOutput Output, CalculationArgument Argument)> WrittenInputs(IReadOnlyList<CalculationOutput> outputs)
        => outputs.SelectMany(o => (o.Inputs ?? [])
            .DistinctBy(a => a.ArgumentCode, StringComparer.OrdinalIgnoreCase)
            .Select(a => (Output: o, Argument: a)));

    private sealed record StoredResult(
        long Id, long DocumentId, string? SourceRowKey, int MethodologyVersionId, string OutputCode, decimal Value, int UnitId,
        long? SubstanceEntryId, CalculationResultKind Kind, long? TableInstanceId);

    private sealed record StoredInput(
        long Id, long DocumentId, string? SourceRowKey, string ArgumentCode, decimal? Value, string? ValueString, int? UnitId, long? TableInstanceId);

    private sealed record IdRange(long? First, long? Last);

    /// <summary>The rows of the present run: only their digests and numbers stay in memory.</summary>
    private async Task<PresentRows> ReadPresentRowsAsync(long calculationRunId, long presentRunId, CancellationToken ct)
    {
        // Both runs belong to the same month of the same document (MayStayAsync).
        var run = await WrittenRunAsync(calculationRunId, ct).ConfigureAwait(false);
        var rows = new PresentRows();
        if (run is not { PeriodKey: { } period, DocumentId: { } documentId })
        {
            rows.GiveUp();
            return rows;
        }

        using var hash = new RowHash();
        var results = db.CalculationResults
            .AsNoTracking()
            .Where(r => r.PeriodKey == period && r.DocumentId == documentId && r.CalculationRunId == presentRunId)

            // The order of the index, so nothing is sorted.
            .OrderBy(r => r.Kind).ThenBy(r => r.TableInstanceId).ThenBy(r => r.Id)
            .Take(MaxComparedRows + 1)
            .Select(r => new StoredResult(
                r.Id, r.DocumentId ?? 0, r.SourceRowKey, r.MethodologyVersionId, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.Kind,
                r.TableInstanceId))
            .AsAsyncEnumerable();
        await foreach (var r in results.WithCancellation(ct).ConfigureAwait(false))
        {
            if (rows.Count == MaxComparedRows)
            {
                rows.GiveUp();
                return rows;
            }

            rows.AddResult(hash.OfResult(r), r.Id);
        }

        // The index of the inputs by run holds no value. The numbers of a run lie close together, so they are read as one part of the key.
        var range = await db.Database
                .SqlQuery<IdRange>(
                    $"""
                     SELECT (SELECT MIN(i.Id) FROM calc.CalculationInput AS i WHERE i.PeriodKey = {period} AND i.CalculationRunId = {presentRunId}) AS [First],
                            (SELECT MAX(i.Id) FROM calc.CalculationInput AS i WHERE i.PeriodKey = {period} AND i.CalculationRunId = {presentRunId}) AS [Last]
                     """)
                .SingleAsync(ct)
                .ConfigureAwait(false);
        if (range is not { First: { } first, Last: { } last })
        {
            return rows;
        }

        var inputs = db.CalculationInputs
            .AsNoTracking()
            .Where(i => i.PeriodKey == period && i.Id >= first && i.Id <= last && i.CalculationRunId == presentRunId)
            .OrderBy(i => i.Id)
            .Take(MaxComparedRows + 1)
            .Select(i => new StoredInput(
                i.Id, i.DocumentId, i.SourceRowKey, i.ArgumentCode, i.Value, i.ValueString, i.UnitId, i.TableInstanceId))
            .AsAsyncEnumerable();
        await foreach (var i in inputs.WithCancellation(ct).ConfigureAwait(false))
        {
            if (rows.Count == MaxComparedRows)
            {
                rows.GiveUp();
                return rows;
            }

            rows.AddInput(hash.OfInput(i), i.Id);
        }

        return rows;
    }

    /// <summary>
    /// Copies what was not written from the present run to the new one, results and inputs with one command each. Fewer rows than were kept in
    /// memory is a refusal: a month must not lose a number without a word.
    /// </summary>
    private async Task CopyKeptAsync(long calculationRunId, long presentRunId, KeptRows kept, CancellationToken ct)
    {
        var periodKey = (await WrittenRunAsync(calculationRunId, ct).ConfigureAwait(false))?.PeriodKey ?? 0;
        var copied = 0;
        if (kept.ResultCount > 0)
        {
            var nextId = await ReserveResultIdRangeAsync(kept.ResultCount, ct).ConfigureAwait(false);
            copied += await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO calc.CalculationResult
                           (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, CalcSubjectId, SourceRowKey, OutputCode,
                            Value, UnitId, SubstanceEntryId, Kind, TableInstanceId)
                    SELECT r.PeriodKey, {nextId} - 1 + ROW_NUMBER() OVER (ORDER BY r.Id), {calculationRunId}, r.MethodologyVersionId,
                           r.DocumentId, r.CalcSubjectId, r.SourceRowKey, r.OutputCode, r.Value, r.UnitId, r.SubstanceEntryId, r.Kind, r.TableInstanceId
                    FROM   OPENJSON({JsonSerializer.Serialize(kept.Results)}) WITH ([First] bigint, [Last] bigint) AS k
                    JOIN   calc.CalculationResult AS r ON r.PeriodKey = {periodKey} AND r.Id BETWEEN k.[First] AND k.[Last] AND r.CalculationRunId = {presentRunId}
                    OPTION (LOOP JOIN);
                    """,
                    ct)
                .ConfigureAwait(false);
        }

        if (kept.InputCount > 0)
        {
            var nextId = await ReserveInputIdRangeAsync(kept.InputCount, ct).ConfigureAwait(false);
            copied += await db.Database.ExecuteSqlAsync(
                    $"""
                    INSERT INTO calc.CalculationInput
                           (PeriodKey, Id, CalculationRunId, DocumentId, SourceRowKey, ArgumentCode, Value, ValueString, UnitId, TableInstanceId)
                    SELECT i.PeriodKey, {nextId} - 1 + ROW_NUMBER() OVER (ORDER BY i.Id), {calculationRunId}, i.DocumentId, i.SourceRowKey,
                           i.ArgumentCode, i.Value, i.ValueString, i.UnitId, i.TableInstanceId
                    FROM   OPENJSON({JsonSerializer.Serialize(kept.Inputs)}) WITH ([First] bigint, [Last] bigint) AS k
                    JOIN   calc.CalculationInput AS i ON i.PeriodKey = {periodKey} AND i.Id BETWEEN k.[First] AND k.[Last] AND i.CalculationRunId = {presentRunId}
                    OPTION (LOOP JOIN);
                    """,
                    ct)
                .ConfigureAwait(false);
        }

        if (copied != kept.Count)
        {
            throw new JobDeferredException(
                RecalculationDocumentLock.DeferDelay,
                $"Run {presentRunId} holds {copied} of the {kept.Count} rows that run {calculationRunId} did not write again. "
                + "The recalculation is put off and starts again.");
        }
    }

    /// <summary>Numbers one after another: the rows of a methodology are written together.</summary>
    internal sealed record IdSpan(long First, long Last);

    /// <summary>The rows that are not written again.</summary>
    internal sealed record KeptRows(IReadOnlyList<IdSpan> Results, int ResultCount, IReadOnlyList<IdSpan> Inputs, int InputCount)
    {
        /// <summary>All of them.</summary>
        public int Count => ResultCount + InputCount;
    }

    /// <summary>
    /// The present run takes over everything the row of the new run says; the row of the new run goes. In the transaction of the switch, after
    /// the check that no newer run is current.
    /// </summary>
    private async Task ConfirmPresentAsync(CalculationRun run, long presentRunId, string modulesProfileJson, CancellationToken ct)
    {
        var confirmed = await db.Database.ExecuteSqlAsync(
                $"""
                UPDATE r
                   SET TriggeredByUserId = n.TriggeredByUserId, StartedAt = n.StartedAt, FinishedAt = {clock.UtcNow}, RegistryAsOfUtc = n.RegistryAsOfUtc,
                       InputsAsOfUtc = n.InputsAsOfUtc, FullAsOfUtc = n.FullAsOfUtc, CellChangeWatermark = n.CellChangeWatermark,
                       InputsCellChangeWatermark = n.InputsCellChangeWatermark, SourceStateJson = n.SourceStateJson,
                       NumbersChangedRunId = COALESCE(n.NumbersChangedRunId, n.Id), ErrorMessage = NULL,
                       ModulesProfileJson = JSON_MODIFY({modulesProfileJson}, '$.confirmedRun', n.Id)
                  FROM calc.CalculationRun AS r
                  JOIN calc.CalculationRun AS n ON n.Id = {run.Id}
                 WHERE r.Id = {presentRunId} AND r.Status = N'Current'
                """,
                ct)
            .ConfigureAwait(false);
        if (confirmed != 1)
        {
            throw new InvalidOperationException(
                $"Run {presentRunId} is no longer current: run {run.Id} cannot confirm its results. The present result stays current.");
        }

        // Nothing refers to it: it has no rows. The object of the caller stays as it is; if the transaction is rolled back, so is the row.
        db.Entry(run).State = EntityState.Detached;
        await db.CalculationRuns.Where(r => r.Id == run.Id).ExecuteDeleteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>The digests of the rows of a run; the same row may be there more than once.</summary>
    internal sealed class PresentRows
    {
        private readonly Lock _gate = new();
        private Digests _results = new();
        private Digests _inputs = new();
        private HashSet<long> _keptResults = [];
        private HashSet<long> _keptInputs = [];
        private KeptRows? _kept;
        private bool _tooMany;

        /// <summary>Rows that have been read.</summary>
        public int Count { get; private set; }

        /// <summary>Results that lie only in the present run.</summary>
        public bool KeepsResults
        {
            get
            {
                lock (_gate)
                {
                    return _keptResults.Count > 0;
                }
            }
        }

        /// <summary>Rows that are not written again.</summary>
        public bool KeepsAny => KeptCount > 0;

        /// <summary>Every row of the run came out again.</summary>
        public bool AllKept => !_tooMany && KeptCount == Count;

        private int KeptCount
        {
            get
            {
                lock (_gate)
                {
                    return _kept?.Count ?? (_keptResults.Count + _keptInputs.Count);
                }
            }
        }

        public void AddResult(UInt128 digest, long id) => Add(_results, digest, id);

        public void AddInput(UInt128 digest, long id) => Add(_inputs, digest, id);

        /// <summary>There are more rows than are compared.</summary>
        public void GiveUp()
        {
            _tooMany = true;
            (_results, _inputs) = (new Digests(), new Digests());
        }

        /// <summary>Keeps all of them or none.</summary>
        public bool TryKeep(IReadOnlyList<UInt128> results, IReadOnlyList<UInt128> inputs)
        {
            lock (_gate)
            {
                if (_tooMany || _kept is not null || _results.Take(results) is not { } ofResults)
                {
                    return false;
                }

                if (_inputs.Take(inputs) is not { } ofInputs)
                {
                    _results.PutBack(results, ofResults);
                    return false;
                }

                _keptResults.UnionWith(ofResults);
                _keptInputs.UnionWith(ofInputs);
                return true;
            }
        }

        public bool KeepsResult(long id)
        {
            lock (_gate)
            {
                return _keptResults.Contains(id);
            }
        }

        /// <summary>What is kept. The comparison is over and its memory is let go: a job of a year goes on with the next month.</summary>
        public KeptRows Kept()
        {
            lock (_gate)
            {
                if (_kept is null)
                {
                    _kept = new KeptRows(Spans(_keptResults), _keptResults.Count, Spans(_keptInputs), _keptInputs.Count);
                    (_results, _inputs, _keptResults, _keptInputs) = (new Digests(), new Digests(), new HashSet<long>(), new HashSet<long>());
                }

                return _kept;
            }
        }

        private static List<IdSpan> Spans(HashSet<long> ids)
        {
            var spans = new List<IdSpan>();
            foreach (var id in ids.Order())
            {
                if (spans.Count > 0 && spans[^1].Last == id - 1)
                {
                    spans[^1] = spans[^1] with { Last = id };
                }
                else
                {
                    spans.Add(new IdSpan(id, id));
                }
            }

            return spans;
        }

        private void Add(Digests to, UInt128 digest, long id)
        {
            to.Add(digest, id);
            Count++;
        }

        private sealed class Digests
        {
            private readonly Dictionary<UInt128, long> _first = [];
            private readonly Dictionary<UInt128, Stack<long>> _more = [];

            public void Add(UInt128 digest, long id)
            {
                if (_first.TryAdd(digest, id))
                {
                    return;
                }

                if (!_more.TryGetValue(digest, out var ids))
                {
                    _more[digest] = ids = new Stack<long>();
                }

                ids.Push(id);
            }

            /// <summary>One number for each digest; <c>null</c> - not all are there, and nothing is taken.</summary>
            public List<long>? Take(IReadOnlyList<UInt128> digests)
            {
                var taken = new List<long>(digests.Count);
                foreach (var digest in digests)
                {
                    if ((_more.TryGetValue(digest, out var ids) && ids.TryPop(out var id))
                        || _first.Remove(digest, out id))
                    {
                        taken.Add(id);
                        continue;
                    }

                    PutBack(digests, taken);
                    return null;
                }

                return taken;
            }

            /// <summary>The first <c>taken.Count</c> digests get their numbers back.</summary>
            public void PutBack(IReadOnlyList<UInt128> digests, List<long> taken)
            {
                for (var i = 0; i < taken.Count; i++)
                {
                    Add(digests[i], taken[i]);
                }
            }
        }
    }

    /// <summary>The digest of a row as it is stored: every column but its number and its run.</summary>
    private sealed class RowHash : IDisposable
    {
        private readonly MemoryStream _bytes = new();
        private readonly BinaryWriter _writer;

        public RowHash() => _writer = new BinaryWriter(_bytes);

        public UInt128 OfResult(CalculationOutput output, CalculationOutputValue value)
            => Result(
                output.DocumentId, output.SourceRowKey, value.MethodologyVersionId, value.OutputCode, value.Value, value.UnitId,
                value.SubstanceEntryId, value.Kind, output.TableInstanceId);

        public UInt128 OfResult(StoredResult row)
            => Result(
                row.DocumentId, row.SourceRowKey, row.MethodologyVersionId, row.OutputCode, row.Value, row.UnitId, row.SubstanceEntryId, row.Kind,
                row.TableInstanceId);

        public UInt128 OfInput(CalculationOutput output, CalculationArgument argument)
            => Input(
                output.DocumentId, output.SourceRowKey, argument.ArgumentCode, argument.Value ?? argument.EntryId,
                argument.ValueString is { Length: > MaxInputText } full ? full[..MaxInputText] : argument.ValueString, argument.UnitId,
                output.TableInstanceId);

        public UInt128 OfInput(StoredInput row)
            => Input(row.DocumentId, row.SourceRowKey, row.ArgumentCode, row.Value, row.ValueString, row.UnitId, row.TableInstanceId);

        public void Dispose()
        {
            _writer.Dispose();
            _bytes.Dispose();
        }

        private UInt128 Result(
            long documentId, string? rowKey, int versionId, string outputCode, decimal value, int unitId, long? substanceId,
            CalculationResultKind kind, long? tableInstanceId)
        {
            _bytes.SetLength(0);
            _writer.Write(documentId);
            Write(rowKey);
            _writer.Write(versionId);
            _writer.Write(outputCode);
            Write(value);
            _writer.Write(unitId);
            Write(substanceId);
            _writer.Write((byte)kind);
            Write(tableInstanceId);
            return Digest();
        }

        private UInt128 Input(
            long documentId, string? rowKey, string argumentCode, decimal? value, string? text, int? unitId, long? tableInstanceId)
        {
            _bytes.SetLength(0);
            _writer.Write(documentId);
            Write(rowKey);
            _writer.Write(argumentCode);
            Write(value);
            Write(text);
            Write(unitId);
            Write(tableInstanceId);
            return Digest();
        }

        private void Write(string? text)
        {
            _writer.Write(text is not null);
            if (text is not null)
            {
                _writer.Write(text);
            }
        }

        private void Write(long? number)
        {
            _writer.Write(number is not null);
            _writer.Write(number ?? 0);
        }

        /// <summary>The number as <c>decimal(34,16)</c> holds it, whatever its trailing zeros are.</summary>
        private void Write(decimal? number)
        {
            _writer.Write(number is not null);
            var stored = decimal.Round(number ?? 0m, 16, MidpointRounding.AwayFromZero);
            _writer.Write(stored == 0m ? 0m : stored / 1.0000000000000000000000000000m);
        }

        private UInt128 Digest()
        {
            _writer.Flush();
            Span<byte> digest = stackalloc byte[SHA256.HashSizeInBytes];
            SHA256.HashData(_bytes.GetBuffer().AsSpan(0, (int)_bytes.Length), digest);
            return BinaryPrimitives.ReadUInt128LittleEndian(digest);
        }
    }
}
