// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.cs
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Domain.Abstractions;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using NSubstitute;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The query that finds the months migrated after their last calculation: what it finds and what it reads.</summary>
[Collection("SqlServer")]
public sealed partial class UnlockedMonthQueryTests(SqlServerFixture sql) : IAsyncLifetime
{
    private static readonly DateTime Created = new(2026, 1, 15, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Migrated = Created.AddDays(1);
    private static readonly DateTime Older = Created.AddHours(1);
    private static readonly DateTime Newer = Created.AddDays(2);
    private static readonly bool[] MigratedOrNot = [true, false];
    private static readonly int[] Months = [202601, 202602, 202603, 202604];

    /// <summary>Own runs of a document: none, full, of one sheet, without a recorded scope, only a superseded one.</summary>
    private static readonly (string Name, DateTime At, string Profile, bool Current)?[] OwnRuns =
    [
        null,
        ("full, older", Older, "doc", true),
        ("full, newer", Newer, "doc", true),
        ("one sheet, newer", Newer, "sheet:1", true),
        ("no scope, newer", Newer, "", true),
        ("superseded, newer", Newer, "doc", false),
    ];

    /// <summary>
    /// The same months as the plain form, which looks the runs up for each document and month: documents with each kind of own run,
    /// migrated or not, on two sheets, in months with and without a run of the whole project, in two projects, one of them with closed
    /// months. For the whole project, some months, one document and a returned sheet.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Finds_the_same_months_as_the_plain_form()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var (first, second) = (await BuildAsync(), await BuildAsync());
        var documents = await ArrangeAsync(db, first, second.TableDefId);
        _ = await ArrangeAsync(db, second, first.TableDefId);
        await db.Database.ExecuteSqlAsync($"UPDATE doc.Period SET [State] = 3 WHERE ProjectId = {second.ProjectId}");

        List<UnlockedMonths> scopes =
        [
            new(first.ProjectId),
            new(second.ProjectId),
            new(first.ProjectId, PeriodKeys: [Months[0], Months[2]]),
            new(first.ProjectId, PeriodKeys: []),
            .. documents.Select(d => new UnlockedMonths(first.ProjectId, d)),
            .. documents.SelectMany(d => new[] { Migrated.AddHours(-1), Migrated.AddHours(1) }.Select(
                approved => new UnlockedMonths(first.ProjectId, d, [Months[2]], new ReturnedSheet(first.SheetDefId, approved)))),
        ];
        foreach (var scope in scopes)
        {
            var plain = await PlainAsync(db, scope);
            var found = await UnlockedMonthRecalculation.FindMigratedAsync(db, scope, CancellationToken.None);

            Assert.Equal(plain.OrderBy(m => (m.DocumentId, m.PeriodKey)), found.OrderBy(m => (m.DocumentId, m.PeriodKey)));
        }

        // The data set has both answers: 24 documents with 4 months, half of them migrated.
        var all = await PlainAsync(db, scopes[0]);
        Assert.InRange(all.Count, 12, 47);
        Assert.Contains(all, m => m.CalculatedAt is null && m.LastRunAt is null);
        Assert.Contains(all, m => m.CalculatedAt is null && m.LastRunAt is not null);
        Assert.Contains(all, m => m.CalculatedAt is not null && m.CalculatedAt != m.LastRunAt);
    }

    /// <summary>
    /// Each run is read once, and no step of the plan works on more rows than there are months, whatever plan the server chose: with the
    /// values of the call and without knowing them, and also for a project that is newer than the statistics. The server then expects one
    /// run and one document and joins by nested loops: the runs of the project were read again for each month of each document.
    /// </summary>
    /// <param name="months">Whether the call names the months, as a window change does, or not, as an activation and a migration do.</param>
    /// <param name="hint">How the plan is made.</param>
    /// <param name="statistics">What the server knows about the project.</param>
    [Theory]
    [InlineData(true, "RECOMPILE", Statistics.Known)]
    [InlineData(true, "OPTIMIZE FOR UNKNOWN", Statistics.Known)]
    [InlineData(false, "RECOMPILE", Statistics.Known)]
    [InlineData(false, "OPTIMIZE FOR UNKNOWN", Statistics.Known)]
    [InlineData(true, "RECOMPILE", Statistics.Older)]
    [InlineData(false, "RECOMPILE", Statistics.Older)]
    [InlineData(true, "RECOMPILE", Statistics.SmallTable)]
    [InlineData(false, "RECOMPILE", Statistics.SmallTable)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Reads_each_run_once(bool months, string hint, Statistics statistics)
    {
        var (chain, _) = await ArrangeLargeAsync(statistics);

        var (found, statements) = await FindAsync(new UnlockedMonths(chain.ProjectId, PeriodKeys: months ? Months : null));
        var cost = await CostAsync(statements, hint);

        var runs = LargeDocuments * Months.Length;
        Assert.Equal(runs, found);
        Console.WriteLine($"MONTHS {hint}, months {months}, {statistics}: {cost}");

        // A run is an entry of the index and its row; a page or two each.
        Assert.InRange(cost.RunRows, runs, 3 * runs);
        Assert.True(cost.RunPages <= 12 * runs, cost.ToString());
        Assert.InRange(cost.InstanceRows, runs, 3 * runs);
        Assert.True(cost.Most <= 3 * runs, cost.ToString());
    }

    /// <summary>
    /// A returned sheet asks about one month of one document: only its own run and the run of the whole project are read, not those of
    /// the other documents and months, also for a project the statistics do not know.
    /// </summary>
    /// <param name="hint">How the plan is made.</param>
    /// <param name="statistics">What the server knows about the project.</param>
    [Theory]
    [InlineData("RECOMPILE", Statistics.Known)]
    [InlineData("OPTIMIZE FOR UNKNOWN", Statistics.Known)]
    [InlineData("RECOMPILE", Statistics.Older)]
    [InlineData("RECOMPILE", Statistics.SmallTable)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Reads_only_the_runs_of_the_document_and_month_it_is_asked_about(string hint, Statistics statistics)
    {
        var (chain, documents) = await ArrangeLargeAsync(statistics);

        var (found, statements) = await FindAsync(
            new UnlockedMonths(chain.ProjectId, documents[7], [Months[2]], new ReturnedSheet(chain.SheetDefId, Older)));
        var cost = await CostAsync(statements, hint);

        Console.WriteLine($"MONTHS one document and month, {hint}, {statistics}: {cost}");
        Assert.Equal(1, found);
        Assert.InRange(cost.RunRows, 1, 8);
        Assert.InRange(cost.RunPages, 1, 40);
        Assert.InRange(cost.InstanceRows, 1, 8);
    }

    /// <summary>
    /// Writing the marks reads the tables of each month once and its earlier marks once, for a project the statistics know and for a new one.
    /// Every month already has marks older than its last run, as in the second migration of a project.
    /// </summary>
    /// <param name="opened">The months are opened, so that rows added by the version are looked for too; otherwise they are migrated.</param>
    /// <param name="statistics">What the server knows about the project.</param>
    [Theory]
    [InlineData(true, Statistics.Known)]
    [InlineData(false, Statistics.Known)]
    [InlineData(true, Statistics.Older)]
    [InlineData(false, Statistics.Older)]
    [InlineData(true, Statistics.SmallTable)]
    [InlineData(false, Statistics.SmallTable)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Writing_the_marks_reads_each_month_once(bool opened, Statistics statistics)
    {
        var (chain, _) = await ArrangeLargeAsync(statistics);
        var marks = LargeDocuments * Months.Length;
        Assert.Equal(marks, (await MarkAsync(chain.ProjectId, opened)).Marks);
        var later = DateTime.UtcNow.AddMinutes(1);
        await using (var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext())
        {
            await db.Database.ExecuteSqlAsync($"UPDATE calc.CalculationRun SET StartedAt = {later} WHERE ProjectId = {chain.ProjectId}");
            await db.Database.ExecuteSqlAsync(
                $"UPDATE doc.TableInstance SET ModifiedAt = {later.AddMinutes(1)} WHERE DocumentId IN (SELECT Id FROM doc.Document WHERE ProjectId = {chain.ProjectId})");
        }

        var (written, statement) = await MarkAsync(chain.ProjectId, opened, commit: false);
        var cost = await CostAsync([statement], hint: null);

        Console.WriteLine($"MONTHS marks, opened {opened}, {statistics}: {cost}");
        Assert.Equal(marks, written);
        Assert.InRange(cost.InstanceRows, marks, 5 * marks);
        Assert.True(cost.JournalRows <= 4 * marks, cost.ToString());
        Assert.True(cost.Most <= 5 * marks, cost.ToString());
    }

    /// <summary>
    /// The form the query had before: kept only here, as the plain statement of the rule. One document and month at a time.
    /// </summary>
    private static async Task<List<UnlockedMonthRecalculation.MonthRow>> PlainAsync(EcrDbContext db, UnlockedMonths scope)
    {
        var periods = scope.PeriodKeys is null ? null : JsonSerializer.Serialize(scope.PeriodKeys);
        return await db.Database
            .SqlQuery<UnlockedMonthRecalculation.MonthRow>(FormattableStringFactory.Create($$"""
                SELECT d.Id AS DocumentId, p.PeriodKey AS PeriodKey,
                       run.CalculatedAt AS CalculatedAt,
                       run.LastRunAt AS LastRunAt
                  FROM doc.Period AS p
                  JOIN doc.Document AS d ON d.ProjectId = p.ProjectId
                  OUTER APPLY (SELECT MAX(r.StartedAt) AS LastRunAt,
                                      MAX({{FullCalculation.Since("r")}}) AS CalculatedAt
                                 FROM calc.CalculationRun AS r
                                WHERE r.Status = 'Current' AND r.ProjectId = d.ProjectId AND r.PeriodKey = p.PeriodKey
                                  AND (r.DocumentId = d.Id OR r.DocumentId IS NULL)) AS run
                 WHERE p.ProjectId = {0}
                   AND ({1} IS NULL OR p.PeriodKey IN (SELECT CAST(k.[value] AS int) FROM OPENJSON({1}) AS k))
                   AND ({2} IS NULL OR d.Id = {2})
                   AND EXISTS (SELECT 1 FROM doc.TableInstance AS ti
                                WHERE ti.PeriodKey = p.PeriodKey AND ti.DocumentId = d.Id
                                  AND ti.ModifiedAt > ti.CreatedAt
                                  AND (run.CalculatedAt IS NULL OR ti.ModifiedAt > run.CalculatedAt
                                       OR (ti.ModifiedAt > {3} AND ti.TableDefId IN
                                             (SELECT t.Id FROM cfg.TableDef AS t WHERE t.SheetDefId = {4}))))
                """, scope.ProjectId, periods, scope.DocumentId, scope.Returned?.ApprovedAt, scope.Returned?.SheetDefId))
            .ToListAsync();
    }

    private Task<TestDocument> BuildAsync()
        => new TestDocumentBuilder(sql.ConnectionString).BuildAsync(periodKey: Months[0], ct: CancellationToken.None);

    /// <summary>
    /// Documents with every kind of own run, migrated or not, on the sheet of the project or on another one; the months have no run of the
    /// whole project, an older one, a newer one, and a newer one of one sheet.
    /// </summary>
    private async Task<IReadOnlyList<long>> ArrangeAsync(EcrDbContext db, TestDocument chain, int otherTableDefId)
    {
        await AddMonthsAsync(db, chain);
        var kinds = (from run in OwnRuns
                     from migrated in MigratedOrNot
                     from table in new[] { chain.TableDefId, otherTableDefId }
                     select (Run: run, Migrated: migrated, Table: table)).ToList();
        var ids = await AddDocumentsAsync(db, chain, kinds.Count);
        await AddInstancesAsync(db, kinds.Select((k, i) => (ids[i], k.Table, k.Migrated)));
        for (var i = 0; i < kinds.Count; i++)
        {
            foreach (var month in Months)
            {
                if (kinds[i].Run is { } run)
                {
                    AddRun(db, chain.ProjectId, month, ids[i], run.At, run.Profile, run.Current);
                }
            }
        }

        AddRun(db, chain.ProjectId, Months[1], null, Older, "doc", current: true);
        AddRun(db, chain.ProjectId, Months[2], null, Newer, "doc", current: true);
        AddRun(db, chain.ProjectId, Months[3], null, Newer.AddHours(1), "sheet:1", current: true);
        await db.SaveChangesAsync();
        return ids;
    }

    private const int LargeDocuments = 150;

    /// <summary>A project where each document has its own older run in each month and was migrated after it.</summary>
    /// <param name="statistics">What the server knows about it.</param>
    private async Task<(TestDocument Chain, IReadOnlyList<long> Documents)> ArrangeLargeAsync(Statistics statistics)
    {
        if (statistics == Statistics.Older)
        {
            // Four other projects first: then the new rows are too few for the server to refresh the statistics by itself.
            for (var i = 0; i < 4; i++)
            {
                _ = await ArrangeLargeAsync();
            }

            await RefreshStatisticsAsync();
            return await ArrangeLargeAsync();
        }

        var arranged = await ArrangeLargeAsync();
        await RefreshStatisticsAsync();
        if (statistics == Statistics.SmallTable)
        {
            await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS calc.CalculationRun WITH ROWCOUNT = 2, PAGECOUNT = 1;");
        }

        return arranged;
    }

    /// <summary>The count of rows and pages back to the real one, for the other tests of the database.</summary>
    public async Task DisposeAsync()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlRawAsync("DBCC UPDATEUSAGE (0, 'calc.CalculationRun') WITH COUNT_ROWS, NO_INFOMSGS;");
    }

    /// <inheritdoc />
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>What the server knows about the project when it makes the plan.</summary>
    public enum Statistics
    {
        /// <summary>The statistics are fresh.</summary>
        Known,

        /// <summary>The statistics are older than the project, as for a new project or year right after its first calculation.</summary>
        Older,

        /// <summary>The server takes the table of the runs for almost empty, so that a scan of it looks cheaper than a seek.</summary>
        SmallTable,
    }

    private async Task RefreshStatisticsAsync()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE STATISTICS calc.CalculationRun WITH FULLSCAN; UPDATE STATISTICS doc.TableInstance WITH FULLSCAN;
            UPDATE STATISTICS doc.Document WITH FULLSCAN; UPDATE STATISTICS doc.Period WITH FULLSCAN; UPDATE STATISTICS aud.RowChange WITH FULLSCAN;
            """);
    }

    private async Task<(TestDocument Chain, IReadOnlyList<long> Documents)> ArrangeLargeAsync()
    {
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var chain = await BuildAsync();
        await AddMonthsAsync(db, chain);
        var ids = await AddDocumentsAsync(db, chain, LargeDocuments);
        await AddInstancesAsync(db, ids.Select(id => (id, chain.TableDefId, true)));
        foreach (var id in ids)
        {
            foreach (var month in Months)
            {
                AddRun(db, chain.ProjectId, month, id, Older, "doc", current: true);
            }
        }

        await db.SaveChangesAsync();
        return (chain, ids);
    }

    /// <summary>The number of months found and the statements that found them.</summary>
    private async Task<(int Found, IReadOnlyList<(string Text, SqlParameter[] Parameters)> Statements)> FindAsync(UnlockedMonths scope)
    {
        var capture = new Capture();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);
        var found = await UnlockedMonthRecalculation.FindMigratedAsync(db, scope, CancellationToken.None);
        return (found.Count, capture.Commands);
    }

    /// <summary>Marks the months of the project; the number of entries and the statement that wrote them.</summary>
    private async Task<(int Marks, (string Text, SqlParameter[] Parameters) Statement)> MarkAsync(
        int project, bool opened, bool commit = true, Func<CalculationTarget, bool>? open = null)
    {
        var capture = new Capture();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);
        var jobs = Substitute.For<IBackgroundJobScheduler>();
        var trigger = Substitute.For<ICalculationTrigger>();
        _ = trigger.FilterRecalculableAsync(Arg.Any<IReadOnlyCollection<CalculationTarget>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IReadOnlyCollection<CalculationTarget>>().Where(open ?? (_ => true)).ToList());
        var clock = Substitute.For<IClock>();
        _ = clock.UtcNow.Returns(DateTime.UtcNow);
        var service = new UnlockedMonthRecalculation(db, trigger, jobs, Substitute.For<IRecalcOutbox>(), clock);
        await using var transaction = await db.Database.BeginTransactionAsync();
        if (opened)
        {
            _ = await service.MarkAsync(new UnlockedMonths(project), CancellationToken.None);
        }
        else
        {
            await service.MarkMigratedAsync(project, changed: null, CancellationToken.None);
        }

        if (commit)
        {
            await transaction.CommitAsync();
        }

        return (capture.Written.Single(), capture.Commands.Single(c => c.Text.Contains("INSERT aud.RowChange", StringComparison.Ordinal)));
    }

    private async Task AddMonthsAsync(EcrDbContext db, TestDocument chain)
    {
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        foreach (var month in Months.Skip(1))
        {
            await builder.AddPeriodAsync(chain, new PeriodKey(month));
        }

        db.ChangeTracker.Clear();
    }

    private static async Task<IReadOnlyList<long>> AddDocumentsAsync(EcrDbContext db, TestDocument chain, int count)
    {
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var documents = Enumerable.Range(1, count).Select(i => new Document(chain.ProjectId, $"UM{tag}-{i}", 1, Created)).ToList();
        db.Documents.AddRange(documents);
        await db.SaveChangesAsync();
        return [.. documents.Select(d => d.Id)];
    }

    private async Task AddInstancesAsync(EcrDbContext db, IEnumerable<(long Document, int Table, bool Migrated)> tables)
    {
        var all = tables.ToList();
        var id = await new BulkCellLoader(sql.ConnectionString, 1000)
            .ReserveIdsAsync("doc.TableInstanceSeq", all.Count * Months.Length, CancellationToken.None);
        foreach (var table in all)
        {
            foreach (var month in Months)
            {
                db.TableInstances.Add(new TableInstance(new PeriodKey(month), id++, table.Document, table.Table, Created));
            }
        }

        await db.SaveChangesAsync();
        var migrated = all.Where(t => t.Migrated).Select(t => t.Document).ToList();

        // Only a version migration moves ModifiedAt of an instance.
        await db.TableInstances.Where(i => migrated.Contains(i.DocumentId))
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.ModifiedAt, Migrated));
    }

    private static void AddRun(EcrDbContext db, int project, int month, long? document, DateTime at, string scope, bool current)
    {
        var run = new CalculationRun(project, month, triggeredByUserId: null, at, document);
        run.Complete("Succeeded", at.AddSeconds(1), scope.Length == 0 ? "{}" : $$"""{"inputsScope":"{{scope}}"}""", errorMessage: null);
        run.MakeCurrent();
        if (!current)
        {
            run.Supersede();
        }

        db.CalculationRuns.Add(run);
    }

    /// <summary>What the statements read, and the join, lookup or other step above the tables with the most rows.</summary>
    /// <remarks>The statements run in a transaction that is rolled back.</remarks>
    private sealed record Cost(long RunRows, long RunPages, long InstanceRows, long JournalRows, long Most, string Step);

    private async Task<Cost> CostAsync(IReadOnlyList<(string Text, SqlParameter[] Parameters)> statements, string? hint)
    {
        var steps = await StepsAsync(statements, hint);
        Assert.NotEmpty(steps);
        var most = steps.Where(s => TableOf(s) is null).MaxBy(s => Sum([s], "ActualRows"))!;
        return new Cost(
            Sum(Of("[CalculationRun]"), "ActualRowsRead", "ActualRows"), Sum(Of("[CalculationRun]"), "ActualLogicalReads"),
            Sum(Of("[TableInstance]"), "ActualRowsRead", "ActualRows"), Sum(Of("[RowChange]"), "ActualRowsRead", "ActualRows"),
            Sum([most], "ActualRows"), $"{(string?)most.Attribute("PhysicalOp")} {(string?)most.Attribute("LogicalOp")}");

        IEnumerable<XElement> Of(string table) => steps.Where(s => TableOf(s) == table && !IsInsert(s));
    }

    private static readonly XNamespace Plan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private static string? TableOf(XElement op) => ObjectOf(op, "Table");

    private static string? ObjectOf(XElement op, string attribute)
        => op.Elements().SelectMany(e => e.Elements(Plan + "Object")).Select(o => (string?)o.Attribute(attribute)).FirstOrDefault();

    private static bool IsInsert(XElement op) => ((string)op.Attribute("LogicalOp")!).Contains("Insert", StringComparison.Ordinal);

    private static long Sum(IEnumerable<XElement> of, params string[] names) => of
        .SelectMany(op => op.Elements(Plan + "RunTimeInformation").Elements(Plan + "RunTimeCountersPerThread"))
        .Sum(c => long.Parse(
            names.Select(n => (string?)c.Attribute(n)).FirstOrDefault(v => v is not null) ?? "0", CultureInfo.InvariantCulture));

    /// <summary>The steps of the actual plans of the statements, which run in a transaction that is rolled back.</summary>
    private async Task<List<XElement>> StepsAsync(IReadOnlyList<(string Text, SqlParameter[] Parameters)> statements, string? hint)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using (var on = new SqlCommand("SET STATISTICS XML ON;", connection, transaction))
        {
            await on.ExecuteNonQueryAsync();
        }

        var steps = new List<XElement>();
        foreach (var (text, parameters) in statements)
        {
            const string Own = "OPTION (RECOMPILE)";
            Assert.True(hint is null || text.Contains(Own, StringComparison.Ordinal), text);
            await using var command = new SqlCommand(
                hint is null ? text : text.Replace(Own, $"OPTION ({hint})", StringComparison.Ordinal), connection, transaction);
            command.Parameters.AddRange([.. parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
            await using var reader = await command.ExecuteReaderAsync();
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string plan && plan.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        steps.AddRange(XDocument.Parse(plan).Descendants(Plan + "RelOp"));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        return steps;
    }

    private sealed class Capture : DbCommandInterceptor
    {
        public List<(string Text, SqlParameter[] Parameters)> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public List<int> Written { get; } = [];

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Commands.Add((command.CommandText, [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            return base.NonQueryExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override ValueTask<int> NonQueryExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            Written.Add(result);
            return base.NonQueryExecutedAsync(command, eventData, result, cancellationToken);
        }
    }
}
