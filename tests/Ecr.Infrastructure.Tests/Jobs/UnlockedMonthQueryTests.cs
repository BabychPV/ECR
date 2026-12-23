// tests/Ecr.Infrastructure.Tests/Jobs/UnlockedMonthQueryTests.cs
using System.Data.Common;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Xml.Linq;
using Ecr.Application.Ports;
using Ecr.Domain.Entities.Calculations;
using Ecr.Domain.Entities.Documents;
using Ecr.Domain.ValueObjects;
using Ecr.Infrastructure.Jobs;
using Ecr.Infrastructure.Persistence;
using Ecr.TestKit;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace Ecr.Infrastructure.Tests.Jobs;

/// <summary>The query that finds the months migrated after their last calculation: what it finds and what it reads.</summary>
[Collection("SqlServer")]
public sealed class UnlockedMonthQueryTests(SqlServerFixture sql)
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
    /// Each run is read once, and no join or lookup of the plan works on more rows than there are runs, whatever plan the server chose: with the
    /// values of the call and without knowing them, as for a plan made for another project. When the runs were looked up for each document
    /// and month, a step went through the runs of the month for every document, and read the JSON of each of them again.
    /// </summary>
    /// <param name="months">Whether the call names the months, as a window change does, or not, as an activation and a migration do.</param>
    /// <param name="hint">How the plan is made.</param>
    [Theory]
    [InlineData(true, "RECOMPILE")]
    [InlineData(true, "OPTIMIZE FOR UNKNOWN")]
    [InlineData(false, "RECOMPILE")]
    [InlineData(false, "OPTIMIZE FOR UNKNOWN")]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Reads_each_run_once(bool months, string hint)
    {
        var (chain, _) = await ArrangeLargeAsync();

        var (found, statement) = await FindAsync(new UnlockedMonths(chain.ProjectId, PeriodKeys: months ? Months : null));
        var (rows, reads, most, step) = await RunsReadAsync(statement, hint);

        var runs = LargeDocuments * Months.Length;
        Assert.Equal(runs, found);
        Console.WriteLine(FormattableString.Invariant($"MONTHS {hint}, months {months}: {rows} rows and {reads} pages for {runs} runs, at most {most} rows in one step ({step})"));

        // Twice, because the runs of a document and those of the whole project are two branches; a lookup is a few pages. A plan that
        // knows no values may scan the whole table, with the runs of other tests - also at most twice.
        await using var db = new TestDocumentBuilder(sql.ConnectionString).CreateContext();
        var stored = hint == "RECOMPILE" ? runs : await db.CalculationRuns.CountAsync();
        Assert.InRange(rows, runs, 3 * stored);
        Assert.True(reads <= 12 * runs, $"{reads} pages for {runs} runs");
        Assert.True(most <= 3 * stored, $"{step}: {most} rows for {runs} runs");
    }

    /// <summary>
    /// A returned sheet asks about one month of one document: only its own run and the run of the whole project are read, not those of
    /// the other documents and months. The plan is made for each call, so the conditions that are not given cost nothing.
    /// </summary>
    [Fact]
    [Trait(TestCategories.Stage, TestCategories.Stage8)]
    [Trait(TestCategories.Category, TestCategories.Integration)]
    [Trait("Requirement", "fx-reopen-after-version-migration")]
    public async Task Reads_only_the_runs_of_the_document_and_month_it_is_asked_about()
    {
        var (chain, documents) = await ArrangeLargeAsync();

        var (found, statement) = await FindAsync(
            new UnlockedMonths(chain.ProjectId, documents[7], [Months[2]], new ReturnedSheet(chain.SheetDefId, Older)));
        var (rows, reads, _, _) = await RunsReadAsync(statement, "RECOMPILE");
        var unknown = await RunsReadAsync(statement, "OPTIMIZE FOR UNKNOWN");

        Console.WriteLine(FormattableString.Invariant(
            $"MONTHS one document and month: {rows} rows and {reads} pages; with a plan for unknown values {unknown.Rows} rows and {unknown.Reads} pages"));
        Assert.Equal(1, found);
        Assert.InRange(rows, 1, 8);
        Assert.InRange(reads, 1, 40);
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
                       CONVERT(nvarchar(30), run.CalculatedAt, 126) AS CalculatedAt,
                       CONVERT(nvarchar(30), run.LastRunAt, 126) AS LastRunAt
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

    /// <summary>The number of months found and the statement that found them.</summary>
    private async Task<(int Found, (string Text, SqlParameter[] Parameters) Statement)> FindAsync(UnlockedMonths scope)
    {
        var capture = new Capture();
        await using var db = new EcrDbContext(
            new DbContextOptionsBuilder<EcrDbContext>().UseSqlServer(sql.ConnectionString).AddInterceptors(capture).Options);
        var found = await UnlockedMonthRecalculation.FindMigratedAsync(db, scope, CancellationToken.None);
        return (found.Count, capture.Commands.Single());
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

    /// <summary>Rows and pages the statement read from the runs, and the join, lookup or other step above the tables with the most rows.</summary>
    /// <remarks>A scan of another table is not counted: its size is that of the test database, not of the project.</remarks>
    private async Task<(long Rows, long Reads, long Most, string Step)> RunsReadAsync((string Text, SqlParameter[] Parameters) statement, string hint)
    {
        await using var connection = new SqlConnection(sql.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SET STATISTICS XML ON;";
        await command.ExecuteNonQueryAsync();

        const string Own = "OPTION (RECOMPILE)";
        Assert.Contains(Own, statement.Text, StringComparison.Ordinal);
        command.CommandText = statement.Text.Replace(Own, $"OPTION ({hint})", StringComparison.Ordinal);
        command.Parameters.AddRange([.. statement.Parameters.Select(p => (SqlParameter)((ICloneable)p).Clone())]);
        var plan = "";
        await using (var reader = await command.ExecuteReaderAsync())
        {
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetValue(0) is string text && text.StartsWith("<ShowPlanXML", StringComparison.Ordinal))
                    {
                        plan = text;
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var steps = XDocument.Parse(plan).Descendants(ns + "RelOp").ToList();
        var runs = steps
            .Where(op => op.Elements().Any(e => e.Elements(ns + "Object").Any(o => (string?)o.Attribute("Table") == "[CalculationRun]")))
            .ToList();
        Assert.NotEmpty(runs);
        var most = steps.Where(s => !s.Elements().Any(e => e.Elements(ns + "Object").Any())).MaxBy(s => Sum([s], "ActualRows"))!;
        return (Sum(runs, "ActualRowsRead", "ActualRows"), Sum(runs, "ActualLogicalReads"), Sum([most], "ActualRows"), (string)most.Attribute("PhysicalOp")!);

        long Sum(IEnumerable<XElement> of, params string[] names) => of
            .SelectMany(op => op.Elements(ns + "RunTimeInformation").Elements(ns + "RunTimeCountersPerThread"))
            .Sum(c => long.Parse(
                names.Select(n => (string?)c.Attribute(n)).FirstOrDefault(v => v is not null) ?? "0", CultureInfo.InvariantCulture));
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
    }
}
