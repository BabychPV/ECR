// src/Ecr.Infrastructure/Jobs/RecalculationJob.ChangedReads.cs
using System.Globalization;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.ValueObjects;
using Ecr.Expressions.Binding;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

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
        /// <summary>Plan as before, keep no verdicts.</summary>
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
    /// <remarks><c>HasOthers</c> is answered only if it was asked (<see cref="CurrentMonthRunsAsync"/>).</remarks>
    private sealed record MonthRun(
        long Id, int Period, long? DocumentId, long? CellChangeWatermark, long? InputsWatermark, DateTime Started, DateTime Ended,
        string? Profile, DateTime? FullAsOf, bool HasOthers)
    {
        /// <summary>
        /// The month's last calculation, by which it is compared with other months; the run itself can be older (H20).
        /// </summary>
        public long LastCalculation { get; } = ModuleProfile.LastCalculationOf(Id, Profile);

        /// <summary>What the month changed, run by run; <c>null</c> - a run before the update or of the whole project.</summary>
        public MonthNumbersHistory? History { get; } = DocumentId is null ? null : MonthNumbersHistory.Read(Profile);

        /// <summary>
        /// Whether the run proves that the WHOLE month has seen everything up to it: a run of the document, not of one sheet or a part.
        /// </summary>
        public bool CoversMonth => DocumentId is not null && Persistence.FullCalculation.ByItself(Started, FullAsOf, Profile);
    }

    /// <summary>The current runs; of the month of a probe - the run that was current then.</summary>
    private static System.Linq.Expressions.Expression<Func<Domain.Entities.Calculations.CalculationRun, bool>> CurrentAsOf(MonthProbe? probe)
    {
        const string current = Domain.Entities.Calculations.CalculationRun.CurrentStatus;
        if (probe is null)
        {
            return r => r.Status == current;
        }

        var (period, runId) = (probe.Period, probe.RunId);
        return r => (r.Status == current && r.PeriodKey != period) || r.Id == runId;
    }

    /// <summary>The present run of each month: of the document or, without one, of the whole project.</summary>
    /// <param name="documentId">Document.</param>
    /// <param name="periods">Months.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="probe">See <see cref="CurrentAsOf"/>.</param>
    /// <param name="othersThan">
    /// Methodologies: asks in the same command whether a current run has a result of a table by any other one (<see cref="MonthRun.HasOthers"/>).
    /// </param>
    private async Task<Dictionary<int, MonthRun>> CurrentMonthRunsAsync(
        long documentId, IReadOnlyCollection<int> periods, CancellationToken ct, MonthProbe? probe = null, List<int>? othersThan = null)
    {
        var keys = periods.ToList();
        var projectId = _projectOf is { } known && known.Document == documentId
            ? known.Project
            : await db.Documents.AsNoTracking().Where(d => d.Id == documentId).Select(d => d.ProjectId).FirstAsync(ct).ConfigureAwait(false);
        var found = db.CalculationRuns.AsNoTracking()
            .Where(CurrentAsOf(probe))
            .Where(r => r.ProjectId == projectId && r.PeriodKey != null && keys.Contains(r.PeriodKey.Value)
                        && (r.DocumentId == null || r.DocumentId == documentId));
        var asked = othersThan is null
            ? found.Select(r => new { Run = r, HasOthers = false })
            : found.Select(r => new
            {
                Run = r,
                HasOthers = db.CalculationResults.Any(
                    x => x.PeriodKey == r.PeriodKey && x.DocumentId == documentId && x.CalculationRunId == r.Id && x.TableInstanceId != null
                         && db.MethodologyVersions.Any(v => v.Id == x.MethodologyVersionId && !othersThan.Contains(v.MethodologyId))),
            });
        var runs = await asked
            .Select(a => new MonthRun(
                a.Run.Id, a.Run.PeriodKey!.Value, a.Run.DocumentId, a.Run.CellChangeWatermark, a.Run.InputsCellChangeWatermark, a.Run.StartedAt,
                a.Run.FinishedAt ?? a.Run.StartedAt, a.Run.ModulesProfileJson, a.Run.FullAsOfUtc, a.HasOthers))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // The numbers of a document can lie in a run of the whole project beside its own: any of them counts.
        return runs.GroupBy(r => r.Period).ToDictionary(g => g.Key, g => g.MaxBy(r => r.Id)! with { HasOthers = g.Any(r => r.HasOthers) });
    }

    /// <summary>The project of the step's document, as the step knows it from its request or its first read; without it one command more each time.</summary>
    private (long Document, int Project)? _projectOf;

    /// <summary>
    /// The columns of the month with other numbers than in its previous run, in the transaction of the switch while that run is still current.
    /// </summary>
    /// <remarks>
    /// Cells - from the journal, not from what the step wrote: after an edit another job has already rewritten the formulas, so the step
    /// itself changes nothing although the numbers differ from the previous run's.
    /// <para>
    /// ⛔ Two boundaries. A computed cell is written under the lock of the document, so everything after the END of the previous run is new. A
    /// person's edit takes no such lock: one made while the previous run was calculating may be behind its end and still unseen, so entered
    /// values are counted from the boundary taken before that run read its inputs.
    /// </para>
    /// </remarks>
    /// <returns>Empty - nothing changed; <c>null</c> - not known.</returns>
    private async Task<IReadOnlyCollection<int>?> ChangedColumnsAsync(
        long documentId, int period, MonthRun previous, IReadOnlyCollection<ChangedResultScope>? outputs, CancellationToken ct)
    {
        if (previous is not { CellChangeWatermark: { } watermark, InputsWatermark: { } inputsWatermark } || outputs is null)
        {
            return null;
        }

        var ended = DateTime.SpecifyKind(previous.Ended, DateTimeKind.Utc);
        var enteredSince = DateTime.SpecifyKind(previous.Started, DateTimeKind.Utc) - TimeSpan.FromSeconds(CellChangeSkewSeconds);
        var cellsSince = ended - TimeSpan.FromSeconds(CellChangeSkewSeconds);
        var submitSince = ended - TimeSpan.FromSeconds(SubmitMarginSeconds);
        var since = new[] { enteredSince, cellsSince, submitSince }.Min();

        // Rows added or deleted: which numbers that changes is not known. The mark "another month changed" is no row: it says that the month
        // is to be calculated (MarkedByOtherMonthsAsync), and numbers written with it have their own entries in the journal of the cells.
        // Both journals in one command: this is asked in every recalculation of a month.
        var columns = (await db.Database
                .SqlQuery<int>(OutOfDateMarks.Written($"""
                    SELECT {RowsChanged} AS Value
                     WHERE EXISTS (SELECT 1 FROM aud.RowChange AS rc
                                    WHERE rc.DocumentId = {documentId} AND rc.PeriodKey = {period} AND rc.ChangedAt >= {enteredSince}
                                      AND NOT (/*mark of another month: rc*/))
                    UNION ALL
                    SELECT f.Id
                      FROM (SELECT DISTINCT TOP ({MonthNumbersHistory.MaxColumns + 1}) c.ColumnDefId AS Id
                              FROM aud.CellChange AS c
                             WHERE c.DocumentId = {documentId} AND c.PeriodKey = {period} AND c.ChangedAt >= {since}
                               AND ((c.Id > {watermark} AND c.ChangedAt >= {cellsSince}
                                     AND c.Origin IN ({CellChangeOrigins.Recalculation}, {CellChangeOrigins.CalcError}, {CellChangeOrigins.CalcErrorResolved}))
                                    OR (c.Id > {inputsWatermark} AND c.ChangedAt >= {enteredSince}
                                        AND c.Origin NOT IN ({CellChangeOrigins.Recalculation}, {CellChangeOrigins.CalcError}, {CellChangeOrigins.CalcErrorResolved}))
                                    OR (c.CorrelationId = {CellChangeOrigins.SubmitRecalculationCorrelation} AND c.ChangedAt >= {submitSince}))) AS f
                    """))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
        if (columns.Contains(RowsChanged) || columns.Count > MonthNumbersHistory.MaxColumns)
        {
            return null;
        }

        if (outputs.Count > 0)
        {
            if (outputs.Any(o => o.OutputCode is null))
            {
                return null;
            }

            // Bindings no longer active too: an approved sheet keeps the ones it was approved with.
            var methodologyIds = outputs.Select(o => o.MethodologyId).Distinct().ToList();
            var bound = (await db.CalculationBindings.AsNoTracking()
                    .Where(b => methodologyIds.Contains(b.MethodologyId))
                    .Select(b => new { b.MethodologyId, b.OutputCode, b.ColumnDefId })
                    .ToListAsync(ct).ConfigureAwait(false))
                .ToLookup(b => (b.MethodologyId, b.OutputCode.ToUpperInvariant()), b => b.ColumnDefId);
            foreach (var output in outputs)
            {
                var filled = bound[(output.MethodologyId, output.OutputCode!.ToUpperInvariant())].ToList();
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

    /// <summary>In the list of changed columns: rows were added or deleted. No column has this id.</summary>
    private const int RowsChanged = -1;

    /// <summary>Whether the month <paramref name="reader"/> must follow what <paramref name="owner"/> changed.</summary>
    private async Task<bool> ReadsAChangeAsync(
        long documentId, MonthRun owner, MonthRun? reader, int readerPeriod, Func<int, int, bool> reads, CancellationToken ct)
    {
        if (reader is not { CoversMonth: true }
            || await SetupAsync(documentId, readerPeriod / 100, ct).ConfigureAwait(false) is not { } setup
            || reader.History?.Setup != setup
            || owner.History is not { } history || history.Setup != setup
            || history.ChangedAfter(reader.LastCalculation) is not { } recorded
            || await WrittenAfterAsync(documentId, owner, ct).ConfigureAwait(false) is not { } written)
        {
            // Not known what changed since the reader's run: exactly what is planned without this rule, "month reads month".
            return reads(owner.Period, readerPeriod);
        }

        var changed = recorded.Union(written).ToHashSet();
        return changed.Count > 0
               && (await FormulasReadAsync(documentId, owner.Period, readerPeriod, changed, ct).ConfigureAwait(false)
                   || await ScriptsReadAsync(documentId, owner.Period, readerPeriod, changed, ct).ConfigureAwait(false));
    }

    /// <summary>Cells of the month written after its current run (an edit, formulas without a run of their own): no run has recorded them yet.</summary>
    private Task<IReadOnlyCollection<int>?> WrittenAfterAsync(long documentId, MonthRun owner, CancellationToken ct)
        => ChangedColumnsAsync(documentId, owner.Period, owner, [], ct);

    /// <summary>
    /// What the numbers of the document's year are calculated with: its tables (they belong to a version of the template), the bindings
    /// of those tables, the published versions of their methodologies. Columns recorded under another setup say nothing: they are of another
    /// version, or the same output now fills another column. Taken once per step, before the inputs are read.
    /// </summary>
    /// <returns><c>null</c> - not known, a fault included: it must not cost the calculation, and every month then counts as changed.</returns>
    /// <param name="documentId">Document.</param>
    /// <param name="year">Year.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="month">The one month of the step: the tables of this month are read with the setup; <c>null</c> - of every month of the year.</param>
    private async Task<string?> SetupAsync(long documentId, int year, CancellationToken ct, int? month = null)
    {
        if (_setup is { } known && known.Document == documentId && known.Year == year)
        {
            return known.Setup;
        }

        var read = await OrUnknownAsync(() => ReadSetupAsync(db, documentId, year, month, ct), documentId, year, ct).ConfigureAwait(false);
        var setup = read?.Setup;
        if (setup != _readsSetup)
        {
            _readsOfColumns.Clear();
            _readsSetup = setup;
        }

        _setup = (documentId, year, setup);
        _tablesOfMonths = read?.Tables ?? [];
        return setup;
    }

    /// <summary>What the rule asks outside a transaction: a fault (a time limit, a deadlock) is one warning and "not known".</summary>
    private async Task<T?> OrUnknownAsync<T>(Func<Task<T?>> read, long documentId, int period, CancellationToken ct)
        where T : class
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (logger is not null)
            {
                LogMonthChangesNotKnown(logger, ex, documentId, period);
            }

            return null;
        }
    }

    private const int TableUsed = 0;

    private const int BindingUsed = 1;

    private const int VersionUsed = 2;

    private const int TableOfMonth = 3;

    /// <param name="Part">What the row is: one of the constants above.</param>
    /// <param name="Id">Id of the table, the binding, the version or the instance.</param>
    /// <param name="PeriodKey">Month of the instance.</param>
    /// <param name="Setup">What the fingerprint takes besides the id.</param>
    private sealed record SetupRow(int Part, long Id, int? PeriodKey, string? Setup);

    /// <param name="Setup">See <see cref="SetupAsync"/>.</param>
    /// <param name="Tables">The tables of the months that have any.</param>
    internal sealed record MonthsSetup(string Setup, Dictionary<int, List<long>> Tables);

    /// <summary>The setup of <see cref="SetupAsync"/>, read by one statement.</summary>
    internal static async Task<MonthsSetup?> ReadSetupAsync(EcrDbContext db, long documentId, int year, int? month, CancellationToken ct)
    {
        var (from, to) = (year * 100, (year * 100) + 99);
        var (firstMonth, lastMonth) = (month ?? from, month ?? to);
        var rows = (await db.Database
                .SqlQuery<SetupRow>($"""
                    -- From the months of the document's own project, each step by a seek of what the one before found, and TOP (it cuts nothing) as a
                    -- barrier: without them the server went through the months of all projects, for every version again.
                    WITH used AS (
                        SELECT DISTINCT TOP (2147483647) i.TableDefId AS Id
                          FROM doc.Document AS d
                         INNER LOOP JOIN doc.Period AS p WITH (FORCESEEK (UQ_Period (ProjectId, PeriodKey)))
                            ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {from} AND {to}
                         INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                            ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
                         WHERE d.Id = {documentId}),
                    bound AS (
                        SELECT b.Id, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson, b.IsActive
                          FROM used AS u
                         INNER LOOP JOIN cfg.CalculationBinding AS b WITH (FORCESEEK (IX_CalculationBinding_Table (TableDefId))) ON b.TableDefId = u.Id)
                    SELECT {TableUsed} AS Part, CAST(u.Id AS bigint) AS Id, NULL AS PeriodKey, CAST(NULL AS nvarchar(max)) AS Setup FROM used AS u
                    UNION ALL
                    SELECT {BindingUsed}, b.Id, NULL, CONCAT(N':', b.ColumnDefId, N':', b.MethodologyId, N':', b.OutputCode, N':', b.IsActive, N':', b.MatchJson)
                      FROM bound AS b
                    UNION ALL
                    SELECT {VersionUsed}, v.Id, NULL, CONCAT(N':', v.Status)
                      FROM (SELECT DISTINCT TOP (2147483647) b.MethodologyId AS Id FROM bound AS b) AS m
                     INNER LOOP JOIN calc.MethodologyVersion AS v WITH (FORCESEEK (UQ_MethodologyVersion (MethodologyId))) ON v.MethodologyId = m.Id
                     WHERE v.Status <> {(byte)Domain.Enums.TemplateVersionStatus.Draft}
                    UNION ALL
                    SELECT {TableOfMonth}, i.Id, i.PeriodKey, NULL
                      FROM doc.Document AS d
                     INNER LOOP JOIN doc.Period AS p WITH (FORCESEEK (UQ_Period (ProjectId, PeriodKey)))
                        ON p.ProjectId = d.ProjectId AND p.PeriodKey BETWEEN {firstMonth} AND {lastMonth}
                     INNER LOOP JOIN doc.TableInstance AS i WITH (FORCESEEK (UQ_TableInstance (PeriodKey, DocumentId)))
                        ON i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id
                     WHERE d.Id = {documentId}
                    """)
                .ToListAsync(ct).ConfigureAwait(false))
            .ToLookup(r => r.Part);
        return new MonthsSetup(
            FingerprintOf(rows),
            rows[TableOfMonth].GroupBy(r => r.PeriodKey!.Value).ToDictionary(g => g.Key, g => g.Select(r => r.Id).Order().ToList()));
    }

    /// <summary>
    /// F149: the fingerprint is made here, not by the server: there the text was put together in tempdb, 48,000 pages for 3,000 bindings. ⛔ The
    /// text stays as it was, "tables|bindings|versions", each by id: a fingerprint is stored with the run, and with another one every month
    /// counts as changed.
    /// </summary>
    private static string FingerprintOf(ILookup<int, SetupRow> rows)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var part in new[] { TableUsed, BindingUsed, VersionUsed })
        {
            if (part != TableUsed)
            {
                Append("|");
            }

            foreach (var row in rows[part].OrderBy(r => r.Id))
            {
                Append(string.Create(CultureInfo.InvariantCulture, $"{row.Id}{row.Setup},"));
            }
        }

        return Convert.ToHexString(hash.GetHashAndReset());

        void Append(string text) => hash.AppendData(System.Text.Encoding.Unicode.GetBytes(text));
    }

    private (long Document, int Year, string? Setup)? _setup;

    /// <summary>The tables read with <see cref="_setup"/>, by month.</summary>
    private Dictionary<int, List<long>> _tablesOfMonths = [];

    /// <summary>The setup <see cref="_readsOfColumns"/> was read under.</summary>
    private string? _readsSetup;

    /// <summary>The tables of one month: a copy of a sheet added or removed leaves no row in <c>aud.RowChange</c>.</summary>
    /// <returns><c>null</c> - not known.</returns>
    /// <remarks>After <see cref="SetupAsync"/> of the same year: a month it has found no table of is asked for by itself.</remarks>
    private Task<string?> TablesOfMonthAsync(long documentId, int period, CancellationToken ct)
        => _setup is { } known && known.Document == documentId && _tablesOfMonths.TryGetValue(period, out var ids)
            ? Task.FromResult<string?>(FingerprintOf(ids))
            : OrUnknownAsync(() => ReadTablesOfMonthAsync(documentId, period, ct), documentId, period, ct);

    private async Task<string?> ReadTablesOfMonthAsync(long documentId, int period, CancellationToken ct)
        => FingerprintOf(await db.TableInstances.AsNoTracking()
            .Where(i => i.DocumentId == documentId && i.PeriodKeyValue == period)
            .Select(i => i.Id).ToListAsync(ct).ConfigureAwait(false));

    private static string FingerprintOf(IEnumerable<long> tables)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.ASCII.GetBytes(string.Join(',', tables.Order()))))[..32];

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
        var versions = (await DocumentTablesAsync(db, documentId, ct).ConfigureAwait(false))
            .Select(t => t.TemplateVersionId)
            .Distinct()
            .Order()
            .ToList();
        if (versions.Count > CrossReadVersionLimit)
        {
            return null;
        }

        if (versions.Count > 1)
        {
            // F184: a later month on another version reads the column under the id it has there. A doubtful one counts: a month too many is calculated
            // once, one too few keeps its number.
            var lineage = await new ColumnPathMapper(db).LineageInDoubtAsync(columns, documentId, ct).ConfigureAwait(false);
            columns = [.. columns.Union(lineage.ByColumn.Values.SelectMany(l => l.Linked.Concat(l.Doubtful))).Order()];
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

        // Any column of the table counts: a whole table, or a row condition - its columns are not in the graph (the rule of the formula
        // recalculation, FormulaDependency.ReadsAnyColumn). Without a table as well - anything.
        var whole = await ofVersions
            .Where(FormulaDependency.ReadsAnyColumn)
            .Where(d => d.TableDefId == null || tables.Contains(d.TableDefId.Value))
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
        long documentId, HashSet<int> readers, IReadOnlyList<int> owners, Func<int, int, bool> reads, CancellationToken ct,
        MonthProbe? probe = null)
    {
        var runs = await CurrentMonthRunsAsync(documentId, [.. owners.Union(readers)], ct, probe).ConfigureAwait(false);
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
        var marked = await MarkedByOtherMonthsAsync(documentId, later, runs, ct).ConfigureAwait(false);
        var result = new List<int>();
        foreach (var month in later)
        {
            if (marked.Contains(month)
                || (!runs.TryGetValue(step, out var owner)
                    ? reads(step, month)
                    : await ReadsAChangeAsync(documentId, owner, runs.GetValueOrDefault(month), month, reads, ct).ConfigureAwait(false)))
            {
                result.Add(month);
            }
        }

        return result;
    }

    /// <summary>
    /// The months with the mark "a number this month reads changed in another month" (<see cref="ReaderMonthMarks"/>) that their run has not
    /// lifted: they are out of date whatever the columns say, so they are never left out.
    /// </summary>
    private async Task<HashSet<int>> MarkedByOtherMonthsAsync(
        long documentId, IReadOnlyList<int> months, IReadOnlyDictionary<int, MonthRun> runs, CancellationToken ct)
    {
        var known = months.Where(runs.ContainsKey).ToList();
        if (known.Count == 0)
        {
            return [];
        }

        var json = System.Text.Json.JsonSerializer.Serialize(
            known.Select(m => new { p = m, since = DateTime.SpecifyKind(runs[m].Started, DateTimeKind.Utc) }));
        return (await db.Database
                .SqlQuery<int>(OutOfDateMarks.Written($"""
                    SELECT m.p AS Value
                      FROM OPENJSON({json}) WITH (p int, since datetime2(7)) AS m
                     WHERE EXISTS (SELECT 1 FROM aud.RowChange AS rc
                                    WHERE rc.DocumentId = {documentId} AND rc.PeriodKey = m.p AND rc.ChangedAt >= m.since
                                      AND /*mark of another month: rc*/)
                    """))
                .ToListAsync(ct).ConfigureAwait(false))
            .ToHashSet();
    }

    /// <summary>What a month's run changed and the run it is compared with.</summary>
    /// <param name="Previous">The run that was current before the switch; <c>null</c> - none of this document.</param>
    /// <param name="Columns">The changed columns; <c>null</c> - not known.</param>
    /// <param name="Failed">Asking failed: nothing about the month can be judged.</param>
    private sealed record MonthChange(MonthRun? Previous, IReadOnlyCollection<int>? Columns, bool Failed = false);

    /// <summary>
    /// <see cref="ReadMonthChangeAsync"/> inside the switch of the month: a fault of its statements ends as "not known", as long as the
    /// transaction still stands. SQL Server ends it itself for some faults (a deadlock); then the switch fails and is repeated, as it is for
    /// any other statement in it.
    /// </summary>
    private async Task<MonthChange> RecordMonthChangesAsync(
        long runId, long documentId, int period, long? comparedWith, ModuleProfile profile, Func<Task<IReadOnlyList<ChangedResultScope>>> different,
        IReadOnlyList<SheetGuard> guards, Dictionary<long, List<GoneResult>> gone, IReadOnlyCollection<ResultCarryOver>? carryOver,
        (string? Setup, string? Tables) setup, CancellationToken ct)
    {
        try
        {
            return await ReadMonthChangeAsync(runId, documentId, period, comparedWith, profile, different, guards, gone, carryOver, setup, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            if (!await TransactionStandsAsync(ct).ConfigureAwait(false))
            {
                throw;
            }

            if (logger is not null)
            {
                LogMonthChangesNotKnown(logger, ex, documentId, period);
            }

            // Whoever read this month before counts as behind; the list starts again from this run.
            profile.NumbersHistory = MonthNumbersHistory.After(null, runId, null, setup.Setup, setup.Tables);
            return new MonthChange(null, null, Failed: true);
        }
    }

    /// <summary>After a fault: whether the open transaction can still be committed. A connection that does not answer has none.</summary>
    private async Task<bool> TransactionStandsAsync(CancellationToken ct)
    {
        try
        {
            return await db.Database.SqlQuery<int>($"SELECT CAST(XACT_STATE() AS int) AS Value").SingleAsync(ct).ConfigureAwait(false) == 1;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    /// <summary>
    /// The later open months that read a month whose calculation failed, by "month reads month": what it had already changed (its formulas
    /// are committed before the methodologies run) is not known.
    /// </summary>
    /// <remarks>⛔ Runs while the failure is on its way out and must not replace it: if the readers cannot be asked, every later month.</remarks>
    private async Task<IReadOnlyList<int>> LaterReadersOfFailedStepAsync(
        long documentId, int step, IReadOnlyList<int> open, CancellationToken ct)
    {
        try
        {
            return await ExtendWithLaterReadersAsync(documentId, step, open, [], ct).ConfigureAwait(false);
        }
#pragma warning disable CA1031 // The failure of the step is thrown further; not knowing its readers means calculating them all.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            LogMonthChangesNotKnown(logger ?? NullLogger<RecalculationJob>.Instance, ex, documentId, step);
            return [.. open.Where(p => p > step)];
        }
    }

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Later months: document {DocumentId}, {Period}: not known what a recalculation changed, so the months that read it are recalculated. The calculation itself is not affected.")]
    private static partial void LogMonthChangesNotKnown(ILogger logger, Exception exception, long documentId, int period);

    /// <summary>The outputs whose change is a change: a table that is carried over has its numbers only in the current run until the switch.</summary>
    /// <param name="outputs">Outputs that differ.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="carryOver">What the switch carries over.</param>
    internal static IReadOnlyCollection<ChangedResultScope>? WithoutCarried(
        IReadOnlyCollection<ChangedResultScope>? outputs, long documentId, IReadOnlyCollection<ResultCarryOver>? carryOver)
    {
        var carried = (
            from item in carryOver ?? []
            where item.DocumentId == documentId
            from methodology in item.MethodologyIds
            from table in item.TableInstanceIds ?? []
            select (methodology, (long?)table)).ToHashSet();
        return carried.Count == 0 ? outputs : outputs?.Where(o => !carried.Contains((o.MethodologyId, o.TableInstanceId))).ToList();
    }

    /// <summary>
    /// Keeps what the month's new run changed (<see cref="MonthNumbersHistory"/>) in its profile. In the transaction of the switch, because
    /// the list and the run must become current together; nothing else of this rule belongs there.
    /// </summary>
    /// <param name="runId">The new run.</param>
    /// <param name="documentId">Document.</param>
    /// <param name="period">Month.</param>
    /// <param name="comparedWith">The run of the month that was current before this one was calculated.</param>
    /// <param name="profile">Profile of the new run, not stored yet.</param>
    /// <param name="different">The comparison of the old and the new results; the switch makes it once for everybody who asks.</param>
    /// <param name="guards">What the run calculated.</param>
    /// <param name="gone">
    /// The results that go with the switch, as far as they are read. A document without any is told here, by the read of its present run:
    /// <paramref name="different"/> needs no command for it (<see cref="ReadGoneAsync"/>).
    /// </param>
    /// <param name="carryOver">What the switch carries over.</param>
    /// <param name="setup">What the run was calculated with, taken before it read its inputs.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<MonthChange> ReadMonthChangeAsync(
        long runId, long documentId, int period, long? comparedWith, ModuleProfile profile, Func<Task<IReadOnlyList<ChangedResultScope>>> different,
        IReadOnlyList<SheetGuard> guards, Dictionary<long, List<GoneResult>> gone, IReadOnlyCollection<ResultCarryOver>? carryOver,
        (string? Setup, string? Tables) setup, CancellationToken ct)
    {
        var calculated = gone.ContainsKey(documentId)
            ? null
            : guards.Where(g => g.DocumentId == documentId).SelectMany(g => g.Bindings).Select(b => b.MethodologyId).Distinct().ToList();

        // Without a run of the document before this one there is nothing to compare with, whatever has become current meanwhile.
        var previous = comparedWith is null
            ? null
            : (await CurrentMonthRunsAsync(documentId, [period], ct, othersThan: calculated).ConfigureAwait(false)).GetValueOrDefault(period);
        if (calculated is not null && previous is { HasOthers: false })
        {
            gone[documentId] = [];
        }

        previous = previous is { DocumentId: not null } ? previous : null;
        IReadOnlyCollection<int>? columns = null;

        // Another run became current while this one was calculated: the comparison may have been made with either of them.
        if (previous?.History is { } history && previous.Id == comparedWith && setup is { Setup: not null, Tables: not null }
            && history.Setup == setup.Setup && history.Tables == setup.Tables)
        {
            var outputs = WithoutCarried(await different().ConfigureAwait(false), documentId, carryOver);
            columns = await ChangedColumnsAsync(documentId, period, previous, outputs, ct).ConfigureAwait(false);
        }

        profile.NumbersHistory = MonthNumbersHistory.After(previous?.History, runId, columns, setup.Setup, setup.Tables);
        return new MonthChange(previous, columns);
    }
}
