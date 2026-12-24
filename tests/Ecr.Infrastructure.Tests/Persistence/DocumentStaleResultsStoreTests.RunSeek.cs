using System.Data.Common;
using System.Globalization;
using System.Xml.Linq;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Persistence;

/// <summary>
/// perf-stale-results-current-run: the check "this current run has numbers of the document" is always a seek by (period, document, run),
/// also when the plan was compiled for another, small month.
/// </summary>
/// <remarks>
/// <para>
/// The period is a parameter, so a plan compiled for a month with a few rows is used again for a month with many. As <c>EXISTS</c> the
/// check then became a seek by the period only: every run read the whole month (28-52 s of CPU instead of 0.3 s, timeouts of the map).
/// The bad plan is reproduced by <c>OPTIMIZE FOR</c>: it is what the server does when the small month comes first, without depending on the
/// order of tests. Nothing on the server is changed; only the statistics are refreshed.
/// </para>
/// <para>
/// Mutation proof: put <c>EXISTS</c> back in <c>StaleResultsByIdsQuery.CurrentRuns</c> or in either freshness statement of
/// <c>MethodologyStore</c>, or join the journal without <c>APPLY</c> - red.
/// </para>
/// </remarks>
public sealed partial class DocumentStaleResultsStoreTests
{
    private const int SeekDocuments = 60;

    private const int SeekRows = 200;

    /// <summary>The map of a month: reads grow with the documents, not with documents times the month.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-stale-results-current-run")]
    public async Task Map_with_a_plan_of_a_small_month_seeks_each_run_of_the_document(bool authors)
    {
        const int Large = 202610;
        const int Small = 202611;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        await SeekMonthAsync(builder, db, Large, SeekDocuments, SeekRows);
        await SeekMonthAsync(builder, db, Small, documents: 1, rows: 5);
        await RefreshStatisticsAsync();

        var capture = new TextCapture("calc.CalculationResult");
        await using var captured = CapturingContext(capture);
        if (authors)
        {
            _ = await StaleResultsByIdsQuery.PeriodAuthorDocuments(captured, Large).ToListAsync();
        }
        else
        {
            _ = await StaleResultsByIdsQuery.PeriodDocuments(captured, Large).ToListAsync();
        }

        var cost = await CostAsync(WithPlanOf(Assert.Single(capture.Commands), Large, Small));
        var runs = await db.CalculationRuns.CountAsync(r => r.PeriodKey == Large && r.Status == "Current");

        // One seek (three pages) per run in each branch. Only the map of documents also reads the rows of the current runs, once, for their
        // versions; the authors have no such branch: with EXISTS they read the whole month and looked up the run of every row.
        var versions = authors ? 0 : await CurrentResultRowsAsync(Large);
        Assert.True(cost.ResultReads <= (30L * runs) + (versions / 50), cost.ToString());
        Assert.True(cost.ResultRows <= versions + (4L * runs), cost.ToString());

        // The journals are read per document: no spool with the changes of the whole month for each document.
        Assert.Equal(0, cost.SpoolRows);
    }

    /// <summary>The freshness of one document: only rows of its current run, whatever month and document the plan was made for.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-stale-results-current-run")]
    public async Task Freshness_of_a_document_reads_neither_its_history_nor_other_documents(bool several)
    {
        const int Period = 202612;
        const int History = 20_000;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        var chain = await SeekMonthAsync(builder, db, Period, SeekDocuments, SeekRows);
        var version = await VersionAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        await RegistryAsync(db, $"FS{tag}", Now.AddHours(1), version);
        var run = await RunAsync(db, chain, version, Now, [], runDocumentId: chain.DocumentId);
        await ResultsAsync(run.Id, version, Period, chain.DocumentId, SeekRows);
        var old = await PendingRunAsync(db, chain, version, Now.AddHours(-5), []);
        await ResultsAsync(old.Id, version, Period, chain.DocumentId, History);
        old.Supersede();
        await db.SaveChangesAsync(CancellationToken.None);
        await SeekMonthAsync(builder, db, Period, SeekDocuments, rows: 1);   // newer runs of other documents
        await RefreshStatisticsAsync();

        var capture = new TextCapture("calc.CalculationResult");
        await using var captured = CapturingContext(capture);
        var store = new MethodologyStore(captured);
        var freshness = several
            ? (await store.GetCalculationFreshnessManyAsync(chain.DocumentId, [Period, Period - 1], null, CancellationToken.None))[Period]
            : await store.GetCalculationFreshnessAsync(chain.DocumentId, Period, null, CancellationToken.None);
        Assert.Equal([$"FS{tag}"], freshness.ChangedRegistryCodes);

        // The run and its registries: two statements, each with the plan of its own values and with a plan for unknown ones.
        Assert.Equal(2, capture.Commands.Count);
        // The only candidate is the run of the document itself: runs of other documents, however new, are not even looked up.
        foreach (var command in capture.Commands)
        {
            foreach (var hint in new[] { "RECOMPILE", "OPTIMIZE FOR UNKNOWN" })
            {
                var cost = await CostAsync(command with { Text = command.Text + $"\nOPTION ({hint})" });
                Assert.True(cost.ResultRows <= SeekRows + 2, $"{hint}: {cost}");
                Assert.True(cost.ResultReads <= 50, $"{hint}: {cost}");

                // Nor per run in another table: a plan that starts from the runs of the month looks up the document for each of them.
                Assert.True(cost.LookupReads <= 40, $"{hint}: {cost}\n{_operators}");
            }
        }
    }

    /// <summary>
    /// The rows of the run are read once, however many registries changed after it. Started from the registries, a plan reads them again
    /// for each one that a methodology uses.
    /// </summary>
    /// <param name="several">The freshness of several months.</param>
    /// <param name="registries">Changed registries the methodology of the document reads; another methodology reads as many more.</param>
    /// <param name="elsewhere">Changed registries that other methodologies read, one each: the plan started from them.</param>
    [Theory]
    [InlineData(false, 1, 0)]
    [InlineData(false, 1, 25)]
    [InlineData(false, 10, 0)]
    [InlineData(false, 80, 0)]
    [InlineData(true, 1, 0)]
    [InlineData(true, 1, 25)]
    [InlineData(true, 10, 0)]
    [InlineData(true, 80, 0)]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-stale-results-current-run")]
    public async Task Freshness_reads_the_run_once_for_all_changed_registries(bool several, int registries, int elsewhere)
    {
        const int Period = 202609;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        var chain = await SeekMonthAsync(builder, db, Period, SeekDocuments, rows: 1);
        var version = await VersionAsync(db);
        var other = await VersionAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var ids = new List<int>();
        for (var i = 0; i < registries; i++)
        {
            ids.Add(await RegistryAsync(db, $"FR{tag}{i}", Now.AddHours(1), version));
            ids.Add(await RegistryAsync(db, $"FO{tag}{i}", Now.AddHours(1), other));
        }

        for (var i = 0; i < elsewhere; i++)
        {
            ids.Add(await RegistryAsync(db, $"FE{tag}{i}", Now.AddHours(1), other + 1_000_000 + i));
        }

        try
        {
            var run = await RunAsync(db, chain, version, Now, [], runDocumentId: chain.DocumentId);
            await ResultsAsync(run.Id, version, Period, chain.DocumentId, SeekRows);
            await RefreshStatisticsAsync();
            await db.Database.ExecuteSqlRawAsync("UPDATE STATISTICS cfg.RegistryUse; UPDATE STATISTICS cfg.RegistryDef;");

            var capture = new TextCapture("calc.CalculationResult");
            await using var captured = CapturingContext(capture);
            var store = new MethodologyStore(captured);
            var freshness = several
                ? (await store.GetCalculationFreshnessManyAsync(chain.DocumentId, [Period, Period - 1], null, CancellationToken.None))[Period]
                : await store.GetCalculationFreshnessAsync(chain.DocumentId, Period, null, CancellationToken.None);
            Assert.Equal(Math.Min(registries, 50), freshness.ChangedRegistryCodes.Count);

            var faults = new List<string>();
            foreach (var (command, number) in capture.Commands.Select((c, i) => (c, i + 1)))
            {
                foreach (var hint in new[] { "RECOMPILE", "OPTIMIZE FOR UNKNOWN" })
                {
                    var cost = await CostAsync(command with { Text = command.Text + $"\nOPTION ({hint})" });
                    if (cost.ResultRows > SeekRows + 2)
                    {
                        faults.Add($"statement {number}, {hint}: {cost}\n{_operators}");
                    }
                }
            }

            Assert.True(faults.Count == 0, string.Join("\n\n", faults));
        }
        finally
        {
            await db.RegistryUses.Where(u => ids.Contains(u.RegistryDefId)).ExecuteDeleteAsync();
            await db.RegistryDefs.Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync();
        }
    }

    /// <summary>
    /// The answer stays the same: no numbers of the document in its newest run, several runs, a run of one sheet,
    /// numbers only in a copy of a sheet, a month without runs, newer runs of another document and of another project.
    /// The map, the freshness of one month and of several months agree with the plain form.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "perf-stale-results-current-run")]
    public async Task Current_run_of_a_document_is_the_newest_one_that_has_its_numbers()
    {
        const int Period = 202603;
        const int Empty = 202604;
        var builder = new TestDocumentBuilder(sql.ConnectionString);
        await using var db = builder.CreateContext();
        var chain = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        var version = await VersionAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        var withoutNumbers = await AddDocumentAsync(db, chain, $"RS{tag}-A");   // its own run has none: the run of the project counts
        var severalRuns = await AddDocumentAsync(db, chain, $"RS{tag}-B");      // its own newer run has numbers: that one counts
        var oneSheet = await AddDocumentAsync(db, chain, $"RS{tag}-C");         // only a run of one sheet
        var never = await AddDocumentAsync(db, chain, $"RS{tag}-D");            // no numbers at all
        var inCopy = chain.DocumentId;                                          // its newest run has numbers only in a copy of a sheet
        _ = await RunAsync(db, chain, version, Now, [withoutNumbers, severalRuns, inCopy]);
        _ = await RunAsync(db, chain, version, Now.AddHours(2), [], runDocumentId: withoutNumbers);
        _ = await RunAsync(db, chain, version, Now.AddHours(2), [severalRuns], runDocumentId: severalRuns);
        var sheetRun = await RunAsync(db, chain, version, Now, [oneSheet], runDocumentId: oneSheet);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.CalculationRun SET ModulesProfileJson = {"""{"modules":[],"inputsScope":"sheet:1"}"""} WHERE Id = {sheetRun.Id}");
        var copyRun = await RunAsync(db, chain, version, Now.AddHours(2), [inCopy], runDocumentId: inCopy);
        var copyInstance = await CopyInstanceAsync(builder, db, chain);
        await db.Database.ExecuteSqlAsync(
            $"UPDATE calc.CalculationResult SET TableInstanceId = {copyInstance} WHERE PeriodKey = {Period} AND CalculationRunId = {copyRun.Id}");
        var other = await AddDocumentAsync(db, chain, $"RS{tag}-E");            // newer runs that are not of these documents
        _ = await RunAsync(db, chain, version, Now.AddHours(4), [other], runDocumentId: other);
        var project = await builder.BuildAsync(periodKey: Period, ct: CancellationToken.None);
        _ = await RunAsync(db, project, version, Now.AddHours(5), [project.DocumentId]);
        long[] documents = [inCopy, withoutNumbers, severalRuns, oneSheet, never];
        foreach (var document in documents)
        {
            await EditAsync(document, Period, chain.ColumnDefIds[1], Now.AddHours(1), user: 71);
        }

        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO aud.RowChange
                (ChangedAt, DocumentId, PeriodKey, TableInstanceId, TableDefId, TableRowId, RowKey, Action, ChangedByUserId, Origin)
            VALUES ({Now.AddHours(3)}, {inCopy}, {Period}, {copyInstance}, {chain.TableDefId}, 1, N'R1', 2, 71, N'UserEdit')
            """);

        var map = await StaleResultsByIdsQuery.PeriodDocuments(db, Period).ToListAsync();
        var plain = await StaleResultsQuery.Documents(db, Period).ToListAsync();
        Assert.Equal(plain.OrderBy(r => r.DocumentId), map.OrderBy(r => r.DocumentId));
        Assert.Equal(
            (await StaleResultsQuery.AuthorDocuments(db, Period).ToListAsync()).OrderBy(r => r.DocumentId).ThenBy(r => r.UserId),
            (await StaleResultsByIdsQuery.PeriodAuthorDocuments(db, Period).ToListAsync()).OrderBy(r => r.DocumentId).ThenBy(r => r.UserId));
        Assert.Equal(Now.AddHours(3), Assert.Single(map, r => r.DocumentId == inCopy).Since);   // not the edit before the run of the copy
        Assert.Equal(new[] { inCopy, withoutNumbers, oneSheet }.Order(), map.Select(r => r.DocumentId).Where(documents.Contains).Order());

        var store = new MethodologyStore(db);
        foreach (var document in documents)
        {
            var one = await store.GetCalculationFreshnessAsync(document, Period, null, CancellationToken.None);
            var many = await store.GetCalculationFreshnessManyAsync(document, [Period, Empty], null, CancellationToken.None);
            Assert.Equal(document != severalRuns && document != never, one.IsStale);
            Assert.Equal(
                document == never ? (DateTime?)null : Now.AddHours(document == severalRuns || document == inCopy ? 2 : 0).AddMinutes(1), one.CalculatedAt);
            Assert.Equal((one.IsStale, one.CalculatedAt, one.InputsChangedAt),
                (many[Period].IsStale, many[Period].CalculatedAt, many[Period].InputsChangedAt));
            Assert.Null(many[Empty].CalculatedAt);
            Assert.False((await store.GetCalculationFreshnessAsync(document, Empty, null, CancellationToken.None)).IsStale);
        }

        Assert.DoesNotContain(await StaleResultsByIdsQuery.PeriodDocuments(db, Empty).ToListAsync(), r => documents.Contains(r.DocumentId));
    }

    /// <summary>Adds a copy of the sheet of the document and returns its table instance in the month.</summary>
    private async Task<long> CopyInstanceAsync(TestDocumentBuilder builder, EcrDbContext db, TestDocument chain)
    {
        var copyId = await SheetCopyInstanceTests.AddCopyAsync(builder, chain);
        var store = new RowStore(db, new BulkCellLoader(sql.ConnectionString, 1000), new TestClock(Now));
        await store.EnsureTableInstancesAsync(chain.DocumentId, chain.PeriodKey, CancellationToken.None);
        var instances = await store.GetTableInstancesAsync(chain.DocumentId, chain.PeriodKey, CancellationToken.None);
        return Assert.Single(instances, i => i.SheetCopyId == copyId).TableInstanceId;
    }

    /// <summary>A month where every document has its own current run with <paramref name="rows"/> numbers and an edit after it.</summary>
    private async Task<TestDocument> SeekMonthAsync(
        TestDocumentBuilder builder, EcrDbContext db, int period, int documents, int rows)
    {
        var chain = await builder.BuildAsync(periodKey: period, ct: CancellationToken.None);
        var version = await VersionAsync(db);
        var tag = Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
        for (var i = 0; i < documents; i++)
        {
            var document = await AddDocumentAsync(db, chain, $"SK{tag}-{i}");
            var run = await RunAsync(db, chain, version, Now, [], runDocumentId: document);
            await ResultsAsync(run.Id, version, period, document, rows);
            for (var edit = 1; edit <= 5; edit++)
            {
                await EditAsync(document, period, chain.ColumnDefIds[1], Now.AddMinutes(edit), user: 71);
            }
        }

        return chain;
    }

    private async Task RefreshStatisticsAsync()
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandTimeout = 120;
        command.CommandText = """
            UPDATE STATISTICS calc.CalculationResult;
            UPDATE STATISTICS calc.CalculationRun;
            UPDATE STATISTICS doc.Document;
            UPDATE STATISTICS aud.CellChange;
            """;
        await command.ExecuteNonQueryAsync();
    }

    private EcrDbContext CapturingContext(TextCapture capture)
        => new(new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);

    /// <summary>The command for <paramref name="period"/> with the plan the server makes for <paramref name="compiledFor"/>.</summary>
    private static CapturedCommand WithPlanOf(CapturedCommand command, int period, int compiledFor)
    {
        var parameter = Assert.Single(command.Parameters, p => p.Value is int value && value == period);
        var name = "@" + parameter.ParameterName.TrimStart('@');
        return command with
        {
            Text = command.Text + string.Create(CultureInfo.InvariantCulture, $"\nOPTION (OPTIMIZE FOR ({name} = {compiledFor}))"),
        };
    }

    /// <summary>What the command read: pages and rows of the results, rows out of spools of the journals, pages of runs and documents.</summary>
    private async Task<SeekCost> CostAsync(CapturedCommand command)
    {
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var operators = XDocument.Parse(await ActualPlanAsync(command)).Descendants(ns + "RelOp").ToList();
        _operators = OperatorsText(operators);
        List<XElement> Of(params string[] tables) => [.. operators
            .Where(op => op.Elements().Any(e => e.Elements(ns + "Object").Any(o => tables.Contains((string?)o.Attribute("Table")))))];
        var results = Of("[CalculationResult]");
        Assert.NotEmpty(results);
        var spools = operators.Where(op => ((string?)op.Attribute("PhysicalOp"))!.EndsWith("Spool", StringComparison.Ordinal)
                                           && op.Descendants(ns + "Object").Any(o => (string?)o.Attribute("Table") == "[CellChange]"));

        long Sum(IEnumerable<XElement> of, params string[] names) => of
            .SelectMany(op => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread"))
            .Sum(t => long.Parse(names.Select(n => (string?)t.Attribute(n)).FirstOrDefault(v => v is not null) ?? "0", CultureInfo.InvariantCulture));

        return new SeekCost(
            Sum(results, "ActualLogicalReads"),
            Sum(results, "ActualRowsRead", "ActualRows"),
            Sum(spools, "ActualRows"),
            Sum(Of("[CalculationRun]", "[Document]"), "ActualLogicalReads"));
    }

    private sealed record SeekCost(long ResultReads, long ResultRows, long SpoolRows, long LookupReads);

    /// <summary>Remembers the commands that contain a text.</summary>
    private sealed class TextCapture(string text) : DbCommandInterceptor
    {
        public List<CapturedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains(text, StringComparison.Ordinal))
            {
                Commands.Add(new CapturedCommand(
                    command.CommandText,
                    [.. command.Parameters.Cast<SqlParameter>().Select(p => (SqlParameter)((ICloneable)p).Clone())]));
            }

            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
