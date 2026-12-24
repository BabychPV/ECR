using System.Globalization;
using System.Xml.Linq;
using Ecr.Application.Calculations;
using Ecr.Application.Ports;
using Ecr.Domain.Enums;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// fx-binding-change-marks-months: the part of the staleness queries that reads the marks takes the month as a parameter, so its cost must
/// not depend on the month the server made the plan for.
/// </summary>
/// <remarks>
/// <para>
/// Each statement runs with a plan for its own values, with a plan for unknown values and with a plan for a month of one document
/// (<c>OPTIMIZE FOR</c>: what the server does when the small month comes first). Nothing on the server is changed; only the statistics are
/// refreshed.
/// </para>
/// <para>
/// Every tenth change is one of a row filter: it reaches the tables through the bindings of the methodology, and no index of the bindings
/// starts with the methodology.
/// </para>
/// <para>
/// The limit is the same thought for every table: it is read a fixed number of times, never once per document, per change or per run. The
/// cost of the rest of the statement is taken away: it is measured before the first change of the binding.
/// </para>
/// <para>
/// ⛔ The tables alone don't show everything: the server can read the changes once, keep them in a work table and read that again for every
/// document. So the rows that all operators of the plan pass on are limited too: with more changes they may grow by a fixed number for each
/// change, never by the number of documents.
/// </para>
/// </remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const string PlansTag = "BindingPlans";

    private const int PlansSmallMonth = 203209;

    private const int FirstChanges = 10;

    private const string AllOperators = "all operators";

    private const string BindingTable = "[CalculationBinding]";

    private static readonly string[] MarkTables = ["[StructureChange]", "[TableInstance]", "[CalculationRun]", "[Document]", BindingTable];

    [Theory]
    [InlineData(203109, 15, 200, 4)]
    [InlineData(203309, 80, 1_500, 10)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Marks_are_read_a_fixed_number_of_times_whatever_month_the_plan_was_made_for(
        int period, int documents, int changes, int oldRuns)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        var small = await builder.BuildAsync(periodKey: PlansSmallMonth, ct: CancellationToken.None);
        await CalculatedMonthAsync(db, small, PlansSmallMonth, documents: 1, oldRuns: 0);
        var chain = await builder.BuildAsync(periodKey: period, ct: CancellationToken.None);
        await CalculatedMonthAsync(db, chain, period, documents, oldRuns);
        var version = await BoundVersionAsync(db, chain, OutputWithResults);

        // Documents of somebody else: the database is shared, and what other tests leave in it is not the cost of these changes.
        var foreign = await builder.BuildAsync(periodKey: PlansSmallMonth, ct: CancellationToken.None);
        await using var cleanup = new ForeignDocuments(builder, foreign.ProjectId);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt)
            SELECT TOP (6000) {foreign.ProjectId}, CONCAT(N'BF-', ROW_NUMBER() OVER (ORDER BY (SELECT NULL))), 1, {Now}, 1, {Now}
              FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b;
            """);
        await RefreshMarkStatisticsAsync(db);

        var statements = await PlanStatementsAsync(chain, period);
        var before = await CostsAsync(statements);

        var states = new[]
        {
            (Name: "calculated after the changes", Scope: "doc", StartedAt: Now.AddHours(6), Stale: false),
            (Name: "last run of another sheet", Scope: "sheet:-1", StartedAt: Now.AddHours(6), Stale: oldRuns == 0),
            (Name: "calculated before the changes", Scope: "doc", StartedAt: Now.AddHours(-1), Stale: true),
        };

        // With the first ten changes the statements already read all they read once, also what other tests left in the shared database.
        // What the operators pass on after that is the cost of the other changes alone.
        await AddChangesAsync(1, FirstChanges);
        var first = new Dictionary<string, Dictionary<string, Dictionary<string, (long Rows, long Reads)>>>();
        foreach (var state in states)
        {
            await SetRunsAsync(state.Scope, state.StartedAt);
            first.Add(state.Name, await CostsAsync(statements));
        }

        await AddChangesAsync(FirstChanges + 1, changes);

        // What one reading of each table is: the instances of the year, the other tables whole (other tests share the database).
        var once = new Dictionary<string, long>
        {
            ["[StructureChange]"] = await CountAsync(db, "SELECT COUNT_BIG(*) AS Value FROM aud.StructureChange"),
            ["[TableInstance]"] = await db.Database
                .SqlQuery<long>($"SELECT COUNT_BIG(*) AS Value FROM doc.TableInstance WHERE PeriodKey / 100 = {period / 100}").SingleAsync(),
            ["[CalculationRun]"] = await CountAsync(db, "SELECT COUNT_BIG(*) AS Value FROM calc.CalculationRun"),
            ["[Document]"] = await CountAsync(db, "SELECT COUNT_BIG(*) AS Value FROM doc.Document"),
            [BindingTable] = await CountAsync(db, "SELECT COUNT_BIG(*) AS Value FROM cfg.CalculationBinding"),
        };

        var red = new List<string>();
        foreach (var (state, scope, startedAt, stale) in states)
        {
            await SetRunsAsync(scope, startedAt);

            var ids = await db.Documents.AsNoTracking().Where(d => d.ProjectId == chain.ProjectId).Select(d => d.Id).ToListAsync();
            Assert.Equal(documents, ids.Count);
            foreach (var found in new[]
                     {
                         await StaleResultsQuery.Documents(db, period).Select(r => r.DocumentId).ToListAsync(),
                         await StaleResultsByIdsQuery.PeriodDocuments(db, period).Select(r => r.DocumentId).ToListAsync(),
                     })
            {
                Assert.Equal(stale ? documents : 0, found.Count(ids.Contains));
            }

            foreach (var (key, cost) in await CostsAsync(statements))
            {
                foreach (var table in MarkTables)
                {
                    var rows = cost[table].Rows - before[key][table].Rows;
                    var reads = cost[table].Reads - before[key][table].Reads;

                    // At most six readings, plus some seeks per document (twelve months of its table instances, its runs); a row that is
                    // looked up by its key costs up to four pages. The bindings have nothing to seek per document. A seek of the runs of
                    // a document gives all of them, the old ones too.
                    var perDocument = table switch
                    {
                        BindingTable => 0,
                        "[CalculationRun]" => 12L * (oldRuns + 1),
                        _ => 12L,
                    };
                    var rowLimit = (6 * once[table]) + (perDocument * documents);
                    var readLimit = (4 * rowLimit) + (40L * documents) + 500;
                    if (rows > rowLimit || reads > readLimit)
                    {
                        red.Add($"{state}, {key}, {table}: {rows} rows (limit {rowLimit}), {reads} pages (limit {readLimit})");
                    }
                }

                // Every change passes through a fixed number of operators, whatever the number of documents and old runs.
                var passed = cost[AllOperators].Rows - first[state][key][AllOperators].Rows;
                var passLimit = 40L * changes;
                if (passed > passLimit)
                {
                    red.Add($"{state}, {key}, {AllOperators}: {passed} rows (limit {passLimit})");
                }

                Assert.True(cost["[StructureChange]"].Rows > 0, $"{state}, {key}: the plan does not read the changes");
            }
        }

        Assert.True(red.Count == 0, string.Join(Environment.NewLine, red));

        Task<int> AddChangesAsync(int from, int to)
            => db.Database.ExecuteSqlInterpolatedAsync($"""
                WITH n AS (SELECT TOP ({to}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects AS a CROSS JOIN sys.all_objects AS b)
                INSERT INTO aud.StructureChange
                    (ChangedAt, TemplateVersionId, EntityType, EntityId, ChangeClass, Operation, ChangedByUserId)
                SELECT DATEADD(second, n.n % 3600, {Now}), {chain.TemplateVersionId},
                       CASE WHEN n.n % 10 = 0 THEN {CalculationBindingChange.RowFilterEntityType} ELSE {CalculationBindingChange.BindingEntityType} END,
                       CASE WHEN n.n % 10 = 0 THEN {version.MethodologyId} ELSE {version.BindingId} END,
                       1, {CalculationBindingChange.UpdatePublished}, {Me}
                  FROM n
                 WHERE n.n >= {from};
                """);

        async Task SetRunsAsync(string scope, DateTime startedAt)
        {
            var profile = $$"""{"inputsScope":"{{scope}}"}""";
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE calc.CalculationRun SET ModulesProfileJson = {profile}, StartedAt = {startedAt}, FinishedAt = {startedAt}
                 WHERE ProjectId = {chain.ProjectId} AND Status = N'Current';
                """);
            await RefreshMarkStatisticsAsync(db);
        }
    }

    /// <summary>
    /// The moment of the mark, sheet by sheet: the list and the map name the first change after the run, the panels the last one; a change that
    /// is not older than the approval is hidden by it. The hours of the changes: the binding 1, 3, 5, 5 and 7, the row filter 4.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage6)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-binding-change-marks-months")]
    public async Task Marks_are_compared_with_the_run_and_the_approval_of_each_sheet()
    {
        (string Case, string Runs, DocumentStatus? Sheet, int? Approved, int? Reopened, int? First, int? Last)[] cases =
        [
            ("run before all changes", "doc@0", null, null, null, 1, 7),
            ("run at the moment of a change", "doc@3", null, null, null, 4, 7),
            ("run at the moment of two changes", "doc@5", null, null, null, 7, 7),
            ("run at the moment of the last change", "doc@7", null, null, null, null, null),
            ("run after all changes", "doc@8", null, null, null, null, null),
            ("submitted", "doc@0", DocumentStatus.Submitted, null, null, 1, 7),
            ("approved at the moment of a change", "doc@0", DocumentStatus.Approved, 5, null, 1, 4),
            ("approved after all changes", "doc@0", DocumentStatus.Approved, 8, null, 1, 7),
            ("approved at the moment of the first change", "doc@0", DocumentStatus.Approved, 1, null, null, null),
            ("no change between the run and the approval", "doc@3", DocumentStatus.Approved, 4, null, null, null),
            ("approved, the moment is not known", "doc@0", DocumentStatus.Approved, null, null, null, null),
            ("run over an approved sheet", "doc@8", DocumentStatus.Approved, 6, null, null, null),
            ("run over an approved sheet that returned to work", "doc@8", DocumentStatus.Draft, 6, 9, 7, 7),
            ("the last run is of another sheet, an earlier one of the document", "doc@4 sheet:-1@8", null, null, null, 5, 7),
            ("the earlier run of the document is after all changes", "sheet:-1@2 doc@7 sheet:-1@8", null, null, null, null, null),
            ("no run calculated the sheet", "sheet:-1@2 sheet:-1@8", null, null, null, 1, 7),
            ("the first run is of another sheet", "sheet:-1@8", null, null, null, 1, 7),
            ("the latest of several earlier runs", "doc@1 doc@3 sheet:-1@4 sheet:-1@8", null, null, null, 4, 7),
            ("another sheet, approved between the changes", "doc@1 sheet:-1@4", DocumentStatus.Approved, 5, null, 3, 4),
        ];

        var (db, chain) = await YearChainAsync(TemplateLayout.PerMonthCopies);
        await using var _ = db;
        try
        {
            var version = await BoundVersionAsync(db, chain, OutputWithResults);
            foreach (var hour in new[] { 1, 3, 5, 5, 7 })
            {
                await BindingRecordAsync(db, chain, version.BindingId, CalculationBindingChange.UpdatePublished, Now.AddHours(hour));
            }

            await FilterRecordAsync(db, chain, version.MethodologyId, Now.AddHours(4));

            var ids = new Dictionary<string, long>();
            foreach (var one in cases)
            {
                var id = await db.Database.SqlQuery<long>($"""
                    DECLARE @id bigint;
                    INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt)
                    VALUES ({chain.ProjectId}, {$"BM-{chain.ProjectId}-{ids.Count}"}, 1, {Now}, 1, {Now});
                    SET @id = SCOPE_IDENTITY();
                    INSERT INTO doc.TableInstance (Id, DocumentId, TableDefId, PeriodKey, CreatedAt, ModifiedAt)
                    VALUES (-@id, @id, {chain.TableDefId}, {YearMonth}, {Now}, {Now});
                    SELECT @id AS Value;
                    """).ToListAsync();
                ids.Add(one.Case, Assert.Single(id));
                var runs = one.Runs.Split(' ');
                foreach (var (scope, startedAt, status) in runs.Select((run, i) => (
                             $$"""{"inputsScope":"{{run.Split('@')[0]}}"}""",
                             At(int.Parse(run.Split('@')[1], CultureInfo.InvariantCulture)),
                             i == runs.Length - 1 ? "Current" : "Superseded")))
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO calc.CalculationRun (ProjectId, DocumentId, PeriodKey, StartedAt, FinishedAt, Status, ModulesProfileJson)
                        VALUES ({chain.ProjectId}, {ids[one.Case]}, {YearMonth}, {startedAt}, {startedAt}, {status}, {scope});
                        """);
                }

                if (one.Sheet is { } sheet)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO wf.ApprovalState (DocumentId, SheetDefId, PeriodKey, Status, ApprovedAt, ReopenedAt, ReopenReason)
                        VALUES ({ids[one.Case]}, {chain.SheetDefId}, {YearMonth}, {(int)sheet}, {At(one.Approved)}, {At(one.Reopened)},
                                {(one.Reopened is null ? null : "back to work")});
                        """);
                }
            }

            var list = await StaleResultsQuery.Documents(db, YearMonth).ToListAsync();
            var map = await StaleResultsByIdsQuery.PeriodDocuments(db, YearMonth).ToListAsync();
            var methodologies = new MethodologyStore(db);
            var wrong = new List<string>();
            foreach (var one in cases)
            {
                var id = ids[one.Case];
                Compare("list", At(one.First), list.SingleOrDefault(r => r.DocumentId == id)?.Since);
                Compare("map", At(one.First), map.SingleOrDefault(r => r.DocumentId == id)?.Since);
                Compare("panels", At(one.Last), (await methodologies.GetCalculationFreshnessAsync(id, YearMonth, null, CancellationToken.None)).InputsChangedAt);
                Compare(
                    "panels of several months", At(one.Last),
                    (await methodologies.GetCalculationFreshnessManyAsync(id, [YearMonth], null, CancellationToken.None))[YearMonth].InputsChangedAt);

                void Compare(string reader, DateTime? expected, DateTime? actual)
                {
                    if (expected != actual)
                    {
                        wrong.Add($"{one.Case}, {reader}: expected {expected:HH:mm}, got {actual:HH:mm}");
                    }
                }
            }

            Assert.True(wrong.Count == 0, string.Join(Environment.NewLine, wrong));
        }
        finally
        {
            await ReleaseMonthRunsAsync(db, chain);
        }

        static DateTime? At(int? hour) => hour is { } h ? Now.AddHours(h) : null;
    }

    /// <summary>
    /// Documents of one project with a table instance, a current run and <paramref name="oldRuns"/> superseded runs each: the first of them
    /// calculated the whole document after the changes, the others only another sheet.
    /// </summary>
    private static async Task CalculatedMonthAsync(EcrDbContext db, TestDocument chain, int period, int documents, int oldRuns)
        => await db.Database.ExecuteSqlInterpolatedAsync($$"""
            WITH n AS (SELECT TOP ({{documents - 1}}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO doc.Document (ProjectId, BusinessKey, CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt)
            SELECT {{chain.ProjectId}}, CONCAT(N'BP-', {{chain.ProjectId}}, N'-', n.n), 1, {{Now}}, 1, {{Now}} FROM n;

            INSERT INTO doc.TableInstance (Id, DocumentId, TableDefId, PeriodKey, CreatedAt, ModifiedAt)
            SELECT -d.Id, d.Id, {{chain.TableDefId}}, {{period}}, {{Now}}, {{Now}}
              FROM doc.Document AS d
             WHERE d.ProjectId = {{chain.ProjectId}}
               AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS t
                                WHERE t.DocumentId = d.Id AND t.TableDefId = {{chain.TableDefId}} AND t.PeriodKey = {{period}});

            WITH n AS (SELECT TOP ({{oldRuns}}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO calc.CalculationRun (ProjectId, DocumentId, PeriodKey, StartedAt, FinishedAt, Status, ModulesProfileJson)
            SELECT {{chain.ProjectId}}, d.Id, {{period}}, {{Now.AddHours(2)}}, {{Now.AddHours(2)}}, N'Superseded',
                   CASE WHEN n.n = 1 THEN N'{"inputsScope":"doc"}' ELSE N'{"inputsScope":"sheet:-1"}' END
              FROM doc.Document AS d CROSS JOIN n
             WHERE d.ProjectId = {{chain.ProjectId}};

            INSERT INTO calc.CalculationRun (ProjectId, DocumentId, PeriodKey, StartedAt, FinishedAt, Status, ModulesProfileJson)
            SELECT {{chain.ProjectId}}, d.Id, {{period}}, {{Now.AddHours(6)}}, {{Now.AddHours(6)}}, N'Current', N'{"inputsScope":"doc"}'
              FROM doc.Document AS d
             WHERE d.ProjectId = {{chain.ProjectId}};
            """);

    /// <summary>Removes the foreign documents of the cost test, also after a failure.</summary>
    private sealed class ForeignDocuments(TestDocumentBuilder builder, int projectId) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await using var db = builder.CreateContext();
            _ = await db.Documents.Where(d => d.ProjectId == projectId && d.BusinessKey.StartsWith("BF-")).ExecuteDeleteAsync();
        }
    }

    private static Task<int> RefreshMarkStatisticsAsync(EcrDbContext db)
        => db.Database.ExecuteSqlRawAsync("""
            UPDATE STATISTICS aud.StructureChange;
            UPDATE STATISTICS doc.TableInstance;
            UPDATE STATISTICS calc.CalculationRun;
            UPDATE STATISTICS doc.Document;
            """);

    private static Task<long> CountAsync(EcrDbContext db, string statement) => db.Database.SqlQueryRaw<long>(statement).SingleAsync();

    /// <summary>The statements of the list, the map, the card and the results panels, each with three kinds of plans.</summary>
    private async Task<Dictionary<string, CapturedCommand>> PlanStatementsAsync(TestDocument chain, int period)
    {
        var captured = new Dictionary<string, CapturedCommand>();
        async Task CaptureAsync(string reader, string tag, Func<EcrDbContext, Task> read)
        {
            var capture = new CommandCapture(tag);
            await using var context = new EcrDbContext(
                new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);
            await read(context);
            Add(reader, Assert.Single(capture.Commands));
        }

        void Add(string reader, CapturedCommand command)
        {
            var month = "@" + Assert.Single(command.Parameters, p => p.Value is int value && value == period).ParameterName.TrimStart('@');
            foreach (var hint in new[]
                     {
                         "RECOMPILE", "OPTIMIZE FOR UNKNOWN",
                         string.Create(CultureInfo.InvariantCulture, $"OPTIMIZE FOR ({month} = {PlansSmallMonth})"),
                     })
            {
                captured.Add($"{reader}, {hint}", command with { Text = command.Text + $"\nOPTION ({hint})" });
            }
        }

        await CaptureAsync("list", PlansTag, c => StaleResultsQuery.Documents(c, period).TagWith(PlansTag).ToListAsync());
        await CaptureAsync("map", PlansTag, c => StaleResultsByIdsQuery.PeriodDocuments(c, period).TagWith(PlansTag).ToListAsync());
        await CaptureAsync(
            "card", StaleResultsMapCache.DirectTag,
            c => new DocumentStore(c).FindAsync(chain.DocumentId, new PeriodKeyFilter(period), CancellationToken.None));

        // Only the statement of the run has the marks; the one of the registries has none.
        var panels = new TextCapture("BindingChangedAt");
        await using (var context = CapturingContext(panels))
        {
            var store = new MethodologyStore(context);
            await store.GetCalculationFreshnessAsync(chain.DocumentId, period, null, CancellationToken.None);
            Add("panels", Assert.Single(panels.Commands));
        }

        return captured;
    }

    private async Task<Dictionary<string, Dictionary<string, (long Rows, long Reads)>>> CostsAsync(
        Dictionary<string, CapturedCommand> statements)
    {
        var costs = new Dictionary<string, Dictionary<string, (long Rows, long Reads)>>();
        foreach (var (key, command) in statements)
        {
            costs.Add(key, TableCosts(await ActualPlanAsync(command)));
        }

        return costs;
    }

    /// <summary>
    /// Rows and pages that the operators of the plan read from each table of the marks, and the rows that all its operators pass on.
    /// </summary>
    private static Dictionary<string, (long Rows, long Reads)> TableCosts(string plan)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var operators = XDocument.Parse(plan).Descendants(ns + "RelOp").ToList();
        var costs = MarkTables.ToDictionary(table => table, table =>
        {
            var threads = operators
                .Where(op => op.Elements().Any(e => e.Elements(ns + "Object").Any(o => (string?)o.Attribute("Table") == table)))
                .SelectMany(op => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread"))
                .ToList();
            return (
                threads.Sum(t => Number((string?)t.Attribute("ActualRowsRead") ?? (string?)t.Attribute("ActualRows"))),
                threads.Sum(t => Number((string?)t.Attribute("ActualLogicalReads"))));
        });
        costs.Add(AllOperators, (
            operators.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread").Sum(t => Number((string?)t.Attribute("ActualRows"))), 0));
        return costs;

        static long Number(string? value) => long.Parse(value ?? "0", CultureInfo.InvariantCulture);
    }
}
