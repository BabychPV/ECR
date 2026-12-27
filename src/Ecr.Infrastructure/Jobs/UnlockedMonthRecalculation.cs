// src/Ecr.Infrastructure/Jobs/UnlockedMonthRecalculation.cs
using System.Runtime.CompilerServices;
using System.Text.Json;
using Ecr.Application.Calculations;
using Ecr.Application.Documents;
using Ecr.Application.Documents.VersionMigration;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Configuration;
using Ecr.Domain.Enums;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SheetMonth = Ecr.Infrastructure.Jobs.OutOfDateMarks.SheetMonth;

namespace Ecr.Infrastructure.Jobs;

/// <summary>Implementation of <see cref="IUnlockedMonthRecalculation"/>: set-based commands, no query per month or row.</summary>
public sealed partial class UnlockedMonthRecalculation(
    EcrDbContext db,
    ICalculationTrigger trigger,
    IBackgroundJobScheduler jobs,
    IRecalcOutbox outbox,
    IClock clock,
    ILogger<UnlockedMonthRecalculation>? logger = null) : IUnlockedMonthRecalculation
{
    private readonly ILogger _logger = logger ?? (ILogger)NullLogger.Instance;

    /// <inheritdoc />
    public async Task<RecalcIntentRef?> MarkAsync(UnlockedMonths scope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var targets = await MarkCoreAsync(scope, only: null, addedRows: true, ct).ConfigureAwait(false);

        // F217: opening a month takes no number off a page, so its readers are asked for the months the page holds. Not so after a move to another
        // template version: it may have taken a number away while the month was closed, so then nothing is said and the whole year is asked for.
        var sourceMonths = targets.Count == 0 ? SourceDocumentChangeHook.NothingTaken : null;
        if (scope is { Returned: { } sheet, DocumentId: { } document, PeriodKeys: { } returned })
        {
            // A result of the whole year and the rows with a month are worked out in the first month, and the approval of this month kept them.
            var again = (await WithFirstMonthAsync(scope.ProjectId, returned, db.SheetDefs.Where(s => s.Id == sheet.SheetDefId), ct).ConfigureAwait(false))
                .Select(p => new CalculationTarget(document, new PeriodKey(p)))
                .Except(targets)
                .ToList();
            if (again.Count > 0)
            {
                // The runs since the approval skipped the sheet, and such a run is newer than the inputs that changed meanwhile: a cell, a
                // methodology, a registry. So a returned sheet is always calculated once more, whatever changed.
                var added = await trigger.FilterRecalculableAsync(again, ct).ConfigureAwait(false);
                await MarkOutOfDateAsync(
                        scope.ProjectId, [.. added.Select(t => new SheetMonth(t.DocumentId, t.PeriodKey.Value, sheet.SheetDefId))],
                        CellChangeOrigins.SheetReturned, ct)
                    .ConfigureAwait(false);
                targets = [.. targets, .. added];
            }
        }
        else if (scope is { InsideOpenWindow: true, DocumentId: { } opened, PeriodKeys: { } keys })
        {
            // Nothing is out of date here: a closed month was calculated all the time. Only a number nothing gives any more was kept, and it goes now.
            var sheets = db.SheetDefs.Where(s => db.TableInstances.Any(
                i => i.DocumentId == opened && keys.Contains(i.PeriodKeyValue) && db.TableDefs.Any(t => t.Id == i.TableDefId && t.SheetDefId == s.Id)));
            targets = await trigger
                .FilterRecalculableAsync(
                    [
                        .. (await WithFirstMonthAsync(scope.ProjectId, keys, sheets, ct).ConfigureAwait(false))
                            .Select(p => new CalculationTarget(opened, new PeriodKey(p))).Union(targets),
                    ], ct)
                .ConfigureAwait(false);
            sourceMonths = null;
        }
        else if (scope.Returned is null)
        {
            // The sheets of a month that a new template version marked already are left out: one entry is enough.
            var months = scope.PeriodKeys?.ToHashSet();
            foreach (var (find, origin) in new (Func<EcrDbContext, UnlockedMonths, CancellationToken, Task<List<SheetMonth>>>, string)[]
                     {
                         (FindOlderThanMethodologiesAsync, CellChangeOrigins.MethodologyPublished),
                         (FindOlderThanBindingsAsync, CellChangeOrigins.CalculationSettings),
                     })
            {
                var marked = targets.Select(t => (t.DocumentId, t.PeriodKey.Value)).ToHashSet();
                var older = (await find(db, scope, ct).ConfigureAwait(false))
                    .Where(m => (months is null || months.Contains(m.PeriodKey)) && !marked.Contains((m.DocumentId, m.PeriodKey)))
                    .ToLookup(m => new CalculationTarget(m.DocumentId, new PeriodKey(m.PeriodKey)));
                if (older.Count > 0)
                {
                    var added = await trigger.FilterRecalculableAsync([.. older.Select(m => m.Key)], ct).ConfigureAwait(false);
                    await MarkOutOfDateAsync(scope.ProjectId, [.. added.SelectMany(t => older[t])], origin, ct).ConfigureAwait(false);
                    targets = [.. targets, .. added];
                }
            }
        }

        // The queue in the database commits the job together with the opening: submit and approve never see the open month without
        // it, and a failure to queue rolls the opening back. Many documents - one job of the project that asks for each of them
        // after the commit: asking takes about half a second per document, and here the project is locked. Another queue is asked
        // after the commit (EnqueueAsync), so the months are stored as an intent and a failure there is not the end of them.
        if (targets.Count == 0)
        {
            return null;
        }

        if (jobs.EnlistsInCallerTransaction)
        {
            var queued = scope.DocumentId is null
                ? await MigrationRecalculation.EnqueueProjectMonthsAsync(jobs, scope.ProjectId, targets, ct, sourceMonths).ConfigureAwait(false)
                : await MigrationRecalculation.RequestMonthsAsync(trigger, targets, ct, sourceMonths).ConfigureAwait(false);
            LogQueued(_logger, targets.Count, queued);
            return null;
        }

        return await outbox.TryAddAsync(RecalcIntents.ForDocumentPeriods(scope.ProjectId, targets), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Which months write what is returned: the returned months, and the first month of their year when the sheet keeps something of them there -
    /// a number in a computed column without a month, or rows that have the returned month (<see cref="RowMonthAnchors"/>). Such a column counts also when
    /// nothing fills it now, no methodology and no formula: the approval kept its number, and what reads that number has to be calculated without it.
    /// </summary>
    /// <remarks>⛔ The one rule for a return: what is worked out in the first month for another reason is added here, not queued beside it.</remarks>
    private async Task<IReadOnlyCollection<int>> WithFirstMonthAsync(
        int projectId, IReadOnlyCollection<int> returned, IQueryable<SheetDef> sheets, CancellationToken ct)
    {
        var months = returned.Select(p => new PeriodKey(p).Sequence).Distinct().ToList();
        var ofTheYear = NumbersOfYear.TablesOf(db.FormulaDefs, db.ColumnDefs, db.TableRelations);
        var inFirstMonth = await (
                from t in db.TableDefs.AsNoTracking()
                join s in db.SheetDefs.AsNoTracking() on t.SheetDefId equals s.Id
                join v in db.TemplateVersions.AsNoTracking() on s.TemplateVersionId equals v.Id
                where sheets.Any(x => x.Id == s.Id) && !t.IsDeleted && v.Layout == TemplateLayout.YearWithMonthColumns
                      && (db.ColumnDefs.Any(c => c.TableDefId == t.Id && !c.IsMonthColumn && !c.IsDeleted
                                                    && (c.DataType == CellDataType.Calculated || c.DataType == CellDataType.Formula))
                          || ofTheYear.Contains(t.Id)
                          || (t.LayoutKind == TableLayoutKind.PerPeriodInstance
                              && db.RowDefs.Any(r => r.TableDefId == t.Id && !r.IsDeleted && r.MonthNumber != null
                                                     && months.Contains((int)r.MonthNumber!.Value))))
                select t.Id)
            .AnyAsync(ct)
            .ConfigureAwait(false);
        if (!inFirstMonth)
        {
            return returned;
        }

        var years = returned.Select(p => p / 100).Distinct().ToList();
        var first = await db.Periods.AsNoTracking()
            .Where(p => p.ProjectId == projectId && years.Contains(p.PeriodKeyValue / 100))
            .GroupBy(p => p.PeriodKeyValue / 100)
            .Select(g => g.Min(p => p.PeriodKeyValue))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return [.. returned.Union(first).Order()];
    }

    /// <inheritdoc />
    public async Task MarkMigratedAsync(int projectId, IReadOnlyCollection<CalculationTarget>? changed, CancellationToken ct)
        => await MarkCoreAsync(new UnlockedMonths(projectId), changed, addedRows: false, ct).ConfigureAwait(false);

    /// <summary>
    /// Sheets of months whose methodology was published after the last full calculation of the month: a publish recalculates what is open
    /// then, and nothing repeats it for the months that open later.
    /// </summary>
    /// <remarks>
    /// The project is locked meanwhile, so the number of commands doesn't depend on the documents, the months or the publishes: the runs,
    /// the versions published since, who imports them (a command per level), the bound sheets, the methodologies, the periods.
    /// A version counts for the months it is valid for, by the rule of the engine (<c>Methodology.VersionOn</c>).
    /// </remarks>
    internal static async Task<List<SheetMonth>> FindOlderThanMethodologiesAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        var runs = await RunsAsync(db, scope, ct).ConfigureAwait(false);
        if (runs.Count == 0)
        {
            return [];
        }

        var oldest = runs.Min(r => r.StartedAt);
        var published = await db.MethodologyVersions.AsNoTracking()
            .Where(v => v.PublishedAt > oldest)
            .Select(v => new { v.Id, v.MethodologyId, PublishedAt = v.PublishedAt!.Value })
            .ToListAsync(ct)
            .ConfigureAwait(false);
        if (published.Count == 0)
        {
            return [];
        }

        // A methodology that imports the published one gives other numbers too.
        var importers = new HashSet<(int Imported, int Importer)>();
        var known = published.Select(v => v.MethodologyId).ToHashSet();
        for (var level = known.ToList(); level.Count > 0;)
        {
            var found = await db.MethodologyImports.AsNoTracking()
                .Where(i => level.Contains(i.ImportedMethodologyId))
                .Join(db.MethodologyVersions, i => i.MethodologyVersionId, v => v.Id, (i, v) => new { i.ImportedMethodologyId, v.MethodologyId })
                .Distinct()
                .ToListAsync(ct)
                .ConfigureAwait(false);
            found.ForEach(e => importers.Add((e.ImportedMethodologyId, e.MethodologyId)));
            level = [.. found.Select(e => e.MethodologyId).Distinct().Where(known.Add)];
        }

        var methodologiesJson = JsonSerializer.Serialize(known);
        var sheets = (await db.Database
                .SqlQuery<BoundSheetRow>($"""
                    SELECT DISTINCT ti.DocumentId, ti.PeriodKey / 100 AS PeriodYear, bound.SheetDefId, bound.MethodologyId
                      FROM doc.Period AS p
                      JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                     CROSS APPLY (SELECT TOP (2147483647) i.DocumentId, i.PeriodKey, i.TableDefId
                                    FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                                   WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id) AS ti
                     INNER HASH JOIN (SELECT DISTINCT b.TableDefId, t.SheetDefId, b.MethodologyId
                                        FROM cfg.CalculationBinding AS b
                                        JOIN cfg.TableDef AS t ON t.Id = b.TableDefId
                                       WHERE b.IsActive = 1
                                         AND b.MethodologyId IN (SELECT CAST(m.[value] AS int) FROM OPENJSON({methodologiesJson}) AS m)) AS bound
                        ON bound.TableDefId = ti.TableDefId
                     WHERE p.ProjectId = {scope.ProjectId} AND ({scope.DocumentId} IS NULL OR d.Id = {scope.DocumentId})
                    OPTION (RECOMPILE)
                    """)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .ToLookup(r => r.MethodologyId);
        if (sheets.Count == 0)
        {
            return [];
        }

        var affected = published.Select(v => v.MethodologyId).Distinct()
            .Select(id => (Id: id, Sheets: Reached(id).SelectMany(m => sheets[m]).Select(r => (r.DocumentId, r.PeriodYear, r.SheetDefId)).ToHashSet()))
            .Where(m => m.Sheets.Count > 0)
            .ToDictionary(m => m.Id, m => m.Sheets.ToLookup(r => (r.DocumentId, r.PeriodYear), r => r.SheetDefId));
        var ids = affected.Keys.ToList();
        var methodologies = await db.Methodologies.AsNoTracking().Include(m => m.Versions)
            .Where(m => ids.Contains(m.Id)).ToListAsync(ct).ConfigureAwait(false);
        var ends = await db.Periods.AsNoTracking().Where(p => p.ProjectId == scope.ProjectId)
            .Select(p => new { p.PeriodKeyValue, p.PeriodEnd }).ToDictionaryAsync(p => p.PeriodKeyValue, p => p.PeriodEnd, ct).ConfigureAwait(false);

        var ofMonth = runs.ToLookup(r => (r.DocumentId, r.PeriodKey));
        var older = new HashSet<SheetMonth>();
        foreach (var methodology in methodologies)
        {
            var publishedAt = published.Where(v => v.MethodologyId == methodology.Id).ToDictionary(v => v.Id, v => v.PublishedAt);
            foreach (var period in runs.Select(r => r.PeriodKey).Distinct())
            {
                if (!ends.TryGetValue(period, out var end) || methodology.VersionOn(end) is not { } valid
                    || !publishedAt.TryGetValue(valid.Id, out var at))
                {
                    continue;
                }

                foreach (var ofYear in affected[methodology.Id].Where(g => g.Key.PeriodYear == period / 100))
                {
                    // A run without a document covers every document of the month; without a full one the month is not trusted.
                    var covering = ofMonth[(ofYear.Key.DocumentId, period)].Concat(ofMonth[(null, period)]).ToList();
                    if (covering.Count > 0 && (covering.Max(r => r.CalculatedAt) is not { } calculatedAt || at > calculatedAt))
                    {
                        older.UnionWith(ofYear.Select(sheet => new SheetMonth(ofYear.Key.DocumentId, period, sheet)));
                    }
                }
            }
        }

        return [.. older];

        HashSet<int> Reached(int start)
        {
            var reached = new HashSet<int> { start };
            var queue = new Queue<int>(reached);
            while (queue.TryDequeue(out var imported))
            {
                foreach (var (_, importer) in importers.Where(e => e.Imported == imported))
                {
                    if (reached.Add(importer))
                    {
                        queue.Enqueue(importer);
                    }
                }
            }

            return reached;
        }
    }

    /// <summary>
    /// Says that the results of the sheets are out of date, until a run that starts later: an entry at the first table of each sheet, because
    /// the submit gate asks about the tables a sheet reads. Without it a calculation that starts and fails for good leaves the old
    /// number, and the sheet can be submitted with it. Not marked: an approved sheet (no calculation would touch it) and a month without
    /// a run.
    /// </summary>
    /// <remarks>
    /// ⛔ In portions: above about 5,000 locks of one statement the server locks the whole journal, and rows could be added in no project
    /// until the commit.
    /// </remarks>
    private async Task MarkOutOfDateAsync(int projectId, IReadOnlyCollection<SheetMonth> sheets, string origin, CancellationToken ct)
        => _ = await OutOfDateMarks.MarkAsync(db, clock, projectId, sheets, origin, ct).ConfigureAwait(false);

    /// <summary>The months of the scope whose template version changed after their last calculation, whatever their state is.</summary>
    /// <remarks>
    /// The last calculation of the month is the last full one (<see cref="FullCalculation"/>); see the port for the rest. A run without a
    /// document covers every document of the month.
    /// ⛔ Two statements, joined here and not by the server: for a project newer than the statistics the server expects one run and one
    /// document, and then any join of the two reads the runs of the project again for each month of each document, for seconds, while the
    /// project is locked. The hints hold the order "months, documents, their rows", so each run and each table of a month is read once.
    /// <c>TOP (2147483647)</c> cuts nothing, it is a barrier for the optimizer: as a plain join with the same hint the server found no
    /// plan for some projects (error 8622).
    /// </remarks>
    internal static async Task<List<MonthRow>> FindMigratedAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        var runs = (await RunsAsync(db, scope, ct).ConfigureAwait(false)).ToLookup(r => (r.DocumentId, r.PeriodKey));
        var found = new List<MonthRow>();
        foreach (var month in await MigratedAsync(db, scope, ct).ConfigureAwait(false))
        {
            // Max of DateTime? skips the missing ones.
            var covering = runs[(month.DocumentId, month.PeriodKey)].Concat(runs[(null, month.PeriodKey)]).ToList();
            var calculatedAt = covering.Max(r => r.CalculatedAt);
            if (calculatedAt is null || month.MigratedAt > calculatedAt || month.ReturnedSheetMigratedAt > scope.Returned?.ApprovedAt)
            {
                found.Add(new MonthRow(month.DocumentId, month.PeriodKey, calculatedAt, covering.Max(r => (DateTime?)r.StartedAt)));
            }
        }

        return found;
    }

    /// <summary>The current runs of the months: of one document and of the whole project, or of all documents.</summary>
    private static async Task<List<RunRow>> RunsAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        static string Runs(string columns, string document) => $$"""
            SELECT TOP (2147483647) c.DocumentId, c.StartedAt, {{FullCalculation.Since("c")}} AS CalculatedAt
              FROM calc.CalculationRun AS c WITH (FORCESEEK(UX_CalculationRun_Current ({{columns}})))
             WHERE c.ProjectId = {0} AND c.PeriodKey = p.PeriodKey AND c.Status = 'Current'{{document}}
            """;

        const string Document = "ProjectId, PeriodKey, DocumentId";
        var ofMonth = scope.DocumentId is null
            ? Runs("ProjectId, PeriodKey", "")
            : $"{Runs(Document, " AND c.DocumentId = {2}")}\nUNION ALL\n{Runs(Document, " AND c.DocumentId IS NULL")}";
        var runs = await db.Database
            .SqlQuery<RunRow>(FormattableStringFactory.Create($$"""
                SELECT r.DocumentId, p.PeriodKey, r.StartedAt, r.CalculatedAt
                  FROM doc.Period AS p
                 CROSS APPLY ({{ofMonth}}) AS r
                 WHERE p.ProjectId = {0}
                   AND ({1} IS NULL OR p.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({1}) AS k))
                OPTION (RECOMPILE)
                """, scope.ProjectId, Periods(scope), scope.DocumentId))
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return runs.ConvertAll(r => r with
        {
            StartedAt = DateTime.SpecifyKind(r.StartedAt, DateTimeKind.Utc),
            CalculatedAt = r.CalculatedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        });
    }

    /// <summary>The months of the documents with a table that a migration changed.</summary>
    private static async Task<List<MigratedRow>> MigratedAsync(EcrDbContext db, UnlockedMonths scope, CancellationToken ct)
    {
        var months = await db.Database
            .SqlQuery<MigratedRow>($"""
                SELECT ti.DocumentId, ti.PeriodKey, MAX(ti.ModifiedAt) AS MigratedAt,
                       MAX(CASE WHEN t.SheetDefId = {scope.Returned?.SheetDefId} THEN ti.ModifiedAt END) AS ReturnedSheetMigratedAt
                  FROM doc.Period AS p
                  JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                 CROSS APPLY (SELECT TOP (2147483647) i.DocumentId, i.PeriodKey, i.TableDefId, i.ModifiedAt
                                FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                               WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = d.Id AND i.ModifiedAt > i.CreatedAt) AS ti
                  JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                 WHERE p.ProjectId = {scope.ProjectId}
                   AND ({Periods(scope)} IS NULL OR p.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({Periods(scope)}) AS k))
                   AND ({scope.DocumentId} IS NULL OR d.Id = {scope.DocumentId})
                 GROUP BY ti.DocumentId, ti.PeriodKey
                OPTION (RECOMPILE)
                """)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        return months.ConvertAll(m => m with
        {
            MigratedAt = DateTime.SpecifyKind(m.MigratedAt, DateTimeKind.Utc),
            ReturnedSheetMigratedAt = m.ReturnedSheetMigratedAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
        });
    }

    private static string? Periods(UnlockedMonths scope) => scope.PeriodKeys is null ? null : JsonSerializer.Serialize(scope.PeriodKeys);

    /// <summary>Finds the months, keeps those that may be recalculated and marks them.</summary>
    /// <param name="scope">Which months.</param>
    /// <param name="only">Narrows the months of the scope; <c>null</c> - all of them.</param>
    /// <param name="addedRows">Look for rows added since; the running migration has already journalled its own.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<IReadOnlyList<CalculationTarget>> MarkCoreAsync(
        UnlockedMonths scope, IReadOnlyCollection<CalculationTarget>? only, bool addedRows, CancellationToken ct)
    {
        var returnedSheet = scope.Returned?.SheetDefId;
        var approvedAt = scope.Returned?.ApprovedAt;
        var approvedStatus = (byte)DocumentStatus.Approved;
        var fixedRows = (byte)TableRowMode.Fixed;
        var migrated = await FindMigratedAsync(db, scope, ct).ConfigureAwait(false);
        if (only is not null)
        {
            var kept = only.Select(t => (t.DocumentId, t.PeriodKey.Value)).ToHashSet();
            migrated.RemoveAll(m => !kept.Contains((m.DocumentId, m.PeriodKey)));
        }

        if (migrated.Count == 0)
        {
            return [];
        }

        var targets = await trigger
            .FilterRecalculableAsync([.. migrated.Select(m => new CalculationTarget(m.DocumentId, new PeriodKey(m.PeriodKey)))], ct)
            .ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return [];
        }

        // One entry without a row (Action 3, TableRowId 0) per document, table and month. The results are older than a formula, an empty
        // row removed or a sheet that reads another one, and none of these leaves a row to journal:
        // - each migrated sheet of a month with a result: its first table. Per sheet, because the submit gate asks only about the tables a
        //   sheet reads;
        // - each table that got rows since the last calculation (in a returned sheet - since its approval), also in a month that was never
        //   calculated: other documents and sheets read it.
        // The entry has the time of the opening - from now on the change counts for this month - by the clock that also gives the start of a
        // run. An entry newer than the last run of any scope is not repeated.
        // ⛔ The rows of a table are not read one by one: whether it got rows is decided by its newest template row. The ids come from one
        // sequence, so the row with the greatest id was added last; it is new when it is newer than its instance and was never filled in
        // (a filled one has its entry in the cell journal). It is found in IX_TableRow_Live alone, and one row is looked up. In a table where
        // people add rows the keys are matched by a hash join: one read of the range, no look into the template for each typed row.
        // A row that has only calculated cells is not filled in either, when they were written after the migration: a calculated cell has no
        // entry of an input in the cell journal. Before it, it is an old row that the last run wrote to (a run moves ModifiedAt as well).
        // A row brought back by a migration keeps its old id, but the migration journals it in every month. Such an entry - as any entry
        // of an added row or a mark - is repeated for its table when only a run of one sheet came after it: the results of the others are
        // still older.
        // Rows keep entries of their own (Action 1) only where they are asked for by id: the rules of an approved year let a row be changed
        // that was added after the approval (AccessDecisionService.RowsAfterApprovalAsync). They look in the first month of the year, for a
        // sheet copy in its own month, and only when a month of the year is approved. There every added row without a value gets one,
        // whether the newest row is filled in or not; only a table whose newest template row is not new has no added rows to look for.
        // A calculated value counts here as a value: a run moves ModifiedAt of an old row too, and such a row must not look added.
        // ⛔ The entry of a row has the time of the ROW (ModifiedAt, but not later than the last migration, which alone adds rows of the
        // template: a value typed in and removed again moves the time of the row), not of the opening: with the time of the opening a row that was already
        // there when a month was approved would look added after that approval, and could be changed. For the same reason a row that has an
        // entry, of whatever time, never gets a second one: the rules take the latest. So for these months the journal is read from its
        // start (Since), not from the last calculation. That the results are out of date is said by the entry of the table.
        var open = targets.Select(t => (t.DocumentId, t.PeriodKey.Value)).ToHashSet();
        var months = JsonSerializer.Serialize(migrated
            .Where(m => open.Contains((m.DocumentId, m.PeriodKey)))
            .Select(m => new { d = m.DocumentId, p = m.PeriodKey, c = m.CalculatedAt, l = m.LastRunAt }));
        var now = clock.UtcNow;
        var journalled = await db.Database
            .ExecuteSqlAsync(JournalOrder.Ordered(
                $"""
                SET NOCOUNT ON;
                DECLARE @now datetime2(3) = {now};
                DECLARE @months TABLE (d bigint NOT NULL, p int NOT NULL, c datetime2(3) NULL, l datetime2(3) NULL,
                                       Since datetime2(3) NOT NULL, IsFirst bit NOT NULL, PRIMARY KEY (d, p));
                INSERT @months (d, p, c, l, Since, IsFirst)
                SELECT j.d, j.p, j.c, j.l,
                       CASE WHEN {addedRows} = CAST(0 AS bit) THEN COALESCE(j.l, '00010101')
                            WHEN j.l IS NULL OR j.c IS NULL THEN '00010101'
                            WHEN {approvedAt} < j.c THEN {approvedAt}
                            ELSE j.c END,
                       CASE WHEN EXISTS (SELECT 1 FROM doc.Period AS e
                                          WHERE e.ProjectId = {scope.ProjectId} AND e.PeriodKey / 100 = j.p / 100 AND e.PeriodKey < j.p)
                            THEN 0 ELSE 1 END
                  FROM OPENJSON({months}) WITH (d bigint, p int, c datetime2(3), l datetime2(3)) AS j;

                DECLARE @approved TABLE (d bigint NOT NULL, y int NOT NULL, PRIMARY KEY (d, y));
                INSERT @approved (d, y)
                SELECT DISTINCT a.DocumentId, a.PeriodKey / 100
                  FROM wf.ApprovalState AS a
                 WHERE {addedRows} = CAST(1 AS bit)
                   AND a.DocumentId IN (SELECT m.d FROM @months AS m) AND a.Status = {approvedStatus} AND a.ApprovedAt IS NOT NULL
                OPTION (RECOMPILE);

                UPDATE m SET Since = '00010101'
                  FROM @months AS m
                 WHERE EXISTS (SELECT 1 FROM @approved AS a WHERE a.d = m.d AND a.y = m.p / 100)
                   AND (m.IsFirst = 1
                        OR EXISTS (SELECT 1 FROM doc.DocumentSheet AS ds WHERE ds.DocumentId = m.d AND ds.CopyOfId IS NOT NULL))
                OPTION (RECOMPILE);

                DECLARE @journal TABLE (d bigint NOT NULL, p int NOT NULL, i bigint NOT NULL, r bigint NOT NULL, s int NOT NULL,
                                        Action tinyint NOT NULL, At datetime2(3) NOT NULL, IsNew bit NOT NULL, INDEX IX_Journal CLUSTERED (d, p, i, r));
                INSERT @journal (d, p, i, r, s, Action, At, IsNew)
                SELECT m.d, m.p, k.TableInstanceId, k.TableRowId, t.SheetDefId, k.Action, k.ChangedAt,
                       CASE WHEN m.l IS NULL OR k.ChangedAt > m.l THEN 1 ELSE 0 END
                  FROM @months AS m
                 CROSS APPLY (SELECT TOP (2147483647) j.TableInstanceId, j.TableDefId, j.TableRowId, j.Action, j.ChangedAt
                                FROM aud.RowChange AS j WITH (FORCESEEK(IX_RowChange_Document (DocumentId, PeriodKey)))
                               WHERE j.DocumentId = m.d AND j.PeriodKey = m.p AND j.ChangedAt > m.Since
                                 AND j.Origin = {CellChangeOrigins.VersionMigration}) AS k
                  JOIN cfg.TableDef AS t ON t.Id = k.TableDefId
                OPTION (RECOMPILE);

                DECLARE @tables TABLE (d bigint NOT NULL, p int NOT NULL, i bigint NOT NULL, t int NOT NULL, s int NOT NULL,
                                       CreatedAt datetime2(3) NOT NULL, MigratedAt datetime2(3) NOT NULL, GotRows bit NOT NULL, IsOlder bit NOT NULL, KeepsRows bit NOT NULL,
                                       PRIMARY KEY (d, p, i));
                INSERT @tables (d, p, i, t, s, CreatedAt, MigratedAt, GotRows, IsOlder, KeepsRows)
                SELECT m.d, m.p, ti.Id, ti.TableDefId, t.SheetDefId, ti.CreatedAt, ti.ModifiedAt,
                       CASE WHEN added.IsEmpty = 1 THEN 1
                            WHEN {addedRows} = CAST(1 AS bit)
                                 AND EXISTS (SELECT 1 FROM @journal AS k
                                              WHERE k.d = m.d AND k.p = m.p AND k.i = ti.Id AND k.IsNew = 0 AND k.Action <> 2
                                                AND (m.c IS NULL OR k.At > m.c OR (k.At > {approvedAt} AND t.SheetDefId = {returnedSheet})))
                                 AND NOT EXISTS (SELECT 1 FROM @journal AS k
                                                  WHERE k.d = m.d AND k.p = m.p AND k.i = ti.Id AND k.IsNew = 1 AND k.Action <> 2)
                            THEN 1 ELSE 0 END,
                       CASE WHEN m.l IS NOT NULL
                                 AND (m.c IS NULL OR ti.ModifiedAt > m.c OR (ti.ModifiedAt > {approvedAt} AND t.SheetDefId = {returnedSheet}))
                            THEN 1 ELSE 0 END,
                       CASE WHEN added.Id IS NOT NULL AND (m.IsFirst = 1 OR ti.SheetCopyId IS NOT NULL)
                                 AND EXISTS (SELECT 1 FROM @approved AS a WHERE a.d = m.d AND a.y = m.p / 100)
                            THEN 1 ELSE 0 END
                  FROM @months AS m
                 CROSS APPLY (SELECT TOP (2147483647) i.Id, i.TableDefId, i.CreatedAt, i.ModifiedAt, i.SheetCopyId
                                FROM doc.TableInstance AS i WITH (FORCESEEK(UQ_TableInstance (PeriodKey, DocumentId)))
                               WHERE i.PeriodKey = m.p AND i.DocumentId = m.d AND i.ModifiedAt > i.CreatedAt) AS ti
                  JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                 OUTER APPLY (SELECT MAX(o.Id) AS Id
                                FROM (SELECT f.Id
                                        FROM (SELECT TOP (1) w.Id
                                                FROM doc.TableRow AS w WITH (FORCESEEK(IX_TableRow_Live (PeriodKey, TableInstanceId)))
                                               WHERE {addedRows} = CAST(1 AS bit) AND t.RowMode = {fixedRows}
                                                 AND w.PeriodKey = m.p AND w.TableInstanceId = ti.Id AND w.IsDeleted = 0
                                                 AND EXISTS (SELECT 1 FROM cfg.RowDef AS rd
                                                              WHERE rd.TableDefId = ti.TableDefId AND rd.RowKey = w.RowKey)
                                               ORDER BY w.Id DESC) AS f
                                      UNION ALL
                                      SELECT MAX(w.Id)
                                        FROM cfg.RowDef AS rd
                                       INNER HASH JOIN doc.TableRow AS w WITH (FORCESEEK(IX_TableRow_Live (PeriodKey, TableInstanceId)))
                                          ON w.RowKey = rd.RowKey
                                       WHERE {addedRows} = CAST(1 AS bit) AND t.RowMode <> {fixedRows} AND rd.TableDefId = ti.TableDefId
                                         AND w.PeriodKey = m.p AND w.TableInstanceId = ti.Id AND w.IsDeleted = 0) AS o) AS newest
                 OUTER APPLY (SELECT r.Id,
                                     CASE WHEN r.RowDefId IS NOT NULL
                                               AND NOT EXISTS (SELECT 1 FROM @journal AS k
                                                                WHERE k.d = m.d AND k.p = m.p AND k.i = ti.Id AND k.IsNew = 1
                                                                  AND (k.r = 0 OR k.Action = 1) AND k.At >= r.ModifiedAt)
                                               AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WITH (FORCESEEK)
                                                                WHERE cv.PeriodKey = m.p AND cv.TableRowId = r.Id
                                                                  AND (cv.IsCalculated = 0 OR r.ModifiedAt < ti.ModifiedAt))
                                          THEN 1 ELSE 0 END AS IsEmpty
                                FROM doc.TableRow AS r WITH (FORCESEEK(PK_TableRow (PeriodKey, Id)))
                               WHERE r.PeriodKey = m.p AND r.Id = newest.Id AND r.ModifiedAt > ti.CreatedAt
                                 AND (m.c IS NULL OR r.ModifiedAt > m.c
                                      OR (r.ModifiedAt > {approvedAt} AND t.SheetDefId = {returnedSheet}))) AS added
                OPTION (RECOMPILE);

                DECLARE @rows TABLE (d bigint NOT NULL, p int NOT NULL, i bigint NOT NULL, r bigint NOT NULL, t int NOT NULL,
                                     RowKey nvarchar(100) NOT NULL, AddedAt datetime2(3) NOT NULL, PRIMARY KEY (d, p, i, r));
                INSERT @rows (d, p, i, r, t, RowKey, AddedAt)
                SELECT x.d, x.p, x.i, r.Id, x.t, r.RowKey, CASE WHEN r.ModifiedAt > x.MigratedAt THEN x.MigratedAt ELSE r.ModifiedAt END
                  FROM @tables AS x
                  JOIN @months AS m ON m.d = x.d AND m.p = x.p
                 CROSS APPLY (SELECT TOP (2147483647) w.Id, w.RowKey, w.ModifiedAt
                                FROM doc.TableRow AS w WITH (FORCESEEK(IX_TableRow_Live (PeriodKey, TableInstanceId)))
                               WHERE w.PeriodKey = x.p AND w.TableInstanceId = x.i
                                 AND w.RowDefId IS NOT NULL AND w.IsDeleted = 0 AND w.ModifiedAt > x.CreatedAt) AS r
                 WHERE x.KeepsRows = 1
                   AND (m.c IS NULL OR r.ModifiedAt > m.c OR (r.ModifiedAt > {approvedAt} AND x.s = {returnedSheet}))
                   AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS cv WITH (FORCESEEK) WHERE cv.PeriodKey = x.p AND cv.TableRowId = r.Id)
                   AND NOT EXISTS (SELECT 1 FROM @journal AS k WHERE k.d = x.d AND k.p = x.p AND k.i = x.i AND k.r = r.Id AND k.Action <> 2)
                OPTION (RECOMPILE);
                /*journal: enter*/
                SET NOCOUNT OFF;

                INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                      Action, ChangedByUserId, Origin, CorrelationId)
                SELECT /*journal: moment*/, mark.d, mark.p, mark.i, mark.t, 0, N'', 3, 0, {CellChangeOrigins.VersionMigration}, NULL
                  FROM (SELECT x.d, x.p, x.i, x.t, x.s, x.GotRows, x.IsOlder,
                               ROW_NUMBER() OVER (PARTITION BY x.d, x.p, x.s ORDER BY x.IsOlder DESC, x.t, x.i) AS Rn
                          FROM @tables AS x) AS mark
                 WHERE mark.GotRows = 1
                    OR EXISTS (SELECT 1 FROM @rows AS v WHERE v.d = mark.d AND v.p = mark.p AND v.i = mark.i)
                    OR (mark.IsOlder = 1 AND mark.Rn = 1
                        AND NOT EXISTS (SELECT 1 FROM @journal AS k WHERE k.d = mark.d AND k.p = mark.p AND k.r = 0 AND k.s = mark.s
                                            AND k.IsNew = 1))
                OPTION (RECOMPILE);

                INSERT aud.RowChange (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey,
                                      Action, ChangedByUserId, Origin, CorrelationId)
                SELECT v.AddedAt, v.d, v.p, v.i, v.t, v.r, v.RowKey, 1, 0, {CellChangeOrigins.VersionMigration}, NULL
                  FROM @rows AS v
                OPTION (RECOMPILE);
                """,
                    "@now", "SELECT x.d AS DocumentId, x.p AS PeriodKey, @now AS ChangedAt FROM @tables AS x", "mark.d", "mark.p"),
                ct)
            .ConfigureAwait(false);
        if (journalled > 0)
        {
            StaleCountsEpoch.Find(db)?.MarkDirty(db, targets.Select(t => (t.PeriodKey.Value, t.DocumentId)));
        }

        return targets;
    }

    /// <inheritdoc />
    public Task EnqueueAsync(RecalcIntentRef? stored, CancellationToken ct)
        => stored is { } intent ? outbox.DispatchNowAsync(intent, ct) : Task.CompletedTask;

    /// <summary>A migrated month.</summary>
    /// <param name="DocumentId">Document.</param>
    /// <param name="PeriodKey">Month.</param>
    /// <param name="CalculatedAt">Start of the last run that calculated the whole document.</param>
    /// <param name="LastRunAt">Start of the last run of any scope.</param>
    internal sealed record MonthRow(long DocumentId, int PeriodKey, DateTime? CalculatedAt, DateTime? LastRunAt);

    private sealed record BoundSheetRow(long DocumentId, int PeriodYear, int SheetDefId, int MethodologyId);

    private sealed record RunRow(long? DocumentId, int PeriodKey, DateTime StartedAt, DateTime? CalculatedAt);

    private sealed record MigratedRow(long DocumentId, int PeriodKey, DateTime MigratedAt, DateTime? ReturnedSheetMigratedAt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Months opened: {Targets}; {Queued} recalculations enqueued.")]
    private static partial void LogQueued(ILogger logger, int targets, int queued);
}
