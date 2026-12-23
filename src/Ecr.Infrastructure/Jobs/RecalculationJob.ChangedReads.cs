// src/Ecr.Infrastructure/Jobs/RecalculationJob.ChangedReads.cs
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Ecr.Infrastructure.Jobs;

/// <content>
/// perf-chain-only-months-that-read-changes: a later month is recalculated only if a number it reads has changed after its own last
/// recalculation. What a month changed is kept in its run (<see cref="MonthNumbersHistory"/>); who reads those columns is asked here.
/// </content>
/// <remarks>
/// ⛔ A month too many is a cost, a month too few is a wrong number: every "not known" answers "it reads a change".
/// </remarks>
public sealed partial class RecalculationJob
{
    /// <summary>What to do with a later month that reads none of the changed numbers.</summary>
    public enum UnreadChanges
    {
        /// <summary>Plan as before, record nothing.</summary>
        Off,

        /// <summary>Plan as before and report every month that would have been left out although its numbers changed.</summary>
        Watch,

        /// <summary>Leave it out.</summary>
        Skip,
    }

    /// <summary>Configuration key of <see cref="LaterMonths"/>: <c>Off</c>, <c>Watch</c> or <c>Skip</c>.</summary>
    public const string LaterMonthsKey = "Jobs:Recalculation:LaterMonthsWithoutReadChanges";

    /// <summary>Value of <see cref="LaterMonthsKey"/> for new instances; absent - <see cref="UnreadChanges.Watch"/>.</summary>
    public static UnreadChanges ConfiguredLaterMonths { get; private set; } = UnreadChanges.Watch;

    /// <summary>What to do with a later month that reads none of the changed numbers.</summary>
    public UnreadChanges LaterMonths { get; init; } = ConfiguredLaterMonths;

    /// <summary>Applies <see cref="LaterMonthsKey"/>.</summary>
    /// <param name="configuration">Application configuration.</param>
    /// <exception cref="ArgumentException">The value is none of the three.</exception>
    public static void ConfigureLaterMonths(Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ConfiguredLaterMonths = configuration[LaterMonthsKey] is not { Length: > 0 } text
            ? UnreadChanges.Watch
            : Enum.TryParse<UnreadChanges>(text, ignoreCase: true, out var value) && Enum.IsDefined(value)
                ? value
                : throw new ArgumentException($"{LaterMonthsKey}: '{text}' is none of Off, Watch, Skip.", nameof(configuration));
    }

    /// <summary>How a kind of formula dependency relates to other months of the same document.</summary>
    internal enum MonthRead
    {
        /// <summary>It can read another month; the rule of <see cref="ReadsMonth"/> decides which.</summary>
        OtherMonth,

        /// <summary>It reads no cell of the document's months (header, registry, another document): other rules follow its changes.</summary>
        NotAMonth,

        /// <summary>Not known here: it counts as a read of every earlier month.</summary>
        Unknown,
    }

    /// <summary>The kind of a dependency; a guard test checks that every kind the extractor can write is named here.</summary>
    /// <param name="kind"><c>cfg.FormulaDependency.DependsOnKind</c>.</param>
    internal static MonthRead MonthReadOf(byte kind) => kind switch
    {
        DependencyExtractor.KindCell or DependencyExtractor.KindCrossPeriod or DependencyExtractor.KindCrossPeriodAbsolute
            => MonthRead.OtherMonth,
        DependencyExtractor.KindHeader or DependencyExtractor.KindRegistry or DependencyExtractor.KindSourceDocument
            => MonthRead.NotAMonth,
        _ => MonthRead.Unknown,
    };

    /// <summary>The run of a month that is current before the switch.</summary>
    private sealed record MonthRun(
        long Id, int Period, long? DocumentId, long? CellChangeWatermark, DateTime Ended, string? Profile)
    {
        /// <summary>
        /// Whether the run proves that the WHOLE month has seen everything up to it: a run of the document, not of one sheet.
        /// </summary>
        public bool CoversMonth => DocumentId is not null && ModuleProfile.ReadInputsScope(Profile) == ModuleProfile.DocumentInputsScope;
    }

    private async Task<Dictionary<int, MonthRun>> CurrentMonthRunsAsync(
        long documentId, IReadOnlyCollection<int> periods, CancellationToken ct)
    {
        var keys = periods.ToList();
        var projectId = await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.ProjectId).FirstAsync(ct)
            .ConfigureAwait(false);
        var runs = await db.CalculationRuns.AsNoTracking()
            .Where(r => r.ProjectId == projectId && r.PeriodKey != null && keys.Contains(r.PeriodKey.Value)
                        && r.Status == Domain.Entities.Calculations.CalculationRun.CurrentStatus
                        && (r.DocumentId == null || r.DocumentId == documentId))
            .Select(r => new MonthRun(
                r.Id, r.PeriodKey!.Value, r.DocumentId, r.CellChangeWatermark, r.FinishedAt ?? r.StartedAt, r.ModulesProfileJson))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return runs.GroupBy(r => r.Period).ToDictionary(g => g.Key, g => g.MaxBy(r => r.Id)!);
    }

    /// <summary>
    /// The columns of the month with other numbers than in its previous run, in the transaction of the switch while that run is still current.
    /// </summary>
    /// <remarks>
    /// Cells - from the journal, not from what the step wrote: after an edit another job has already rewritten the formulas, so the step
    /// itself changes nothing although the numbers differ from the previous run's. Entered values count like computed ones.
    /// </remarks>
    /// <returns>Empty - nothing changed; <c>null</c> - not known.</returns>
    private async Task<IReadOnlyCollection<int>?> ChangedColumnsAsync(
        long documentId, int period, MonthRun previous, IReadOnlyCollection<ChangedOutput>? outputs, CancellationToken ct)
    {
        if (previous.CellChangeWatermark is not { } watermark || outputs is null)
        {
            return null;
        }

        var ended = DateTime.SpecifyKind(previous.Ended, DateTimeKind.Utc);
        var since = ended - TimeSpan.FromSeconds(Math.Max(CellChangeSkewSeconds, SubmitMarginSeconds));
        var cellsSince = ended - TimeSpan.FromSeconds(CellChangeSkewSeconds);
        var submitSince = ended - TimeSpan.FromSeconds(SubmitMarginSeconds);

        // Rows added, deleted or moved: which numbers that changes is not known.
        if (await db.Database
                .SqlQuery<int>($"SELECT TOP (1) 1 AS Value FROM aud.RowChange WHERE DocumentId = {documentId} AND PeriodKey = {period} AND ChangedAt >= {cellsSince}")
                .AnyAsync(ct).ConfigureAwait(false))
        {
            return null;
        }

        var columns = (await db.Database
                .SqlQuery<int>($"""
                    SELECT DISTINCT TOP ({MonthNumbersHistory.MaxColumns + 1}) c.ColumnDefId AS Value
                      FROM aud.CellChange AS c
                     WHERE c.DocumentId = {documentId} AND c.PeriodKey = {period} AND c.ChangedAt >= {since}
                       AND ((c.Id > {watermark} AND c.ChangedAt >= {cellsSince})
                            OR (c.CorrelationId = {CellChangeOrigins.SubmitRecalculationCorrelation} AND c.ChangedAt >= {submitSince}))
                    """)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        if (columns.Count > MonthNumbersHistory.MaxColumns)
        {
            return null;
        }

        if (outputs.Count > 0)
        {
            var methodologyIds = outputs.Select(o => o.MethodologyId).Distinct().ToList();
            var bound = (await db.CalculationBindings.AsNoTracking()
                    .Where(b => b.IsActive && methodologyIds.Contains(b.MethodologyId))
                    .Select(b => new { b.MethodologyId, b.OutputCode, b.ColumnDefId })
                    .ToListAsync(ct).ConfigureAwait(false))
                .ToLookup(b => (b.MethodologyId, b.OutputCode.ToUpperInvariant()), b => b.ColumnDefId);
            foreach (var output in outputs)
            {
                var filled = bound[(output.MethodologyId, output.OutputCode.ToUpperInvariant())].ToList();
                if (filled.Count == 0)
                {
                    // A number that fills no column: who reads it is not known here.
                    return null;
                }

                columns.UnionWith(filled);
            }
        }

        return columns;
    }

    /// <summary>Whether the month <paramref name="reader"/> must follow what <paramref name="owner"/> changed.</summary>
    private async Task<bool> ReadsAChangeAsync(
        long documentId, MonthRun owner, MonthRun? reader, int readerPeriod, Func<int, int, bool> reads, CancellationToken ct,
        bool mayReuse = false)
    {
        if (reader is not { CoversMonth: true } || owner.DocumentId is null
            || MonthNumbersHistory.Read(owner.Profile)?.ChangedAfter(reader.Id) is not { } recorded
            || await WrittenAfterAsync(documentId, owner, mayReuse, ct).ConfigureAwait(false) is not { } written)
        {
            // Not known what changed since the reader's run: as before, by "month reads month".
            return reads(owner.Period, readerPeriod);
        }

        var changed = recorded.Union(written).ToHashSet();
        return changed.Count > 0
               && (await FormulasReadAsync(documentId, owner.Period, readerPeriod, changed, ct).ConfigureAwait(false)
                   || await ScriptsReadAsync(documentId, owner.Period, readerPeriod, changed, ct).ConfigureAwait(false));
    }

    /// <summary>Cells of the month written after its current run (an edit, formulas without a run of their own): no run has recorded them yet.</summary>
    private async Task<IReadOnlyCollection<int>?> WrittenAfterAsync(long documentId, MonthRun owner, bool mayReuse, CancellationToken ct)
    {
        if (!mayReuse || !_writtenAfter.TryGetValue(owner.Id, out var columns))
        {
            columns = await ChangedColumnsAsync(documentId, owner.Period, owner, [], ct).ConfigureAwait(false);
            _writtenAfter[owner.Id] = columns;
        }

        return columns;
    }

    /// <summary>For watching only: a chain asks about the same owners in every month.</summary>
    private readonly Dictionary<long, IReadOnlyCollection<int>?> _writtenAfter = [];

    /// <summary>Whether a formula of the document's template versions reads one of <paramref name="changed"/> of another month.</summary>
    private async Task<bool> FormulasReadAsync(
        long documentId, int owner, int reader, IReadOnlySet<int> changed, CancellationToken ct)
    {
        var key = (documentId, string.Join(',', changed.Order()));
        if (!_readsOfColumns.TryGetValue(key, out var found))
        {
            found = await LoadReadsOfColumnsAsync(documentId, changed, ct).ConfigureAwait(false);
            _readsOfColumns[key] = found;
        }

        return found is null || found.Exists(r => ReadsMonth(r, owner, reader));
    }

    private readonly Dictionary<(long DocumentId, string Columns), List<ColumnRead>?> _readsOfColumns = [];

    /// <summary>A dependency on one of the changed columns, or on a whole table that has one.</summary>
    /// <param name="Kind">Kind of the dependency.</param>
    /// <param name="Offset">Offset, or the number of the month for an absolute one.</param>
    /// <param name="Month">The column belongs to this month; <c>null</c> - not a month column, or no column named.</param>
    internal sealed record ColumnRead(byte Kind, short? Offset, byte? Month);

    /// <summary>Whether the dependency, evaluated in the month <paramref name="reader"/>, can take the number from <paramref name="owner"/>.</summary>
    /// <remarks>The same relations as <see cref="BuildReads"/>, without its exceptions: an annual or unnamed column may be of any month.</remarks>
    internal static bool ReadsMonth(ColumnRead read, int owner, int reader)
    {
        if (reader / 100 != owner / 100)
        {
            return true;
        }

        var (o, r) = (owner % 100, reader % 100);
        return MonthReadOf(read.Kind) switch
        {
            MonthRead.NotAMonth => false,
            MonthRead.Unknown => true,
            _ when read.Kind == DependencyExtractor.KindCrossPeriodAbsolute => read.Offset == o,
            _ when read.Offset is { } offset && offset != 0 => r + offset == o,
            _ => read.Month is null || read.Month == o,
        };
    }

    /// <returns><c>null</c> - the template versions are more than the limit: not known.</returns>
    private async Task<List<ColumnRead>?> LoadReadsOfColumnsAsync(long documentId, IReadOnlySet<int> changed, CancellationToken ct)
    {
        var columns = changed.ToList();
        var versions = await (
                from i in DocumentInstancesQuery(db, documentId)
                join t in db.TableDefs.AsNoTracking() on i.TableDefId equals t.Id
                join sh in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sh.Id
                select sh.TemplateVersionId)
            .Distinct()
            .OrderBy(id => id)
            .Take(CrossReadVersionLimit + 1)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (versions.Count > CrossReadVersionLimit)
        {
            return null;
        }

        var tables = await db.ColumnDefs.AsNoTracking().Where(c => columns.Contains(c.Id)).Select(c => c.TableDefId).Distinct()
            .ToListAsync(ct).ConfigureAwait(false);
        var ofVersions =
            from d in db.FormulaDependencies.AsNoTracking()
            join f in db.FormulaDefs.AsNoTracking() on d.FormulaDefId equals f.Id
            join t in db.TableDefs.AsNoTracking() on f.TableDefId equals t.Id
            join sh in db.SheetDefs.AsNoTracking() on t.SheetDefId equals sh.Id
            where versions.Contains(sh.TemplateVersionId) && !f.IsDeleted
            select d;
        var named = await (
                from d in ofVersions
                where d.ColumnDefId != null && columns.Contains(d.ColumnDefId.Value)
                join c in db.ColumnDefs.AsNoTracking() on d.ColumnDefId equals (int?)c.Id
                select new { d.DependsOnKind, d.PeriodOffset, Month = c.IsMonthColumn ? c.MonthNumber : null })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Without a column: the whole table or a range of it; without a table as well - anything.
        var whole = await ofVersions
            .Where(d => d.ColumnDefId == null && (d.TableDefId == null || tables.Contains(d.TableDefId.Value)))
            .Select(d => new { d.DependsOnKind, d.PeriodOffset })
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return
        [
            .. named.Select(d => new ColumnRead(d.DependsOnKind, d.PeriodOffset, d.Month)),
            .. whole.Select(d => new ColumnRead(d.DependsOnKind, d.PeriodOffset, null)),
        ];
    }

    /// <summary>Whether a script bound in the month <paramref name="reader"/> reads one of <paramref name="changed"/> of the owner month.</summary>
    private async Task<bool> ScriptsReadAsync(
        long documentId, int owner, int reader, IReadOnlySet<int> changed, CancellationToken ct)
    {
        var columns = changed.ToList();
        var entered = await db.ColumnDefs.AsNoTracking()
            .AnyAsync(
                c => columns.Contains(c.Id) && c.DataType != Domain.Enums.CellDataType.Formula
                     && c.DataType != Domain.Enums.CellDataType.Calculated,
                ct)
            .ConfigureAwait(false);
        if (entered && await ScriptsReadMonthColumnsAsync(documentId, ct).ConfigureAwait(false))
        {
            return true;
        }

        if (monthRouter is not { Enabled: true })
        {
            // Without routing nothing says which month's column a script takes; it reads other months at all only if it names them.
            return await ScriptsReadMonthColumnsAsync(documentId, ct).ConfigureAwait(false);
        }

        return (await ReaderPeriodsByYearAsync(documentId, [owner], ct, changed).ConfigureAwait(false)).Contains(reader);
    }

    /// <summary>Those of <paramref name="readers"/> that read a change of an earlier month of <paramref name="owners"/>.</summary>
    private async Task<HashSet<int>> ReallyBehindAsync(
        long documentId, HashSet<int> readers, IReadOnlyList<int> owners, Func<int, int, bool> reads, CancellationToken ct)
    {
        var runs = await CurrentMonthRunsAsync(documentId, [.. owners.Union(readers)], ct).ConfigureAwait(false);
        var behind = new HashSet<int>();
        foreach (var reader in readers)
        {
            foreach (var owner in owners.Where(p => p < reader && runs.ContainsKey(p)))
            {
                if (await ReadsAChangeAsync(documentId, runs[owner], runs.GetValueOrDefault(reader), reader, reads, ct).ConfigureAwait(false))
                {
                    behind.Add(reader);
                    break;
                }
            }
        }

        return behind;
    }

    /// <summary>
    /// The open months after <paramref name="step"/> that read a number of it that changed after their own run. Decided from the runs in the
    /// database, not from what this step changed: a repeated job whose first attempt ended after the changed month finds the same readers.
    /// </summary>
    private async Task<List<int>> LaterMonthsThatReadChangesAsync(
        long documentId, int step, IReadOnlyList<int> later, CancellationToken ct)
    {
        if (later.Count == 0)
        {
            return [];
        }

        var reads = await CrossReadsAsync(documentId, ct).ConfigureAwait(false);
        var runs = await CurrentMonthRunsAsync(documentId, [step, .. later], ct).ConfigureAwait(false);
        var result = new List<int>();
        foreach (var month in later)
        {
            if (!runs.TryGetValue(step, out var owner)
                    ? reads(step, month)
                    : await ReadsAChangeAsync(documentId, owner, runs.GetValueOrDefault(month), month, reads, ct).ConfigureAwait(false))
            {
                result.Add(month);
            }
        }

        return result;
    }

    /// <summary>
    /// Records what the month's new run changed (<see cref="MonthNumbersHistory"/>), and when watching - whether a month that would have been
    /// left out has got other numbers after all.
    /// </summary>
    /// <param name="runId">The new run.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    /// <param name="profile">Profile of the new run, not stored yet.</param>
    /// <param name="outputs">Outputs with other numbers; <c>null</c> - not known.</param>
    /// <param name="watched">The month is in the plan only because an earlier month was recalculated.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The changed columns; <c>null</c> - not known.</returns>
    private async Task<IReadOnlyCollection<int>?> RecordMonthChangesAsync(
        long runId, long documentId, int period, ModuleProfile profile, IReadOnlyCollection<ChangedOutput>? outputs, bool watched,
        CancellationToken ct)
    {
        var year = period / 100;
        var months = watched
            ? await db.TableInstances.AsNoTracking()
                .Where(i => i.DocumentId == documentId && i.PeriodKeyValue > year * 100 && i.PeriodKeyValue <= period)
                .Select(i => i.PeriodKeyValue).Distinct().ToListAsync(ct).ConfigureAwait(false)
            : [period];
        var runs = await CurrentMonthRunsAsync(documentId, months, ct).ConfigureAwait(false);
        var previous = runs.GetValueOrDefault(period);
        var comparable = previous is { DocumentId: not null } ? previous : null;
        var columns = comparable is null
            ? null
            : await ChangedColumnsAsync(documentId, period, comparable, outputs, ct).ConfigureAwait(false);
        profile.NumbersHistory = MonthNumbersHistory.After(
            MonthNumbersHistory.Read(comparable?.Profile), comparable?.Id, runId, columns);

        if (!watched || logger is null)
        {
            return columns;
        }

        var reads = await CrossReadsAsync(documentId, ct).ConfigureAwait(false);
        foreach (var owner in runs.Values.Where(r => r.Period < period))
        {
            if (await ReadsAChangeAsync(documentId, owner, previous, period, reads, ct, mayReuse: true).ConfigureAwait(false))
            {
                LogMonthNeeded(logger, documentId, period, owner.Period);
                return columns;
            }
        }

        if (columns is null)
        {
            LogMonthLeftOutUnknown(logger, documentId, period);
        }
        else if (columns.Count == 0)
        {
            LogMonthLeftOutRight(logger, documentId, period);
        }
        else
        {
            LogMonthLeftOutWrong(logger, documentId, period, string.Join(',', columns.Order().Take(20)), columns.Count);
        }

        return columns;
    }

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Later months: document {DocumentId}, month {Period} is needed, it reads a change of {Owner}.")]
    private static partial void LogMonthNeeded(ILogger logger, long documentId, int period, int owner);

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Later months: document {DocumentId}, month {Period} would be left out, rightly: its numbers did not change.")]
    private static partial void LogMonthLeftOutRight(ILogger logger, long documentId, int period);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Later months: document {DocumentId}, month {Period} would be left out; whether its numbers changed is not known.")]
    private static partial void LogMonthLeftOutUnknown(ILogger logger, long documentId, int period);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Later months: document {DocumentId}, month {Period} would be left out WRONGLY: its numbers changed in columns {Columns} ({Count} in all). Do not switch the skipping on.")]
    private static partial void LogMonthLeftOutWrong(ILogger logger, long documentId, int period, string columns, int count);
}
